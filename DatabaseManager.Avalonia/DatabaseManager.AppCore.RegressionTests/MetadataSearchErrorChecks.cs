using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using Microsoft.Data.Sqlite;

internal static class MetadataSearchErrorChecks
{
    public static async Task RunAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "dbm-meta-search-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string validPath = Path.Combine(directory, "valid.db");
        string corruptPath = Path.Combine(directory, "corrupt.db");

        try
        {
            await using (var connection = new SqliteConnection($"Data Source={validPath};Pooling=False"))
            {
                connection.Open();
                await using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE users (user_id INTEGER PRIMARY KEY, name TEXT);";
                await command.ExecuteNonQueryAsync();
            }
            await File.WriteAllTextAsync(corruptPath, "this is not a sqlite database");

            var validConnection = new ConnectionItem { Name = "valid", DatabaseType = "Sqlite", Database = validPath };
            var validWarnings = new List<string>();
            var validItems = await new DefaultDbSchemaService(new ConnectionFixture(validConnection))
                .SearchMetadataAsync("valid", "user", databaseName: "valid", onWarning: validWarnings.Add);
            Check(validWarnings.Count == 0 && validItems.Count > 0,
                "A healthy metadata search should return matches without warnings.");

            var corruptConnection = new ConnectionItem { Name = "corrupt", DatabaseType = "Sqlite", Database = corruptPath };
            var corruptWarnings = new List<string>();
            var corruptItems = await new DefaultDbSchemaService(new ConnectionFixture(corruptConnection))
                .SearchMetadataAsync("corrupt", "user", databaseName: "corrupt", onWarning: corruptWarnings.Add);
            Check(corruptItems.Count == 0 && corruptItems is MetadataSearchResultList { IsIncomplete: true },
                "Metadata read failures must mark the result incomplete instead of showing zero hits as a clean search.");
            Check(corruptWarnings.Count > 0 && corruptWarnings.Any(w => w.Contains("读取失败", StringComparison.Ordinal)),
                "Metadata read failures must report the failing category through the warning callback.");

            Console.WriteLine("Metadata search error checks passed: healthy search and explicit failure reporting.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(directory, true); } catch (IOException) { }
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class ConnectionFixture(ConnectionItem connection) : IDbConnectionService
    {
        public IReadOnlyList<ConnectionItem> GetConnections() => [connection];
        public Task<IReadOnlyList<ConnectionItem>> GetConnectionsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(GetConnections());
        public IReadOnlyList<ConnectionItem> GetConnections(string databaseType) => GetConnections();
        public ConnectionItem? GetConnectionById(string id) => connection;
        public Task<ConnectionItem?> GetConnectionByIdAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult<ConnectionItem?>(connection);
        public Task<IReadOnlyList<string>> TestConnectionAsync(ConnectionItem c, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<string?> SaveAsync(ConnectionItem c, CancellationToken ct = default)
            => Task.FromResult<string?>(connection.Id);
        public Task<bool> DeleteAsync(IEnumerable<string> ids, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<bool> IsNameExistedAsync(bool isAdd, string? accountId, string name, string? id, CancellationToken ct = default)
            => Task.FromResult(false);
    }
}
