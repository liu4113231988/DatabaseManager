using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using Microsoft.Data.Sqlite;

internal static class ConvertVerificationChecks
{
    private const string CreateTableSql = """
        CREATE TABLE "verify_sample" (
            "id" INTEGER NOT NULL PRIMARY KEY,
            "name" TEXT,
            "amount" NUMERIC,
            "created_at" TEXT,
            "payload" BLOB
        );
        """;

    public static async Task RunAsync()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"dbm-convert-verify-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);

        try
        {
            string sourcePath = Path.Combine(folder, "source.db");
            string targetPath = Path.Combine(folder, "target.db");

            await CreateDatabaseAsync(sourcePath, CreateTableSql);
            await CreateDatabaseAsync(targetPath, CreateTableSql);

            await InsertRowsAsync(sourcePath);
            await InsertRowsAsync(targetPath);

            var sourceInterpreter = CreateInterpreter(sourcePath);
            var targetInterpreter = CreateInterpreter(targetPath);
            var sourceSchema = await sourceInterpreter.GetSchemaInfoAsync(new SchemaInfoFilter
            {
                DatabaseObjectType = DatabaseObjectType.Table | DatabaseObjectType.Column | DatabaseObjectType.PrimaryKey,
            });

            var consistent = await CreateVerifier(sourceInterpreter, targetInterpreter, sourceSchema).VerifyAsync();
            Check(consistent.Count == 1, "校验结果应覆盖一张表。");
            Check(consistent[0].IsVerified, "源/目标数据一致时应通过校验：" + consistent[0].Message);
            Check(consistent[0].SourceRows == 2 && consistent[0].TargetRows == 2, "校验结果应包含源/目标行数。");

            await ExecuteAsync(targetPath, "UPDATE \"verify_sample\" SET \"name\"='changed' WHERE \"id\"=2");
            var mismatched = await CreateVerifier(sourceInterpreter, targetInterpreter, sourceSchema).VerifyAsync();
            Check(!mismatched[0].IsVerified, "目标值被修改后应判定为不一致。");
            Check(mismatched[0].Message.Contains("name", StringComparison.OrdinalIgnoreCase),
                "不一致结果应定位到具体列：" + mismatched[0].Message);

            await ExecuteAsync(targetPath, "INSERT INTO \"verify_sample\" (\"id\") VALUES (3)");
            var rowCountMismatch = await CreateVerifier(sourceInterpreter, targetInterpreter, sourceSchema).VerifyAsync();
            Check(!rowCountMismatch[0].IsVerified, "目标行数变化后应判定为不一致。");
            Check(rowCountMismatch[0].Message.Contains("行数不一致", StringComparison.Ordinal),
                "行数不一致时应给出明确提示：" + rowCountMismatch[0].Message);

            Console.WriteLine("Convert verification checks passed: row count, checksum and first-difference location.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, true); }
            catch (IOException) { Console.WriteLine("Temporary SQLite files are still held by the provider: " + folder); }
        }
    }

    private static ConvertVerifier CreateVerifier(
        DbInterpreter source,
        DbInterpreter target,
        SchemaInfo sourceSchema)
    {
        return new ConvertVerifier(
            source,
            target,
            sourceSchema,
            Array.Empty<SchemaMappingInfo>(),
            ConvertVerifyMode.Checksum,
            null,
            CancellationToken.None);
    }

    private static SqliteInterpreter CreateInterpreter(string path)
    {
        var connectionInfo = new ConnectionInfo { Database = path, RequireExistingDatabase = true };
        var option = new DbInterpreterOption
        {
            ObjectFetchMode = DatabaseObjectFetchMode.Details,
            GetTableAllObjects = true,
        };
        return new SqliteInterpreter(connectionInfo, option);
    }

    private static async Task CreateDatabaseAsync(string path, string createSql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = createSql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InsertRowsAsync(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO "verify_sample" ("id", "name", "amount", "created_at", "payload") VALUES
            (1, 'alpha', 12.50, '2026-12-03 10:00:00', X'0001FF'),
            (2, 'beta', 0.00, NULL, NULL);
            """;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteAsync(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
