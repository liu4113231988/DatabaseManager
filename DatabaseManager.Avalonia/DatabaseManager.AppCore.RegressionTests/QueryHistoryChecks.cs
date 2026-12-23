using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;
using Microsoft.Data.Sqlite;
using System.Collections.Specialized;

internal static class QueryHistoryChecks
{
    internal static async Task RunAsync()
    {
        var folder = Directory.CreateTempSubdirectory("dbm-history-test").FullName;
        try
        {
            var history = new DefaultQueryHistoryService(folder);
            // Seed the older, retained favorites in one transaction, then exercise actual Add/Update/trim.
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(folder, "query-history.db3"), Pooling = false }.ToString()))
            {
                db.Open();
                using var sql = db.CreateCommand();
                sql.CommandText = """
                    WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<505)
                    INSERT INTO QueryHistory(Time,ConnectionName,SqlText,IsFavorite)
                    SELECT datetime('now'),'旧连接',CASE WHEN i=1 THEN 'SELECT Ä_100% FROM OLD' ELSE 'SELECT old' END,1 FROM n;
                    WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<500)
                    INSERT INTO QueryHistory(Time,ConnectionName,SqlText) SELECT datetime('now'),'other','SELECT recent '||i FROM n;
                    """;
                sql.ExecuteNonQuery();
            }
            var newest = new QueryHistoryEntry { SqlText = "SELECT newest" };
            history.Add(newest);
            var all = history.GetRecent(2000);
            Check(all.Count == 1005 && all[0].Id == newest.Id && all.Count(x => x.IsFavorite) == 505 &&
                !all.Any(x => x.SqlText == "SELECT recent 1"), "Retain 500 ordinary records independently of 505 favorites.");
            var vm = new QueryHistoryViewModel(history);
            int resets = 0;
            vm.Entries.CollectionChanged += (_, e) => { if (e.Action == NotifyCollectionChangedAction.Reset) resets++; };
            await vm.RefreshCommand.ExecuteAsync(null);
            Check(vm.Entries.Count == 100 && vm.HasMore && resets == 1, "One bounded page, one visual reset.");
            vm.SelectedEntry = vm.Entries[8];
            var selected = vm.SelectedEntry.Id;
            history.Add(new() { SqlText = "SELECT after page one" });
            await vm.LoadMoreCommand.ExecuteAsync(null);
            Check(vm.Entries.Count == 200 && vm.Entries.DistinctBy(e => e.Id).Count() == 200 && vm.SelectedEntry?.Id == selected &&
                resets == 2, "Concurrent inserts must not shift pages or lose selection.");
            vm.FilterText = "ä_100%";
            Check(vm.Entries.Count == 0 && !vm.InsertToEditorCommand.CanExecute(null), "Editing invalidates old insertion target.");
            await vm.RefreshCommand.ExecuteAsync(null);
            Check(vm.Entries.Single().Id == 1, "Unicode/literal wildcard search must find old favorite outside the newest 500.");
            vm.SelectedEntry = vm.Entries[0];
            string? inserted = null;
            vm.InsertToEditorRequested = sql => inserted = sql;
            vm.InsertToEditorCommand.Execute(null);
            Check(inserted == "SELECT Ä_100% FROM OLD", "Insert must use selected SQL exactly and not execute it.");
            bool? asked = null;
            vm.ConfirmClear = all => { asked = all; return Task.FromResult(false); };
            await vm.ClearAllCommand.ExecuteAsync(null);
            Check(asked == true && history.GetRecent(2000).Count == 1005, "Cancel must preserve every record.");
            vm.ConfirmClear = all => { asked = all; return Task.FromResult(true); };
            await vm.ClearCommand.ExecuteAsync(null);
            Check(asked == false && history.GetRecent(2000).Count == 505, "Default cleanup must retain favorites even beyond the display filter.");
            vm.SelectedEntry = vm.Entries.Single();
            if (vm.SelectedEntry.IsFavorite) await vm.ToggleFavoriteCommand.ExecuteAsync(null);
            Check(!history.ReadPage("ä_100%",false,null,10,default).Single().IsFavorite, "Toggle must update by ID.");
            await vm.ClearAllCommand.ExecuteAsync(null);
            Check(asked == true && history.GetRecent(1).Count == 0, "Only explicit confirmed clear-all removes favorites.");
            vm.Close();
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(folder,true); }

        var gate = new DelayedReader();
        var racing = new QueryHistoryViewModel(gate);
        var first = racing.RefreshAsync();
        await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        racing.FilterText = "second";
        var second = racing.RefreshAsync();
        gate.Release.Set();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Check(racing.Entries.Single().SqlText == "second" && gate.MaxActive == 1, "Late stale reads must not overwrite new search or overlap provider reads.");
        gate.Release.Reset();
        gate.Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        racing.FilterText = "closing";
        var closing = racing.RefreshAsync();
        await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        racing.Close(); gate.Release.Set();
        await closing.WaitAsync(TimeSpan.FromSeconds(5));
        Check(racing.Entries.Count == 0, "Closing must discard late completions.");
        Console.WriteLine("Query history checks passed: protected retention, literal search, bounded pages, clear confirmation and stale read rejection.");
    }
    private static void Check(bool test,string message) { if (!test) throw new InvalidOperationException(message); }
    private sealed class DelayedReader : IQueryHistoryService
    {
        internal TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim Release = new(false);
        private int active;
        internal int MaxActive;
        public IReadOnlyList<QueryHistoryEntry> ReadPage(string filter,bool favoritesOnly,long? beforeId,int limit,CancellationToken token)
        {
            var n=Interlocked.Increment(ref active);
            MaxActive=Math.Max(n,MaxActive);
            try { Started.TrySetResult(); Release.Wait(TimeSpan.FromSeconds(5)); return [new(){ Id=1,SqlText=filter }]; }
            finally { Interlocked.Decrement(ref active); }
        }
        public void Add(QueryHistoryEntry row)=>throw new NotSupportedException();
        public void Update(QueryHistoryEntry row)=>throw new NotSupportedException();
        public void Clear(bool all=true)=>throw new NotSupportedException();
        public IReadOnlyList<QueryHistoryEntry> GetRecent(int n=200)=>throw new NotSupportedException();
    }
}
