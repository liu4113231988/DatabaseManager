using System.Data;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;
using DatabaseManager.Core.Model;

internal static class DataCompareContextChecks
{
    public static async Task RunAsync()
    {
        var source = new ConnectionItem { Id = "source", Name = "source", DatabaseType = "Sqlite", Database = "source.db" };
        var targetB = new ConnectionItem { Id = "target-b", Name = "target-b", DatabaseType = "Sqlite", Database = "b.db" };
        var targetC = new ConnectionItem { Id = "target-c", Name = "target-c", DatabaseType = "Sqlite", Database = "c.db" };
        var compare = new StubCompareService();
        var sync = new StubSyncScriptService();
        var vm = new DataCompareViewModel(new QueryExecutionChecks.Connections(source, targetB, targetC), compare, sync);
        var previews = new List<ScriptPreviewViewModel>();
        vm.RequestScriptPreview += previews.Add;

        vm.SourceConnection = source;
        await WaitUntilAsync(() => !vm.IsTablesLoading && vm.Tables.Count == 1);
        vm.TargetConnection = targetB;

        await vm.ExecuteCommand.ExecuteAsync(null);
        Check(vm.Results.Count == 1, "The initial comparison should produce one result.");
        await vm.GenerateScriptsCommand.ExecuteAsync(null);
        Check(sync.SyncCalls.Count == 1 && sync.SyncCalls[0].Target.Database == "b.db"
            && previews.Count == 1 && previews[0].TargetConnection?.Database == "b.db",
            "Scripts and preview must target the connection used by the comparison.");

        targetB.Database = "mutated-after-comparison";
        await vm.GenerateDataRollbackCommand.ExecuteAsync(null);
        Check(sync.RollbackCalls.Count == 1 && sync.RollbackCalls[0].Target.Database == "b.db",
            "Generating rollback scripts must use the immutable comparison target snapshot.");
        targetB.Database = "b.db";

        vm.TargetConnection = targetC;
        Check(vm.Results.Count == 0 && vm.Scripts.Count == 0,
            "Changing the target connection must immediately invalidate retained differences and scripts.");
        await vm.GenerateScriptsCommand.ExecuteAsync(null);
        Check(sync.SyncCalls.Count == 1 && previews.Count == 2,
            "Invalidated results must not generate scripts against the new target.");

        vm.TargetConnection = targetB;
        await vm.ExecuteCommand.ExecuteAsync(null);
        vm.SelectedMode = vm.Modes[0];
        Check(vm.Results.Count == 0, "Changing display mode must require a fresh comparison.");

        vm.SelectedMode = vm.Modes[^1];
        await vm.ExecuteCommand.ExecuteAsync(null);
        vm.Tables[0].IsSelected = false;
        Check(vm.Results.Count == 0, "Changing selected tables must invalidate comparison results.");
        vm.Tables[0].IsSelected = true;

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completion = new TaskCompletionSource<IReadOnlyList<DataCompareResultItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        compare.CompareEntered = entered;
        compare.CompareCompletion = completion;
        var staleComparison = vm.ExecuteCommand.ExecuteAsync(null);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.TargetConnection = targetC;
        completion.SetResult(compare.CreateResults());
        await staleComparison.WaitAsync(TimeSpan.FromSeconds(5));
        Check(vm.Results.Count == 0 && vm.SelectedResult is null,
            "A comparison that completes after the connection changes must not repopulate stale results.");

        vm.TargetConnection = targetB;
        vm.SelectedMode = vm.Modes[^1];
        compare.CompareEntered = null;
        compare.CompareCompletion = null;
        await vm.ExecuteCommand.ExecuteAsync(null);

        var syncEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var syncCompletion = new TaskCompletionSource<IReadOnlyList<ScriptItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        sync.GenerateEntered = syncEntered;
        sync.GenerateCompletion = syncCompletion;
        var staleGeneration = vm.GenerateScriptsCommand.ExecuteAsync(null);
        await syncEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.TargetConnection = targetC;
        syncCompletion.SetResult(new[] { new ScriptItem("stale", "DELETE FROM orders;", ScriptKind.Data) });
        await staleGeneration.WaitAsync(TimeSpan.FromSeconds(5));
        Check(previews.Count == 2 && vm.Scripts.Count == 0,
            "Script generation that finishes after invalidation must not open a stale preview.");
        Check(sync.SyncCalls.Count == 2 && sync.SyncCalls[1].Target.Database == "b.db",
            "The in-flight generation must retain the original comparison target even if the selection changes.");

        compare.CompareResultFactory = () => new[]
        {
            compare.CreateResults()[0],
            new DataCompareResultItem(new DataCompareResultDetail
            {
                RequestedTableName = "missing_table",
                ComparisonError = "目标表不存在。",
            }),
        };
        await vm.ExecuteCommand.ExecuteAsync(null);
        Check(vm.Results.Count == 2 && vm.Results.Any(r => !r.IsComparable),
            "Failed tables should remain visible with their comparison state.");
        await vm.GenerateScriptsCommand.ExecuteAsync(null);
        await vm.GenerateDataRollbackCommand.ExecuteAsync(null);
        Check(sync.SyncCalls.Count == 2 && sync.RollbackCalls.Count == 1 && previews.Count == 2,
            "Incomplete comparison results must not open sync or rollback previews.");

        compare.CompareResultFactory = null;
        compare.CompareException = new InvalidOperationException("metadata unavailable");
        await vm.ExecuteCommand.ExecuteAsync(null);
        Check(vm.Results.Count == 0 && vm.StatusMessage.Contains("对比失败", StringComparison.Ordinal),
            "A failed comparison must not retain a successful result context.");

        var schemaCompare = new SchemaCompareViewModel(new QueryExecutionChecks.Connections(source, targetB), compare, sync);
        schemaCompare.SourceConnection = source;
        schemaCompare.TargetConnection = targetB;
        compare.SchemaResultFactory = () => new SchemaCompareContext
        {
            Source = source,
            Target = targetB,
            Roots = new[] { new SchemaCompareItem(new SchemaCompareDifference { Type = "table" }) { Text = "orders" } },
        };
        await schemaCompare.ExecuteCommand.ExecuteAsync(null);
        Check(schemaCompare.DifferenceRoots.Count == 1, "The schema test should start with a successful comparison.");
        compare.SchemaResultFactory = () => new SchemaCompareContext
        {
            Source = source,
            Target = targetB,
            ErrorMessage = "metadata failed",
        };
        await schemaCompare.ExecuteCommand.ExecuteAsync(null);
        Check(schemaCompare.DifferenceRoots.Count == 0 && schemaCompare.StatusMessage.Contains("对比失败", StringComparison.Ordinal),
            "A schema comparison error must clear old differences instead of reporting no differences.");

        compare.SchemaCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleSchema = schemaCompare.ExecuteCommand.ExecuteAsync(null);
        schemaCompare.SelectedObjectType = schemaCompare.ObjectTypes[0];
        compare.SchemaCompletion.SetResult(new SchemaCompareContext { Source = source, Target = targetB,
            Roots = new[] { new SchemaCompareItem(new SchemaCompareDifference { Type = "table" }) } });
        await staleSchema.WaitAsync(TimeSpan.FromSeconds(5));
        Check(schemaCompare.DifferenceRoots.Count == 0 && !schemaCompare.GenerateRollbackCommand.CanExecute(null),
            "Late provider results cannot re-enable generation after scope changes.");
        compare.SchemaCompletion = null;
        compare.SchemaResultFactory = () => new SchemaCompareContext { Source = source.Clone(), Target = targetB.Clone(),
            Roots = new[] { new SchemaCompareItem(new SchemaCompareDifference { Type = "table" }) } };
        await schemaCompare.ExecuteCommand.ExecuteAsync(null);
        schemaCompare.RequestScriptPreview = _ => throw new InvalidOperationException("Unexpected stale preview");
        sync.GenerateEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        sync.GenerateCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateGeneration = schemaCompare.GenerateRollbackCommand.ExecuteAsync(null);
        await sync.GenerateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        schemaCompare.Close();
        sync.GenerateCompletion.SetResult(new[] { new ScriptItem("stale", "DROP TABLE orders", ScriptKind.Structural) });
        await lateGeneration.WaitAsync(TimeSpan.FromSeconds(5));
        Check(!schemaCompare.StatusMessage.Contains("Unexpected") && schemaCompare.DifferenceRoots.Count == 0
            && !schemaCompare.ExecuteCommand.CanExecute(null), "Closing invalidates queued rollback and later previews.");

        var sourceCatalog = new SchemaInfo();
        var targetCatalog = new SchemaInfo();
        sourceCatalog.Tables.AddRange([new Table { Schema = "sales", Name = "orders" }, new Table { Schema = "audit", Name = "orders" }]);
        targetCatalog.Tables.Add(new Table { Schema = "audit", Name = "orders" });
        targetCatalog.Views.Add(new View { Schema = "archive", Name = "report", Definition = "SELECT 1" });
        sourceCatalog.Views.Add(new View { Schema = "sales", Name = "report", Definition = "SELECT 1" });
        var catalog = new DatabaseManager.Core.SchemaCompare(DatabaseType.SqlServer, null, null, sourceCatalog, targetCatalog);
        var diffs = await catalog.Compare();
        Check(diffs.Single(d => d.DatabaseObjectType == DatabaseObjectType.Table && d.DifferenceType == SchemaCompareDifferenceType.Added).Source.Schema == "sales"
            && diffs.Count(d => d.DatabaseObjectType == DatabaseObjectType.View && d.DifferenceType != SchemaCompareDifferenceType.None) == 2,
            "A same-named object in a different SQL Server schema must not be compared to the first match.");
        var routine = new Function { Schema = "sales", Name = "report", IdentitySignature = "integer" };
        var emptyCatalog = new SchemaInfo();
        var overloads = new SchemaInfo();
        emptyCatalog.Functions.Add(new Function { Schema = "sales", Name = "report", IdentitySignature = "text" });
        overloads.Functions.Add(routine);
        var pgDiffs = await new DatabaseManager.Core.SchemaCompare(DatabaseType.Postgres, null, null, emptyCatalog, overloads).Compare();
        var deletion = pgDiffs.Single(d => d.DifferenceType == SchemaCompareDifferenceType.Deleted);
        Check(deletion.Target == routine && pgDiffs.Count(d => d.DifferenceType == SchemaCompareDifferenceType.Added) == 1,
            "PostgreSQL overloaded functions must match by schema, name and argument types.");
        var pg = new ConnectionItem { Name = "generation-only", DatabaseType = "Postgres", Database = "db" };
        var ddl = new DefaultSyncScriptService();
        var plan = new SchemaCompareContext { Source = pg, Target = pg.Clone(), Roots = [new SchemaCompareItem(deletion)] };
        var drop = (await ddl.GenerateStructuralScriptsAsync(plan, plan.Roots)).Single().SqlText;
        Check(drop.Contains("\"sales\".\"report\"(integer) RESTRICT;") && !drop.Contains("CASCADE"),
            "Selected overload must not cascade to unselected dependents: " + drop);
        Console.WriteLine("Data compare context checks passed: snapshots, invalidation, stale responses and explicit comparison failures.");
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new InvalidOperationException("Timed out waiting for table loading.");
            await Task.Delay(10);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed record SyncCall(ConnectionItem Source, ConnectionItem Target);

    private sealed class StubCompareService : ICompareService
    {
        public TaskCompletionSource? CompareEntered { get; set; }
        public TaskCompletionSource<IReadOnlyList<DataCompareResultItem>>? CompareCompletion { get; set; }
        public Func<IReadOnlyList<DataCompareResultItem>>? CompareResultFactory { get; set; }
        public Exception? CompareException { get; set; }
        public TaskCompletionSource<SchemaCompareContext>? SchemaCompletion { get; set; }
        public Func<SchemaCompareContext>? SchemaResultFactory { get; set; }

        public Task<SchemaCompareContext> CompareSchemaAsync(ConnectionItem source, ConnectionItem target,
            DatabaseObjectType databaseObjectType, IProgress<string>? onFeedback = null,
            CancellationToken cancellationToken = default)
            => SchemaCompletion?.Task ?? Task.FromResult(SchemaResultFactory?.Invoke()
                ?? new SchemaCompareContext { Source = source, Target = target });

        public Task<IReadOnlyList<TableItem>> GetTablesAsync(ConnectionItem connection,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TableItem>>(new[] { new TableItem("orders", "main", "main.orders") });

        public async Task<IReadOnlyList<DataCompareResultItem>> CompareDataAsync(ConnectionItem source, ConnectionItem target,
            IReadOnlyList<TableSelection> tables, DataCompareDisplayMode displayMode = DataCompareDisplayMode.None,
            IProgress<string>? onFeedback = null, CancellationToken cancellationToken = default)
        {
            CompareEntered?.TrySetResult();
            if (CompareCompletion is not null)
                return await CompareCompletion.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (CompareException is not null)
                throw CompareException;
            return CompareResultFactory?.Invoke() ?? CreateResults();
        }

        public Task<(DataTable Data, Dictionary<int, List<DataCompareValueInfo>> ValueInfos)> GetTableDataAsync(
            ConnectionItem source, ConnectionItem target, DataCompareResultDetail detail, string category,
            int pageSize, long pageNumber, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<string> GenerateSyncScriptsAsync(ConnectionItem source, ConnectionItem target,
            IReadOnlyList<DataCompareResultDetail> details, IProgress<string>? onFeedback = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IReadOnlyList<DataCompareResultItem> CreateResults()
        {
            var keys = new DataTable();
            keys.Columns.Add("id", typeof(int));
            keys.Rows.Add(1);
            var detail = new DataCompareResultDetail
            {
                SourceTable = new Table { Schema = "main", Name = "orders" },
                TargetTable = new Table { Schema = "main", Name = "orders" },
            };
            detail.DifferentKeyRows.Add(keys.Rows[0]);
            return new[] { new DataCompareResultItem(detail) };
        }
    }

    private sealed class StubSyncScriptService : ISyncScriptService
    {
        public List<SyncCall> SyncCalls { get; } = new();
        public List<SyncCall> RollbackCalls { get; } = new();
        public TaskCompletionSource? GenerateEntered { get; set; }
        public TaskCompletionSource<IReadOnlyList<ScriptItem>>? GenerateCompletion { get; set; }

        public Task<IReadOnlyList<ScriptItem>> GenerateStructuralScriptsAsync(SchemaCompareContext context,
            IReadOnlyList<SchemaCompareItem> roots, IProgress<string>? onFeedback = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<ScriptItem>> GenerateStructuralRollbackScriptsAsync(SchemaCompareContext context,
            IReadOnlyList<SchemaCompareItem> roots, IProgress<string>? onFeedback = null,
            CancellationToken cancellationToken = default) => GenerateAsync(RollbackCalls, context.Source, context.Target);

        public Task<IReadOnlyList<ScriptItem>> GenerateDataSyncScriptsAsync(ConnectionItem source, ConnectionItem target,
            IReadOnlyList<DataCompareResultItem> results, IProgress<string>? onFeedback = null,
            CancellationToken cancellationToken = default)
            => GenerateAsync(SyncCalls, source, target);

        public Task<IReadOnlyList<ScriptItem>> GenerateDataRollbackScriptsAsync(ConnectionItem source, ConnectionItem target,
            IReadOnlyList<DataCompareResultItem> results, IProgress<string>? onFeedback = null,
            CancellationToken cancellationToken = default)
            => GenerateAsync(RollbackCalls, source, target);

        public Task<ScriptExecutionResult> ExecuteScriptsAsync(ConnectionItem target, IReadOnlyList<ScriptItem> scripts,
            IProgress<string>? onFeedback = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        private async Task<IReadOnlyList<ScriptItem>> GenerateAsync(List<SyncCall> calls,
            ConnectionItem source, ConnectionItem target)
        {
            calls.Add(new SyncCall(source, target));
            GenerateEntered?.TrySetResult();
            if (GenerateCompletion is not null)
                return await GenerateCompletion.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return new[] { new ScriptItem("orders", "DELETE FROM main.orders;", ScriptKind.Data) };
        }
    }
}
