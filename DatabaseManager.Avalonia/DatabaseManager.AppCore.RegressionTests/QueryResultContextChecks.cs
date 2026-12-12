using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;

internal static class QueryResultContextChecks
{
    public static async Task RunAsync()
    {
        var query = new StubQueryService();
        var edit = new StubEditService();
        var vm = new QueryTabViewModel(query, edit);
        vm.ConnectionName = "connection-a";
        vm.DatabaseName = "main";
        vm.SqlText = "SELECT id, value FROM orders";

        var firstExecution = vm.ExecuteCommand.ExecuteAsync(null);
        await query.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.SqlText = "SELECT id, value FROM other_table";
        query.FirstCompletion.SetResult(CreateResult());
        await firstExecution.WaitAsync(TimeSpan.FromSeconds(5));

        Check(edit.MetadataCalls.Count == 1 && edit.MetadataCalls[0].Table == "orders",
            $"Editing metadata must come from the executed SQL, actual: {string.Join(",", edit.MetadataCalls.Select(c => c.Table))}.");
        Check(vm.IsResultEditable && vm.Rows.Count == 1, "The original single-table result should be editable.");

        vm.SqlText = "SELECT id, value FROM later_unrelated_query";
        vm.ApplyCellValue(vm.Rows[0], 1, "20");
        await vm.SaveEditsCommand.ExecuteAsync(null);

        Check(edit.SaveCalls.Count == 1, "The modified result row should be saved.");
        var save = edit.SaveCalls[0];
        Check(save.Connection == "connection-a" && save.Database == "main" && save.Table == "orders",
            $"Save must use the result's execution context, actual {save.Connection}/{save.Database}/{save.Table}.");

        await vm.SortByServerAsync(0);
        Check(query.Sqls.Last().Contains("FROM orders", StringComparison.OrdinalIgnoreCase)
            && !query.Sqls.Last().Contains("later_unrelated_query", StringComparison.OrdinalIgnoreCase),
            $"Server-side sorting must wrap the executed result SQL: {query.Sqls.Last()}");
        await vm.SortByServerAsync(0);
        Check(CountOccurrences(query.Sqls.Last(), "ORDER BY") == 1,
            $"Repeated sorting must replace the previous sort instead of stacking clauses: {query.Sqls.Last()}");

        var staleQuery = new StubQueryService { DelayFirst = false };
        var staleEdit = new StubEditService { BlockMetadata = true };
        var staleVm = new QueryTabViewModel(staleQuery, staleEdit);
        staleVm.ConnectionName = "connection-a";
        staleVm.DatabaseName = "main";
        staleVm.SqlText = "SELECT id, value FROM orders";
        var staleExecution = staleVm.ExecuteCommand.ExecuteAsync(null);
        await staleEdit.MetadataEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        staleVm.ConnectionName = "connection-b";
        staleEdit.MetadataCompletion.SetResult(edit.CreateMetadata("orders"));
        await staleExecution.WaitAsync(TimeSpan.FromSeconds(5));

        Check(!staleVm.IsResultEditable && staleEdit.SaveCalls.Count == 0,
            "Metadata arriving after the connection changes must not enable editing for the old result.");

        Console.WriteLine("Query result context checks passed: executed SQL, save target, sorting and stale metadata.");
    }

    private static QueryResult CreateResult() => new()
    {
        Columns = new[] { "id", "value" },
        Rows = new[] { (IReadOnlyList<string>)new[] { "1", "10" } },
        RowCount = 1,
    };

    private static int CountOccurrences(string text, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed record MetadataCall(string Connection, string Database, string Table);
    private sealed record SaveCall(string Connection, string Database, string Table);

    private sealed class StubEditService : IDataEditService
    {
        public List<MetadataCall> MetadataCalls { get; } = new();
        public List<SaveCall> SaveCalls { get; } = new();
        public bool BlockMetadata { get; set; }
        public TaskCompletionSource MetadataEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<TableMetadataResult> MetadataCompletion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<TableMetadataResult> GetTableMetadataAsync(string connectionName, string databaseName,
            string tableName, string? schema, CancellationToken cancellationToken = default)
        {
            MetadataCalls.Add(new MetadataCall(connectionName, databaseName, tableName));
            if (!BlockMetadata) return Task.FromResult(CreateMetadata(tableName));
            MetadataEntered.TrySetResult();
            return MetadataCompletion.Task;
        }

        public TableMetadataResult CreateMetadata(string table) => new()
        {
            TableInfo = new DataTableInfo
            {
                Name = table,
                Columns = new[]
                {
                    new DataColumnInfo { Name = "id", DataType = "INTEGER", IsPrimaryKey = true },
                    new DataColumnInfo { Name = "value", DataType = "INTEGER" },
                },
                PrimaryKeyColumns = new[] { "id" },
            }
        };

        public Task<DataLoadResult> LoadDataAsync(string connectionName, string databaseName, string tableName,
            string? schema, bool isView, int pageSize, long pageNumber, bool loadTotalCount = true,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<DataSaveResult> SaveChangesAsync(string connectionName, string databaseName, string tableName,
            string? schema, IReadOnlyList<DataEditRow> inserts, IReadOnlyList<DataEditRow> updates,
            IReadOnlyList<DataEditRow> deletes, CancellationToken cancellationToken = default)
        {
            SaveCalls.Add(new SaveCall(connectionName, databaseName, tableName));
            return Task.FromResult(new DataSaveResult { IsSuccess = true, RowCount = updates.Count + inserts.Count + deletes.Count });
        }
    }

    private sealed class StubQueryService : IQueryService
    {
        public bool DelayFirst { get; set; } = true;
        public List<string> Sqls { get; } = new();
        public TaskCompletionSource FirstEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<QueryResult> FirstCompletion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public async Task<QueryResult> ExecuteAsync(string connectionName, string sql,
            CancellationToken cancellationToken = default, int commandTimeoutSeconds = 60, string? databaseName = null)
        {
            Sqls.Add(sql);
            if (DelayFirst && Interlocked.Increment(ref _calls) == 1)
            {
                FirstEntered.TrySetResult();
                return await FirstCompletion.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            return CreateResult();
        }

        public Task<QueryResult> ExecuteStandaloneAsync(ConnectionItem connection, string sql,
            CancellationToken cancellationToken = default, int commandTimeoutSeconds = 600)
            => Task.FromResult(CreateResult());
        public Task<bool> BeginTransactionAsync(string connectionName, CancellationToken cancellationToken = default, string? databaseName = null) => Task.FromResult(false);
        public Task<bool> CommitAsync(string connectionName, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> RollbackAsync(string connectionName, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public bool IsTransactionActive(string connectionName) => false;
        public string? GetTransactionDatabase(string connectionName) => null;
        public Task<bool> SetAutoCommitAsync(string connectionName, bool enabled, CancellationToken cancellationToken = default, bool commitActiveTransaction = true) => Task.FromResult(true);
        public bool IsAutoCommit(string connectionName) => true;
        public Task CloseConnectionAsync(string connectionName) => Task.CompletedTask;
        public bool IsConnected(string connectionName) => true;
        public void NotifyConnected(string connectionName) { }
        public Task<bool> IsSavedTargetCurrentAsync(string connectionName, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }
}
