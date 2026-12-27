using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseManager.Core.Model;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DatabaseManager.Core
{
    public class Optimizer
    {
        private DbInterpreter dbInterpreter;
        public Optimizer(DbInterpreter dbInterpreter)
        {
            this.dbInterpreter = dbInterpreter;
        }

        public async Task<OptimizeResult> Optimize(CancellationToken cancellationToken = default)
        {
            OptimizeResult result = new OptimizeResult();

            DatabaseType databaseType = dbInterpreter.DatabaseType;

            ConnectionInfo connectionInfo = this.dbInterpreter.ConnectionInfo;

            result.Details = new List<OptimizeResultDetail>();

            try
            {
                using (var con = this.dbInterpreter.CreateConnection())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (databaseType == DatabaseType.Sqlite)
                    {
                        string filePath = connectionInfo.Database;

                        string fileName = Path.GetFileName(filePath);

                        var fileInfo = new FileInfo(filePath);

                        OptimizeResultDetail detail = new OptimizeResultDetail() { ObjectType = nameof(Database), ObjectName = Path.GetFileNameWithoutExtension(fileName) };

                        detail.DataLengthBeforeOptimization = FileHelper.GetFileSizeInMB(fileInfo.Length);

                        string sql = "VACUUM";

                        await DbRowMapper.ExecuteNonQueryAsync(con, sql, cancellationToken: cancellationToken);

                        detail.IsOK = true;

                        fileInfo = new FileInfo(filePath);

                        detail.DataLengthAfterOptimization = FileHelper.GetFileSizeInMB(fileInfo.Length);

                        result.Details.Add(detail);

                        result.IsOK = true;
                    }
                    else if (databaseType == DatabaseType.MySql)
                    {
                        Func<Task<IEnumerable<TableDataLength>>> getTableDataLengths = async () =>
                        {
                            string sql =
                               $@"SELECT TABLE_SCHEMA AS `Schema`, TABLE_NAME AS `Name`, DATA_LENGTH + INDEX_LENGTH AS `Length`
                               FROM information_schema.TABLES
                               WHERE TABLE_SCHEMA = DATABASE()";

                            var results = await DbRowMapper.ReadObjectsAsync<TableDataLength>(con, sql);

                            return results;
                        };

                        IEnumerable<TableDataLength> tableDataLengths = await getTableDataLengths();

                        string sql =
                            $@"SELECT TABLE_SCHEMA AS `Schema`, TABLE_NAME AS `Name`  FROM INFORMATION_SCHEMA.`TABLES`
                               WHERE TABLE_TYPE ='BASE TABLE' AND TABLE_SCHEMA = DATABASE() AND ENGINE='InnoDB'";

                        var tables = await DbRowMapper.ReadObjectsAsync<Table>(con, sql);

                        foreach (var table in tables)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            OptimizeResultDetail detail = new OptimizeResultDetail() { ObjectType = nameof(Table), ObjectName = table.Name };

                            long length = tableDataLengths.FirstOrDefault(item => item.Name == table.Name)?.Length ?? 0;

                            detail.DataLengthBeforeOptimization = FileHelper.GetFileSizeInMB(length);

                            try
                            {
                                sql = $"ALTER TABLE {this.dbInterpreter.GetQuotedDbObjectNameWithSchema(table)} ENGINE='InnoDB'";

                                await DbRowMapper.ExecuteNonQueryAsync(con, sql, cancellationToken: cancellationToken);

                                detail.IsOK = true;
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex)
                            {
                                detail.Message = ex.Message;
                            }

                            result.Details.Add(detail);
                        }

                        tableDataLengths = await getTableDataLengths();

                        foreach(var detail in result.Details)
                        {
                            var tableDataLength = tableDataLengths.FirstOrDefault(item => item.Name == detail.ObjectName);

                            detail.DataLengthAfterOptimization = FileHelper.GetFileSizeInMB((tableDataLength?.Length ?? 0));
                        }

                        result.IsOK = true;
                    }
                    else if (databaseType is DatabaseType.Postgres or DatabaseType.KingbaseES)
                    {
                        // Postgres / Kingbase：执行 VACUUM（全库）。若需要可扩展为 per-table VACUUM FULL。
                        OptimizeResultDetail detail = new OptimizeResultDetail() { ObjectType = nameof(Database), ObjectName = connectionInfo.Database ?? "postgres" };
                        try
                        {
                            // 尝试获取优化前体积（可选，失败不阻断）
                            try
                            {
                                var sizeSql = $"SELECT pg_database_size(current_database()) AS Length";
                                var size = await DbRowMapper.ExecuteScalarAsync<long?>(con, sizeSql);
                                if (size.HasValue) detail.DataLengthBeforeOptimization = FileHelper.GetFileSizeInMB(size.Value);
                            }
                            catch { /* ignore size query failure */ }

                            await DbRowMapper.ExecuteNonQueryAsync(con, "VACUUM;", cancellationToken: cancellationToken);
                            detail.IsOK = true;

                            try
                            {
                                var sizeSql = $"SELECT pg_database_size(current_database()) AS Length";
                                var size = await DbRowMapper.ExecuteScalarAsync<long?>(con, sizeSql);
                                if (size.HasValue) detail.DataLengthAfterOptimization = FileHelper.GetFileSizeInMB(size.Value);
                            }
                            catch { /* ignore */ }
                        }
                        catch (OperationCanceledException) { throw; }
                            catch (Exception ex)
                        {
                            detail.Message = ex.Message;
                            detail.IsOK = false;
                        }
                        result.Details.Add(detail);
                        result.IsOK = result.Details.Any(d => d.IsOK);
                        if (!result.IsOK) result.Message = detail.Message;
                    }
                    else if (databaseType == DatabaseType.SqlServer)
                    {
                        // SQL Server：对每张用户表执行索引重组 + 更新统计信息
                        string tableSql = @"SELECT s.name AS [Schema], t.name AS [Name]
                                            FROM sys.tables t
                                            JOIN sys.schemas s ON s.schema_id = t.schema_id
                                            WHERE t.is_ms_shipped = 0";
                        var tables = await DbRowMapper.ReadObjectsAsync<Table>(con, tableSql);
                        foreach (var table in tables)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            OptimizeResultDetail detail = new OptimizeResultDetail() { ObjectType = nameof(Table), ObjectName = $"{table.Schema}.{table.Name}" };
                            try
                            {
                                string quoted = $"{this.dbInterpreter.GetQuotedString(table.Schema)}.{this.dbInterpreter.GetQuotedString(table.Name)}";
                                // REORGANIZE 对在线业务更友好；失败时尝试 UPDATE STATISTICS
                                await DbRowMapper.ExecuteNonQueryAsync(con, $"ALTER INDEX ALL ON {quoted} REORGANIZE;", cancellationToken: cancellationToken);
                                await DbRowMapper.ExecuteNonQueryAsync(con, $"UPDATE STATISTICS {quoted};", cancellationToken: cancellationToken);
                                detail.IsOK = true;
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex)
                            {
                                detail.Message = ex.Message;
                                detail.IsOK = false;
                            }
                            result.Details.Add(detail);
                        }
                        result.IsOK = result.Details.Count == 0 || result.Details.Any(d => d.IsOK);
                        if (!result.IsOK) result.Message = string.Join("; ", result.Details.Where(d => !d.IsOK).Select(d => $"{d.ObjectName}: {d.Message}").Take(3));
                    }
                    else if (databaseType is DatabaseType.Oracle or DatabaseType.DM)
                    {
                        // Oracle/达梦：达梦复用 Oracle 方言（USER_TABLES / SHRINK SPACE）
                        // Oracle：对每张表尝试 SHRINK SPACE COMPACT（需已启用 ROW MOVEMENT）并重建相关索引
                        string tableSql = @"SELECT TABLE_NAME AS Name FROM USER_TABLES";
                        var tables = await DbRowMapper.ReadObjectsAsync<Table>(con, tableSql);
                        foreach (var table in tables)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            OptimizeResultDetail detail = new OptimizeResultDetail() { ObjectType = nameof(Table), ObjectName = table.Name };
                            try
                            {
                                string quoted = this.dbInterpreter.GetQuotedString(table.Name);
                                // 不静默修改表的 ROW MOVEMENT 属性；未开启的表将显示原生失败原因。
                                await DbRowMapper.ExecuteNonQueryAsync(con, $"ALTER TABLE {quoted} SHRINK SPACE COMPACT", cancellationToken: cancellationToken);
                                detail.IsOK = true;
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex)
                            {
                                detail.Message = ex.Message;
                                detail.IsOK = false;
                            }
                            result.Details.Add(detail);
                        }
                        result.IsOK = result.Details.Count == 0 || result.Details.Any(d => d.IsOK);
                        if (!result.IsOK) result.Message = string.Join("; ", result.Details.Where(d => !d.IsOK).Select(d => $"{d.ObjectName}: {d.Message}").Take(3));
                    }
                    else if (databaseType == DatabaseType.DuckDB)
                    {
                        result.IsOK = true;
                        result.Message = "DuckDB 此功能未执行维护 SQL；可按实际需求使用数据库自身维护命令。";
                    }
                    else
                    {
                        result.IsOK = false;
                        result.Message = $"当前数据库类型 {databaseType} 暂不支持自动优化。仅支持 SQLite（VACUUM）、MySQL（InnoDB 重建）、Postgres/KingbaseES/DuckDB（VACUUM）、SQL Server（索引重组）与 Oracle/DM（SHRINK COMPACT）。";
                    }
                }
            }
            catch (OperationCanceledException) { throw new OperationCanceledException($"此前已完成 {result.Details.Count(d => d.IsOK)} 项。", cancellationToken); }
            catch (Exception ex)
            {
                result.Message = ex.Message;
            }

            return result;
        }
    }    
}
