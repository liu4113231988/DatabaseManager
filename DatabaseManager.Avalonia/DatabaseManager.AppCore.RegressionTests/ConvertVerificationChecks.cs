using System.Globalization;
using DatabaseConverter.Core;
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
        CheckPostgresTimestamps();
        CheckSimultaneousSchemaMappings();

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

            await CheckConversionResultsAsync(folder, sourcePath);

            Console.WriteLine("Convert verification checks passed: row count, checksum and first-difference location.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, true); }
            catch (IOException) { Console.WriteLine("Temporary SQLite files are still held by the provider: " + folder); }
        }
    }

    private static void CheckPostgresTimestamps()
    {
        var source = new SqlServerInterpreter(new ConnectionInfo(), new DbInterpreterOption());
        var target = new PostgresInterpreter(new ConnectionInfo(), new DbInterpreterOption
        {
            ScriptOutputMode = GenerateScriptOutputMode.WriteToString,
        });
        var translator = new DataTypeTranslator(source, target);
        var datetime = new TableColumn { DataType = "datetime", TableName = "sample", Name = "created_at" };
        var datetime2 = new TableColumn { DataType = "datetime2", Scale = 7, TableName = "sample", Name = "updated_at" };
        var datetimeOffset = new TableColumn { DataType = "datetimeoffset", Scale = 3, TableName = "sample", Name = "logged_at" };
        TranslateHelper.TranslateTableColumnDataType(translator, datetime);
        TranslateHelper.TranslateTableColumnDataType(translator, datetime2);
        TranslateHelper.TranslateTableColumnDataType(translator, datetimeOffset);

        Check(datetime.DataType == "timestamp(3) without time zone", "SQL Server datetime 应保留毫秒。");
        Check(datetime2.DataType == "timestamp(6) without time zone", "SQL Server datetime2 应按 PostgreSQL 的微秒精度迁移。");
        Check(datetimeOffset.DataType == "timestamp(3) with time zone", "SQL Server datetimeoffset 应保留时间点语义。");

        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            var value = new DateTime(2026, 8, 21, 9, 47, 10, 663);
            var (_, script) = DbConverter.GenerateScripts(
                new PostgresScriptGenerator(target),
                new Table { Schema = "public", Name = "sample" },
                [datetime, datetime2, datetimeOffset],
                [new Dictionary<string, object>
                {
                    [datetime.Name] = value,
                    [datetime2.Name] = value.AddTicks(4510),
                    [datetimeOffset.Name] = new DateTimeOffset(value, TimeSpan.FromHours(8)),
                }]);

            Check(script.Contains("'2026-08-21 09:47:10.6630000'", StringComparison.Ordinal), "普通插入 SQL 应保留 .663 毫秒：" + script);
            Check(script.Contains("'2026-08-21 09:47:10.6634510'", StringComparison.Ordinal), "普通插入 SQL 应保留微秒：" + script);
            Check(script.Contains("'2026-08-21 09:47:10.6630000+08:00'", StringComparison.Ordinal), "普通插入 SQL 应保留显式偏移：" + script);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    private static void CheckSimultaneousSchemaMappings()
    {
        var first = new Table { Schema = "dbo", Name = "first" };
        var second = new Table { Schema = "public", Name = "second" };
        var foreignKey = new TableForeignKey { Schema = "dbo", ReferencedSchema = "public" };
        var schema = new SchemaInfo { Tables = [first, second], TableForeignKeys = [foreignKey] };
        SchemaInfoHelper.MapDatabaseObjectSchema(schema,
        [
            new SchemaMappingInfo { SourceSchema = "dbo", TargetSchema = "public" },
            new SchemaMappingInfo { SourceSchema = "public", TargetSchema = "archive" },
        ]);

        Check(first.Schema == "public" && second.Schema == "archive", "映射应以对象的源 Schema 为准，避免相邻映射重复作用。");
        Check(foreignKey.Schema == "public" && foreignKey.ReferencedSchema == "archive", "外键两端应分别使用对应的 Schema 映射。");
    }

    private static async Task CheckConversionResultsAsync(string folder, string sourcePath)
    {
        static ConnectionItem Connect(string path) => new() { DatabaseType = "Sqlite", Database = path };

        var service = new DefaultConvertService();
        var source = Connect(sourcePath);
        var offlineTarget = new ConnectionItem
        {
            DatabaseType = "Postgres",
            Server = "127.0.0.1",
            Port = "1",
            Database = "preview_only",
            UserId = "preview_only",
        };
        var offlinePreview = await service.PreviewAsync(source, offlineTarget, new ConvertOptions { CreateSchemaIfNotExists = true });
        Check(offlinePreview.IsSuccess, "开启自动建 Schema 时，预览仍应能在目标离线时生成：" + offlinePreview.Message);

        string targetPath = Path.Combine(folder, "migration.db");
        await CreateDatabaseAsync(targetPath, "PRAGMA user_version = 1;");
        var target = Connect(targetPath);
        var options = new ConvertOptions { UseTransaction = true, VerifyMode = ConvertVerifyMode.Checksum };

        var preview = await service.PreviewAsync(source, target, options);
        Check(preview.IsSuccess, "应能生成目标预览：" + preview.Message);

        var converted = await service.ConvertAsync(source, target, ConvertMode.SchemaAndData, options,
            targetSchemaInfo: preview.TranslatedSchemaInfo);
        Check(converted.ResultType == ConvertResultType.Information, "应提交目标迁移事务：" + converted.Message);
        Check(converted.TableVerifications is [{ IsVerified: true, TargetRows: 2 }], "提交后应从目标数据库读回两行。");

        string failingTargetPath = Path.Combine(folder, "failing.db");
        await CreateDatabaseAsync(failingTargetPath, CreateTableSql.Replace("\"name\" TEXT", "\"name\" TEXT CHECK (\"name\" <> 'beta')"));
        var failed = await service.ConvertAsync(source, Connect(failingTargetPath), ConvertMode.Data, options);
        Check(failed.ResultType == ConvertResultType.Error, "拒绝插入时应将转换标记为失败：" + failed.Message);
        using var connection = new SqliteConnection($"Data Source={failingTargetPath};Pooling=False");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM verify_sample";
        Check(Convert.ToInt64(await command.ExecuteScalarAsync()) == 0, "数据写入失败后应回滚整个目标事务。");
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
