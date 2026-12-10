using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;
using Microsoft.Data.Sqlite;
using Npgsql;

internal static class MigrationPreviewDriftChecks
{
    private static readonly DefaultConvertService Service = new();

    public static async Task RunAsync()
    {
        var folder = Directory.CreateTempSubdirectory("dbm-preview-drift-");
        try
        {
            var source = new ConnectionItem { DatabaseType = "Sqlite", Database = Path.Combine(folder.FullName, "source.db") };
            var target = new ConnectionItem { DatabaseType = "Sqlite", Database = Path.Combine(folder.FullName, "target.db") };
            var otherTarget = new ConnectionItem { DatabaseType = "Sqlite", Database = Path.Combine(folder.FullName, "other_target.db") };
            await ExecuteSqlite(source, """
                CREATE TABLE chosen(id INTEGER PRIMARY KEY, label TEXT DEFAULT 'before');
                CREATE TABLE unselected(id INTEGER);
                INSERT INTO chosen(id) VALUES (1);
                """);
            await ExecuteSqlite(target, "PRAGMA user_version=1;");
            await ExecuteSqlite(otherTarget, "PRAGMA user_version=1;");
            var selected = (await Service.LoadSourceObjectsAsync(source)).Where(k => k.Name == "chosen").ToHashSet();
            var options = new ConvertOptions { UseTransaction = true, ObjectSelection = new(DatabaseObjectType.Table, selected) };
            var first = await Service.PreviewAsync(source, target, options);
            Check(first.IsSuccess && SchemaInfoHelper.GetMigrationPreviewStamp(first.TranslatedSchemaInfo) is not null, "生成预览必须携带源结构校验标记。");

            var wrongTarget = await Service.ConvertAsync(source, otherTarget, ConvertMode.Schema, options,
                targetSchemaInfo: SchemaInfoHelper.Clone(first.TranslatedSchemaInfo!));
            Check(wrongTarget.RequiresNewPreview && Equals(0L, await ExecuteSqlite(otherTarget, "SELECT count(*) FROM sqlite_master")),
                "同型但不同目标库不能使用旧预览：" + wrongTarget.Message);

            await ExecuteSqlite(source, "ALTER TABLE chosen ADD COLUMN added INTEGER DEFAULT 17;");
            var stale = await Service.ConvertAsync(source, target, ConvertMode.Schema, options,
                targetSchemaInfo: SchemaInfoHelper.Clone(first.TranslatedSchemaInfo!));
            Check(stale.ResultType == ConvertResultType.Error && stale.RequiresNewPreview &&
                stale.Message.Contains("未向目标库发送写入命令") && Equals(0L, await ExecuteSqlite(target, "SELECT count(*) FROM sqlite_master")),
                "预览后加列必须在仅结构执行时拒绝，不可静默漏列：" + stale.Message);

            var tasks = new DefaultTaskCenterService();
            var vm = new ConvertViewModel(new ProfileDbConnectionService(null!), Service, tasks)
            {
                SourceConnection = source, TargetConnection = target, UseTransaction = true
            };
            vm.SelectedMode = vm.Modes.Single(m => m.Value == ConvertMode.Schema);
            await vm.LoadSourceObjectsCommand.ExecuteAsync(null);
            vm.VisibleSourceObjects.Single(o => o.Key?.Name == "unselected").IsSelected = false;
            await vm.PreviewCommand.ExecuteAsync(null);
            Check(vm.HasPreview && !vm.NeedPreview, "手动生成预览后可重现结构漂移。");
            await ExecuteSqlite(source, "ALTER TABLE chosen ADD COLUMN later INTEGER;");
            var finished = new TaskCompletionSource<TaskRun>(TaskCreationOptions.RunContinuationsAsynchronously);
            tasks.TaskFinished += r => finished.TrySetResult(r);
            await vm.ExecuteCommand.ExecuteAsync(null);
            Check((await finished.Task.WaitAsync(TimeSpan.FromSeconds(10))).State == TaskRunState.Failed &&
                !vm.HasPreview && vm.NeedPreview, "过期预览须清空；再次点击不能绕过预览。");
            await vm.ExecuteCommand.ExecuteAsync(null);
            Check(vm.HasPreview && vm.PreviewSql.Contains("later") && Equals(0L, await ExecuteSqlite(target, "SELECT count(*) FROM sqlite_master")),
                "第二次点击应只生成新预览，不能写入。");

            var fresh = await Service.PreviewAsync(source, target, options);
            var edited = SchemaInfoHelper.Clone(fresh.TranslatedSchemaInfo!);
            edited.TableColumns.Single(c => c.Name == "label").DefaultValue = "'edited'";
            await ExecuteSqlite(source, "ALTER TABLE unselected ADD COLUMN unrelated INTEGER; INSERT INTO chosen(id) VALUES (2);");
            var successful = await Service.ConvertAsync(source, target, ConvertMode.SchemaAndData, options, targetSchemaInfo: edited);
            Check(successful.ResultType == ConvertResultType.Information &&
                Equals(2L, await ExecuteSqlite(target, "SELECT count(*) FROM chosen WHERE added=17 AND later IS NULL")) &&
                Equals(1L, await ExecuteSqlite(target, "SELECT count(*) FROM pragma_table_info('chosen') WHERE name='label' AND dflt_value LIKE '%edited%'")),
                "未选表或源行变化不应阻止；新列及有意编辑的目标默认值应正确应用：" + successful.Message);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            folder.Delete(true);
        }

        if (Environment.GetEnvironmentVariable("DBM_OBJECT_SCOPE_POSTGRES") is { Length: > 0 } connection)
            await TestPostgresAsync(connection);
        Console.WriteLine("Migration preview drift checks passed: changed columns, same-name view DDL, target binding, edited plans and no writes.");
    }

