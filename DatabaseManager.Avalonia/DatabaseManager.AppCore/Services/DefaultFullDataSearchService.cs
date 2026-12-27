using System.Data;
using System.Diagnostics;
using System.Text;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;

namespace DatabaseManager.AppCore.Services;

/// <summary>
/// 全库数据搜索实现：
/// - 枚举表/视图（经 <see cref="DbInterpreter"/>，遵循 Schema 过滤）；
/// - 按方言拼接引用标识符与 LIKE 转义，文本类列拼 OR 条件，每表限制返回行数；
/// - 命中行再在客户端按列确认并生成预览与定位条件。
/// </summary>
public class DefaultFullDataSearchService : IFullDataSearchService
{
    /// <summary>文本类数据类型（小写包含匹配）。</summary>
    private static readonly string[] TextTypes =
    {
        "char", "text", "clob", "string", "uuid", "uniqueidentifier", "json", "xml",
        "enum", "citext", "long", "interval",
    };

    public Task<FullDataSearchResult> SearchAsync(
        ConnectionItem connection,
        string keyword,
        FullDataSearchOptions? options = null,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default)
        // 逐表扫描与逐行匹配耗时较长，整体放到线程池，避免占用 UI 线程。
        => Task.Run(() => SearchCoreAsync(connection, keyword, options, onProgress, cancellationToken), cancellationToken);

