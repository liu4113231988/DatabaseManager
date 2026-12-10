using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using Npgsql;

internal static class PostgresTargetGuardChecks
{
    public static async Task RunAsync()
    {
        if (Environment.GetEnvironmentVariable("DBM_OBJECT_SCOPE_POSTGRES") is not { Length: > 0 } cs)
            return;

        var config = new NpgsqlConnectionStringBuilder(cs);
        await using var src = new NpgsqlConnection(cs);
        await src.OpenAsync();
        var scope = "target_guard_" + Guid.NewGuid().ToString("N")[..10];
        var database = scope + "_db";
        var insertRole = scope + "_writer";
        var service = new DefaultConvertService();
        ConnectionItem Item(string databaseName, string? role = null) => new()
        {
            DatabaseType = "Postgres", Server = config.Host!, Port = config.Port.ToString(),
            Database = databaseName, UserId = role ?? config.Username, Password = role == null ? config.Password : null,
        };
        await Sql(src, $"CREATE DATABASE {database}");
        try
        {
            await Sql(src, $"""
                CREATE SCHEMA {scope};
                CREATE TABLE {scope}.readings(id int PRIMARY KEY, observed timestamp(3) NOT NULL);
                INSERT INTO {scope}.readings VALUES (1, '2025-03-02 01:02:03.456');
                CREATE ROLE {insertRole} LOGIN;
                """);
            var targetCs = new NpgsqlConnectionStringBuilder(cs) { Database = database }.ConnectionString;
            await using var dst = new NpgsqlConnection(targetCs);
            await dst.OpenAsync();
            await Sql(dst, $"""
                CREATE SCHEMA {scope};
                CREATE TABLE {scope}.readings(id int PRIMARY KEY, observed timestamp(3) NOT NULL);
                GRANT USAGE ON SCHEMA {scope} TO {insertRole};
                GRANT INSERT ON {scope}.readings TO {insertRole};
                """);
            var source = Item(config.Database!);
            var target = Item(database);
            var keys = (await service.LoadSourceObjectsAsync(source, schema: scope)).ToHashSet();
            ConvertOptions Options(bool useTransaction = true, bool bulkCopy = true) => new()
            {
                UseTransaction = useTransaction, BulkCopy = bulkCopy, VerifyMode = ConvertVerifyMode.None,
                SourceSchema = scope, TargetSchema = scope, ObjectSelection = new(DatabaseObjectType.Table, keys)
            };

            // A conflicting writer lock must fail before any COPY or INSERT is sent.
            await using (var tx = await dst.BeginTransactionAsync())
            {
                await Sql(dst, $"LOCK TABLE {scope}.readings IN ACCESS EXCLUSIVE MODE NOWAIT", tx);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                var blocked = await service.ConvertAsync(source, target, ConvertMode.Data, Options(), cancellationToken: timeout.Token);
                Check(blocked.ResultType == ConvertResultType.Error && blocked.Message.Contains("无法保护 PostgreSQL 目标表结构") &&
                    blocked.Message.Contains("未向目标库发送写入命令"), "目标被占用时应在写入前退出：" + blocked.Message);
                await tx.RollbackAsync();
            }
            Check(Equals(0L, await Sql(dst, $"SELECT count(*) FROM {scope}.readings")), "预检失败后目标须为空。");

            // At source-row count, the target precision was already checked but no write
            // has started. Without the lock, this ALTER silently rounds the imported time.
            bool sawRead = false;
            bool ddlBlocked = false;
            var migrated = await service.ConvertAsync(source, Item(database, insertRole), ConvertMode.Data, Options(),
                onFeedback: line =>
                {
                    if (sawRead || !line.Contains("record count is", StringComparison.Ordinal)) return;
                    sawRead = true;
                    Sql(dst, $"INSERT INTO {scope}.readings VALUES (2, '2025-01-01')").GetAwaiter().GetResult();
                    try
                    {
                        using var tx = dst.BeginTransaction();
                        Sql(dst, $"SET LOCAL lock_timeout = '250ms'; ALTER TABLE {scope}.readings ALTER COLUMN observed TYPE timestamp(0)", tx)
                            .GetAwaiter().GetResult();
                    }
                    catch (PostgresException ex) when (ex.SqlState == "55P03") { ddlBlocked = true; }
                });
            Check(sawRead && ddlBlocked && migrated.ResultType == ConvertResultType.Information &&
                Equals(2L, await Sql(dst, $"SELECT count(*) FROM {scope}.readings")) &&
                Equals(true, await Sql(dst, $"SELECT observed = timestamp '2025-03-02 01:02:03.456' FROM {scope}.readings WHERE id=1")),
                "目标需保留毫秒，允许正常写入，且表级 INSERT 账号应可迁移：" + migrated.Message);

            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var stopped = await service.ConvertAsync(source, target, ConvertMode.Data, Options(),
                onFeedback: line =>
                {
                    if (line.Contains("record count is", StringComparison.Ordinal)) cancel.Cancel();
                }, cancellationToken: cancel.Token);
            Check(stopped.IsCanceled, "取消必须回滚并释放目标锁。");
            await using (var tx = await dst.BeginTransactionAsync())
            {
                await Sql(dst, $"LOCK TABLE {scope}.readings IN ACCESS EXCLUSIVE MODE NOWAIT", tx);
                await tx.RollbackAsync();
            }
            Check(Equals(2L, await Sql(dst, $"SELECT count(*) FROM {scope}.readings")), "取消后行数不应增加。");

            await Sql(dst, $"DELETE FROM {scope}.readings WHERE id=1");
            var noTransaction = await service.ConvertAsync(source, target, ConvertMode.Data, Options(useTransaction: false, bulkCopy: false));
            Check(noTransaction.ResultType == ConvertResultType.Information &&
                Equals(2L, await Sql(dst, $"SELECT count(*) FROM {scope}.readings")),
                "不使用事务的普通 INSERT 流程应保持可用：" + noTransaction.Message);

            Console.WriteLine("PostgreSQL target guard checks passed: pre-write contention, precision, concurrent INSERT, cancellation, and non-transaction mode.");
        }
        finally
        {
            await Sql(src, $"DROP DATABASE {database} WITH (FORCE)");
            await Sql(src, $"DROP SCHEMA IF EXISTS {scope} CASCADE; DROP ROLE IF EXISTS {insertRole}");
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
