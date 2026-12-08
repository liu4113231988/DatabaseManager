using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;
using Microsoft.Data.Sqlite;
using Npgsql;

internal static class ConvertObjectSelectionChecks
{
    private static readonly DefaultConvertService Service = new();

    public static async Task RunAsync()
    {
        var folder = Directory.CreateTempSubdirectory("dbm-scope-");
        try
        {
            var source = new ConnectionItem { DatabaseType = "Sqlite", Database = Path.Combine(folder.FullName, "source.db") };
            var target = new ConnectionItem { DatabaseType = "Sqlite", Database = Path.Combine(folder.FullName, "target.db") };
            await Sqlite(source, """
                CREATE TABLE keep_tbl (id integer PRIMARY KEY, flag integer NOT NULL DEFAULT 0);
                CREATE TABLE skip_tbl (id integer PRIMARY KEY);
                CREATE VIEW keep_v AS SELECT id FROM keep_tbl;
                CREATE VIEW skip_v AS SELECT id FROM skip_tbl;
                CREATE TRIGGER keep_tr AFTER INSERT ON keep_tbl BEGIN UPDATE keep_tbl SET flag=1 WHERE id=NEW.id; END;
                CREATE TRIGGER skip_tr AFTER INSERT ON keep_tbl BEGIN UPDATE keep_tbl SET flag=9 WHERE id=NEW.id; END;
                INSERT INTO keep_tbl VALUES (1,0);
                INSERT INTO skip_tbl VALUES (3);
                """);
            await Sqlite(target, "PRAGMA user_version = 2;");
            var catalog = await Service.LoadSourceObjectsAsync(source);
            Check(catalog.Count == 6 && catalog.Count(o => o.Kind == DatabaseObjectType.Trigger && o.Parent == "keep_tbl") == 2,
                "目录应列出表、视图、触发器及所属表：" + string.Join(", ", catalog.Select(o => o.DisplayName)));

            ConvertOptions Specific(params string[] names) => new()
            {
                ObjectSelection = new(ConvertObjectSelection.Supported, catalog.Where(o => names.Contains(o.Name)).ToHashSet()),
                UseTransaction = true,
                VerifyMode = ConvertVerifyMode.Checksum
            };

            var vm = new ConvertViewModel(new ProfileDbConnectionService(null!), Service, new DefaultTaskCenterService())
            {
                SourceConnection = source,
                TargetConnection = target
            };
            await vm.LoadSourceObjectsCommand.ExecuteAsync(null);
            vm.ObjectSearch = "skip_";
            vm.ClearVisibleObjectsCommand.Execute(null);
            vm.ObjectSearch = "";
            Check(vm.VisibleSourceObjects.Count == 6 && vm.VisibleSourceObjects.Count(o => o.IsSelected) == 3,
                "搜索后的全选/取消不能影响不可见对象。");
            vm.ObjectKinds.Single(o => o.Kind == DatabaseObjectType.Trigger).IsSelected = false;
            await vm.PreviewCommand.ExecuteAsync(null);
            Check(vm.HasPreview && vm.PreviewTables is [{ Name: "keep_tbl" }], "界面预览要应用类型和逐项选择。");
            vm.VisibleSourceObjects.Single(o => o.Key?.Name == "keep_tbl").IsSelected = false;
            Check(!vm.HasPreview, "改变勾选必须使旧预览失效。");
            vm.SelectedMode = vm.Modes.Single(mode => mode.Value == ConvertMode.Data);
            Check(vm.VisibleObjectKinds is [{ Kind: DatabaseObjectType.Table }] && !vm.CanPreviewSchema,
                "仅数据模式应只显示表并禁用结构预览。");

            var chosen = Specific("keep_tbl", "keep_v");
            var preview = await Service.PreviewAsync(source, target, chosen);
            var schema = preview.TranslatedSchemaInfo;
            Check(preview.IsSuccess && schema is { Tables: [{ Name: "keep_tbl" }], Views: [{ Name: "keep_v" }], TableTriggers: [] }
                && schema.TableColumns.Count == 2 && schema.TablePrimaryKeys.Count == 1,
                "预览选择白名单，仍保留表列和主键：" + preview.Message);

            var unrelated = await Service.PreviewAsync(source, target, Specific("skip_tbl"));
            var stalePreview = await Service.ConvertAsync(source, target, ConvertMode.Schema, chosen,
                targetSchemaInfo: unrelated.TranslatedSchemaInfo);
            Check(stalePreview.ResultType == ConvertResultType.Error && stalePreview.Message.Contains("preview"),
                "以前选择范围的预览不可覆盖本次白名单。");

            var run = await Service.ConvertAsync(source, target, ConvertMode.SchemaAndData, chosen, targetSchemaInfo: schema);
            Check(run.ResultType == ConvertResultType.Information && run.TableVerifications is [{ IsVerified: true }],
                "执行预览白名单并校验仅迁移一张表：" + run.Message);
            Check(Equals(2L, await Sqlite(target,
                "SELECT count(*) FROM sqlite_master WHERE name IN ('keep_tbl','keep_v','skip_tbl','skip_v','keep_tr','skip_tr')")),
                "未选表、视图或触发器被写入目标库。");

            var triggerOnly = await Service.ConvertAsync(source, target, ConvertMode.Schema, Specific("keep_tr"));
            Check(triggerOnly.ResultType == ConvertResultType.Information, "应能给目标已有表单独迁移触发器：" + triggerOnly.Message);
            Check(Equals("keep_tr", await Sqlite(target, "SELECT group_concat(name) FROM sqlite_master WHERE type='trigger'")),
                "只允许创建选中的触发器。");
            await Sqlite(target, "INSERT INTO keep_tbl(id) VALUES (2);");
            Check(Equals(1L, await Sqlite(target, "SELECT flag FROM keep_tbl WHERE id=2;")), "选中的触发器应实际运行。");

            var dataOnly = await Service.ConvertAsync(source, target, ConvertMode.Data, Specific("keep_v"));
            Check(dataOnly.ResultType == ConvertResultType.Error && dataOnly.Message.Contains("至少需要勾选一张表"),
                "仅数据模式不能把视图视为表，也不能回退到全库。");
            var empty = await Service.PreviewAsync(source, target, Specific());
            Check(!empty.IsSuccess, "空白名单不能回退到全库预览。");
            var stale = Specific("skip_tbl");
            await Sqlite(source, "DROP TABLE skip_tbl;");
            var staleRun = await Service.ConvertAsync(source, target, ConvertMode.Schema, stale);
            Check(staleRun.ResultType == ConvertResultType.Error && staleRun.Message.Contains("skip_tbl"),
                "过期选择应该提示刷新，而非扩大迁移范围。");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            folder.Delete(true);
        }

        if (Environment.GetEnvironmentVariable("DBM_OBJECT_SCOPE_POSTGRES") is { Length: > 0 } pg)
            await RunPostgresAsync(pg);
        Console.WriteLine("Conversion object selection checks passed: exact preview/execute, trigger-only, data-only, and stale/empty selections.");
    }