    private static async Task TestPostgresAsync(string connectionString)
    {
        var cs = new NpgsqlConnectionStringBuilder(connectionString);
        await using var conn = new NpgsqlConnection(cs.ConnectionString);
        await conn.OpenAsync();
        var tag = "drift_" + Guid.NewGuid().ToString("N")[..12];
        string targetDatabase = tag + "_db";
        async Task<object?> Sql(NpgsqlConnection connection, string text)
        {
            await using var command = new NpgsqlCommand(text, connection);
            return await command.ExecuteScalarAsync();
        }
        ConnectionItem Item(string db) => new()
        {
            DatabaseType = "Postgres", Server = cs.Host!, Port = cs.Port.ToString(),
            Database = db, UserId = cs.Username, Password = cs.Password
        };
        await Sql(conn, $"CREATE DATABASE {targetDatabase};");
        try
        {
            await using var dst = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(cs.ConnectionString) { Database = targetDatabase }.ConnectionString);
            await dst.OpenAsync();
            await Sql(conn, $"CREATE SCHEMA {tag}; CREATE VIEW {tag}.same_view AS SELECT 1 AS val;");
            await Sql(dst, $"CREATE SCHEMA {tag};");
            var source = Item(cs.Database!);
            var target = Item(targetDatabase);
            var options = new ConvertOptions { UseTransaction = true, SourceSchema = tag, TargetSchema = tag,
                ObjectSelection = new(DatabaseObjectType.View, null) };
            var preview = await Service.PreviewAsync(source, target, options);
            Check(preview.IsSuccess, "PG 视图预览失败：" + preview.Message);
            await Sql(conn, $"CREATE OR REPLACE VIEW {tag}.same_view AS SELECT 2 AS val;");
            var stale = await Service.ConvertAsync(source, target, ConvertMode.Schema, options,
                targetSchemaInfo: SchemaInfoHelper.Clone(preview.TranslatedSchemaInfo!));
            Check(stale.RequiresNewPreview && await Sql(dst, $"SELECT to_regclass('{tag}.same_view')::text") is DBNull,
                "基于对象名的校验不能放过同名视图定义变化：" + stale.Message);
            var refreshed = await Service.PreviewAsync(source, target, options);
            var run = await Service.ConvertAsync(source, target, ConvertMode.Schema, options, targetSchemaInfo: refreshed.TranslatedSchemaInfo);
            Check(run.ResultType == ConvertResultType.Information &&
                Equals(2, await Sql(dst, $"SELECT val FROM {tag}.same_view")),
                "重新生成后应使用新视图定义：" + run.Message);
        }
        finally
        {
            await Sql(conn, $"DROP DATABASE {targetDatabase} WITH (FORCE);");
            await Sql(conn, $"DROP SCHEMA IF EXISTS {tag} CASCADE;");
        }
    }

    private static async Task<object?> ExecuteSqlite(ConnectionItem item, string text)
    {
        await using var connection = new SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = item.Database, Pooling = false }.ToString());
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = text;
        return await command.ExecuteScalarAsync();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
