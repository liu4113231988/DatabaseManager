using System.Collections.Specialized;
using DatabaseManager.AppCore.Common;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;

internal static class ResultGridPerformanceChecks
{
    /// <summary>
    /// 验证大结果集渲染路径的批量通知与幂等刷新：
    /// 列/行集合一次替换只触发一次 Reset，翻页不重建筛选排序视图，未变化的页不重置集合。
    /// </summary>
    public static async Task RunAsync()
    {
        var range = new RangeObservableCollection<int>();
        int rangeNotifications = 0;
        range.CollectionChanged += (_, e) =>
        {
            rangeNotifications++;
            if (e.Action != NotifyCollectionChangedAction.Reset)
                throw new InvalidOperationException("Batch replacement must emit a single Reset notification.");
        };
        range.ReplaceRange(new[] { 1, 2, 3, 4, 5 });
        if (rangeNotifications != 1 || range.Count != 5)
            throw new InvalidOperationException("Batch replacement must apply all items in one notification.");

        range.ReplaceRange(range);
        Check(range.SequenceEqual(new[] { 1, 2, 3, 4, 5 }), "Self replacement must not clear the source.");
        range.ReplaceRange(new System.Collections.ObjectModel.ReadOnlyCollection<int>(range));
        Check(range.Count == 5, "Replacing from a live wrapper must preserve all items.");

        var frozenRow = new QueryResultRow(["value"], ["initial"]);
        var before = frozenRow.CaptureValues();
        frozenRow.SetValue(0, "edited");
        var during = frozenRow.CaptureValues();
        frozenRow.RevertToOriginal();
        Check(Equals(before.Span[0], "initial") && Equals(during.Span[0], "edited")
            && frozenRow[0] == "initial", "Captured values must survive a subsequent edit and revert.");

        var blob = DefaultQueryService.ReadDeclaredBlob(3, (buffer, offset, count) =>
        {
            buffer[offset] = (byte)(10 + offset);
            return 1;
        });
        Check(blob.SequenceEqual(new byte[] { 10, 11, 12 }), "Partial chunks must be read until complete.");
        foreach (long invalid in new long[] { 0, -1, 4 })
        {
            try
            {
                DefaultQueryService.ReadDeclaredBlob(3, (_, offset, _) => offset == 0 ? 1 : invalid);
                throw new InvalidOperationException("An incomplete BLOB was reported as complete.");
            }
            catch (InvalidDataException) { }
        }

        var path = Path.Combine(Path.GetTempPath(), $"database-manager-result-grid-{Guid.NewGuid():N}.db");
        var connection = new ConnectionItem { Name = "ResultGridPerf", DatabaseType = "Sqlite", Database = path };
        var service = new DefaultQueryService(new QueryExecutionChecks.Connections(connection));
        var tab = new QueryTabViewModel(service) { ConnectionName = connection.Name };
        int columnNotifications = 0;
        int rowNotifications = 0;
        tab.Columns.CollectionChanged += (_, _) => columnNotifications++;
        tab.Rows.CollectionChanged += (_, _) => rowNotifications++;

        try
        {
            File.WriteAllBytes(path, []);
            service.NotifyConnected(connection.Name);
            await Execute(service, connection.Name, "CREATE TABLE sample (id INTEGER PRIMARY KEY, a TEXT, b TEXT, c TEXT)");
            await Execute(service, connection.Name, "INSERT INTO sample VALUES "
                + string.Join(",", Enumerable.Range(1, 120).Select(i => $"({i},'a{i}','b{i}','c{i}')")));

            tab.SqlText = "SELECT id, a, b, c FROM sample ORDER BY id";
            await tab.ExecuteAsync();
            Check(tab.Columns.Count == 4 && tab.TotalRows == 120 && tab.Rows.Count == 50, "Initial result page must be sliced correctly.");
            Check(columnNotifications == 1 && rowNotifications == 1, "Applying a result must notify columns and rows once each.");

            tab.GoToPage(2);
            Check(tab.Rows.Count == 50 && tab.Rows[0][0] == "51", "Second page must start at row 51.");
            Check(rowNotifications == 2, "Changing page must update rows once.");

            tab.PageSize = 100;
            Check(tab.Rows.Count == 20 && tab.Rows[0][0] == "101", "Resizing page must keep the current page start.");
            Check(rowNotifications == 3, "Changing page size must update rows once.");

            tab.GoToPage(1);
            Check(tab.Rows.Count == 100 && tab.Rows[99][0] == "100", "Returning to page 1 must show the first 100 rows.");
            Check(rowNotifications == 4, "Navigating back must update rows once.");

            // 相同列、相同页内容重执行：列与行集合都不应重置。
            await tab.ExecuteAsync();
            Check(columnNotifications == 1 && rowNotifications == 4, "Re-running an identical query must not rebuild columns or rows.");

            tab.ApplyViewFilter(0, "等于", "5");
            Check(tab.VisibleRowCount == 1 && tab.Rows.Count == 1 && tab.Rows[0][0] == "5", "View filter must still slice correctly.");
            tab.ClearViewFilters();
            Check(tab.VisibleRowCount == 120 && tab.Rows.Count == 100, "Clearing view filters must restore the full view.");
        }
        finally
        {
            await service.CloseConnectionAsync(connection.Name);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    private static async Task Execute(DefaultQueryService service, string connectionName, string sql)
    {
        var result = await service.ExecuteAsync(connectionName, sql);
        Check(result.IsSuccess, result.ErrorMessage ?? sql);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