    private static async Task RunPostgresAsync(string connectionString)
    {
        var config = new NpgsqlConnectionStringBuilder(connectionString);
        await using var db = new NpgsqlConnection(config.ConnectionString);
        await db.OpenAsync();
        static async Task<object?> Sql(NpgsqlConnection conn, string text)
        {
            await using var command = new NpgsqlCommand(text, conn);
            return await command.ExecuteScalarAsync();
        }
        ConnectionItem Endpoint(string database) => new()
        {
            DatabaseType = "Postgres", Server = config.Host!, Port = config.Port.ToString(),
            Database = database, UserId = config.Username, Password = config.Password
        };

        string prefix = "obj_scope_" + Guid.NewGuid().ToString("N")[..10];
        string a = prefix + "_a", b = prefix + "_b", dest = a, unused = prefix + "_unused";
        string targetDatabase = prefix + "_db";
        await Sql(db, $"CREATE DATABASE {targetDatabase};");
        try
        {
            await Sql(db, $"""
                CREATE SCHEMA {a}; CREATE SCHEMA {b};
                CREATE TABLE {a}.same_name(id int); CREATE TABLE {b}.same_name(id int);
                CREATE PROCEDURE {a}.same_name(x integer) LANGUAGE plpgsql AS $$BEGIN NULL; END;$$;
                CREATE PROCEDURE {a}.same_name(x text) LANGUAGE plpgsql AS $$BEGIN NULL; END;$$;
                CREATE PROCEDURE {b}.same_name(x text) LANGUAGE plpgsql AS $$BEGIN NULL; END;$$;
                """);
            var source = Endpoint(config.Database!);
            var target = Endpoint(targetDatabase);
            var keys = (await Service.LoadSourceObjectsAsync(source))
                .Where(key => key.Name == "same_name" && (key.Schema == a || key.Schema == b)).ToArray();
            Check(keys.Length == 5, "目录应独立显示跨 Schema 同名对象和两个重载。");
            var chosen = keys.Single(o => o.Schema == a && o.Kind == DatabaseObjectType.Procedure && o.Signature == "integer");
            var options = new ConvertOptions
            {
                CreateSchemaIfNotExists = true,
                UseTransaction = true,
                ObjectSelection = new(DatabaseObjectType.Procedure, new HashSet<ConvertObjectKey> { chosen }),
                SchemaMappings = [new() { SourceSchema = a, TargetSchema = dest }, new() { SourceSchema = b, TargetSchema = unused }]
            };
            var preview = await Service.PreviewAsync(source, target, options);
            Check(preview.IsSuccess && preview.TranslatedSchemaInfo?.Procedures is [{ IdentitySignature: "integer" }] &&
                preview.TranslatedSchemaInfo.Tables.Count == 0, "只能预览选中的过程签名：" + preview.Message);
            var run = await Service.ConvertAsync(source, target, ConvertMode.Schema, options, targetSchemaInfo: preview.TranslatedSchemaInfo);
            Check(run.ResultType == ConvertResultType.Information, "PG 单个存储过程执行失败：" + run.Message + string.Join("\n", run.Logs));
            await using var dst = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(config.ConnectionString) { Database = targetDatabase }.ConnectionString);
            await dst.OpenAsync();
            Check(Equals(1L, await Sql(dst, $"SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace WHERE n.nspname='{dest}' AND p.prokind='p'")),
                "目标应仅有选定重载。");
            Check(Equals(0L, await Sql(dst, $"SELECT count(*) FROM pg_namespace WHERE nspname='{unused}'")), "不能附带创建其他目标 Schema。");
        }
        finally
        {
            await Sql(db, $"DROP DATABASE {targetDatabase} WITH (FORCE);");
            await Sql(db, $"DROP SCHEMA IF EXISTS {a} CASCADE; DROP SCHEMA IF EXISTS {b} CASCADE;");
        }
    }

    private static async Task<object?> Sqlite(ConnectionItem target, string sql)
    {
        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = target.Database }.ToString());
        await db.OpenAsync();
        await using var statement = db.CreateCommand();
        statement.CommandText = sql;
        return await statement.ExecuteScalarAsync();
    }

    private static void Check(bool value, string error)
    {
        if (!value) throw new InvalidOperationException(error);
    }
}
