using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;

internal static class QueryConnectionContextChecks
{
    public static async Task RunAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"dbm-tab-context-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var a = new ConnectionItem { Name = "Context A", DatabaseType = "Sqlite", Database = Path.Combine(folder, "a.db") };
        var b = new ConnectionItem { Name = "Context B", DatabaseType = "Sqlite", Database = Path.Combine(folder, "b.db") };
        var connections = new QueryExecutionChecks.Connections(a, b);
        var query = new DefaultQueryService(connections);
        var schema = new DefaultDbSchemaService(connections);
        var explorer = new ObjectsExplorerViewModel(schema);
        var vm = new MainWindowViewModel(schema, connections, query, new DefaultDataEditService(connections),
            explorer, new QueryEditorViewModel(query));
        try
        {
            foreach (var connection in new[] { a, b })
            {
                File.WriteAllBytes(connection.Database, []);
                var result = await query.ExecuteStandaloneAsync(connection,
                    $"CREATE TABLE marker (value TEXT); INSERT INTO marker VALUES ('{connection.Name}');");
                Check(result.IsSuccess, result.ErrorMessage ?? "Create marker database failed.");
            }
            await vm.InitializeAsync();
            var draft = vm.SelectedQueryTab!;
            await vm.ConnectConnectionNodeAsync(explorer.FindConnectionNode(a.Name)!);
            Check(draft.ConnectionName == a.Name && draft.DatabaseName == a.Database,
                "First successful connection must bind the unbound draft.");
            // The user may close a tab while its execution confirmation is still open.
            var closingDraft = vm.OpenSqlInNewTab(a.Name, "UPDATE marker SET value='must not run'", a.Database);
            closingDraft.SqlText += ";";
            closingDraft.DangerousSqlConfirmationEnabled = true;
            var consent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            closingDraft.RequestDangerousExecution = (_,_,_) => consent.Task;
            var pendingWrite = closingDraft.ExecuteAsync();
            var closeDecision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int prompts = 0;
            vm.RequestCloseTab = _ => { prompts++; return closeDecision.Task; };
            var firstClose = vm.CloseQueryTabAsync(closingDraft);
            Check(!await vm.CloseQueryTabAsync(closingDraft) && prompts == 1, "Concurrent closes must not duplicate the prompt.");
            closeDecision.SetResult(false);
            Check(!await firstClose && vm.QueryTabs.Contains(closingDraft), "Declining close must retain the draft.");
            vm.RequestCloseTab = _ => Task.FromResult(true);
            Check(await vm.CloseQueryTabAsync(closingDraft), "Confirmed close must remove the tab.");
            consent.SetResult(true);
            await pendingWrite;
            Check((await query.ExecuteStandaloneAsync(a,"SELECT value FROM marker")).Rows.Single()[0] == a.Name,
                "Late confirmation on a closed tab must never execute SQL.");
            var tabA = vm.OpenSqlInNewTab(a.Name, "SELECT value FROM marker", a.Database);
            await vm.ConnectConnectionNodeAsync(explorer.FindConnectionNode(b.Name)!);
            Check(draft.ConnectionName == a.Name && tabA.ConnectionName == a.Name && tabA.DatabaseName == a.Database,
                "Connecting B must preserve every existing A tab.");
            Check(vm.QueryEditor.ConnectionName == a.Name, "Transaction toolbar must follow the selected tab, not the browser.");
            await tabA.ExecuteAsync();
            Check(tabA.Rows.Single()[0] == a.Name, "A tab must still execute against database A after connecting B.");

            vm.NewQuery();
            var tabB = vm.SelectedQueryTab!;
            Check(tabB.ConnectionName == b.Name && tabB.DatabaseName == b.Database,
                "Only a new tab inherits the browser connection B.");
            tabB.SqlText = "SELECT value FROM marker";
            await tabB.ExecuteAsync();
            Check(tabB.Rows.Single()[0] == b.Name, "B tab must execute against database B.");

            // Real metadata result from A, while both the browser and selected query are on B.
            Check((await query.ExecuteStandaloneAsync(a, """CREATE TABLE "select.with.dot" ("result.id" TEXT); INSERT INTO "select.with.dot" VALUES ('only A');""")).IsSuccess, "Search fixture creation.");
            var search = new SearchViewModel(schema);
            search.SetConnections([a.Name, b.Name], a.Name, a.Database);
            search.Keyword = "select.with.dot";
            await search.SearchCommand.ExecuteAsync(null);
            var hit = search.Results.Single(r => r.Kind == SearchObjectKind.Table);
            Check(vm.OpenSearchSelectDraft(hit), "A real hit must open a draft.");
            var searchTab = vm.SelectedQueryTab!;
            Check(searchTab.ConnectionName == a.Name && searchTab.DatabaseName == a.Database && !searchTab.Rows.Any() &&
                searchTab.SqlText.Contains("\"select.with.dot\""), "Draft must target the hit, quote literal dots and not execute.");
            await searchTab.ExecuteAsync();
            Check(searchTab.Rows.Single()[0] == "only A", "Generated SQL must execute on the intended SQLite database.");
            search.Keyword = "result.id";
            await search.SearchCommand.ExecuteAsync(null);
            var columnHit = search.Results.Single(r => r.Kind == SearchObjectKind.Column);
            Check(columnHit.ParentName == "select.with.dot" && !vm.OpenSearchSelectDraft(columnHit), "Column hits retain parent identity and cannot generate a table draft.");
            var invalidDb = new ConnectionItem { Name = "invalid", DatabaseType = "Sqlite", Database = Path.Combine(folder, "invalid.db") };
            await File.WriteAllTextAsync(invalidDb.Database, "invalid database contents");
            var invalidSearch = new SearchViewModel(new DefaultDbSchemaService(new QueryExecutionChecks.Connections(invalidDb)));
            invalidSearch.SetConnections([invalidDb.Name], invalidDb.Name, invalidDb.Database);
            invalidSearch.Keyword = "sample";
            await invalidSearch.SearchCommand.ExecuteAsync(null);
            Check(invalidSearch.Results.Count == 0 && invalidSearch.StatusMessage.Contains("未能读取"),
                "An unreadable SQLite catalog must not be reported as a successful zero-hit search.");
            var originalId = a.Id;
            a.Id = "replacement-with-same-name";
            Check(!vm.OpenSearchSelectDraft(hit) && ReferenceEquals(vm.SelectedQueryTab, searchTab), "Same-name replacement profiles must not receive prior search hits.");
            a.Id = originalId;
            hit.ConnectionName = "deleted profile";
            Check(!vm.OpenSearchSelectDraft(hit) && ReferenceEquals(vm.SelectedQueryTab, searchTab), "Removed profiles cannot fall back to an unrelated connection.");

            vm.SelectedQueryTab = tabA;
            await vm.QueryEditor.SetAutoCommitAsync(false);
            Check(!vm.QueryEditor.AutoCommit && !query.IsAutoCommit(a.Name) && !query.IsTransactionActive(a.Name),
                "Manual mode must persist before its first SQL statement.");
            tabA.SqlText = "UPDATE marker SET value='manual'";
            await tabA.ExecuteAsync();
            Check(query.IsTransactionActive(a.Name) && !vm.QueryEditor.AutoCommit,
                "The normal tab execution path must start a manual transaction without resetting its checkbox.");
            Check(draft.IsSharedTransaction && tabA.IsSharedTransaction && !tabB.IsSharedTransaction,
                "Shared-transaction indicator must mark every tab sharing the active manual-transaction connection.");
            Check((await query.ExecuteStandaloneAsync(a, "SELECT value FROM marker")).Rows.Single()[0] == a.Name,
                "Uncommitted manual-mode writes must remain invisible to standalone SQL.");
            await vm.QueryEditor.RollbackTransactionAsync();
            Check(!query.IsTransactionActive(a.Name) && !vm.QueryEditor.AutoCommit,
                "Rollback ends the transaction but preserves manual mode.");
            Check(!draft.IsSharedTransaction && !tabA.IsSharedTransaction,
                "Rollback must clear the shared-transaction indicator on every associated tab.");
            var sibling = vm.OpenSqlInNewTab(a.Name, "SELECT value FROM marker", a.Database);
            await tabA.ExecuteAsync();
            Check(tabA.IsSharedTransaction && draft.IsSharedTransaction && sibling.IsSharedTransaction,
                "A background tab execution must refresh the shared-transaction indicator without a tab switch.");
            await vm.QueryEditor.CommitTransactionAsync();
            Check(!query.IsTransactionActive(a.Name) && !vm.QueryEditor.AutoCommit && !tabA.IsSharedTransaction && !sibling.IsSharedTransaction
                && (await query.ExecuteStandaloneAsync(a, "SELECT value FROM marker")).Rows.Single()[0] == "manual",
                "A background sibling tab starts a fresh transaction which the selected tab can commit without a tab switch.");
            await tabA.ExecuteAsync();

            // 连接门闩会按引用计数回收，测试通过私有入口临时占用一个门闩来模拟执行中的操作。
            var acquireGate = typeof(DefaultQueryService).GetMethod("AcquireGate",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var releaseGate = typeof(DefaultQueryService).GetMethod("ReleaseGate",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var gateEntry = acquireGate.Invoke(query, new object[] { a.Name })!;
            var gate = (SemaphoreSlim)gateEntry.GetType()
                .GetProperty("Semaphore")!.GetValue(gateEntry)!;
            var runningTab = vm.OpenSqlInNewTab(a.Name, "SELECT value FROM marker", a.Database);
            await gate.WaitAsync();
            Task activeQuery;
            try
            {
                activeQuery = runningTab.ExecuteAsync();
                vm.RequestCloseTab = _ => Task.FromResult(false);
                Check(!await vm.CloseQueryTabAsync(runningTab) && runningTab.IsExecuting &&
                    !activeQuery.IsCompleted, "Declining close must not cancel an active query.");
            }
            finally { gate.Release(); }
            await activeQuery;
            Check(runningTab.Rows.Single()[0] == "manual", "Retained tab must still receive the original successful result.");
            vm.RequestCloseTab = _ => Task.FromResult(true);
            await vm.CloseQueryTabAsync(runningTab);
            vm.SelectedQueryTab = tabA;

            await gate.WaitAsync();
            Task modeChange;
            try
            {
                modeChange = vm.QueryEditor.SetAutoCommitAsync(true);
                Check(!modeChange.IsCompleted && vm.QueryEditor.IsTransactionBusy && !vm.QueryEditor.CanChangeTransaction,
                    "Switching to auto commit must asynchronously wait for the current connection operation.");
                vm.SelectedQueryTab = tabB;
                await tabB.ExecuteAsync();
                Check(tabB.Rows.Single()[0] == b.Name && vm.QueryEditor.AutoCommit,
                    "A pending mode change must not block B or copy A's transaction display to B.");
            }
            finally { gate.Release(); }
            await modeChange.WaitAsync(TimeSpan.FromSeconds(10));
            Check(query.IsAutoCommit(a.Name) && !query.IsTransactionActive(a.Name) && vm.QueryEditor.AutoCommit,
                "Async mode change must commit A and leave selected B's state intact.");
            await query.ExecuteAsync(a.Name, $"UPDATE marker SET value='{a.Name}'");
            tabA.SqlText = "SELECT value FROM marker";
            vm.SelectedQueryTab = tabA;
            await vm.QueryEditor.BeginTransactionAsync();
            await query.ExecuteAsync(a.Name, "UPDATE marker SET value='pending'");
            vm.SelectedQueryTab = tabB;
            Check(vm.QueryEditor.ConnectionName == b.Name && !vm.QueryEditor.IsTransactionActive && vm.QueryEditor.AutoCommit,
                "B must not display A's transaction state.");
            Check(query.IsTransactionActive(a.Name), "Switching tabs must never commit A's transaction.");
            await vm.QueryEditor.BeginTransactionAsync();
            await vm.QueryEditor.RollbackTransactionAsync();
            Check(query.IsTransactionActive(a.Name) && !query.IsTransactionActive(b.Name),
                "B transaction commands must leave A's transaction intact.");
            vm.SelectedQueryTab = tabA;
            Check(vm.QueryEditor.IsTransactionActive && !vm.QueryEditor.AutoCommit,
                "Returning to A must restore its transaction display without side effects.");
            await vm.QueryEditor.RollbackTransactionAsync();
            Check((await query.ExecuteAsync(a.Name, "SELECT value FROM marker")).Rows.Single()[0] == a.Name,
                "A's pending update must have been rolled back, never implicitly committed by tab switches.");

            var snapshot = vm.GetSelectedQueryConnection()!;
            Check(snapshot.Name == a.Name && snapshot.Database == a.Database && !ReferenceEquals(snapshot, a),
                "Execution plan context must snapshot the selected A tab while the browser is on B.");
            snapshot.Database = "other";
            Check(a.Database != "other", "Tool snapshots must not mutate saved connection profiles.");
            Check(vm.OpenSqlInNewTab(a.Name, "SELECT 1").DatabaseName == a.Database,
                "Explicit A tools must not inherit B's database when no override is supplied.");
            vm.SelectedConnection = a;
            vm.CurrentDatabase = "browser-only";
            vm.SelectedConnection = b;
            vm.NewQuery();
            Check(vm.SelectedQueryTab!.DatabaseName == b.Database, "Selecting B must discard A's browser database context.");
            await query.ExecuteAsync(a.Name, "UPDATE marker SET value='closing'");
            await gate.WaitAsync();
            Task disconnect;
            Task<QueryResult> queued;
            try
            {
                disconnect = vm.DisconnectConnectionNodeAsync(explorer.FindConnectionNode(a.Name)!);
                Check(!disconnect.IsCompleted && !query.IsConnected(a.Name),
                    "Disconnect must reject new work immediately and asynchronously wait for in-flight work.");
                queued = query.ExecuteAsync(a.Name, "UPDATE marker SET value='must not execute'");
                using var canceled = new CancellationTokenSource();
                var waiting = query.ExecuteAsync(a.Name, "DELETE FROM marker", canceled.Token);
                canceled.Cancel();
                Check(!(await waiting).IsSuccess, "Queued queries must be cancellable without releasing another operation's lock.");
                Check((await query.ExecuteAsync(b.Name, "SELECT value FROM marker")).IsSuccess,
                    "Disconnecting A must not block queries on B.");
            }
            finally { gate.Release(); }
            releaseGate.Invoke(query, new object[] { a.Name, gateEntry });
            await disconnect.WaitAsync(TimeSpan.FromSeconds(10));
            Check(!(await queued).IsSuccess
                && (await query.ExecuteStandaloneAsync(a, "SELECT value FROM marker")).Rows.Single()[0] == a.Name,
                "Disconnect must roll back pending changes and reject queued writes.");
            Check(query.IsConnected(b.Name) && vm.IsConnected && tabA.ConnectionName == a.Name,
                "Disconnecting A must retain A's binding and leave B's browser connection active.");

            var group = new DbObjectTreeNode { Name = "group", NodeType = DbObjectTreeNodeType.Folder };
            var bNode = explorer.FindConnectionNode(b.Name)!;
            explorer.RootNodes.Remove(bNode);
            group.AddChild(bNode);
            explorer.RootNodes.Add(group);
            await vm.ConnectConnectionNodeAsync(explorer.FindConnectionNode(a.Name)!);
            Check(vm.CanDisconnectAll, "Grouped active connections must enable Disconnect All.");
            await vm.DisconnectAllAsync();
            Check(!query.IsConnected(a.Name) && !query.IsConnected(b.Name) && !bNode.IsConnectionActive && !vm.CanDisconnectAll,
                "Disconnect All must include both root-level and grouped connections.");
            await vm.QueryEditor.SetAutoCommitAsync(false);
            Check(vm.QueryEditor.AutoCommit && !vm.QueryEditor.IsTransactionBusy && vm.SelectedQueryTab!.StatusMessage.Contains("失败"),
                "Failed mode changes on a disconnected connection must restore the displayed mode and report failure.");
        }
        finally
        {
            await query.CloseConnectionAsync(a.Name);
            await query.CloseConnectionAsync(b.Name);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, true); }
            catch (IOException) { Console.WriteLine("Temporary SQLite files are still held by the provider: " + folder); }
        }
        await VerifySavedTargetChangeAsync();
        Console.WriteLine("Query connection context checks passed.");
    }

    private static async Task VerifySavedTargetChangeAsync()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"dbm-target-change-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var old = new ConnectionItem
        {
            Id = Guid.NewGuid().ToString(), Name = "Saved profile", Group = "test group",
            DatabaseType = "Sqlite", Database = Path.Combine(folder, "old.db"),
        };
        var next = old.Clone();
        next.Database = Path.Combine(folder, "new.db");
        ConnectionItem[] entries = [old];
        var connections = new QueryExecutionChecks.Connections(entries);
        var query = new DefaultQueryService(connections);
        var schema = new DefaultDbSchemaService(connections);
        var explorer = new ObjectsExplorerViewModel(schema);
        var vm = new MainWindowViewModel(schema, connections, query, new DefaultDataEditService(connections),
            explorer, new QueryEditorViewModel(query));
        try
        {
            foreach (var item in new[] { old, next })
            {
                File.WriteAllBytes(item.Database, []);
                var value = item == old ? "old" : "new";
                Check((await query.ExecuteStandaloneAsync(item, $"CREATE TABLE marker(value TEXT); INSERT INTO marker VALUES ('{value}');")).IsSuccess,
                    "Both isolated files must be writable.");
            }

            await vm.InitializeAsync();
            var node = explorer.FindConnectionNode(old.Name)!;
            await vm.ConnectConnectionNodeAsync(node);
            var tab = vm.SelectedQueryTab!;
            tab.SqlText = "SELECT value FROM marker";
            await tab.ExecuteAsync();
            Check(tab.Rows.Single()[0] == "old", "The original target must be established.");
            Check(vm.GetConnectionEditBlockReason(next)?.Contains("断开") == true,
                "An online connection cannot be edited to target a new database.");
            var cosmetic = old.Clone();
            cosmetic.Group = "new group";
            entries[0] = cosmetic;
            await vm.RefreshConnectionsAsync();
            Check(vm.GetConnectionEditBlockReason(cosmetic) == null && ReferenceEquals(node, explorer.FindConnectionNode(old.Name))
                && node.IsConnectionActive, "Changing a group must preserve its active object tree node.");

            Check(await query.BeginTransactionAsync(old.Name), "The old target should start a transaction.");
            Check((await query.ExecuteAsync(old.Name, "UPDATE marker SET value='pending'")).IsSuccess,
                "The original transaction should accept its own SQL before a profile change.");
            Check(vm.GetConnectionEditBlockReason(next)?.Contains("回滚") == true,
                "The edit dialog must not change a target with an active transaction.");

            // Simulate a profile changed by a different instance between refreshes.
            entries[0] = next;
            var denied = await query.ExecuteAsync(old.Name, "UPDATE marker SET value='must not run'");
            Check(!denied.IsSuccess && denied.ErrorMessage?.Contains("变更") == true
                && !await query.IsSavedTargetCurrentAsync(old.Name) && query.IsTransactionActive(old.Name),
                "A changed target must block new SQL without rolling back the original transaction.");
            await vm.RefreshConnectionsAsync();
            Check(!node.IsConnectionActive && node.Children.Count == 0 && tab.RequiresTargetReselection,
                "Refreshing a changed grouped target must drop old metadata and invalidate existing tab bindings.");
            Check(await query.RollbackAsync(old.Name), "The user must still be able to explicitly roll back the original transaction.");
            await vm.DisconnectConnectionNodeAsync(node);
            Check(string.IsNullOrEmpty(tab.ConnectionName) && tab.SqlText == "SELECT value FROM marker" && !tab.HasResult,
                "Disconnecting a changed target must retain SQL but clear its old result and binding.");
            await vm.ConnectConnectionNodeAsync(node);
            await tab.ExecuteAsync();
            Check(tab.Rows.Single()[0] == "new" && tab.DatabaseName == next.Database,
                "Explicit reconnection must load the new endpoint with a fresh context.");
            Check((await query.ExecuteStandaloneAsync(old, "SELECT value FROM marker")).Rows.Single()[0] == "old",
                "Blocked and rolled-back writes must never reach the original file.");
        }
        finally
        {
            await query.CloseConnectionAsync(old.Name);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(folder, true);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
