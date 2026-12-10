using System;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DatabaseConverter.Core;

public partial class DbConverter
{
    private static async Task<DbTransaction> BeginPostgresTargetPreflightAsync(
        DbConnection connection, CancellationToken cancellationToken)
    {
        await connection.OpenAsync(cancellationToken);
        // Catalog checks after locking must see changes committed after name discovery,
        // even on a server whose default_transaction_isolation is repeatable read.
        return await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
    }

    private static async Task ProtectPostgresTargetTablesAsync(DbConnection connection, DbTransaction transaction,
        ((string Schema, string Name) Key, string Kind, long Oid)[] tables, CancellationToken cancellationToken)
    {
        if (tables.Length == 0)
            return;

        static string Quote(string id) => "\"" + id.Replace("\"", "\"\"") + "\"";
        var keys = tables.Select(t => t.Key)
            .OrderBy(x => x.Schema, StringComparer.Ordinal).ThenBy(x => x.Name, StringComparer.Ordinal).ToArray();

        try
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandTimeout = 15;
            // This is the same table lock mode used by INSERT. Acquire it before
            // checking the column contract, without blocking normal reads or writes.
            foreach (var chunk in keys.Chunk(64))
            {
                var qualified = string.Join(", ", chunk.Select(t => $"{Quote(t.Schema)}.{Quote(t.Name)}"));
                command.CommandText = $"LOCK TABLE {qualified} IN ROW EXCLUSIVE MODE NOWAIT";
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            var actual = (await ReadPostgresTargetRelationsAsync(connection, keys, cancellationToken))
                .ToDictionary(t => t.Key);
            foreach (var table in tables)
            {
                if (!actual.TryGetValue(table.Key, out var found) || found.Oid != table.Oid || found.Kind != table.Kind)
                    throw new NotSupportedException(
                        $"PostgreSQL 目标表 {Quote(table.Key.Schema)}.{Quote(table.Key.Name)} 已变化；请刷新目标结构。本次未写入目标库。");
            }
        }
        catch (DbException ex) when (ex.SqlState is "55P03" or "42P01" or "42501" or "42809" or "3F000")
        {
            string details = ex.SqlState switch
            {
                "55P03" => "其他会话持有或正在等待冲突的表锁；请在目标结构稳定后重试。",
                "42501" => "请确认目标账号具有目标表的表级 INSERT 权限。",
                _ => "目标表或架构已变化；请刷新目标结构后重试。"
            };
            throw new NotSupportedException($"无法保护 PostgreSQL 目标表结构：{details} 本次未写入目标库。{Environment.NewLine}{ex.Message}", ex);
        }
    }
}
