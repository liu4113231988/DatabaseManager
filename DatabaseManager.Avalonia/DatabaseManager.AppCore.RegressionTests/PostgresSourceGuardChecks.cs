using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using Npgsql;

internal static class PostgresSourceGuardChecks
{
    public static async Task RunAsync()
    {
        if (Environment.GetEnvironmentVariable("DBM_OBJECT_SCOPE_POSTGRES") is not { Length: > 0 } cs)
            return;

        var config = new NpgsqlConnectionStringBuilder(cs);
        await using var src = new NpgsqlConnection(cs);
        await src.OpenAsync();
        await using var concurrent = new NpgsqlConnection(cs);
        await concurrent.OpenAsync();
        var scope = "source_guard_" + Guid.NewGuid().ToString("N")[..10];
        var targetDb = scope + "_db";
        var readRole = scope + "_ro";
        var service = new DefaultConvertService();
        ConnectionItem Item(string database) => new()
        {
            DatabaseType = "Postgres", Server = config.Host!, Port = config.Port.ToString(),
            Database = database, UserId = config.Username, Password = config.Password,
        };
        await Sql(src, $"CREATE DATABASE {targetDb};");
        try
        {
            await using var dst = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(cs) { Database = targetDb }.ConnectionString);
            await dst.OpenAsync();
            await Sql(src, $"""
                CREATE SCHEMA {scope};
                CREATE TABLE {scope}.copy_table(id int PRIMARY KEY);
                CREATE TABLE {scope}.cancel_table(id int PRIMARY KEY);
                INSERT INTO {scope}.copy_table SELECT generate_series(1,501);
                INSERT INTO {scope}.cancel_table VALUES (1);
                """);
            await Sql(dst, $"CREATE SCHEMA {scope};");
            var sourceItem = Item(config.Database!);
            var targetItem = Item(targetDb);
            var keys = (await service.LoadSourceObjectsAsync(sourceItem, schema: scope)).ToArray();
            ConvertOptions Options(string name) => new()
            {
                UseTransaction = true, BulkCopy = true, VerifyMode = ConvertVerifyMode.None,
                SourceSchema = scope, TargetSchema = scope,
                ObjectSelection = new(DatabaseObjectType.Table, keys.Where(k => k.Name == name).ToHashSet())
            };

            await using (var exclusive = await concurrent.BeginTransactionAsync())
            {
                await Sql(concurrent, $"LOCK TABLE {scope}.copy_table IN ACCESS EXCLUSIVE MODE NOWAIT", exclusive);
                using var token = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                var blocked = await service.ConvertAsync(sourceItem, targetItem, ConvertMode.SchemaAndData,
                    Options("copy_table"), cancellationToken: token.Token);
                Check(blocked.ResultType == ConvertResultType.Error && blocked.Message.Contains("无法保护 PostgreSQL 源表结构") &&
                    blocked.Message.Contains("未向目标库发送写入命令") &&
                    await Sql(dst, $"SELECT to_regclass('{scope}.copy_table')::text") is DBNull,
                    "取不到结构读锁时须在目标无写入的情况下退出：" + blocked.Message);
                await exclusive.RollbackAsync();
            }

            bool changedBeforeGuard = false;
            var drift = await service.ConvertAsync(sourceItem, targetItem, ConvertMode.SchemaAndData, Options("copy_table"),
                onFeedback: line =>
                {
                    if (changedBeforeGuard || !line.StartsWith("已读取源库对象", StringComparison.Ordinal)) return;
                    Sql(concurrent, $"ALTER TABLE {scope}.copy_table ADD COLUMN extra int DEFAULT 7").GetAwaiter().GetResult();
                    changedBeforeGuard = true;
                });
            Check(changedBeforeGuard && drift.ResultType == ConvertResultType.Error &&
                drift.Message.Contains("源表列定义已变化") && await Sql(dst, $"SELECT to_regclass('{scope}.copy_table')::text") is DBNull,
                "初次读元数据后、获锁前新增的列也必须被检测：" + drift.Message);

            bool blockedDdl = false;
            bool inserted = false;
            bool queuedDdl = false;
            Task<object?>? pendingDdl = null;
            await using (var waiter = new NpgsqlConnection(cs))
            {
                await waiter.OpenAsync();
                var waitingPid = (int)(await Sql(waiter, "SELECT pg_backend_pid()"))!;
                var migrated = await service.ConvertAsync(sourceItem, targetItem, ConvertMode.SchemaAndData, Options("copy_table"),
                    onFeedback: line =>
                    {
                        if (inserted || !line.Contains("Begin to sync schema", StringComparison.Ordinal)) return;
                        try
                        {
                            using var tx = concurrent.BeginTransaction();
                            Sql(concurrent, $"LOCK TABLE {scope}.copy_table IN ACCESS EXCLUSIVE MODE NOWAIT", tx).GetAwaiter().GetResult();
                        }
                        catch (PostgresException ex) when (ex.SqlState == "55P03") { blockedDdl = true; }
                        Sql(concurrent, $"INSERT INTO {scope}.copy_table VALUES (502,7)").GetAwaiter().GetResult();
                        inserted = true;
                        pendingDdl = Sql(waiter, $"ALTER TABLE {scope}.copy_table ADD COLUMN after_copy int");
                        // Wait in the fixture until the concurrent DDL is genuinely queued.
                        for (int n = 0; n < 80; n++)
                        {
                            if (Equals(true, Sql(concurrent, $"SELECT EXISTS(SELECT 1 FROM pg_locks WHERE pid={waitingPid} AND locktype='relation' AND NOT granted)").GetAwaiter().GetResult()))
                            {
                                queuedDdl = true;
                                break;
                            }
                            Thread.Sleep(10);
                        }
                    });
                if (pendingDdl is not null) await pendingDdl.WaitAsync(TimeSpan.FromSeconds(8));
                Check(blockedDdl && queuedDdl && inserted && pendingDdl is not null && migrated.ResultType == ConvertResultType.Information &&
                    Equals(501L, await Sql(dst, $"SELECT count(*) FROM {scope}.copy_table WHERE extra=7")) &&
                    Equals(502L, await Sql(src, $"SELECT count(*) FROM {scope}.copy_table")),
                    "锁应阻止并发 DDL、允许普通写入，且快照读取不应被排队 DDL 阻塞：" + migrated.Message);
            }

            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var stopped = await service.ConvertAsync(sourceItem, targetItem, ConvertMode.SchemaAndData, Options("cancel_table"),
                onFeedback: line =>
                {
                    if (line.Contains("Begin to sync schema", StringComparison.Ordinal)) cancel.Cancel();
                }, cancellationToken: cancel.Token);
            Check(stopped.IsCanceled && await Sql(dst, $"SELECT to_regclass('{scope}.cancel_table')::text") is DBNull,
                "取消时不能留下未提交的目标表。");
            await Sql(concurrent, $"ALTER TABLE {scope}.cancel_table ADD COLUMN lock_released int");

            // The lock must not require ownership, DDL permission, or a superuser.
            await Sql(src, $"CREATE ROLE {readRole} LOGIN; GRANT USAGE ON SCHEMA {scope} TO {readRole}; GRANT SELECT ON {scope}.cancel_table TO {readRole}");
            await Sql(dst, $"CREATE TABLE {scope}.cancel_table(id int PRIMARY KEY, lock_released int)");
            var readOnlySource = Item(config.Database!);
            readOnlySource.UserId = readRole;
            readOnlySource.Password = null;
            var leastPrivilege = await service.ConvertAsync(readOnlySource, targetItem, ConvertMode.Data, Options("cancel_table"));
            Check(leastPrivilege.ResultType == ConvertResultType.Information &&
                Equals(1L, await Sql(dst, $"SELECT count(*) FROM {scope}.cancel_table")),
                "只有源表 SELECT 权限的账号也应能够正常复制：" + leastPrivilege.Message);

            Console.WriteLine("PostgreSQL source guard checks passed: pre-write contention, changed columns, DML, queued DDL, and cancellation release.");
        }
        finally
        {
            await Sql(src, $"DROP DATABASE {targetDb} WITH (FORCE);");
            await Sql(src, $"DROP SCHEMA IF EXISTS {scope} CASCADE; DROP ROLE IF EXISTS {readRole};");
        }
    }

    private static async Task<object?> Sql(NpgsqlConnection connection, string sql, NpgsqlTransaction? transaction = null)
    {
        await using var cmd = new NpgsqlCommand(sql, connection, transaction) { CommandTimeout = 8 };
        return await cmd.ExecuteScalarAsync();
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
