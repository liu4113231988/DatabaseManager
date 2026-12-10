using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using System;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DatabaseConverter.Core;

public partial class DbConverter
{
    private sealed class SourceProjectionChangedException(string message) : NotSupportedException(message);

    private sealed class PostgresSourceGuard(DbConnection connection, DbTransaction transaction) : IDisposable
    {
        public DbTransaction Transaction { get; } = transaction;

        public void Dispose()
        {
            try { Transaction.Dispose(); }
            finally { connection.Dispose(); }
        }
    }

    private static async Task<PostgresSourceGuard> LockPostgresSourceForTransferAsync(
        DbInterpreter interpreter, SchemaInfo source, CancellationToken cancellationToken)
    {
        static string Quote(string id) => "\"" + id.Replace("\"", "\"\"") + "\"";
        var tables = source.Tables.Select(t => (t.Schema, t.Name)).Distinct()
            .OrderBy(x => x.Schema, StringComparer.Ordinal).ThenBy(x => x.Name, StringComparer.Ordinal).ToArray();
        if (tables.Any(t => string.IsNullOrEmpty(t.Schema) || string.IsNullOrEmpty(t.Name)))
            throw new NotSupportedException("无法确认 PostgreSQL 源表的完整名称；本次未写入目标库。");

        var connection = interpreter.CreateConnection();
        DbTransaction transaction = null;
        try
        {
            await connection.OpenAsync(cancellationToken);
            transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandTimeout = 15;
            command.CommandText = "SET TRANSACTION READ ONLY";
            await command.ExecuteNonQueryAsync(cancellationToken);
            // Acquire the locks before the first catalog SELECT establishes the
            // repeatable-read snapshot. Keep normal INSERT/UPDATE/DELETE possible.
            foreach (var chunk in tables.Chunk(64))
            {
                string tableName = string.Join(", ", chunk.Select(t => $"{Quote(t.Schema)}.{Quote(t.Name)}"));
                command.CommandText = $"LOCK TABLE {tableName} IN ACCESS SHARE MODE NOWAIT";
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            command.CommandText = "SELECT pg_catalog.current_database()";
            var actualDatabase = (string)await command.ExecuteScalarAsync(cancellationToken);
            if (!string.Equals(interpreter.ConnectionInfo.Database?.Trim(), actualDatabase, StringComparison.Ordinal))
                throw new NotSupportedException($"PostgreSQL 源会话打开了数据库 {actualDatabase}，与选择的源库不一致；本次未写入目标库。");

            // Recheck the exact projection in the now-protected source session:
            // a committed ALTER in the metadata-to-lock gap must not omit a column.
            var selected = tables.ToHashSet();
            var filter = new SchemaInfoFilter
            {
                TableNames = tables.All(t => IsSafeCatalogFilter(t.Name))
                    ? tables.Select(t => t.Name).Distinct(StringComparer.Ordinal).ToArray() : null,
                Schema = tables.Select(t => t.Schema).Distinct(StringComparer.Ordinal).Count() == 1
                    && IsSafeCatalogFilter(tables[0].Schema) ? tables[0].Schema : null,
            };
            bool throwOnError = interpreter.Option.ThrowExceptionWhenErrorOccurs;
            interpreter.Option.ThrowExceptionWhenErrorOccurs = true;
            try
            {
                var actual = (await interpreter.GetTableColumnsAsync(connection, filter))
                    .Where(c => selected.Contains((c.Schema, c.TableName))).ToList();
                cancellationToken.ThrowIfCancellationRequested();
                var expected = source.TableColumns.Where(c => selected.Contains((c.Schema, c.TableName))).ToList();
                var foundTables = actual.Select(c => (c.Schema, Name: c.TableName)).ToHashSet();
                if (!selected.IsSubsetOf(foundTables) ||
                    SchemaInfoHelper.GetMigrationShapeStamp(new SchemaInfo { TableColumns = expected }) !=
                    SchemaInfoHelper.GetMigrationShapeStamp(new SchemaInfo { TableColumns = actual }))
                    throw new SourceProjectionChangedException("PostgreSQL 源表列定义已变化，无法按旧结构复制。请刷新源对象并重新预览；本次未写入目标库。");
            }
            finally
            {
                interpreter.Option.ThrowExceptionWhenErrorOccurs = throwOnError;
            }

            return new PostgresSourceGuard(connection, transaction);
        }
        catch (DbException ex) when (ex.SqlState is "55P03" or "42P01" or "42501" or "42809")
        {
            Release();
            if (ex.SqlState == "42P01")
                throw new SourceProjectionChangedException("PostgreSQL 源表已被移除或改名。请重新加载对象；本次未写入目标库。");
            var details = ex.SqlState == "55P03" ? "其他会话正在或即将修改表结构，请稍后重试。" :
                "请核对源表类型及源账号的 SELECT 权限。";
            // The server diagnostic includes the specific relation even if this was a batch.
            throw new NotSupportedException($"无法保护 PostgreSQL 源表结构：{details} 本次未写入目标库。{Environment.NewLine}{ex.Message}", ex);
        }
        catch
        {
            Release();
            throw;
        }

        void Release()
        {
            try { transaction?.Dispose(); }
            finally { connection.Dispose(); }
        }

        static bool IsSafeCatalogFilter(string identifier) =>
            identifier.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
    }
}