    private async Task<FullDataSearchResult> SearchCoreAsync(
        ConnectionItem connection,
        string keyword,
        FullDataSearchOptions? options,
        Action<string>? onProgress,
        CancellationToken cancellationToken)
    {
        options ??= new FullDataSearchOptions();
        var result = new FullDataSearchResult();

        if (string.IsNullOrWhiteSpace(keyword))
        {
            result.Error = "搜索关键字不能为空。";
            return result;
        }

        var dbType = ParseDatabaseType(connection.DatabaseType);
        if (dbType == DatabaseType.Unknown)
        {
            result.Error = $"不支持的数据库类型：{connection.DatabaseType}。";
            return result;
        }

        var sw = Stopwatch.StartNew();

        try
        {
            var interpreter = CreateInterpreter(connection, options.Database);

            await using var conn = interpreter.CreateConnection();
            await conn.OpenAsync(cancellationToken);

            // 1) 枚举目标对象（表 + 可选视图）。
            var filter = new SchemaInfoFilter
            {
                DatabaseObjectType = DatabaseObjectType.Table,
                Schema = options.Schema,
            };

            var objects = new List<(string Name, string? Schema, bool IsView)>();

            var tables = await interpreter.GetTablesAsync(conn, filter);
            foreach (var t in tables)
            {
                objects.Add((t.Name, t.Schema, false));
            }

            if (options.IncludeViews)
            {
                var views = await interpreter.GetViewsAsync(conn, filter);
                foreach (var v in views)
                {
                    objects.Add((v.Name, v.Schema, true));
                }
            }

            if (objects.Count > options.MaxTables)
            {
                objects = objects.Take(options.MaxTables).ToList();
            }

            onProgress?.Invoke($"共 {objects.Count} 个对象待扫描。");

            // 2) 逐表搜索。
            int index = 0;
            foreach (var (name, schema, isView) in objects)
            {
                cancellationToken.ThrowIfCancellationRequested();
                index++;

                var tableResult = new FullDataSearchTableResult { TableName = name, Schema = schema ?? string.Empty };
                result.Tables.Add(tableResult);
                result.ScannedTables++;

                onProgress?.Invoke($"({index}/{objects.Count}) 正在扫描 {tableResult.DisplayName} ...");

                try
                {
                    var columns = await GetSearchableColumnsAsync(
                        interpreter, conn, dbType, name, schema, options, cancellationToken);

                    if (columns.Count == 0)
                    {
                        continue;
                    }

                    var sql = BuildSearchSqlCore(dbType, QualifiedTable(dbType, tableResult), columns, keyword, options.MaxMatchesPerTable);
                    var rows = await ExecuteQueryAsync(conn, sql, options.CommandTimeoutSeconds, cancellationToken);

                    foreach (var row in rows)
                    {
                        // 客户端逐列确认命中，产出预览与定位条件。
                        var matched = new List<string>();
                        var preview = new StringBuilder();

                        foreach (var (colName, colValue) in row)
                        {
                            if (columns.Contains(colName) && colValue is not null
                                && colValue.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                            {
                                matched.Add(colName);

                                if (preview.Length > 0)
                                {
                                    preview.Append("; ");
                                }

                                if (preview.Length < 200)
                                {
                                    var text = colValue.Length > 60 ? colValue[..60] + "…" : colValue;
                                    preview.Append($"{colName}={text}");
                                }

                                tableResult.MatchedColumns.Add(colName);
                            }
                        }

                        if (matched.Count == 0)
                        {
                            continue;
                        }

                        var searchRow = new FullDataSearchRow { Preview = preview.ToString() };
                        foreach (var col in matched.Distinct())
                        {
                            var value = row.FirstOrDefault(kv => kv.Key == col).Value ?? string.Empty;
                            searchRow.Conditions.Add(new KeyValuePair<string, string>(col, value));
                        }

                        tableResult.Rows.Add(searchRow);
                        result.TotalMatches++;

                        if (tableResult.Rows.Count >= options.MaxMatchesPerTable)
                        {
                            break;
                        }
                    }

                    if (tableResult.Rows.Count > 0)
                    {
                        result.MatchedTables++;
                        onProgress?.Invoke($"已命中 {tableResult.DisplayName}（{tableResult.Rows.Count} 行）。");
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // 单表错误（权限/超时/类型不支持）不中断整体。
                    tableResult.Error = ex.Message;
                }
            }

            onProgress?.Invoke(
                $"扫描完成：{result.ScannedTables} 个对象，命中 {result.MatchedTables} 个对象 / {result.TotalMatches} 行。");
        }
        catch (OperationCanceledException)
        {
            result.Error = "搜索已取消。";
        }
        catch (Exception ex)
        {
            result.Error = $"搜索失败：{ex.Message}";
        }
        finally
        {
            sw.Stop();
            result.ElapsedMilliseconds = sw.ElapsedMilliseconds;
        }

        return result;
    }

    /// <summary>获取参与搜索的列（文本类列或全部列）。</summary>
    private async Task<List<string>> GetSearchableColumnsAsync(
        DbInterpreter interpreter,
        System.Data.Common.DbConnection conn,
        DatabaseType dbType,
        string tableName,
        string? schema,
        FullDataSearchOptions options,
        CancellationToken cancellationToken)
    {
        var filter = new SchemaInfoFilter
        {
            DatabaseObjectType = DatabaseObjectType.Table,
            Schema = schema,
            TableNames = new[] { tableName },
        };

        var columns = await interpreter.GetTableColumnsAsync(conn, filter);
        var names = new List<string>();

        foreach (var col in columns)
        {
            if (col.IsComputed)
            {
                continue;
            }

            if (options.TextColumnsOnly && !IsTextType(col.DataType))
            {
                continue;
            }

            names.Add(col.Name);
        }

        return names;
    }

    private static bool IsTextType(string? dataType)
    {
        if (string.IsNullOrEmpty(dataType))
        {
            return false;
        }

        var lower = dataType.ToLowerInvariant();
        return TextTypes.Any(t => lower.Contains(t));
    }

    /// <summary>按方言构造带 LIKE 条件与行数限制的搜索 SQL。</summary>
    internal static string BuildSearchSql(
        DatabaseType dbType, string quotedTable, List<string> columnNames, string keyword, int limit)
    {
        return BuildSearchSqlCore(dbType, SqlDialectHelper.QuoteQualifiedIdentifier(dbType, quotedTable), columnNames, keyword, limit);
    }

    private static string QualifiedTable(DatabaseType dbType, FullDataSearchTableResult table) =>
        string.IsNullOrEmpty(table.Schema) ? SqlDialectHelper.QuoteIdentifier(dbType, table.TableName)
            : SqlDialectHelper.QuoteIdentifier(dbType, table.Schema) + "." + SqlDialectHelper.QuoteIdentifier(dbType, table.TableName);

    private static string BuildSearchSqlCore(DatabaseType dbType, string quotedTable, IEnumerable<string> columnNames, string keyword, int limit)
    {
        string where = BuildMatchPredicate(dbType, columnNames, keyword);
        return dbType switch
        {
            DatabaseType.SqlServer => $"SELECT TOP {limit} * FROM {quotedTable} WHERE {where}",
            // Oracle 与达梦 Oracle 兼容模式均不支持 LIMIT，统一使用 ROWNUM。
            DatabaseType.Oracle or DatabaseType.DM => $"SELECT * FROM {quotedTable} WHERE ({where}) AND ROWNUM <= {limit}",
            // KingbaseES PG 兼容模式与 PostgreSQL 走双引号标识符、可移植 LIKE 转义与 LIMIT 分页。
            DatabaseType.KingbaseES or DatabaseType.Postgres => $"SELECT * FROM {quotedTable} WHERE {where} LIMIT {limit}",
            _ => $"SELECT * FROM {quotedTable} WHERE {where} LIMIT {limit}",
        };
    }

    private static string BuildMatchPredicate(DatabaseType dbType, IEnumerable<string> columnNames, string keyword)
    {
        string escaped = EscapeLike(dbType, keyword);
        // Use a portable explicit escape character: a backslash in MySQL/PG
        // string literals depends on session SQL mode. SQL Server uses brackets.
        string likeSuffix = dbType == DatabaseType.SqlServer ? string.Empty : " ESCAPE '!'";
        var conditions = columnNames.Distinct().Select(c =>
            $"{SearchExpression(dbType, c)} LIKE {QuoteValue(dbType, $"%{escaped}%")}{likeSuffix}");
        return string.Join(" OR ", conditions);
    }

    private static string SearchExpression(DatabaseType dbType, string column)
    {
        string identifier = SqlDialectHelper.QuoteIdentifier(dbType, column);
        return dbType switch
        {
            DatabaseType.Postgres or DatabaseType.KingbaseES or DatabaseType.Sqlite or DatabaseType.DuckDB => $"CAST({identifier} AS TEXT)",
            DatabaseType.SqlServer => $"CONVERT(NVARCHAR(MAX), {identifier})",
            DatabaseType.MySql => $"CAST({identifier} AS CHAR)",
            // Preserve native CLOB handling for Oracle and DM. Arbitrary non-text
            // types on these providers remain subject to provider conversion support.
            _ => identifier,
        };
    }

    /// <summary>Generate only a bounded-condition SELECT for the actual matched object/row.</summary>
    public static string? BuildMatchSelectSql(DatabaseType dbType, FullDataSearchTableResult table, string keyword, FullDataSearchRow? row = null)
    {
        if (string.IsNullOrEmpty(table.TableName) || string.IsNullOrEmpty(keyword)) return null;
        string where = row is null ? BuildMatchPredicate(dbType, table.MatchedColumns, keyword)
            : string.Join(" AND ", row.Conditions.Select(kv =>
                $"{SqlDialectHelper.QuoteIdentifier(dbType, kv.Key)} = {QuoteValue(dbType, kv.Value)}"));
        return string.IsNullOrEmpty(where) ? null : $"SELECT * FROM {QualifiedTable(dbType, table)}\nWHERE {where};";
    }

    private static async Task<List<List<KeyValuePair<string, string>>>> ExecuteQueryAsync(
        System.Data.Common.DbConnection conn, string sql, int timeoutSeconds, CancellationToken ct)
    {
        var rows = new List<List<KeyValuePair<string, string>>>();

        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = Math.Clamp(timeoutSeconds, 1, 300);
        cmd.CommandText = sql;

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var columnNames = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();

        while (await reader.ReadAsync(ct))
        {
            var row = new List<KeyValuePair<string, string>>(reader.FieldCount);
            for (int i = 0; i < reader.FieldCount; i++)
            {
                var value = reader.IsDBNull(i) ? null : reader.GetValue(i)?.ToString();
                row.Add(new KeyValuePair<string, string>(columnNames[i], value ?? string.Empty));
            }

            rows.Add(row);
        }

        return rows;
    }

    private static string QuoteValue(DatabaseType dbType, string value)
    {
        // The text is user/data controlled. MySQL's backslash rules vary by
        // NO_BACKSLASH_ESCAPES; a UTF-8 hex literal is mode-independent.
        if (dbType == DatabaseType.MySql && value.Length > 0)
            return "CONVERT(0x" + Convert.ToHexString(Encoding.UTF8.GetBytes(value)) + " USING utf8mb4)";
        if (dbType is DatabaseType.Postgres or DatabaseType.KingbaseES)
            return "E'" + value.Replace("\\", "\\\\").Replace("'", "''") + "'";
        return (dbType == DatabaseType.SqlServer ? "N'" : "'") + value.Replace("'", "''") + "'";
    }

    private static string EscapeLike(DatabaseType dbType, string keyword) => dbType switch
    {
        DatabaseType.SqlServer => keyword.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]"),
        _ => keyword.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_"),
    };

    private static DbInterpreter CreateInterpreter(ConnectionItem connection, string? databaseOverride)
    {
        var connectionInfo = ConnectionHelper.ToConnectionInfo(connection);
        connectionInfo.Database = string.IsNullOrEmpty(databaseOverride) ? connection.Database : databaseOverride;

        var option = new DbInterpreterOption
        {
            ObjectFetchMode = DatabaseObjectFetchMode.Simple,
            ThrowExceptionWhenErrorOccurs = true,
            AllowSqlServerDefaultDatabaseFallback = false,
        };

        return DbInterpreterHelper.GetDbInterpreter(ParseDatabaseType(connection.DatabaseType), connectionInfo, option);
    }

    private static DatabaseType ParseDatabaseType(string databaseType)
        => Enum.TryParse<DatabaseType>(databaseType, true, out var type) ? type : DatabaseType.Unknown;
}
