using System.Globalization;
using DatabaseConverter.Core;
using DatabaseConverter.Model;
using Npgsql;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;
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
        await CheckPostgresCatalogTimestampPrecisionAsync();
        CheckSimultaneousSchemaMappings();
        if (Environment.GetEnvironmentVariable("DBM_OBJECT_SCOPE_POSTGRES") is { Length: > 0 } pg)
            await CheckPostgresMigrationSnapshotAsync(pg);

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
            await CheckEditedPreviewAsync(folder);

            Console.WriteLine("Convert verification checks passed: row count, checksum and first-difference location.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, true); }
            catch (IOException) { Console.WriteLine("Temporary SQLite files are still held by the provider: " + folder); }
        }
    }

    private static async Task CheckEditedPreviewAsync(string folder)
    {
        var source = new ConnectionItem { DatabaseType = "Sqlite", Database = Path.Combine(folder, "preview-source.db") };
        var target = new ConnectionItem { DatabaseType = "Sqlite", Database = Path.Combine(folder, "preview-target.db") };
        await CreateDatabaseAsync(source.Database, "CREATE TABLE edit_me (id integer PRIMARY KEY, flag integer DEFAULT 0);");
        await CreateDatabaseAsync(target.Database, "PRAGMA user_version = 1;");
        var service = new DefaultConvertService();
        var taskCenter = new DefaultTaskCenterService();
        var vm = new ConvertViewModel(new ProfileDbConnectionService(null!), service, taskCenter)
            { SourceConnection = source, TargetConnection = target, UseTransaction = true };
        vm.SelectedMode = vm.Modes.Single(mode => mode.Value == ConvertMode.Schema);
        await vm.PreviewCommand.ExecuteAsync(null);

        Check(vm.HasPreview && vm.PreviewTables.Count == 1 && vm.PreviewSql.Contains("edit_me"), "未生成可编辑结构预览。");
        var edit = vm.PreviewTables.Single().Columns.Single(c => c.Name == "flag");
        var length = edit.MaxLengthText;
        edit.MaxLengthText = "not-a-number";
        Check(vm.PreviewSql.Length == 0 && vm.PreviewMessage.Contains("整数"), "非法数字不能保留之前的 SQL。");
        await vm.ExecuteCommand.ExecuteAsync(null);
        Check(taskCenter.Runs.Count == 0, "非法预览不应开始任务。");

        edit.MaxLengthText = length;
        var dataType = edit.DataType;
        edit.DataType = "integer; SELECT 1";
        Check(vm.PreviewSql.Length == 0 && vm.PreviewMessage.Contains("基础类型名"), "数据类型字段不能混入 SQL。");
        edit.DataType = dataType;
        edit.DefaultValue = "1; SELECT 1";
        Check(vm.PreviewSql.Length == 0 && vm.PreviewMessage.Contains("单个 SQL 表达式"), "默认值字段不能包含多个语句。");
        edit.DefaultValue = "(1) CHECK (flag = 1)";
        Check(vm.PreviewSql.Length == 0, "默认值字段不能暗中增加列约束。");

        edit.DefaultValue = "29";
        Check(vm.PreviewSql.Contains("29") && vm.PreviewSql.Contains("flag"), "编辑默认值后 SQL 必须更新。");
        await using var targetDb = new SqliteConnection($"Data Source={target.Database}");
        await targetDb.OpenAsync();
        await using var command = targetDb.CreateCommand();
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE name = 'edit_me'";
        Check(Equals(0L, await command.ExecuteScalarAsync()), "刷新 SQL 不得写目标库。");

        var finished = new TaskCompletionSource<TaskRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        taskCenter.TaskFinished += run => finished.TrySetResult(run);
        await vm.ExecuteCommand.ExecuteAsync(null);
        var result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Check(result.State == TaskRunState.Completed, "编辑后的预览未能执行：" + result.ResultSummary);
        command.CommandText = "INSERT INTO edit_me(id) VALUES (1); SELECT flag FROM edit_me;";
        Check(Equals(29L, await command.ExecuteScalarAsync()), "实际执行的默认值应与编辑后的预览一致。");
    }

    private static async Task CheckPostgresMigrationSnapshotAsync(string connectionString)
    {
        var cfg = new NpgsqlConnectionStringBuilder(connectionString);
        var scope = "snapshot_" + Guid.NewGuid().ToString("N")[..12];
        var targetName = scope + "_db";
        await using var sourceDb = new NpgsqlConnection(cfg.ConnectionString);
        await sourceDb.OpenAsync();

        static async Task<object?> SqlAsync(NpgsqlConnection db, string sql)
        {
            await using var cmd = new NpgsqlCommand(sql, db);
            return await cmd.ExecuteScalarAsync();
        }

        ConnectionItem Endpoint(string database) => new()
        {
            Name = database, DatabaseType = "Postgres", Server = cfg.Host!, Port = cfg.Port.ToString(CultureInfo.InvariantCulture),
            Database = database, UserId = cfg.Username, Password = cfg.Password
        };

        await SqlAsync(sourceDb, $"CREATE DATABASE {targetName}");
        try
        {
            int batch = DbInterpreter.Setting.DataBatchSize;
            int rows = batch + 1;
            await SqlAsync(sourceDb, $"""
                CREATE SCHEMA {scope};
                CREATE TABLE {scope}.stream_rows (id int PRIMARY KEY, payload text);
                INSERT INTO {scope}.stream_rows SELECT i, i::text FROM generate_series(1, {rows}) AS i;
                CREATE TABLE {scope}.self_rows (id int PRIMARY KEY, parent_id int REFERENCES {scope}.self_rows(id));
                INSERT INTO {scope}.self_rows VALUES (3, NULL), (2, 3), (1, 2);
                """);

            var source = Endpoint(cfg.Database!);
            var target = Endpoint(targetName);
            var service = new DefaultConvertService();
            var table = (await service.LoadSourceObjectsAsync(source, schema: scope))
                .Single(k => k.Kind == DatabaseObjectType.Table && k.Name == "stream_rows");
            var options = new ConvertOptions
            {
                SourceSchema = scope, TargetSchema = scope, CreateSchemaIfNotExists = true,
                UseTransaction = true, BulkCopy = true, VerifyMode = ConvertVerifyMode.Checksum,
                ObjectSelection = new(DatabaseObjectType.Table, new HashSet<ConvertObjectKey> { table })
            };

            bool changed = false;
            var result = await service.ConvertAsync(source, target, ConvertMode.SchemaAndData, options, onFeedback: message =>
            {
                if (changed || !message.Contains($"Transferred {batch}/{rows}", StringComparison.Ordinal))
                    return;
                using var cmd = new NpgsqlCommand($"DELETE FROM {scope}.stream_rows WHERE id = 1", sourceDb);
                changed = cmd.ExecuteNonQuery() == 1;
            });

            await using var targetDb = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(cfg.ConnectionString)
                { Database = targetName }.ConnectionString);
            await targetDb.OpenAsync();
            Check(changed, "The concurrent source edit must happen during conversion, after the first batch.");
            Check(result.ResultType == ConvertResultType.Warning && result.Message.Contains("目标写入阶段已完成") &&
                result.TableVerifications is [{ IsVerified: false }] &&
                result.TableVerifications[0].SourceRows == batch && result.TableVerifications[0].TargetRows == rows &&
                Equals((long)batch, await SqlAsync(sourceDb, $"SELECT count(*) FROM {scope}.stream_rows")),
                "The fresh full-table comparison must not describe a different live source as a failed copy: " + result.Message);
            Check(Equals(true, await SqlAsync(targetDb,
                $"SELECT count(*) = {rows} AND min(id) = 1 AND max(id) = {rows} AND bool_and(payload = id::text) FROM {scope}.stream_rows")),
                "Migration must copy the original source snapshot, including the last row.");

            var self = (await service.LoadSourceObjectsAsync(source, schema: scope))
                .Single(k => k.Kind == DatabaseObjectType.Table && k.Name == "self_rows");
            options.ObjectSelection = new(DatabaseObjectType.Table, new HashSet<ConvertObjectKey> { self });
            var selfResult = await service.ConvertAsync(source, target, ConvertMode.SchemaAndData, options);
            Check(selfResult.ResultType == ConvertResultType.Information && Equals(3L,
                await SqlAsync(targetDb, $"SELECT count(*) FROM {scope}.self_rows")),
                "Self-referencing foreign keys must retain parent-first migration: " + selfResult.Message);
        }
        finally
        {
            await SqlAsync(sourceDb, $"DROP DATABASE IF EXISTS {targetName} WITH (FORCE)");
            await SqlAsync(sourceDb, $"DROP SCHEMA IF EXISTS {scope} CASCADE");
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
        var datetime2 = new TableColumn { DataType = "datetime2", Scale = 6, TableName = "sample", Name = "updated_at" };
        var datetimeOffset = new TableColumn { DataType = "timestamp(3) with time zone", Scale = 3, TableName = "sample", Name = "logged_at" };
        TranslateHelper.TranslateTableColumnDataType(translator, datetime);
        TranslateHelper.TranslateTableColumnDataType(translator, datetime2);

        Check(datetime.DataType == "timestamp(3) without time zone", "SQL Server datetime 应保留毫秒。");
        Check(datetime2.DataType == "timestamp(6) without time zone", "SQL Server datetime2 应按 PostgreSQL 的微秒精度迁移。");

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

    private static void CheckExistingTimestamp(PostgresInterpreter target, TableColumn actual, bool compatible)
    {
        var source = new SqlServerInterpreter(new ConnectionInfo(), new DbInterpreterOption());
        var expected = new TableColumn
        {
            Schema = actual.Schema, TableName = actual.TableName, Name = actual.Name, DataType = "datetime",
        };
        var translator = new ColumnTranslator(source, target, [expected])
        {
            Option = new DbConverterOption { GenerateScriptMode = GenerateScriptMode.Data },
            ExistedTableColumns = [actual],
        };
        try
        {
            translator.Translate();
            Check(compatible, "目标 timestamp 精度不足或时区语义不同，不应允许复制。");
        }
        catch (NotSupportedException ex)
        {
            Check(!compatible, "目标列能保留毫秒，预检不应报错：" + ex.Message);
            Check(ex.Message.Contains(target.ParseDataType(actual), StringComparison.Ordinal),
                "预检错误应显示目标的实际类型：" + ex.Message);
        }
    }

    private static async Task CheckPostgresCatalogTimestampPrecisionAsync()
    {
        var target = new PostgresInterpreter(new ConnectionInfo(), new DbInterpreterOption());
        var sample = new TableColumn
        {
            Schema = "public", TableName = "anlihsfst", Name = "estdtm", DataType = "timestamp without time zone",
        };
        Check(target.ParseDataType(sample) == "timestamp(6) without time zone", "省略时间精度时不应补成 (0)。");
        CheckExistingTimestamp(target, sample, true);
        sample.Scale = 3;
        CheckExistingTimestamp(target, sample, true);
        sample.Scale = 0;
        CheckExistingTimestamp(target, sample, false);
        sample.DataType = "timestamp with time zone";
        sample.Scale = 3;
        CheckExistingTimestamp(target, sample, false);

        // Use a disposable PostgreSQL database when explicitly opted in.
        var connectionString = Environment.GetEnvironmentVariable("DBM_TEST_POSTGRES_CONNECTION");
        if (string.IsNullOrWhiteSpace(connectionString)) return;
        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        target = new PostgresInterpreter(new ConnectionInfo { Database = settings.Database }, new DbInterpreterOption { ScriptOutputMode = GenerateScriptOutputMode.WriteToString });
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        var schema = "dbm_precision_" + Guid.NewGuid().ToString("N");
        async Task ExecuteSqlAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        await ExecuteSqlAsync($"CREATE SCHEMA {schema}");
        try
        {
            await ExecuteSqlAsync($"""
                CREATE TABLE {schema}.anlihsfst (
                    estdtm timestamp(3) without time zone,
                    wide timestamp without time zone,
                    rounded timestamp(0) without time zone,
                    zoned timestamp(3) with time zone,
                    clock time(2) without time zone,
                    amount numeric(9,4));
                """);
            var actual = (await target.GetTableColumnsAsync(connection, new SchemaInfoFilter
            {
                TableNames = ["anlihsfst"],
            })).Where(col => col.Schema == schema).ToDictionary(col => col.Name);
            Check(actual["estdtm"].Scale == 3 && actual["wide"].Scale == 6 && actual["rounded"].Scale == 0,
                "必须从 PostgreSQL catalog 读取真实 timestamp(3)、默认 (6) 和显式 (0)。");
            Check(actual["zoned"].Scale == 3 && actual["clock"].Scale == 2 && actual["amount"].Scale == 4,
                "timestamp/time 的小数秒和 numeric 的小数位不能混用。");
            CheckExistingTimestamp(target, actual["estdtm"], true);
            CheckExistingTimestamp(target, actual["wide"], true);
            CheckExistingTimestamp(target, actual["rounded"], false);
            CheckExistingTimestamp(target, actual["zoned"], false);

            var (_, script) = DbConverter.GenerateScripts(new PostgresScriptGenerator(target),
                new Table { Schema = schema, Name = "anlihsfst" }, [actual["estdtm"]],
                [new Dictionary<string, object> { ["estdtm"] = new DateTime(2026, 12, 8, 13, 21, 17, 123) }]);
            await ExecuteSqlAsync(script);
            await using var read = new NpgsqlCommand($"SELECT estdtm FROM {schema}.anlihsfst", connection);
            Check(await read.ExecuteScalarAsync() is DateTime saved && saved.Millisecond == 123,
                "实际写入 PostgreSQL 后必须保留 .123 毫秒。");
            await CheckMappedPostgresCopyAsync(connection, settings, schema);
            Console.WriteLine("PostgreSQL catalog precision checks passed.");
        }
        finally
        {
            await ExecuteSqlAsync($"DROP SCHEMA {schema} CASCADE");
        }
    }

    private static async Task CheckMappedPostgresCopyAsync(
        NpgsqlConnection connection, NpgsqlConnectionStringBuilder settings, string from)
    {
        var to = "dbm_target_" + Guid.NewGuid().ToString("N");
        var other = "dbm_decoy_" + Guid.NewGuid().ToString("N");
        async Task<object?> SqlAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            return await command.ExecuteScalarAsync();
        }
        PostgresInterpreter Interpreter() => new(new ConnectionInfo
        {
            Server = settings.Host, Port = settings.Port.ToString(CultureInfo.InvariantCulture),
            Database = settings.Database, UserId = settings.Username, Password = settings.Password,
        }, new DbInterpreterOption { ScriptOutputMode = GenerateScriptOutputMode.WriteToString });

        await SqlAsync($"""
            CREATE SCHEMA {to};
            CREATE SCHEMA {other};
            CREATE TABLE {from}.ordered ("Code" text, code text, "_ROWNUMBER" integer, id integer PRIMARY KEY);
            INSERT INTO {from}.ordered VALUES ('upper', 'lower', 77, 3);
            CREATE TABLE {to}.renamed (id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                "_ROWNUMBER" integer, code text, "Code" text,
                calculated text GENERATED ALWAYS AS ("Code" || code) STORED);
            CREATE TABLE {other}.renamed ("Code" integer);
            """);
        async Task<DbConvertResult> ConvertAsync(GenerateScriptMode mode, bool bulk)
        {
            using var converter = new DbConverter(
                new DbConveterInfo { DbInterpreter = Interpreter(), DatabaseObjectType = DatabaseObjectType.Table | DatabaseObjectType.Column, TableNameMappings = new() { ["ordered"] = "renamed" } },
                new DbConveterInfo { DbInterpreter = Interpreter() },
                new DbConverterOption
                {
                    GenerateScriptMode = mode, ExecuteScriptOnTargetServer = true, BulkCopy = bulk, UseTransaction = true,
                    OnlyForTableCopy = true,
                    SchemaMappings = [new SchemaMappingInfo { SourceSchema = from, TargetSchema = to }],
                });
            return await converter.Convert(CancellationToken.None, new SchemaInfo { Tables = [new Table { Schema = from, Name = "ordered" }] }, from);
        }

        var skip = DbInterpreter.Setting.NotCreateIfExists;
        try
        {
            DbInterpreter.Setting.NotCreateIfExists = true;
            foreach (var (mode, bulk) in new[] { (GenerateScriptMode.Data, false), (GenerateScriptMode.Schema | GenerateScriptMode.Data, true) })
            {
                var result = await ConvertAsync(mode, bulk);
                Check(result.InfoType == DbConvertResultInfoType.Information, "映射重命名/既有表迁移失败：" + result.Message);
                var value = await SqlAsync($"""SELECT id::text || ':' || "_ROWNUMBER"::text || ':' || "Code" || ':' || code || ':' || calculated FROM {to}.renamed""");
                Check(Equals(value, "3:77:upper:lower:upperlower"),
                    "引号大小写、列顺序、实列 _ROWNUMBER、生成列和 identity 必须保持正确：" + value);
                Check(Equals(await SqlAsync($"SELECT count(*) FROM {other}.renamed"), 0L), "不能写入其他 Schema 的同名表。");
                await SqlAsync($"TRUNCATE {to}.renamed");
            }
        }
        finally
        {
            DbInterpreter.Setting.NotCreateIfExists = skip;
            await SqlAsync($"DROP SCHEMA {to} CASCADE; DROP SCHEMA {other} CASCADE;");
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

        string appendPath = Path.Combine(folder, "append.db");
        await CreateDatabaseAsync(appendPath, CreateTableSql);
        await ExecuteAsync(appendPath, "INSERT INTO verify_sample(id, name) VALUES (99, 'existing')");
        var append = await service.ConvertAsync(source, Connect(appendPath), ConvertMode.Data, options);
        Check(append.ResultType == ConvertResultType.Warning &&
            append.TableVerifications is [{ IsVerified: false, SourceRows: 2, TargetRows: 3 }] &&
            append.Message.Contains("目标写入阶段已完成") && append.Message.Contains("本次导入批次未单独校验"),
            "追加后的全表差异不能描述成写入失败：" + append.Message);
        using (var appended = new SqliteConnection($"Data Source={appendPath};Pooling=False"))
        {
            await appended.OpenAsync();
            using var verify = appended.CreateCommand();
            verify.CommandText = "SELECT COUNT(*) FROM verify_sample WHERE (id=1 AND name='alpha') OR (id=2 AND name='beta') OR (id=99 AND name='existing')";
            Check(Equals(3L, await verify.ExecuteScalarAsync()), "追加后目标旧行和导入新行都必须保留。");
        }

        string reorderedPath = Path.Combine(folder, "reordered.db");
        await CreateDatabaseAsync(reorderedPath, """
            CREATE TABLE verify_sample (
                payload BLOB, created_at TEXT, amount NUMERIC, name TEXT, id INTEGER NOT NULL PRIMARY KEY);
            """);
        var reordered = await service.ConvertAsync(source, Connect(reorderedPath), ConvertMode.Data, options);
        Check(reordered.ResultType == ConvertResultType.Information &&
            reordered.TableVerifications is [{ IsVerified: true, TargetRows: 2 }],
            "目标列顺序不同仍应按名字正确复制并通过校验：" + reordered.Message);

        string missingPath = Path.Combine(folder, "missing-column.db");
        await CreateDatabaseAsync(missingPath, """
            CREATE TABLE verify_sample (id INTEGER PRIMARY KEY, amount NUMERIC, created_at TEXT, payload BLOB);
            """);
        var missing = await service.ConvertAsync(source, Connect(missingPath), ConvertMode.Data, options);
        Check(missing.ResultType == ConvertResultType.Error && missing.Message!.Contains(".name"),
            "目标缺列必须在写入前报出列名：" + missing.Message);

        // The checksum must not report success on the intersection of column names.
        var incompleteSchema = await CreateInterpreter(sourcePath).GetSchemaInfoAsync(new SchemaInfoFilter
        {
            DatabaseObjectType = DatabaseObjectType.Table | DatabaseObjectType.Column,
        });
        var incomplete = await CreateVerifier(CreateInterpreter(sourcePath), CreateInterpreter(missingPath), incompleteSchema).VerifyAsync();
        Check(incomplete is [{ IsVerified: false }] && incomplete[0].Message.Contains(".name"),
            "校验不应跳过丢失的源列。");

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
