using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using Microsoft.Data.Sqlite;

internal static class ImportMappingChecks
{
    public static async Task RunAsync()
    {
        var folder = Directory.CreateTempSubdirectory("dbm-import-map-");
        try
        {
            var file = Path.Combine(folder.FullName, "input.csv");
            var path = Path.Combine(folder.FullName, "fixture.db");
            var target = new ConnectionItem { Name = "fixture", DatabaseType = "Sqlite", Database = path };
            var service = new DefaultExportImportService(new QueryExecutionChecks.Connections(target));
            await using var sqlite = new SqliteConnection($"Data Source={path};Pooling=False");
            await sqlite.OpenAsync();
            await using var command = sqlite.CreateCommand();
            command.CommandText = "CREATE TABLE target(id INTEGER PRIMARY KEY, quantity INTEGER NOT NULL, note TEXT DEFAULT 'default note');";
            await command.ExecuteNonQueryAsync();

            await File.WriteAllTextAsync(file, "quantity,unknown,id,note\n27,999,1,imported\n");
            var auto = await service.ImportDataAsync(target, "target", null, file);
            Check(auto.IsSuccess && await Read(1) == "27|imported", $"Header-based mapping failed after an unmatched middle column: {auto.Message}");

            await File.WriteAllTextAsync(file, "incoming_qty,note,source_id\n42,ignore me,2\n");
            var mapping = new[] { Map("source_id", "id"), Map("incoming_qty", "quantity") };
            var explicitResult = await service.ImportDataAsync(target, "target", null, file, columnMappings: mapping);
            Check(explicitResult.IsSuccess && await Read(2) == "42|default note",
                $"Only the specified columns should be imported, regardless of order: {explicitResult.Message}");

            await File.WriteAllTextAsync(file, "3,123,56\n");
            var preview = await service.PreviewFileAsync(file, firstRowIsColumnName: false);
            Check(preview.IsSuccess && preview.Columns.SequenceEqual(new[] { "column1", "column2", "column3" }),
                "A headerless preview must expose selectable synthetic names in file order.");
            var noHeader = await service.ImportDataAsync(target, "target", null, file, firstRowIsColumnName: false,
                columnMappings: [Map("column1", "id"), Map("column3", "quantity")]);
            Check(noHeader.IsSuccess && await Read(3) == "56|default note",
                $"Headerless imports must honor explicit positions: {noHeader.Message}");

            await File.WriteAllTextAsync(file, "id,quantity,note\n4,66,ignored\n");
            foreach (var invalid in new[]
            {
                Array.Empty<ColumnMappingItem>(),
                new[] { Map("missing", "id"), Map("quantity", "quantity") },
                new[] { Map("id", "missing"), Map("quantity", "quantity") },
                new[] { Map("id", "id"), Map("id", "quantity") },
                new[] { Map("id", "id"), Map("quantity", "id") },
            })
            {
                var result = await service.ImportDataAsync(target, "target", null, file, columnMappings: invalid);
                Check(!result.IsSuccess && result.Message.Contains("列") && await Read(4) is null,
                    $"Bad/empty mapping must fail before writing any data: {result.Message}");
            }

            await File.WriteAllTextAsync(file, "id,quantity,quantity\n4,77,88\n");
            var duplicateHeader = await service.ImportDataAsync(target, "target", null, file);
            Check(!duplicateHeader.IsSuccess && await Read(4) is null, "Duplicate named columns must not be silently accepted.");

            var matrix = new System.Data.DataTable("source");
            matrix.Columns.Add("from_id", typeof(int));
            matrix.Columns.Add("not_imported", typeof(int));
            matrix.Columns.Add("from_quantity", typeof(int));
            matrix.Rows.Add(5, 999, 81);
            string xlsx = Path.Combine(folder.FullName, "mapped.xlsx");
            new DatabaseManager.FileUtility.ExcelWriter(new() { FilePath = xlsx, ShowColumnNames = false }).Write(matrix);
            var xlsxPreview = await service.PreviewFileAsync(xlsx, firstRowIsColumnName: false);
            var xlsxImport = await service.ImportDataAsync(target, "target", null, xlsx, firstRowIsColumnName: false,
                columnMappings: [Map("column1", "id"), Map("column3", "quantity")]);
            Check(xlsxPreview.IsSuccess && xlsxPreview.Columns.Count == 3
                && xlsxImport.IsSuccess && await Read(5) == "81|default note",
                $"Excel without a header must preserve original column positions: {xlsxImport.Message}");

            Console.WriteLine("Import column mapping passed: reordered columns, gaps, explicit exclusions, headerless positions and invalid mappings.");

            async Task<string?> Read(int rowId)
            {
                command.CommandText = $"SELECT quantity || '|' || note FROM target WHERE id={rowId};";
                return (string?)await command.ExecuteScalarAsync();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            folder.Delete(recursive: true);
        }
    }

    private static ColumnMappingItem Map(string source, string target) => new() { SourceColumn = source, TargetColumn = target };
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
