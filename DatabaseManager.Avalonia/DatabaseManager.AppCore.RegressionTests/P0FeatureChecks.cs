using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;

internal static class P0FeatureChecks
{
    public static async Task RunAsync()
    {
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
            schedules.RunNow(definition);
            await tasks.ExecuteAsync();
            Check(tasks.Failed && (await query.ExecuteAsync("p0", "SELECT name FROM items WHERE id=1")).Rows[0][0] == "first", "Stop on failure.");
            definition.ContinueOnFailure = true;
            schedules.Save(definition); schedules.RunNow(definition);
            definition.Steps[2].SqlText = "UPDATE items SET name='unexpected' WHERE id=1";
            await tasks.ExecuteAsync();
            Check(tasks.Failed && (await query.ExecuteAsync("p0", "SELECT name FROM items WHERE id=1")).Rows[0][0] == "last", "Continue on failure, frozen run definition, final failure state.");
            Check(tasks.RunItem!.GetLogSnapshot().Any(l => l.Contains("步骤 3")), "Step logs retained before UI dispatch.");
            definition.Steps[2].SqlText = "UPDATE items SET name='cancelled' WHERE id=1";
            schedules.RunNow(definition);
            tasks.RunItem!.Cts.Cancel(); await tasks.ExecuteAsync();
            Check((await query.ExecuteAsync("p0", "SELECT name FROM items WHERE id=1")).Rows[0][0] == "last", "Cancelled batch must not execute steps.");

            var legacy = new ScheduleDefinition
            {
                Name = "legacy", ConnectionName = connection.Name, SqlText = "UPDATE items SET name='unsafe'",
                ScheduleKind = "EveryNMinutes", IntervalMinutes = 1, CreatedAt = DateTime.Now.AddDays(-1),
            };
            schedules.Save(legacy);
            var previousRun = tasks.RunItem;
            schedules.CheckAndRunDue(DateTime.Now);
            Check(ReferenceEquals(previousRun, tasks.RunItem), "Legacy schedules must not run automatically by name.");
            Throws(() => schedules.RunNow(legacy), "Legacy schedules must not run manually without rebinding.");
            schedules.Delete(legacy.Id);

            var renamed = connection.Clone();
            renamed.Name = "renamed connection";
            catalog[0] = renamed;
            var job = new ScheduleDefinition { Name = "binding", SqlText = "UPDATE items SET name='renamed route' WHERE id=1" };
            job.BindSource(connection);
            schedules.Save(job);
            schedules.RunNow(job);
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
            schedules.RunNow(job);
            await tasks.ExecuteAsync();
            Check(tasks.Failed && schedules.GetAll().Single(d => d.Id == job.Id).LastResult!.Contains("不会改用同名连接") &&
                (await query.ExecuteStandaloneAsync(replacement, "SELECT name FROM items WHERE id=1")).Rows[0][0] == "untouched",
                "A same-name replacement must never receive the scheduled SQL.");

            replacement.Id = connection.Id;
            schedules.RunNow(job);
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
            schedules.RunNow(batch);
            await tasks.ExecuteAsync();
            Check(tasks.Failed && (await query.ExecuteStandaloneAsync(connection, "SELECT name FROM items WHERE id=1"))
                .Rows[0][0] == "renamed route", "Every batch route must be checked before the first step writes.");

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
