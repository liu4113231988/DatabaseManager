using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;

internal static class P0FeatureChecks
{
    public static async Task RunAsync()
    {
        VerifyConcurrentTaskLogs();
        await VerifyQueryDatabaseRefreshAsync();
        var plan = ExecutionPlanParser.Parse(new QueryResult { Rows = new[] { new[] { "[{\"Plan\":{\"Node Type\":\"Hash Join\",\"Total Cost\":40,\"Plans\":[{\"Node Type\":\"Seq Scan\",\"Relation Name\":\"items\",\"Total Cost\":30,\"Actual Total Time\":2.5}]}}]" } } });
        Check(plan.Count == 1 && plan[0].Children[0].ObjectName == "items" && plan[0].Children[0].Milliseconds == 2.5 && plan[0].Children[0].IsHotspot, "Structured execution plan tree and metrics.");
        var sqlitePlan = ExecutionPlanParser.Parse(new QueryResult { Columns = new[] { "id", "parent", "detail" }, Rows = new[] { new[] { "1", "0", "ROOT" }, new[] { "2", "1", "SCAN items" } } });
        Check(sqlitePlan.Count == 1 && sqlitePlan[0].Children.Count == 1 && sqlitePlan[0].Cost is null, "SQLite hierarchy must not invent costs.");
        var invalid = new ConnectionItem { Server = "127.0.0.1", Port = "5432", Ssh = new() { Enabled = true } };
        Throws(() => ConnectionHelper.ToConnectionInfo(invalid), "SSH without a verified host fingerprint must fail closed.");
        Check(ConnectionHelper.ToConnectionInfo(new() { Server = "db", Port = "42", Database = "test" }).Server == "db", "Direct connections must be unchanged.");
        Throws(() => DefaultScheduleService.Validate(new() { ConnectionName = "test", TaskType = "typo" }), "Unknown schedule type must fail.");

        var folder = Path.Combine(Path.GetTempPath(), "dbm-p0-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var connection = new ConnectionItem { Id = Guid.NewGuid().ToString(), Name = "p0", DatabaseType = "Sqlite", Database = Path.Combine(folder, "test.db") };
        ConnectionItem[] catalog = [connection];
        var connections = new QueryExecutionChecks.Connections(catalog);
        var query = new DefaultQueryService(connections);
        query.NotifyConnected(connection.Name);
        try
        {
            File.WriteAllBytes(connection.Database, []);
            Check((await query.ExecuteAsync("p0", "CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT, payload BLOB); INSERT INTO items VALUES (1,'alpha',X'0102'),(2,'beta',X'0304');")).IsSuccess, "Create fixture.");
            var tab = new QueryTabViewModel(query, new DefaultDataEditService(connections)) { ConnectionName = "p0", DatabaseName = connection.Database, SqlText = "SELECT * FROM items", DangerousSqlConfirmationEnabled = false, AutoRefreshAfterSave = false };
            await tab.ExecuteAsync();
            Check(tab.IsResultEditable && tab.Rows.Count == 2, "Simple query editable metadata.");
            tab.PinResultCommand.Execute(null);
            var pinned = tab.ResultSnapshots.Single(s => s.IsPinned);
            int nameIndex = tab.Columns.IndexOf("name");
            Check(tab.ReplaceValues(nameIndex, "alpha", "gamma", false) == 1 && tab.Rows[0][nameIndex] == "alpha", "Replace preview must not mutate.");
            Check(tab.ReplaceValues(nameIndex, "alpha", "gamma", true) == 1 && tab.HasPendingChanges, "Replace marks edits dirty.");
            tab.DatabaseName = "other";
            Check(tab.DatabaseName == connection.Database && tab.HasPendingChanges, "Database switching must preserve unsaved edits.");
            var displayed = tab.SelectedResultSnapshot;
            tab.SelectedResultSnapshot = pinned;
            Check(tab.SelectedResultSnapshot == displayed, "Unsaved edits must prevent result switch.");
            await tab.SaveEditsCommand.ExecuteAsync(null);
            Check(!tab.HasPendingChanges && (await query.ExecuteAsync("p0", "SELECT name FROM items WHERE id=1")).Rows[0][0] == "gamma", "Edited values saved once: " + tab.StatusMessage);
            Check(pinned.Result.Rows[0][nameIndex] == "alpha", "Pinned snapshot must be independent.");
            var row = tab.Rows[0];
            var values = Enumerable.Range(0, tab.Columns.Count).Select(i => row[i]).ToArray();
            values[tab.Columns.IndexOf("payload")] = "0xAABB";
            tab.ApplyFormValues(row, values);
            await tab.SaveEditsCommand.ExecuteAsync(null);
            Check((await query.ExecuteAsync("p0", "SELECT hex(payload) FROM items WHERE id=1")).Rows[0][0] == "AABB", "Binary editing must preserve bytes.");
            tab.IsExecuting = true;
            tab.DatabaseName = "other";
            Check(tab.DatabaseName == connection.Database, "Executing tabs cannot change database.");
            tab.IsExecuting = false;
            Check(await query.BeginTransactionAsync("p0"), "Begin switch guard transaction.");
            tab.DatabaseName = "other";
            Check(tab.DatabaseName == connection.Database, "Active transactions prevent database switching.");
            await query.RollbackAsync("p0");
            Check(await query.SetAutoCommitAsync("p0", true), "Restore auto commit for independent editing and scheduled operations.");
            var sibling = new QueryTabViewModel(query) { ConnectionName = "p0", DatabaseName = connection.Database };
            tab.DatabaseName = "other";
            Check(!tab.IsResultEditable && sibling.DatabaseName == connection.Database && tab.Rows.Count == 2,
                "Switching preserves read-only results and does not affect sibling tabs.");

            var tasks = new CaptureTasks();
            var schedules = new DefaultScheduleService(tasks, connections, query, new DefaultBackupService(), new DefaultExportImportService(connections), storageDirectory: folder);
            var definition = new ScheduleDefinition { Name = "batch", ConnectionName = "p0", Steps = new()
            {
                new() { Name="first", ConnectionName="p0", SqlText="UPDATE items SET name='first' WHERE id=1" },
                new() { Name="fail", ConnectionName="p0", SqlText="SELECT * FROM missing" },
                new() { Name="last", ConnectionName="p0", SqlText="UPDATE items SET name='last' WHERE id=1" },
            }};
            foreach (var step in definition.Steps) step.BindSource(connection);
            schedules.Save(definition);
            schedules.RunNow(definition.Id);
            await tasks.ExecuteAsync();
            Check(tasks.Failed && (await query.ExecuteAsync("p0", "SELECT name FROM items WHERE id=1")).Rows[0][0] == "first", "Stop on failure.");
            definition.ContinueOnFailure = true;
            schedules.Save(definition); schedules.RunNow(definition.Id);
            definition.Steps[2].SqlText = "UPDATE items SET name='unexpected' WHERE id=1";
            await tasks.ExecuteAsync();
            Check(tasks.Failed && (await query.ExecuteAsync("p0", "SELECT name FROM items WHERE id=1")).Rows[0][0] == "last", "Continue on failure, frozen run definition, final failure state.");
            Check(tasks.RunItem!.GetLogSnapshot().Any(l => l.Contains("步骤 3")), "Step logs retained before UI dispatch.");
            definition.Steps[2].SqlText = "UPDATE items SET name='cancelled' WHERE id=1";
            schedules.RunNow(definition.Id);
            tasks.RunItem!.Cts.Cancel(); await tasks.ExecuteAsync();
            Check((await query.ExecuteAsync("p0", "SELECT name FROM items WHERE id=1")).Rows[0][0] == "last", "Cancelled batch must not execute steps.");

            // Stock v1.4.3 stored only connection names. Load a copy of that on-disk format,
            // rather than serializing a definition with the new scheduler before testing it.
            var oldProfiles = Path.Combine(folder, "v143-Profiles");
            var migratedProfiles = Path.Combine(folder, "v144-Profiles");
            Directory.CreateDirectory(oldProfiles);
            Directory.CreateDirectory(migratedProfiles);
            var oldFile = Path.Combine(oldProfiles, "schedules.json");
            var upgradedFile = Path.Combine(migratedProfiles, "schedules.json");
            File.WriteAllText(oldFile, """
                [
                  {"Id":"legacy-single","Name":"old SQL","ConnectionName":"p0","Enabled":true,
                   "ScheduleKind":"EveryNMinutes","IntervalMinutes":1,"CreatedAt":"2024-01-01T00:00:00",
                   "SqlText":"UPDATE items SET name='rebound single' WHERE id=1"},
                  {"Id":"legacy-batch","Name":"old batch","ConnectionName":"p0","Enabled":true,
                   "ScheduleKind":"EveryNMinutes","IntervalMinutes":1,"CreatedAt":"2024-01-01T00:00:00",
                   "Steps":[{"ConnectionName":"p0","SqlText":"UPDATE items SET name='rebound batch' WHERE id=1"}]}
                ]
                """);
            File.Copy(oldFile, upgradedFile);
            var legacyTasks = new CaptureTasks();
            var upgraded = new DefaultScheduleService(legacyTasks, connections, query, new DefaultBackupService(),
                new DefaultExportImportService(connections), storageDirectory: migratedProfiles);
            var oldDefinitions = upgraded.GetAll().OrderBy(d => d.Id).ToArray();
            Check(oldDefinitions.Length == 2 && oldDefinitions.All(d => d.Enabled && !d.HasConnectionBindings),
                "Both enabled v1.4.3 schedules must remain visible and require binding.");
            upgraded.CheckAndRunDue(DateTime.Now);
            Check(legacyTasks.RunItem is null && File.ReadAllText(oldFile) == File.ReadAllText(upgradedFile),
                "The first scan must not run or rewrite name-only plans.");
            foreach (var legacy in oldDefinitions)
            {
                Throws(() => upgraded.RunNow(legacy.Id), "Legacy schedules must not run manually without rebinding.");
                if (legacy.Steps.Count == 0) legacy.BindSource(connection);
                else foreach (var step in legacy.Steps) step.BindSource(connection);
                legacy.Enabled = false;
                upgraded.Save(legacy);
                Check(upgraded.GetAll().Any(d => d.Id == legacy.Id && d.HasConnectionBindings && !d.Enabled),
                    "Rebinding must persist while a plan remains disabled.");
                Check(upgraded.RunNow(legacy.Id), "The rebound plan should be available for a controlled manual run.");
                await legacyTasks.ExecuteAsync();
                var expected = legacy.Steps.Count == 0 ? "rebound single" : "rebound batch";
                Check(!legacyTasks.Failed && (await query.ExecuteStandaloneAsync(connection, "SELECT name FROM items WHERE id=1"))
                    .Rows[0][0] == expected, "The rebound plan must execute only on its selected disposable database.");
            }
            Check(!File.ReadAllText(oldFile).Contains("ConnectionId"), "Verification must not change the original test profiles.");
            Console.WriteLine("v1.4.3 schedule upgrade passed: enabled name-only plans blocked until rebound.");

            var renamed = connection.Clone();
            renamed.Name = "renamed connection";
            catalog[0] = renamed;
            var job = new ScheduleDefinition { Name = "binding", SqlText = "UPDATE items SET name='renamed route' WHERE id=1" };
            job.BindSource(connection);
            schedules.Save(job);
            schedules.RunNow(job.Id);
            await tasks.ExecuteAsync();
            Check(!tasks.Failed && (await query.ExecuteStandaloneAsync(connection, "SELECT name FROM items WHERE id=1"))
                .Rows[0][0] == "renamed route", "Renaming the selected profile must not break its stable binding.");

            var replacement = connection.Clone();
            replacement.Database = Path.Combine(folder, "replacement.db");
            replacement.Id = Guid.NewGuid().ToString();
            File.WriteAllBytes(replacement.Database, []);
            Check((await query.ExecuteStandaloneAsync(replacement,
                "CREATE TABLE items(id integer, name text); INSERT INTO items VALUES (1,'untouched');")).IsSuccess, "Create replacement fixture.");
            catalog[0] = replacement;
            schedules.RunNow(job.Id);
            await tasks.ExecuteAsync();
            Check(tasks.Failed && schedules.GetAll().Single(d => d.Id == job.Id).LastResult!.Contains("不会改用同名连接") &&
                (await query.ExecuteStandaloneAsync(replacement, "SELECT name FROM items WHERE id=1")).Rows[0][0] == "untouched",
                "A same-name replacement must never receive the scheduled SQL.");

            replacement.Id = connection.Id;
            schedules.RunNow(job.Id);
            await tasks.ExecuteAsync();
            Check(tasks.Failed && schedules.GetAll().Single(d => d.Id == job.Id).LastResult!.Contains("已变更") &&
                (await query.ExecuteStandaloneAsync(replacement, "SELECT name FROM items WHERE id=1")).Rows[0][0] == "untouched",
                "Changing the target on the same ID must also block the scheduled SQL.");

            catalog[0] = connection;
            var batch = new ScheduleDefinition { Name = "preflight", ContinueOnFailure = true };
            var first = new ScheduleDefinition { Name = "would write", SqlText = "UPDATE items SET name='incorrect'" };
            first.BindSource(connection);
            var second = new ScheduleDefinition { Name = "missing binding", SqlText = "SELECT 1" };
            var removed = connection.Clone();
            removed.Id = Guid.NewGuid().ToString();
            second.BindSource(removed);
            batch.Steps = [first, second];
            schedules.Save(batch);
            schedules.RunNow(batch.Id);
            await tasks.ExecuteAsync();
            Check(tasks.Failed && (await query.ExecuteStandaloneAsync(connection, "SELECT name FROM items WHERE id=1"))
                .Rows[0][0] == "renamed route", "Every batch route must be checked before the first step writes.");

            await VerifyScheduleCadenceAsync(folder,connection,connections,query);
            await VerifyScheduleStorageAsync(folder, connection, connections, query);

        }
        finally
        {
            await query.CloseConnectionAsync(connection.Name);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, true); }
            catch (IOException) { Console.WriteLine("Temporary SQLite files are still held by the provider: " + folder); }
        }
        Console.WriteLine("P0 feature regression checks passed.");
    }
    // A provider can report cancellation as a QueryResult rather than throwing.
    private sealed class CancelSecondSql(IDbConnectionService profiles) : DefaultQueryService(profiles), IQueryService
    {
        Task<QueryResult> IQueryService.ExecuteStandaloneAsync(ConnectionItem c,string sql,CancellationToken ct,int timeout) =>
            sql == "SELECT cancelled_fixture" ? Task.FromResult(new QueryResult {IsCancelled=true,ErrorMessage="已取消"}) : ExecuteStandaloneAsync(c,sql,ct,timeout);
    }

    private static async Task VerifyScheduleCadenceAsync(string folder, ConnectionItem c, IDbConnectionService profiles, IQueryService query)
    {
        var tasks=new CaptureTasks(); var storage=Path.Combine(folder,"cadence");
        DefaultScheduleService Open(CaptureTasks taskCenter) => new(taskCenter,profiles,new CancelSecondSql(profiles),new DefaultBackupService(),new DefaultExportImportService(profiles),storageDirectory:storage);
        var service=Open(tasks);
        var anchor=new DateTime(2096,3,1,0,0,0,DateTimeKind.Utc);
        var leap=new ScheduleDefinition { Name="leap", CreatedAt=anchor, ScheduleKind="Cron", CronExpression="0 0 29 2 *", SqlText="INSERT INTO cadence VALUES(1)" };
        leap.BindSource(c); service.Save(leap);
        await query.ExecuteStandaloneAsync(c,"CREATE TABLE cadence(n INTEGER)");
        var next=service.ComputeNextRun(leap,anchor);
        Check(next == new DateTime(2104,2,29) && next.Value.Kind==DateTimeKind.Utc,"Leap schedule crosses non-leap century without fallback.");
        service.CheckAndRunDue(new DateTime(2104,2,28,23,59,59)); Check(tasks.RunItem is null,"Never run leap-day writes early.");
        service.CheckAndRunDue(next!.Value); await tasks.ExecuteAsync();
        Check(!tasks.Failed && (await query.ExecuteStandaloneAsync(c,"SELECT COUNT(*) FROM cadence")).Rows[0][0]=="1","Exactly one due SQLite INSERT.");
        foreach(var kind in new[]{"Cron", "EveryDay","EveryNMinutes","unknown"})
        {
            var bad=leap.Clone(); bad.ScheduleKind=kind; bad.CronExpression="0 0 31 2 *"; bad.DailyTime="25:61"; bad.IntervalMinutes=0;
            Throws(()=>service.Save(bad),"Invalid schedule must not replace the saved plan.");
            Check(service.ComputeNextRun(bad,anchor) is null,"Invalid timing must not acquire a synthetic next run.");
        }
        Check(!CronSchedule.TryGetNextOccurrence("0,,30 * * * *", anchor,out _,out _),"Reject empty list items.");
        Check(!CronSchedule.TryGetNextOccurrence("* * * * *", DateTime.MaxValue,out _,out _),"No overflow at end of calendar.");
        var file=Path.Combine(storage,"schedules.json"); await File.WriteAllTextAsync(file,(await File.ReadAllTextAsync(file)).Replace("0 0 29 2 *","0 0 31 2 *"));
        var reopenedTasks=new CaptureTasks(); var reopened=Open(reopenedTasks); reopened.CheckAndRunDue(new DateTime(2110,1,1));
        Check(reopenedTasks.RunItem is null,"Loaded impossible schedule must not submit SQL."); Throws(()=>reopened.RunNow(leap.Id),"Invalid stored schedule must require repair.");
        var batch=new ScheduleDefinition {Name="cancel",ContinueOnFailure=true,Steps=[new(){SqlText="INSERT INTO cadence VALUES(2)"},new(){SqlText="SELECT cancelled_fixture"},new(){SqlText="INSERT INTO cadence VALUES(3)"}]};
        foreach(var step in batch.Steps)step.BindSource(c);
        reopened.Save(batch); reopened.RunNow(batch.Id); await reopenedTasks.ExecuteAsync();
        Check(reopened.GetAll().Single(d=>d.Id==batch.Id).LastResult?.StartsWith("已取消；已有 1 个步骤完成")==true &&
            (await query.ExecuteStandaloneAsync(c,"SELECT COUNT(*) FROM cadence")).Rows[0][0]=="2","Provider cancellation stops subsequent SQL while reporting committed prior steps.");
    }

    private static async Task VerifyScheduleStorageAsync(string folder, ConnectionItem connection,
        IDbConnectionService connections, IQueryService query)
    {
        var storage = Path.Combine(folder, "schedule-storage");
        var file = Path.Combine(storage, "schedules.json");
        var held = file + ".held";
        var tasks = new CaptureTasks();
        DefaultScheduleService Open() => new(tasks, connections, query, new DefaultBackupService(),
            new DefaultExportImportService(connections), storageDirectory: storage);
        var service = Open();
        var failuresReportedAsChanges = 0;
        service.SchedulesChanged += () => failuresReportedAsChanges++;
        var saved = new ScheduleDefinition
        {
            Name = "saved", SqlText = "UPDATE items SET name='saved' WHERE id=1",
            ScheduleKind = "EveryNMinutes", IntervalMinutes = 1, CreatedAt = DateTime.Now.AddHours(-1),
        };
        saved.BindSource(connection);
        service.Save(saved);
        var original = File.ReadAllBytes(file);
        var changed = saved.Clone();
        changed.SqlText = "UPDATE items SET name='unsaved' WHERE id=1";
        var added = changed.Clone();
        added.Id = Guid.NewGuid().ToString("N");

        // Force an I/O failure on every platform without relying on chmod or disk exhaustion.
        File.Move(file, held);
        Directory.CreateDirectory(file);
        try
        {
            ExpectStorageFailure(() => service.Save(changed));
            Check(service.GetAll().Single().SqlText == saved.SqlText,
                "A failed update must retain the last saved SQL in the running scheduler.");
            ExpectStorageFailure(() => service.Save(added));
            Check(service.GetAll().Count == 1, "A failed insert must not add runnable work.");
            ExpectStorageFailure(() => service.Delete(saved.Id));
            Check(service.GetAll().Single().Id == saved.Id, "A failed delete must not drop the saved definition.");
            Check(failuresReportedAsChanges == 1, "Failed persistence must not publish a change.");
            Check(File.ReadAllBytes(held).SequenceEqual(original), "Failed persistence must not mutate the previous file.");
        }
        finally
        {
            Directory.Delete(file);
            File.Move(held, file);
        }

        // External callers and a stale edit form must never modify the live definition.
        saved.SqlText = changed.SqlText;
        var stale = service.GetAll().Single();
        service.GetAll().Single().SqlText = changed.SqlText;
        Throws(() => service.RunNow(added.Id), "An unsaved schedule must not run on demand.");
        service.CheckAndRunDue(DateTime.Now);
        Check(!service.RunNow(saved.Id), "An already submitted schedule must not be started again.");
        await tasks.ExecuteAsync();
        Check(!tasks.Failed && (await query.ExecuteStandaloneAsync(connection, "SELECT name FROM items WHERE id=1"))
            .Rows[0][0] == "saved", "The scheduler must run only the saved SQL after failed edits.");
        var initialRun = Open().GetAll().Single().LastRunAt;
        Check(initialRun.HasValue && stale.LastRunAt is null, "Reload must retain execution history without mutating old views.");
        stale.Name = "edited after run";
        service.Save(stale);
        Check(Open().GetAll().Single().LastRunAt == initialRun, "Saving a stale edit must not erase a newer run result.");

        var beforeHistoryFailure = File.ReadAllBytes(file);
        Check(service.RunNow(saved.Id), "Manual run must use the saved definition.");
        File.Move(file, held);
        Directory.CreateDirectory(file);
        try
        {
            await tasks.ExecuteAsync();
            var run = tasks.RunItem!;
            Check(!tasks.Failed && run.GetLogSnapshot().Any(log => log.Contains("任务执行结果未写入计划文件")),
                "History failure must be visible without masking successful SQL.");
            service.CheckAndRunDue(DateTime.Now);
            Check(ReferenceEquals(run, tasks.RunItem), "A history write error must not immediately resubmit the completed run.");
        }
        finally
        {
            Directory.Delete(file);
            File.Move(held, file);
        }
        Check(File.ReadAllBytes(file).SequenceEqual(beforeHistoryFailure), "History failure must leave persisted plans intact.");

        var corrupt = "{ broken";
        File.WriteAllText(file, corrupt);
        ExpectStorageFailure(() => service.Save(stale));
        var blocked = Open();
        Check(blocked.StorageLoadError is not null && blocked.GetAll().Count == 0,
            "Invalid JSON must disable scheduling and report a specific load error.");
        ExpectStorageFailure(() => blocked.Save(stale));
        ExpectStorageFailure(() => blocked.RunNow(stale.Id));
        Check(File.ReadAllText(file) == corrupt, "Corrupt or externally changed files must not be overwritten.");
        Check(!Directory.EnumerateFiles(storage, "*.tmp").Any(), "An unsuccessful write must not leave a staging file.");

    }

    private static void ExpectStorageFailure(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        throw new InvalidOperationException("The injected schedule write error should reach the caller.");
    }

    private static async Task VerifyQueryDatabaseRefreshAsync()
    {
        var connection = new ConnectionItem { Name = "startup", DatabaseType = "Postgres", Database = "app_db" };
        var connections = new QueryExecutionChecks.Connections(connection);
        var query = new DefaultQueryService(connections);
        var schema = new DefaultDbSchemaService(connections);
        var explorer = new ObjectsExplorerViewModel(schema);
        var vm = new MainWindowViewModel(schema, connections, query, new DefaultDataEditService(connections),
            explorer, new QueryEditorViewModel(query));
        await vm.InitializeAsync();
        var node = explorer.FindConnectionNode(connection.Name)!;
        node.Children.Add(new DbObjectTreeNode { Name = "report_db", NodeType = DbObjectTreeNodeType.Database });
        var tab = vm.OpenSqlInNewTab(connection.Name, "SELECT 1", connection.Database);
        for (int i = 0; i < 30; i++) vm.RefreshQueryDatabases(tab);
        Check(connections.ReadCount == 1, "Startup and database selectors must share the loaded connections.");
        Check(tab.AvailableDatabases.SequenceEqual(new[] { "app_db", "report_db" }), "Database choices retain the current context and loaded databases.");
        node.Children.Add(new DbObjectTreeNode { Name = "new_db", NodeType = DbObjectTreeNodeType.Database });
        vm.RefreshQueryDatabases(tab);
        Check(tab.AvailableDatabases.Contains("new_db"), "Database choices must reflect newly loaded tree nodes.");
        connection.DatabaseType = "Sqlite";
        await vm.RefreshConnectionsAsync();
        vm.RefreshQueryDatabases(tab);
        Check(connections.ReadCount == 2 && tab.AvailableDatabases.Count == 0, "Explicit connection refresh must still reload profiles and clear unsupported choices.");
    }

    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static void Throws(Action action, string message) { try { action(); } catch (InvalidOperationException) { return; } throw new InvalidOperationException(message); }
    private static void VerifyConcurrentTaskLogs()
    {
        var previousContext = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(null);
            var run = new TaskRun("Parallel logs", "test");
            Parallel.For(0, 4_000, i =>
            {
                run.Report($"message {i}");
                if (i % 32 == 0)
                    Check(run.GetLogSnapshot().Count <= 500, "A live history snapshot must stay bounded.");
            });
            run.Report(" ");
            Check(run.GetLogSnapshot().Count == 500 && run.Logs.SequenceEqual(run.GetLogSnapshot()),
                "Concurrent reports must keep the last 500 lines in the same order in the display and history.");

            var ui = new QueuedTaskContext();
            SynchronizationContext.SetSynchronizationContext(ui);
            var tasks = new DefaultTaskCenterService();
            var monitor = new TaskCenterViewModel(tasks);
            monitor.Open();
            int logRefreshes = 0;
            var owner = Environment.CurrentManagedThreadId;
            const string summary = "test task finished";
            var finished = tasks.Run("Queued logs", "test", (item, _) =>
            {
                Check(monitor.Runs.Contains(item), "An already open task center must see new work without manual refresh.");
                monitor.SelectedRun = item;
                item.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(TaskRun.DisplayLogText)) logRefreshes++; };
                item.Logs.CollectionChanged += (_, _) =>
                    Check(Environment.CurrentManagedThreadId == owner, "Task log notifications must run on the owner thread.");
                var producer = new Thread(() =>
                {
                    for (int i = 0; i < 1_000; i++) item.Report($"queued {i}");
                });
                producer.Start();
                producer.Join();
                Check(ui.Pending.Count == 1 && item.Logs.Count == 1,
                    "Background reports must queue only one callback and not mutate the UI collection.");
                item.ResultSummary = summary;
                return Task.CompletedTask;
            });

            var history = tasks.GetHistory().First();
            Check(finished.State == TaskRunState.Completed && finished.ProgressText == "queued 999"
                && finished.Logs.Count == 500 && finished.Logs[^2].EndsWith("queued 999", StringComparison.Ordinal)
                && finished.Logs[^1].EndsWith(summary, StringComparison.Ordinal)
                && history.Logs.SequenceEqual(finished.Logs),
                "Completion must drain pending logs before the final summary and persistence.");
            if (!ui.Pending.TryDequeue(out var callback))
                throw new InvalidOperationException("Expected a queued UI callback after completion.");
            callback();
            Check(finished.Logs.SequenceEqual(history.Logs), "The delayed callback must not append duplicates.");
            Check(logRefreshes == 1 && finished.DisplayLogText.Contains("queued 999") && finished.ProgressOrResult == summary &&
                ReferenceEquals(monitor.SelectedRun, finished), "Bursty logs must update selected text once per drain; show the final result and retain selection.");
            var live = tasks.Register("live", "fixture");
            live.Report("in progress");
            Check(live.ProgressOrResult == "in progress" && monitor.Runs[0] == live && monitor.SelectedRun == finished,
                "New running rows must display progress without moving the current selection.");
            monitor.Close();
            tasks.Register("after close", "fixture");
            Check(monitor.Runs[0] == live, "Closed windows must no longer observe the service.");
            run.Cts.Dispose();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }
    }

    private sealed class QueuedTaskContext : SynchronizationContext
    {
        public System.Collections.Concurrent.ConcurrentQueue<Action> Pending { get; } = new();
        public override void Post(SendOrPostCallback d, object? state) => Pending.Enqueue(() => d(state));
    }

    private sealed class CaptureTasks : ITaskCenterService
    {
        private Func<TaskRun,CancellationToken,Task>? _work;
        public TaskRun? RunItem;
        public bool Failed;
        public async Task ExecuteAsync() { Failed = false; try { await _work!(RunItem!, RunItem!.Cts.Token); } catch { Failed = true; } }
        public TaskRun Run(string title,string category,Func<TaskRun,CancellationToken,Task> work) { _work=work; return RunItem=new TaskRun(title,category); }
        public IReadOnlyList<TaskRun> Runs => Array.Empty<TaskRun>();
        public int RunningCount => 0;
        public bool HasRunning => false;
        public event Action<TaskRun>? TaskFinished { add {} remove {} }
        public event Action? RunsChanged { add {} remove {} }
        public TaskRun Register(string title,string category) => new(title,category);
        public void Cancel(string id) => RunItem?.Cts.Cancel();
        public IReadOnlyList<TaskHistoryEntry> GetHistory() => Array.Empty<TaskHistoryEntry>();
    }
}
