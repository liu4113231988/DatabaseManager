using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseManager.Core.Model;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DatabaseManager.Core
{
    public class Analysiser
    {
        private DbInterpreter dbInterpreter;

        public Analysiser(DbInterpreter dbInterpreter)
        {
            this.dbInterpreter = dbInterpreter;
        }

        public async Task<IEnumerable<IndexFragmentation>> GetIndexFragmentations(CancellationToken cancellationToken = default)
        {
            DatabaseType databaseType = dbInterpreter.DatabaseType;

            using (var con = this.dbInterpreter.CreateConnection())
            {
                return databaseType switch
                {
                    DatabaseType.SqlServer => await this.GetSqlServerFragmentationsAsync(con, cancellationToken),
                    DatabaseType.Postgres or DatabaseType.KingbaseES => await this.GetPostgresStyleFragmentationsAsync(con, cancellationToken),
                    DatabaseType.Oracle or DatabaseType.DM => await this.GetOracleStyleFragmentationsAsync(con, cancellationToken),
                    DatabaseType.MySql => await this.GetMySqlFragmentationsAsync(con, cancellationToken),
                    DatabaseType.Sqlite => await this.GetSqliteFragmentationsAsync(con, cancellationToken),
                    // DuckDB 为列式存储，无传统 B-Tree 索引碎片统计概念，返回空集合避免误报。
                    DatabaseType.DuckDB => Enumerable.Empty<IndexFragmentation>(),
                    _ => throw new NotSupportedException($"{databaseType} 暂不支持索引碎片分析。")
                };
            }
        }

        private async Task<IEnumerable<IndexFragmentation>> GetSqlServerFragmentationsAsync(DbConnection con, CancellationToken cancellationToken)
        {
            const string sql = @"SELECT SCHEMA_NAME(t.schema_id) AS [Schema],OBJECT_NAME(i.OBJECT_ID) AS TableName,  i.name AS IndexName,ROUND(avg_fragmentation_in_percent,2) AS FragmentationPercent
FROM sys.dm_db_index_physical_stats(DB_ID(), NULL, NULL, NULL, NULL) indexstats
INNER JOIN sys.indexes i 
JOIN sys.tables t ON i.object_id=t.object_id
ON i.object_id = indexstats.object_id 
AND i.index_id = indexstats.index_id
WHERE avg_fragmentation_in_percent>0 AND i.index_id > 0 AND i.name IS NOT NULL AND i.is_disabled = 0";

            return await DbRowMapper.ReadObjectsAsync<IndexFragmentation>(con, sql, cancellationToken: cancellationToken);
        }

        // KingbaseES 为 PG 兼容模式，复用 pgstatindex 路径。
        private async Task<IEnumerable<IndexFragmentation>> GetPostgresStyleFragmentationsAsync(DbConnection con, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (con.State == System.Data.ConnectionState.Closed) await con.OpenAsync(cancellationToken);
            using var extension = con.CreateCommand();
            extension.CommandText = "SELECT n.nspname FROM pg_catalog.pg_extension e JOIN pg_catalog.pg_namespace n ON n.oid=e.extnamespace WHERE e.extname='pgstattuple'";
            var schema = (await extension.ExecuteScalarAsync(cancellationToken)) as string;
            if (string.IsNullOrEmpty(schema)) throw new InvalidOperationException("索引碎片分析需要数据库已安装 pgstattuple 扩展并授予相应权限。不会自动安装扩展。");
            var function = dbInterpreter.GetQuotedString(schema) + ".pgstatindex";
            var sql = $@"WITH valid_indexes AS (SELECT c.oid,n.nspname,t.relname AS table_name,c.relname AS index_name FROM pg_catalog.pg_index i JOIN pg_catalog.pg_class c ON c.oid=i.indexrelid
                         JOIN pg_catalog.pg_class t ON t.oid=i.indrelid
                         JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
                         JOIN pg_catalog.pg_am a ON a.oid=c.relam
                         WHERE a.amname='btree' AND c.relkind='i' AND i.indisvalid AND i.indisready
                           AND n.nspname NOT IN ('pg_catalog','information_schema')
                           AND n.nspname NOT LIKE 'pg_toast%' AND n.nspname NOT LIKE 'pg_temp_%' OFFSET 0)
                         SELECT x.nspname AS ""Schema"",x.table_name AS ""TableName"",x.index_name AS ""IndexName"",p.leaf_fragmentation AS ""FragmentationPercent""
                         FROM valid_indexes x CROSS JOIN LATERAL {function}(x.oid::regclass) p
                         WHERE p.leaf_fragmentation>0 AND p.leaf_fragmentation<>'NaN'::float8";
            // The function takes a regclass, so duplicate index names in different schemas are not conflated.
            return await DbRowMapper.ReadObjectsAsync<IndexFragmentation>(con, sql, cancellationToken: cancellationToken);
        }

        // DM 为 Oracle 兼容方言，复用 ANALYZE INDEX ... VALIDATE STRUCTURE + INDEX_STATS 路径。
        private async Task<IEnumerable<IndexFragmentation>> GetOracleStyleFragmentationsAsync(DbConnection con, CancellationToken cancellationToken)
        {
            var tableNames = (await dbInterpreter.GetTablesAsync(con)).Select(item => item.Name).ToArray();
            var indexes = await dbInterpreter.GetTableIndexesAsync(con, new SchemaInfoFilter { TableNames = tableNames }, false);
            var results = new List<IndexFragmentation>();
            // Oracle INDEX_STATS holds only the last validated index in this session.
            // Read it immediately, using the analyzed index identity rather than the service/database name.
            foreach (var index in indexes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string execSql = $"ANALYZE INDEX {dbInterpreter.GetQuotedDbObjectNameWithSchema(index)} VALIDATE STRUCTURE";
                await DbRowMapper.ExecuteNonQueryAsync(con, execSql, cancellationToken: cancellationToken);
                const string sql = @"SELECT NAME AS ""IndexName"",
                    CASE WHEN LF_ROWS_LEN>0 THEN ROUND(DEL_LF_ROWS_LEN*100.0/LF_ROWS_LEN,2) ELSE 0 END AS ""FragmentationPercent"" FROM INDEX_STATS";
                var stats = await DbRowMapper.ReadObjectsAsync<IndexFragmentation>(con, sql, cancellationToken: cancellationToken);
                var stat = stats.SingleOrDefault(x => string.Equals(x.IndexName, index.Name, StringComparison.Ordinal));
                if (stat is null || !double.TryParse(stat.FragmentationPercent, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double ratio))
                    throw new InvalidOperationException($"无法读取索引 {index.Schema}.{index.Name} 的本次验证统计信息。");
                if (ratio > 0)
                {
                    stat.Schema = index.Schema;
                    stat.TableName = index.TableName;
                    results.Add(stat);
                }
            }
            return results;
        }

        // MySQL 不暴露逐索引碎片率，这里用表级 DATA_FREE 占用比作为碎片指标（逐索引行展示，重建时按表 OPTIMIZE）。
        private async Task<IEnumerable<IndexFragmentation>> GetMySqlFragmentationsAsync(DbConnection con, CancellationToken cancellationToken)
        {
            const string sql = @"SELECT DISTINCT
  t.TABLE_SCHEMA AS `Schema`,
  t.TABLE_NAME AS `TableName`,
  s.INDEX_NAME AS `IndexName`,
  ROUND(t.DATA_FREE * 100.0 / NULLIF(t.DATA_LENGTH + t.INDEX_LENGTH, 0), 2) AS `FragmentationPercent`
FROM information_schema.TABLES t
JOIN information_schema.STATISTICS s
  ON s.TABLE_SCHEMA = t.TABLE_SCHEMA AND s.TABLE_NAME = t.TABLE_NAME
WHERE t.TABLE_SCHEMA = DATABASE()
  AND t.DATA_FREE > 0
  AND (t.DATA_LENGTH + t.INDEX_LENGTH) > 0";

            return await DbRowMapper.ReadObjectsAsync<IndexFragmentation>(con, sql, cancellationToken: cancellationToken);
        }

        // SQLite 无索引碎片统计，用文件空闲页占比（freelist_count / page_count）作为 VACUUM 回收指标。
        private async Task<IEnumerable<IndexFragmentation>> GetSqliteFragmentationsAsync(DbConnection con, CancellationToken cancellationToken)
        {
            long pageCount = Convert.ToInt64(await this.dbInterpreter.GetScalarAsync(con, "PRAGMA page_count"));
            if (pageCount <= 0)
            {
                return Enumerable.Empty<IndexFragmentation>();
            }

            long freelist = Convert.ToInt64(await this.dbInterpreter.GetScalarAsync(con, "PRAGMA freelist_count"));
            double ratio = freelist * 100.0 / pageCount;
            if (ratio <= 0)
            {
                return Enumerable.Empty<IndexFragmentation>();
            }

            string dbFile = this.dbInterpreter.ConnectionInfo.Database;
            string tableName = string.IsNullOrEmpty(dbFile) ? "(database)" : Path.GetFileName(dbFile);

            return new List<IndexFragmentation>
            {
                new IndexFragmentation
                {
                    Schema = "main",
                    TableName = tableName,
                    IndexName = "(文件空闲空间)",
                    FragmentationPercent = Math.Round(ratio, 2).ToString()
                }
            };
        }

        public async Task<OperateResult> RebuildIndex(IndexFragmentation indexFragmentation, CancellationToken cancellationToken = default)
        {
            OperateResult result = new OperateResult();

            TableIndex index = new TableIndex() { Schema = indexFragmentation.Schema, TableName = indexFragmentation.TableName, Name = indexFragmentation.IndexName };

            try
            {
                DatabaseType databaseType = dbInterpreter.DatabaseType;

                string sql = this.GetRebuildIndexSql(databaseType, index);

                if (string.IsNullOrEmpty(sql))
                {
                    result.IsOK = false;
                    result.Message = $"{databaseType} 无需重建索引。";
                    return result;
                }

                sql = sql.Trim(' ', ';');

                using (var con = this.dbInterpreter.CreateConnection())
                {
                    await con.OpenAsync(cancellationToken);

                    // SQLite 的 VACUUM 不能在事务内执行，MySQL 的 OPTIMIZE TABLE 会隐式提交，均不走显式事务。
                    bool useTransaction = databaseType is DatabaseType.SqlServer or DatabaseType.Postgres or DatabaseType.KingbaseES;

                    using DbTransaction trans = useTransaction ? await con.BeginTransactionAsync(cancellationToken) : null;

                    try
                    {
                        if (databaseType == DatabaseType.MySql)
                        {
                            using var command = con.CreateCommand();
                            command.CommandText = sql;
                            using var reader = await command.ExecuteReaderAsync(cancellationToken);
                            bool success = false;
                            var errors = new List<string>();
                            while (await reader.ReadAsync(cancellationToken))
                            {
                                var kind = reader["Msg_type"].ToString();
                                var msg = reader["Msg_text"].ToString();
                                if (kind == "error") errors.Add(msg);
                                if (kind == "status" && (msg == "OK" || msg == "Table is already up to date")) success = true;
                            }
                            if (!success || errors.Count > 0) throw new InvalidOperationException("OPTIMIZE TABLE 未返回成功状态：" + string.Join("；", errors));
                        }
                        else await DbRowMapper.ExecuteNonQueryAsync(con, sql, transaction: trans, cancellationToken: cancellationToken);

                        if (trans != null)
                        {
                            await trans.CommitAsync();
                        }

                        result.IsOK = true;
                    }
                    catch
                    {
                        if (trans != null)
                        {
                            await trans.RollbackAsync();
                        }

                        throw;
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                result.Message = ex.Message;
            }

            return result;
        }

        private string GetRebuildIndexSql(DatabaseType databaseType, TableIndex index)
        {
            var scriptGenerator = DbScriptGeneratorHelper.GetDbScriptGenerator(this.dbInterpreter);

            Script script = databaseType switch
            {
                DatabaseType.SqlServer => (scriptGenerator as SqlServerScriptGenerator).RebuildIndex(index),
                DatabaseType.Postgres or DatabaseType.KingbaseES => (scriptGenerator as PostgresScriptGenerator).RebuildIndex(index),
                DatabaseType.Oracle or DatabaseType.DM => (scriptGenerator as OracleScriptGenerator).RebuildIndex(index),
                DatabaseType.MySql => new Script($"OPTIMIZE TABLE {this.dbInterpreter.GetQuotedDbObjectNameWithSchema(index.Schema, index.TableName)}"),
                DatabaseType.Sqlite => new Script("VACUUM"),
                _ => null
            };

            return script?.Content;
        }
    }
}
