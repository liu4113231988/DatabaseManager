using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;
using Microsoft.Data.Sqlite;

internal static class WriteSafetyChecks
{
    public static async Task RunAsync()
    {
        var folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"write-safety-{Guid.NewGuid():N}"));
        try
        {
            await VerifyRestoreAsync(folder.FullName);
            await VerifyOnlineBackupAsync(folder.FullName);
            await VerifySyncAsync(folder.FullName);
            await VerifyQueryConfirmationsAsync(folder.FullName);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var file in folder.GetFiles()) file.Delete();
            folder.Delete();
        }
        Console.WriteLine("Write safety checks passed: restore validation, partial sync failure and query confirmations.");
    }

    private static async Task VerifyRestoreAsync(string folder)
    {
        var restore = new DefaultBackupService();
        var target = await CreateAsync(folder, "target", "original", "fixture key");
        var invalid = Path.Combine(folder, "invalid.bak");
        await File.WriteAllTextAsync(invalid, "Not a SQLite database");
        var original = await File.ReadAllBytesAsync(target.Database);
        Check(!(await restore.RestoreAsync(target, invalid, null)).IsOK, "An invalid backup must report failure.");
        var tasks = new DefaultTaskCenterService();
        var finished = new TaskCompletionSource<TaskRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        tasks.TaskFinished += run => finished.TrySetResult(run);
        var backupWindow = new BackupViewModel(new QueryExecutionChecks.Connections(target), restore, tasks);
        backupWindow.SetTargetConnection(target);
        Check(await backupWindow.RefreshConnectionsAsync(), "The restore fixture must select its target.");
        backupWindow.RestoreFilePath = invalid;
        backupWindow.ConfirmRestore = (_, _, _) => Task.FromResult(true);
        await backupWindow.RestoreCommand.ExecuteAsync(null);
        Check((await finished.Task.WaitAsync(TimeSpan.FromSeconds(10))).State == TaskRunState.Failed,
            "An invalid restore must also be marked as failed by the task center.");

        var encrypted = await CreateAsync(folder, "backup #%;", "restored", "fixture key");
        var wrongKey = target.Clone();
        wrongKey.Password = "wrong key";
        Check(!(await restore.RestoreAsync(wrongKey, encrypted.Database, null)).IsOK, "An encrypted backup must require the target key.");
        Check(original.SequenceEqual(File.ReadAllBytes(target.Database)), "Rejected backups must leave the target unchanged.");
        Check(!Directory.EnumerateFiles(folder, "*.restore-*", SearchOption.TopDirectoryOnly).Any(),
            "Rejected backups must remove staged files.");

        using var canceled = new CancellationTokenSource();
        try
        {
            await restore.RestoreAsync(target, encrypted.Database, null, _ => canceled.Cancel(), canceled.Token);
            throw new InvalidOperationException("Canceling a restore must stop before replacing the database.");
        }
        catch (OperationCanceledException) { }
        Check(original.SequenceEqual(File.ReadAllBytes(target.Database)), "A canceled restore must preserve the existing database.");

        var query = new DefaultQueryService(new QueryExecutionChecks.Connections(target));
        Check((await query.ExecuteStandaloneAsync(target, "SELECT value FROM sample")).Rows.Single()[0] == "original",
            "Read through the normal connection before replacing the file.");
        var result = await restore.RestoreAsync(target, encrypted.Database, null);
        Check(result.IsOK, $"A valid SQLCipher backup must restore: {result.Message}");
        var safetyCopy = Directory.GetFiles(folder, "target.db.before-restore-*.bak").Single();
        Check(original.SequenceEqual(File.ReadAllBytes(safetyCopy)), "The safety copy must preserve the previous database.");
        Check((await query.ExecuteStandaloneAsync(target, "SELECT value FROM sample")).Rows.Single()[0] == "restored",
            "The restored file must open with the configured key and contain the backup data.");
    }

    private static async Task VerifyOnlineBackupAsync(string folder)
    {
        foreach (var key in new string?[] { null, "fixture-key" })
        {
            var source = await CreateAsync(folder, key == null ? "plain-wal" : "keyed-wal", "baseline", key);
            var info = ConnectionHelper.ToConnectionInfo(source);
            var cs = new SqliteConnectionStringBuilder(new DatabaseInterpreter.Core.SqliteConnectionStringBuilder().BuildConntionString(info)) { Pooling = false };
            using var writer = new SqliteConnection(cs.ConnectionString);
            writer.Open();
            using var cmd = writer.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;";
            cmd.ExecuteNonQuery();
            using var reader = new SqliteConnection(cs.ConnectionString);
            reader.Open();
            using var oldRead = reader.BeginTransaction(deferred: true);
            using var snapshot = reader.CreateCommand();
            snapshot.Transaction = oldRead;
            snapshot.CommandText = "SELECT value FROM sample";
            Check((string?)snapshot.ExecuteScalar() == "baseline", "The old reader needs a pinned snapshot.");
            cmd.CommandText = "UPDATE sample SET value='new WAL commit';";
            cmd.ExecuteNonQuery();
            var service = new DefaultBackupService();
            var first = await service.BackupAsync(source, folder, null, false);
            Check(first.IsOK && File.Exists(first.FilePath), "Active WAL backup: " + first.Message);
            var zipped = await service.BackupAsync(source, folder, null, true);
            Check(zipped.IsOK, "ZIP backup: " + zipped.Message);
            using var archive = System.IO.Compression.ZipFile.OpenRead(zipped.FilePath);
            var extracted = Path.Combine(folder, "extract-" + Path.GetFileName(first.FilePath));
            using (var entry = archive.Entries.Single().Open())
            using (var file = File.Create(extracted)) await entry.CopyToAsync(file);
            foreach (var path in new[] { first.FilePath, extracted })
            {
                var db = source.Clone();
                db.Database = path;
                var q = new DefaultQueryService(new QueryExecutionChecks.Connections(db));
                var rows = await q.ExecuteStandaloneAsync(db, "SELECT value FROM sample");
                Check(rows.IsSuccess && rows.Rows.Single()[0] == "new WAL commit", "Backup must include committed WAL content.");
                if (key != null)
                {
                    db.Password = "incorrect";
                    Check(!(await q.ExecuteStandaloneAsync(db, "SELECT value FROM sample")).IsSuccess, "A keyed backup must still require its key.");
                }
            }
            Check((string?)snapshot.ExecuteScalar() == "baseline", "Backup must not displace the existing reader.");
            var second = await service.BackupAsync(source, folder, null, false);
            Check(second.IsOK && first.FilePath != second.FilePath && File.Exists(first.FilePath), "Repeated backups must not overwrite earlier artifacts.");
        }
        Console.WriteLine("SQLite WAL snapshots passed: pinned reader, latest committed data, keyed and unkeyed files, ZIP and independent outputs.");
    }

    private static async Task VerifySyncAsync(string folder)
    {
        var target = await CreateAsync(folder, "sync", "original");
        var service = new DefaultSyncScriptService();
        var first = new ScriptItem("first", "UPDATE sample SET value='committed' WHERE id=1;", ScriptKind.Data);
        var failed = new ScriptItem("failed", "INSERT INTO sample VALUES (2,'rollback'); INSERT INTO absent_table VALUES (1);", ScriptKind.Data);
        var last = new ScriptItem("last", "INSERT INTO sample VALUES (3,'skip');", ScriptKind.Data);
        var result = await service.ExecuteScriptsAsync(target, [first, failed, last]);
        Check(!result.IsSuccess && result.ExecutedCount == 1 && result.Message.Contains("已确认完成：first")
            && result.Message.Contains("失败：failed") && result.Message.Contains("未执行：last"),
            "Sync failure must distinguish completed, failed and skipped scripts.");

        var query = new DefaultQueryService(new QueryExecutionChecks.Connections(target));
        var rows = await query.ExecuteStandaloneAsync(target, "SELECT value FROM sample ORDER BY id");
        Check(rows.Rows.Single()[0] == "committed", "The failed table must roll back and later scripts must not execute.");

        var tasks = new DefaultTaskCenterService();
        var finished = new TaskCompletionSource<TaskRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        tasks.TaskFinished += run => finished.TrySetResult(run);
        var preview = new ScriptPreviewViewModel(service, tasks) { TargetConnection = target };
        preview.RequestExecuteConfirm = (_, _) => Task.FromResult(true);
        preview.Scripts.Add(failed);
        await preview.ExecuteSelectedCommand.ExecuteAsync(null);
        var task = await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Check(task.State == TaskRunState.Failed && preview.StatusMessage.Contains("执行失败"),
            "Manual sync failure must propagate to the task center.");
    }

    public static async Task RunStructuralPreviewAsync()
    {
        var folder = Directory.CreateTempSubdirectory("schema-preview-");
        try { await VerifyStructuralPreviewAsync(folder.FullName); }
        finally { SqliteConnection.ClearAllPools(); folder.Delete(true); }
    }

    private static async Task VerifyStructuralPreviewAsync(string folder)
    {
        var source = await CreateAsync(folder, "ddl-source", "source");
        var target = await CreateAsync(folder, "ddl-target", "target");
        var other = await CreateAsync(folder, "ddl-other", "other");
        var profiles = new QueryExecutionChecks.Connections(source, target, other);
        var query = new DefaultQueryService(profiles);
        var compare = new SchemaCompareViewModel(profiles, new DefaultCompareService(), new DefaultSyncScriptService());
        await compare.RefreshConnectionsAsync();
        Check(compare.SourceConnection == source && compare.TargetConnection == target,
            "Different default connections must be chosen, including profiles without persistent IDs.");
        async Task<string> Scalar(ConnectionItem db, string sql) => (await query.ExecuteStandaloneAsync(db, sql)).Rows.Single()[0]!;
        async Task<string> Indexes(ConnectionItem db) => await Scalar(db,
            "SELECT coalesce(group_concat(name, ','),'') FROM (SELECT name FROM sqlite_master WHERE type='index' AND name LIKE 'ix_%' ORDER BY name)");
        Check((await query.ExecuteStandaloneAsync(source, "CREATE INDEX ix_keep ON sample(value); CREATE INDEX ix_skip ON sample(id);")).IsSuccess,
            "The fixture must create two distinct source-only indexes.");
        await compare.ExecuteCommand.ExecuteAsync(null);
        var group = compare.DifferenceRoots.Single();
        var table = group.Children.Single();
        var children = table.Children.SelectMany(f => f.Children).ToList();
        var skip = children.Single(x => x.Text == "ix_skip");
        skip.IsSelected = false;
        Check(group.SelectionState == null && table.SelectionState == null && !table.IsSelected, "An unchecked leaf must mark all groups mixed.");
        var previews = new List<ScriptPreviewViewModel>();
        compare.RequestScriptPreview = previews.Add;
        await compare.GenerateScriptsCommand.ExecuteAsync(null);
        Check(previews.Count == 1, compare.StatusMessage);
        var preview = previews.Single();
        var sql = preview.Scripts.Single().SqlText;
        Check(sql.Contains("ix_keep") && !sql.Contains("ix_skip") && !sql.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase),
            "Partial SQL must mention the chosen index only.");
        await preview.ExecuteSelectedCommand.ExecuteAsync(null);
        Check(await Indexes(target) == "", "Missing confirmation must not write.");

        preview.RequestExecuteConfirm = (_, _) => { preview.TargetConnection = other; return Task.FromResult(true); };
        await preview.ExecuteSelectedCommand.ExecuteAsync(null);
        Check(await Indexes(other) == "" && await Indexes(target) == "", "Changed confirmation destination must not write either database.");
        preview.TargetConnection = target.Clone();
        preview.RequestExecuteConfirm = (_, _) => { preview.Scripts[0].SqlText = "DROP TABLE sample;"; return Task.FromResult(true); };
        await preview.ExecuteSelectedCommand.ExecuteAsync(null);
        Check(await Scalar(target, "SELECT value FROM sample") == "target", "Changed SQL must not execute.");
        preview.Scripts[0].SqlText = sql;
        preview.RequestExecuteConfirm = (_, _) => { skip.IsSelected = true; return Task.FromResult(true); };
        await preview.ExecuteSelectedCommand.ExecuteAsync(null);
        Check(await Indexes(target) == "", "Changing the original comparison selection must reject its preview.");
        skip.IsSelected = false;
        await compare.GenerateScriptsCommand.ExecuteAsync(null);
        preview = previews.Last();
        preview.RequestExecuteConfirm = (_, count) => Task.FromResult(count == 1);
        await preview.ExecuteSelectedCommand.ExecuteAsync(null);
        Check(await Indexes(target) == "ix_keep" && await Indexes(source) == "ix_keep,ix_skip",
            "Only the selected source index may be created, and only on the target.");
        await compare.GenerateRollbackCommand.ExecuteAsync(null);
        var undo = previews.Last();
        Check(undo != preview && undo.Scripts.Count == 1 && undo.Scripts[0].SqlText.Contains("ix_keep")
            && !undo.Scripts[0].SqlText.Contains("ix_skip"), compare.StatusMessage);
        undo.RequestExecuteConfirm = (_, _) => Task.FromResult(true);
        await undo.ExecuteSelectedCommand.ExecuteAsync(null);
        Check(await Indexes(target) == "" && await Scalar(target, "SELECT value FROM sample") == "target",
            "Partial rollback must only drop the selected index and retain table data.");
        compare.SelectedObjectType = compare.ObjectTypes[1];
        Check(compare.DifferenceRoots.Count == 0 && !compare.GenerateScriptsCommand.CanExecute(null),
            "Object type change must clear stale differences and disable generation.");
        await preview.ExecuteSelectedCommand.ExecuteAsync(null);
        Check(await Indexes(target) == "", "Preview belonging to an invalidated comparison must reject execution.");
        await compare.ExecuteCommand.ExecuteAsync(null);
        Check(compare.DifferenceRoots.Count == 0, "Unchanged objects must not appear as actionable differences.");

        // A partial rollback of this new column would drop a column and could also drop another index.
        Check((await query.ExecuteStandaloneAsync(source, "ALTER TABLE sample ADD extra_col TEXT;")).IsSuccess, "Column fixture setup failed.");
        compare.SelectedObjectType = compare.ObjectTypes[0];
        await compare.ExecuteCommand.ExecuteAsync(null);
        table = compare.DifferenceRoots.Single().Children.Single();
        table.IsSelected = false;
        table.Children.SelectMany(f => f.Children).Single(c => c.Text == "extra_col").IsSelected = true;
        var countBefore = previews.Count;
        await compare.GenerateRollbackCommand.ExecuteAsync(null);
        Check(previews.Count == countBefore && compare.StatusMessage.Contains("未选约束或索引"), compare.StatusMessage);
        Check((await query.ExecuteStandaloneAsync(source, "ALTER TABLE sample RENAME TO old_sample; CREATE TABLE sample(id INTEGER PRIMARY KEY,value INTEGER); DROP TABLE old_sample;")).IsSuccess,
            "SQLite rebuild fixture setup failed.");
        await compare.ExecuteCommand.ExecuteAsync(null);
        countBefore = previews.Count;
        await compare.GenerateScriptsCommand.ExecuteAsync(null);
        Check(previews.Count == countBefore && compare.StatusMessage.Contains("重建整表")
            && await Scalar(target, "SELECT value FROM sample") == "target", "Unsafe positional table rebuild must not be offered: " + compare.StatusMessage);
        Console.WriteLine("Structural compare/preview: SQLite partial index apply + rollback and destination/SQL/selection invalidation passed.");
    }

    private static async Task VerifyQueryConfirmationsAsync(string folder)
    {
        var target = await CreateAsync(folder, "query", "original");
        target.Group = " Production ";
        var connections = new QueryExecutionChecks.Connections(target);
        var query = new DefaultQueryService(connections);
        var schema = new DefaultDbSchemaService(connections);
        var editor = new QueryEditorViewModel(query);
        var vm = new MainWindowViewModel(schema, connections, query, new DefaultDataEditService(connections),
            new ObjectsExplorerViewModel(schema), editor);
        await vm.InitializeAsync();
        query.NotifyConnected(target.Name);
        var tab = vm.OpenSqlInNewTab(target.Name, "UPDATE sample SET value='unconfirmed'", target.Database);
        tab.DangerousSqlConfirmationEnabled = false;
        int confirmations = 0;
        tab.RequestDangerousExecution = (name, database, sql) =>
        {
            Check(name == target.Name && database == target.Database && sql == tab.SqlText,
                "The SQL confirmation must receive the actual tab target and SQL.");
            confirmations++;
            return Task.FromResult(false);
        };
        await tab.ExecuteAsync();
        Check(vm.IsSelectedQueryProduction && confirmations == 1 && tab.StatusMessage.Contains("已取消"),
            "Production writes must request confirmation even with the tab preference disabled.");

        tab.SqlText = "SELECT * FROM sample";
        await tab.ExecuteAsync();
        Check(tab.IsResultEditable && confirmations == 1, "A plain SELECT must remain available on a production connection.");

        var values = tab.Columns.Select((_, index) => tab.Rows[0][index]).ToArray();
        values[tab.Columns.IndexOf("value")] = "new";
        tab.ApplyFormValues(tab.Rows[0], values);
        tab.RequestIndependentSave = (_, _) => Task.FromResult(false);
        await tab.SaveEditsAsync();
        Check(tab.HasPendingChanges && tab.StatusMessage.Contains("已取消"), "Canceling grid save must retain pending edits.");
        tab.RevertEdits();

        await editor.SetAutoCommitAsync(false);
        Check((await query.ExecuteAsync(target.Name, "UPDATE sample SET value='pending'")).IsSuccess, "The fixture must start a manual transaction.");
        editor.OnConnectionChanged();
        Check(editor.TransactionDatabase == target.Database, "The editor must expose the active transaction database.");
        editor.RequestAutoCommitConfirmation = (name, database) =>
        {
            Check(name == target.Name && database == target.Database, "Implicit commit confirmation must identify its active transaction.");
            return Task.FromResult(false);
        };
        await editor.SetAutoCommitAsync(true);
        Check(!editor.AutoCommit && query.IsTransactionActive(target.Name), "Declining implicit commit must preserve manual mode and the transaction.");
        Check(!await query.SetAutoCommitAsync(target.Name, true, commitActiveTransaction: false),
            "An active transaction must never be implicitly committed by an unconfirmed queued request.");
        await editor.RollbackTransactionAsync();
        Check((await query.ExecuteStandaloneAsync(target, "SELECT value FROM sample")).Rows.Single()[0] == "original",
            "Declined grid and SQL writes must leave the original row intact.");
        await query.CloseConnectionAsync(target.Name);
    }

    private static async Task<ConnectionItem> CreateAsync(string folder, string name, string value, string? password = null)
    {
        var item = new ConnectionItem { Name = name, DatabaseType = "Sqlite", Database = Path.Combine(folder, name + ".db"), Password = password };
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = password is null ? item.Database : new Uri(item.Database).AbsoluteUri + "?cipher=sqlcipher&legacy=4",
            Password = password,
            Pooling = false,
        };
        using var database = new SqliteConnection(builder.ConnectionString);
        await database.OpenAsync();
        using var command = database.CreateCommand();
        command.CommandText = "CREATE TABLE sample (id INTEGER PRIMARY KEY, value TEXT); INSERT INTO sample VALUES (1, $value);";
        command.Parameters.AddWithValue("$value", value);
        await command.ExecuteNonQueryAsync();
        return item;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
