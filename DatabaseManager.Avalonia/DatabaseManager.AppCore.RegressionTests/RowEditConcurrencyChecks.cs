using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;
using Microsoft.Data.Sqlite;

internal static class RowEditConcurrencyChecks
{
    public static async Task RunAsync()
    {
        var folder = Directory.CreateTempSubdirectory("dbm-edit-conflict-");
        var item = new ConnectionItem { Name = "edit_conflict", DatabaseType = "Sqlite", Database = Path.Combine(folder.FullName, "fixture.db") };
        var connections = new QueryExecutionChecks.Connections(item);
        var query = new DefaultQueryService(connections);
        var service = new DefaultDataEditService(connections);
        try
        {
            File.WriteAllBytes(item.Database, []);
            query.NotifyConnected(item.Name);
            await Sql("""
                CREATE TABLE sample(
                    id INTEGER PRIMARY KEY,
                    text_value TEXT DEFAULT 'text-default',
                    note TEXT,
                    status TEXT NOT NULL DEFAULT 'new',
                    optional_text TEXT DEFAULT 'default-note'
                );
                INSERT INTO sample(id, text_value, note) VALUES
                    (1,NULL,'original'),(2,'','empty'),(3,'saved','delete me'),(4,NULL,'batch');
                """);
            var vm = new QueryTabViewModel(query, service) { ConnectionName = item.Name, DatabaseName = item.Database,
                SqlText = "SELECT * FROM sample ORDER BY id", AutoRefreshAfterSave = false };
            await vm.ExecuteAsync();
            Check(vm.IsResultEditable, "Fixture must be editable.");
            Check(vm.Rows[0][0] == "1", "Unexpected test row order.");

            // 单格编辑的增量待保存统计：修改后再改回原值应清空摘要且无需全表扫描。
            var statRow = vm.Rows[0];
            vm.ApplyCellValue(statRow, 2, "stat-edit");
            Check(vm.HasPendingChanges && vm.PendingChangeSummary == "修改 1",
                $"Cell edit must increment modified count: {vm.PendingChangeSummary}");
            vm.ApplyCellValue(statRow, 2, "original");
            Check(!vm.HasPendingChanges && vm.PendingChangeSummary.Length == 0,
                "Reverting a cell to its original value must clear the pending summary.");
            vm.ApplyViewFilter(2, "等于", "original");
            vm.ApplyCellValue(statRow, 2, "no longer matches");
            Check(vm.VisibleRowCount == 0 && vm.HasPendingChanges,
                "Editing the active filter key must immediately update the visible rows.");
            vm.RevertEdits();
            Check(vm.VisibleRowCount == 1, "Reverting an edit must restore the filtered row.");
            vm.ClearViewFilters();
            var foreignRow = new QueryResultRow(vm.Columns.ToList(), new[] { "99", null, null, null });
            vm.ApplyCellValue(foreignRow, 2, "foreign");
            Check(!vm.HasPendingChanges && foreignRow.State == DataRowState.Unchanged,
                "Rows not belonging to the current result must be ignored in O(1).");
            vm.ReplaceValues(2, "original", "my edit", true);
            await Sql("UPDATE sample SET text_value='other session' WHERE id=1;");
            await vm.SaveEditsAsync();
            Check(vm.HasPendingChanges && vm.StatusMessage.Contains("修改或删除")
                && (await Sql("SELECT note FROM sample WHERE id=1")).Rows[0][0] == "original",
                $"The query grid must reject an update when the original NULL changed: {vm.StatusMessage}");

            vm.RevertEdits();
            await vm.ExecuteAsync();
            vm.ReplaceValues(2, "empty", "empty preserved", true);
            await vm.SaveEditsAsync();
            Check(!vm.HasPendingChanges && (await Sql("SELECT note FROM sample WHERE id=2 AND text_value=''")).Rows.Single()[0] == "empty preserved",
                $"An actual empty string must not be treated as NULL in the saved snapshot: {vm.StatusMessage}");

            vm.RemoveRowForEdit(vm.Rows.Single(row => row[0] == "3"));
            await vm.SaveEditsAsync();
            Check(!vm.HasPendingChanges && (await Sql("SELECT COUNT(*) FROM sample WHERE id=3")).Rows[0][0] == "0",
                $"A delete-only save must actually delete exactly the chosen row: {vm.StatusMessage}");

            await vm.ExecuteAsync();
            vm.RemoveRowForEdit(vm.Rows.Single(row => row[0] == "2"));
            vm.ReplaceValues(2, "batch", "local", true);
            await Sql("DELETE FROM sample WHERE id=4;");
            await vm.SaveEditsAsync();
            Check(vm.HasPendingChanges && vm.StatusMessage.Contains("修改或删除")
                && (await Sql("SELECT COUNT(*) FROM sample WHERE id=2")).Rows[0][0] == "1",
                "A later conflict must roll back an earlier delete in the same save.");
            vm.RevertEdits();
            vm.SqlText = "SELECT id, note FROM sample WHERE id=2";
            await vm.ExecuteAsync();
            vm.RemoveRowForEdit(vm.Rows.Single());
            Check(!vm.HasPendingChanges && vm.StatusMessage.Contains("全部列"),
                "Deleting from a partial projection must first require a full row snapshot.");
            vm.ReplaceValues(1, "empty preserved", "projected edit", true);
            await vm.SaveEditsAsync();
            Check(!vm.HasPendingChanges && (await Sql("SELECT note FROM sample WHERE id=2")).Rows.Single()[0] == "projected edit",
                "Partial projections must not treat unloaded columns as NULL.");

            vm.SqlText = "SELECT * FROM sample ORDER BY id";
            await vm.ExecuteAsync();
            vm.AddRowForEdit(out var defaultRow);
            Check(defaultRow is not null, "A new row should be available for editing.");
            vm.ApplyCellValue(defaultRow!, 0, "10");
            vm.ApplyCellValue(defaultRow!, 2, "uses defaults");
            vm.AddRowForEdit(out var explicitNullRow);
            vm.ApplyCellValue(explicitNullRow!, 0, "11");
            vm.ApplyCellValue(explicitNullRow!, 2, "explicit null");
            vm.ApplyCellValue(explicitNullRow!, 4, "temporary");
            vm.ApplyCellValue(explicitNullRow!, 4, string.Empty);
            vm.AddRowForEdit(out var defaultOnlyRow);
            Check(defaultOnlyRow is not null, "A default-only row should be available for editing.");
            var untouchedFormValues = Enumerable.Range(0, vm.Columns.Count).Select(_ => "ignored").ToArray();
            vm.ApplyFormValues(defaultOnlyRow!, untouchedFormValues, Array.Empty<int>());
            await vm.SaveEditsAsync();
            Check(!vm.HasPendingChanges, $"Insert save failed: {vm.StatusMessage}");
            var defaultValues = (await Sql("SELECT status, optional_text FROM sample WHERE id=10")).Rows.Single();
            Check(defaultValues[0] as string == "new" && defaultValues[1] as string == "default-note",
                $"Unedited inserted columns must use database defaults, actual {defaultValues[0] ?? "<NULL>"} / {defaultValues[1] ?? "<NULL>"}.");
            var explicitNull = (await Sql("SELECT optional_text, typeof(optional_text), text_value, note FROM sample WHERE id=11")).Rows.Single();
            Check(Convert.ToString(explicitNull[1]) == "null" && explicitNull[2] as string == "text-default",
                $"Only an actually edited-then-cleared column must be an explicit NULL; an untouched blank cell must keep its default. actual value={explicitNull[0] ?? "<NULL>"}, type={explicitNull[1]}, text={explicitNull[2]}, note={explicitNull[3]}.");
            var defaultOnly = (await Sql("SELECT status, optional_text FROM sample WHERE id=12")).Rows.Single();
            Check(defaultOnly[0] as string == "new" && defaultOnly[1] as string == "default-note",
                $"A wholly untouched inserted row must use identity and database defaults, actual {defaultOnly[0] ?? "<NULL>"} / {defaultOnly[1] ?? "<NULL>"}.");

            Console.WriteLine("Row editing concurrency passed: NULL vs empty, defaults, default-only insert, delete-only and all-or-nothing saves.");

            async Task<QueryResult> Sql(string sql)
            {
                var r = await query.ExecuteStandaloneAsync(item, sql);
                Check(r.IsSuccess, r.ErrorMessage ?? "SQLite command failed.");
                return r;
            }
        }
        finally
        {
            await query.CloseConnectionAsync(item.Name);
            SqliteConnection.ClearAllPools();
            folder.Delete(recursive: true);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
