using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using Microsoft.Data.Sqlite;

internal static class TransferOutcomeChecks
{
    public static async Task RunAsync()
    {
        var folder = Directory.CreateTempSubdirectory("dbm-transfer-");
        try
        {
            string path = Path.Combine(folder.FullName, "fixture.db");
            string csv = Path.Combine(folder.FullName, "input.csv");
            await File.WriteAllLinesAsync(csv, new[] { "id,value" }.Concat(
                Enumerable.Range(1, 501).Select(i => $"{i},item{i}")));
            var item = new ConnectionItem { Name = "fixture", DatabaseType = "Sqlite", Database = path };
            var connections = new QueryExecutionChecks.Connections(item);
            var files = new DefaultExportImportService(connections);
            await using var sqlite = new SqliteConnection($"Data Source={path};Pooling=False");
            await sqlite.OpenAsync();
            await using var command = sqlite.CreateCommand();
            command.CommandText = "CREATE TABLE data(id INTEGER PRIMARY KEY, value TEXT NOT NULL);";
            await command.ExecuteNonQueryAsync();
            async Task<long> CountAsync()
            {
                command.CommandText = "SELECT COUNT(*) FROM data;";
                return (long)(await command.ExecuteScalarAsync())!;
            }

            using (var cancel = new CancellationTokenSource())
            {
                var result = await files.ImportDataAsync(item, "data", null, csv,
                    onFeedback: line => { if (line.Contains("End insert data.")) cancel.Cancel(); },
                    cancellationToken: cancel.Token);
                Check(cancel.IsCancellationRequested && !result.IsSuccess && result.Message.Contains("取消")
                    && await CountAsync() == 0, $"Cancelled import must not report success or keep any batches: {result.Message}");
            }
            var imported = await files.ImportDataAsync(item, "data", null, csv);
            Check(imported.IsSuccess && await CountAsync() == 501, $"Import commit failed: {imported.Message}");

            command.CommandText = "CREATE TRIGGER reject_last BEFORE INSERT ON data WHEN new.id = 1501 BEGIN SELECT RAISE(ABORT, 'fixture last batch'); END;";
            await command.ExecuteNonQueryAsync();
            await File.WriteAllLinesAsync(csv, new[] { "id,value" }.Concat(
                Enumerable.Range(1001, 501).Select(i => $"{i},item{i}")));
            var rejected = await files.ImportDataAsync(item, "data", null, csv);
            Check(!rejected.IsSuccess && rejected.Message.Contains("fixture last batch") && await CountAsync() == 501,
                $"A second-batch database error must leave existing rows unchanged: {rejected.Message}");

            string destination = Path.Combine(folder.FullName, "output.csv");
            await File.WriteAllTextAsync(destination, "previous good export");
            using (var cancel = new CancellationTokenSource())
            {
                var result = await files.ExportDataAsync(item, "data", null, false, "CSV", destination,
                    onFeedback: line => { if (line.Contains("End write to file.")) cancel.Cancel(); },
                    cancellationToken: cancel.Token);
                Check(cancel.IsCancellationRequested && !result.IsSuccess && result.Message.Contains("取消")
                    && await File.ReadAllTextAsync(destination) == "previous good export",
                    $"Cancelled export must leave the earlier output intact: {result.Message}");
            }
            var badExport = await files.ExportDataAsync(item, "missing_data", null, false, "CSV", destination);
            Check(!badExport.IsSuccess && await File.ReadAllTextAsync(destination) == "previous good export",
                $"A read failure must not replace an existing file: {badExport.Message}");
            var exported = await files.ExportDataAsync(item, "data", null, false, "CSV", destination);
            Check(exported.IsSuccess && exported.FilePath == destination && File.ReadLines(destination).Count() == 502
                && Directory.EnumerateFiles(folder.FullName, ".dbm-export-*").Count() == 0,
                $"Successful export did not publish the requested file or clean up staging: {exported.Message}");
            using (var late = new CancellationTokenSource())
            {
                var actuallyCommitted = await files.ExportDataAsync(item, "data", null, false, "CSV", destination,
                    onFeedback: line => { if (line.StartsWith("导出成功")) late.Cancel(); },
                    cancellationToken: late.Token);
                Check(late.IsCancellationRequested && actuallyCommitted.IsSuccess && !actuallyCommitted.IsCancelled,
                    "Cancellation after publication must not misreport a completed export as cancelled.");
            }
            Console.WriteLine("Data transfer outcomes passed: cancelled and failed imports roll back, export output is replaced only upon success.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            folder.Delete(recursive: true);
        }
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
