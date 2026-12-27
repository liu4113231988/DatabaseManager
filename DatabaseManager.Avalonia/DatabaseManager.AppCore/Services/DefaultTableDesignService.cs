using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;

namespace DatabaseManager.AppCore.Services;

/// <summary>
/// 基于 <see cref="DbInterpreter"/> / <see cref="DbScriptGenerator"/> 的表设计服务实现。
/// 加载表结构、生成 CREATE/ALTER 脚本、在事务内执行保存。
/// </summary>
public class DefaultTableDesignService : ITableDesignService
{
    private readonly IDbConnectionService _connectionService;

    public DefaultTableDesignService(IDbConnectionService connectionService)
    {
        _connectionService = connectionService;
    }

    public async Task<TableDesignLoadResult> LoadTableAsync(
        string connectionName,
        string databaseName,
        string tableName,
        string? schema,
        bool isNew,
        CancellationToken cancellationToken = default)
    {
        var connection = await _connectionService.FindSavedConnectionAsync(connectionName, cancellationToken);
        if (connection is null)
        {
            return new TableDesignLoadResult { ErrorMessage = $"未找到连接 '{connectionName}'。" };
        }

        var interpreter = CreateInterpreter(connection, databaseName);
        var dbType = ParseDatabaseType(connection.DatabaseType);
        try
        {
            using var db = interpreter.CreateConnection();
            string endpoint = GetEndpointKey(interpreter, db);
            if (isNew)
                return new TableDesignLoadResult
                {
                    IsSuccess = true, DatabaseType = dbType.ToString(),
                    Design = new TableDesignInfo { DatabaseName = databaseName, Schema = schema, Name = tableName, IsNew = true },
                };

            await db.OpenAsync(cancellationToken);
            // PostgreSQL metadata is read from a single MVCC snapshot, not six separate live versions.
            using var snapshot = interpreter is PostgresInterpreter
                ? await db.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken)
                : null;
            var result = await ReadTableAsync(interpreter, db, snapshot, connectionName, endpoint,
                databaseName, tableName, schema, cancellationToken);
            if (snapshot is not null)
                await snapshot.CommitAsync(cancellationToken);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new TableDesignLoadResult { ErrorMessage = ex.Message };
        }
    }

    private static async Task<TableDesignLoadResult> ReadTableAsync(DbInterpreter interpreter, DbConnection db,
        DbTransaction? transaction, string connectionName, string endpoint, string databaseName, string tableName,
        string? schema, CancellationToken cancellationToken)
    {
        var dbType = interpreter.DatabaseType;
        var design = new TableDesignInfo { DatabaseName = databaseName, Schema = schema, Name = tableName };
        var filter = new SchemaInfoFilter { Schema = schema, TableNames = new[] { tableName } };
        interpreter.Option.ThrowExceptionWhenErrorOccurs = true; // Missing metadata from an error is not an empty schema.
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var schemaInfo = new SchemaInfo
            {
                Tables = await interpreter.GetTablesAsync(db, filter),
                TableColumns = await interpreter.GetTableColumnsAsync(db, filter),
                TablePrimaryKeys = await interpreter.GetTablePrimaryKeysAsync(db, filter),
                TableForeignKeys = await interpreter.GetTableForeignKeysAsync(db, filter),
                TableIndexes = await interpreter.GetTableIndexesAsync(db, filter),
                TableConstraints = await interpreter.GetTableConstraintsAsync(db, filter),
            };

            var table = schemaInfo.Tables.SingleOrDefault(t => string.Equals(t.Name, tableName, StringComparison.Ordinal)
                && (string.IsNullOrEmpty(schema) || string.Equals(t.Schema, schema, StringComparison.Ordinal)));
            if (table is null && string.IsNullOrEmpty(schema))
                table = schemaInfo.Tables.SingleOrDefault(t => string.Equals(t.Name, tableName, StringComparison.OrdinalIgnoreCase));
            if (table is null)
                return new TableDesignLoadResult { ErrorMessage = $"未找到表 {schema}.{tableName}。" };
            design.Schema = table.Schema;
            design.Name = table.Name;
            design.Comment = table.Comment ?? string.Empty;
            design.IdentitySeed = table.IdentitySeed;
            design.IdentityIncrement = table.IdentityIncrement;
            var defaults = interpreter is SqlServerInterpreter sqlServer
                ? (await sqlServer.GetTableDefaultValueConstraintsAsync(db,
                    new SchemaInfoFilter { Schema = table.Schema, TableNames = new[] { table.Name } }))
                    .Where(c => c.TableName == table.Name && c.Schema == table.Schema)
                    .ToDictionary(c => c.ColumnName, c => c.Name, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);

            // 驱动的目录过滤可能不区分大小写；按解析出来的真实表限定子对象。
            bool BelongsToTable(TableChild child) =>
                string.Equals(child.TableName, table.Name, StringComparison.Ordinal)
                && string.Equals(child.Schema, table.Schema, StringComparison.Ordinal);

            // 列
            design.Columns = schemaInfo.TableColumns
                .Where(BelongsToTable)
                .OrderBy(c => c.Order)
                .Select(c => new TableDesignColumn
                {
                    Name = c.Name,
                    OriginalName = c.Name,
                    DefaultConstraintName = defaults.GetValueOrDefault(c.Name),
                    ColumnExtra = c.ColumnExtra,
                    NativeColumnType = c.NativeColumnType,
                    OriginalCharacterSet = c.CharacterSet,
                    OriginalCollation = c.Collation,
                    CharacterSet = c.CharacterSet ?? string.Empty,
                    Collation = c.Collation ?? string.Empty,
                    GeneratedAlways = c.IsGeneratedAlways,
                    CanEditStructure = dbType != DatabaseType.Sqlite && !c.IsIdentity && !c.IsComputed && !c.IsGeneratedAlways
                        && (dbType != DatabaseType.MySql || CanModifyMySqlColumn(c.ColumnExtra)),
                    CanEditDefault = dbType != DatabaseType.Sqlite && !c.IsIdentity && !c.IsComputed && !c.IsGeneratedAlways,
                    CanEditComment = TableDesignCapabilities.SupportsComment(dbType)
                        && (dbType != DatabaseType.MySql || CanModifyMySqlColumn(c.ColumnExtra)),
                    DataType = c.DataType ?? string.Empty,
                    MaxLength = c.MaxLength,
                    Precision = c.Precision,
                    Scale = c.Scale,
                    IsNullable = c.IsNullable,
                    IsIdentity = c.IsIdentity,
                    DefaultValue = FormatLoadedDefault(dbType, c),
                    ComputeExp = c.ComputeExp ?? string.Empty,
                    IsComputedPersisted = c.IsPersisted,
                    Comment = c.Comment ?? string.Empty,
                    Order = c.Order,
                })
                .ToList();

            // 主键
            var pk = schemaInfo.TablePrimaryKeys.FirstOrDefault(BelongsToTable);
            if (pk is not null)
            {
                design.PrimaryKey = new TableDesignKey
                {
                    Name = pk.Name,
                    Clustered = pk.Clustered,
                    Columns = pk.Columns.Select(c => c.ColumnName).ToList(),
                };
            }

            // 索引
            design.Indexes = schemaInfo.TableIndexes
                .Where(i => BelongsToTable(i) && !i.IsPrimary)
                .Select(i => new TableDesignIndex
                {
                    Name = i.Name,
                    IsUnique = i.IsUnique,
                    IndexType = i.IsUnique ? "UNIQUE" : (i.Type ?? string.Empty),
                    Columns = i.Columns.Where(c => !c.IsInclude).Select(c => c.ColumnName).ToList(),
                    DescendingColumns = new HashSet<string>(
                        i.Columns.Where(c => c.IsDesc && !c.IsInclude).Select(c => c.ColumnName),
                        TableDesignCapabilities.NameComparer(dbType)),
                    IncludedColumns = i.Columns.Where(c => c.IsInclude).Select(c => c.ColumnName).ToList(),
                })
                .ToList();

            // 外键
            design.ForeignKeys = schemaInfo.TableForeignKeys
                .Where(BelongsToTable)
                .Select(fk => new TableDesignForeignKey
                {
                    Name = fk.Name,
                    ReferencedSchema = fk.ReferencedSchema,
                    ReferencedTableName = fk.ReferencedTableName,
                    UpdateCascade = fk.UpdateCascade,
                    DeleteCascade = fk.DeleteCascade,
                    UpdateAction = fk.UpdateAction is { Length: > 0 } ua ? ua : (fk.UpdateCascade ? "CASCADE" : "NO ACTION"),
                    DeleteAction = fk.DeleteAction is { Length: > 0 } da ? da : (fk.DeleteCascade ? "CASCADE" : "NO ACTION"),
                    Columns = fk.Columns.Select(c => new ForeignKeyMapping
                    {
                        ColumnName = c.ColumnName,
                        ReferencedColumnName = c.ReferencedColumnName,
                    }).ToList(),
                })
                .ToList();

            // 约束
            design.Constraints = schemaInfo.TableConstraints
                .Where(BelongsToTable)
                .Select(c => new TableDesignConstraint
                {
                    Name = c.Name,
                    Definition = c.Definition,
                })
                .ToList();

            design.Baseline = new TableDesignBaseline(connectionName, endpoint, databaseName, design.Schema, design.Name,
                await ReadTableIdentityAsync(interpreter, db, transaction, design, cancellationToken),
                TableDesignFingerprint.Capture(design));
            return new TableDesignLoadResult { IsSuccess = true, DatabaseType = dbType.ToString(), Design = design };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new TableDesignLoadResult { ErrorMessage = ex.Message };
        }
    }

    private static string GetEndpointKey(DbInterpreter interpreter, DbConnection db) =>
        TableDesignFingerprint.Hash($"{interpreter.DatabaseType}:{db.ConnectionString}");

    private static async Task<string?> ReadTableIdentityAsync(DbInterpreter interpreter, DbConnection db,
        DbTransaction? transaction, TableDesignInfo design, CancellationToken cancellationToken)
    {
        if (interpreter is not PostgresInterpreter)
            return null;

        // The OID distinguishes a dropped/recreated table even when its visible metadata is identical.
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT c.oid::text
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = @schema AND c.relname = @table AND c.relkind IN ('r', 'p', 'f')
            """;
        foreach (var (name, value) in new[] { ("schema", design.Schema ?? ""), ("table", design.Name) })
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
        return await command.ExecuteScalarAsync(cancellationToken) as string
            ?? throw new InvalidOperationException("找不到原表标识；请重新打开表设计器。");
    }

    public async Task<TablePartitionLoadResult> LoadPartitionAsync(
        string connectionName,
        string databaseName,
        string tableName,
        string? schema,
        CancellationToken cancellationToken = default)
    {
        var connection = await _connectionService.FindSavedConnectionAsync(connectionName, cancellationToken);
        if (connection is null)
        {
            return new TablePartitionLoadResult { ErrorMessage = $"未找到连接 '{connectionName}'。" };
        }

        var dbType = ParseDatabaseType(connection.DatabaseType);
        var supported = dbType is DatabaseType.MySql or DatabaseType.Oracle or DatabaseType.Postgres
            or DatabaseType.KingbaseES or DatabaseType.SqlServer;
        if (!supported)
        {
            return NoPartition(dbType, $"{dbType} 暂不提供分区元数据读取。");
        }

        try
        {
            var interpreter = CreateInterpreter(connection, databaseName);
            var table = new Table
            {
                Schema = string.IsNullOrEmpty(schema) ? interpreter.DefaultSchema : schema,
                Name = tableName,
            };
            await using var dbConnection = interpreter.CreateConnection();
            await dbConnection.OpenAsync(cancellationToken);

            var generator = DbScriptGeneratorHelper.GetDbScriptGenerator(interpreter);
            var result = new TablePartitionLoadResult { IsSuccess = true, DatabaseType = dbType.ToString() };

            switch (dbType)
            {
                case DatabaseType.MySql:
                {
                    var summary = await ((MySqlInterpreter)interpreter).GetPartitionSummary(dbConnection, table, true);
                    if (summary is null || !summary.HasPartition) return NoPartition(dbType, "该表未启用分区。");
                    ApplySummary(result, dbType, summary);
                    result.Definition = ((MySqlScriptGenerator)generator).CreateTablePartition(summary).Content.Trim();
                    break;
                }
                case DatabaseType.Oracle:
                {
                    var summary = await ((OracleInterpreter)interpreter).GetPartitionSummary(dbConnection, table, true);
                    if (summary is null || !summary.HasPartition) return NoPartition(dbType, "该表未启用分区。");
                    ApplySummary(result, dbType, summary);
                    result.Definition = ((OracleScriptGenerator)generator).CreateTablePartition(summary).Content.Trim();
                    break;
                }
                case DatabaseType.Postgres:
                case DatabaseType.KingbaseES:
                {
                    var postgres = (PostgresInterpreter)interpreter;
                    var postgresGenerator = (PostgresScriptGenerator)generator;
                    var summary = await postgres.GetPartitionSummary(dbConnection, table, true);
                    if (summary is not null)
                    {
                        ApplySummary(result, dbType, summary);
                        result.Definition = postgresGenerator.CreateTablePartition(summary).Content.Trim();
                    }
                    else
                    {
                        ApplySummary(result, dbType, null);
                    }

                    var inheritedTables = summary?.Partitions
                        ?? (await postgres.GetPartitionInfos(dbConnection, table, isInherited: true)).ToList();
                    var builder = new StringBuilder(result.Definition);
                    foreach (var partition in inheritedTables.Where(p => !string.IsNullOrWhiteSpace(p.Bound)))
                    {
                        if (builder.Length > 0) builder.AppendLine().AppendLine();
                        builder.Append(postgresGenerator.CreateInheritedTable(partition).Content.Trim());
                    }
                    result.Definition = builder.ToString().Trim();
                    if (result.Definition.Length == 0) return NoPartition(dbType, "该表未启用分区，也没有继承分区。");
                    break;
                }
                case DatabaseType.SqlServer:
                {
                    var sqlServer = (SqlServerInterpreter)interpreter;
                    var sqlServerGenerator = (SqlServerScriptGenerator)generator;
                    var scheme = await sqlServer.GetPartitionSchemeByTable(dbConnection, table, true);
                    if (scheme is null || string.IsNullOrWhiteSpace(scheme.SchemeName))
                    {
                        return NoPartition(dbType, "该表未绑定分区方案。");
                    }

                    var filegroups = scheme.Filegroups ?? new List<string>();
                    result.Summary = $"分区方案：{scheme.SchemeName}；分区列：{scheme.ColumnName}；分区函数：{scheme.FunctionName}；文件组数：{filegroups.Count}";
                    result.Items = filegroups.Select((name, index) => new TablePartitionItem
                    {
                        Name = name, HighValue = string.Empty, Tablespace = name, Order = index + 1,
                    }).ToList();

                    var definitions = new StringBuilder(sqlServerGenerator.CreatePartitionScheme(scheme).Content.Trim());
                    var function = (await sqlServer.GetPartitionFunctions(dbConnection, new[] { scheme.FunctionName }, true)).FirstOrDefault();
                    if (function is not null)
                    {
                        definitions.AppendLine().AppendLine();
                        definitions.Append(sqlServerGenerator.CreatePartitionFunction(function).Content.Trim());
                    }
                    result.Definition = definitions.ToString().Trim();
                    break;
                }
            }

            return result;
        }
        catch (Exception ex)
        {
            return new TablePartitionLoadResult
            {
                DatabaseType = dbType.ToString(),
                ErrorMessage = $"分区元数据读取失败：{ex.Message}",
            };
        }
    }

    private static TablePartitionLoadResult NoPartition(DatabaseType dbType, string message)
        => new() { IsSuccess = true, DatabaseType = dbType.ToString(), Summary = message };

    private static void ApplySummary(TablePartitionLoadResult result, DatabaseType dbType, PartitionSummary? summary)
    {
        if (summary is null)
        {
            result.Summary = "未读取到主表分区定义。";
            return;
        }

        string columns = string.Join(", ", (summary.Columns ?? new List<PartitionColumn>())
            .Select(c => c.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name)));
        result.Summary = $"{dbType} 分区类型：{summary.Type ?? "未知"}；分区键：{(columns.Length > 0 ? columns : "未识别")}；分区数：{summary.PartitionCount}";
        result.Items = (summary.Partitions ?? new List<PartitionInfo>())
            .Select(p => new TablePartitionItem
            {
                Name = p.Name ?? p.TableName ?? string.Empty,
                HighValue = p.HighValue ?? p.Bound ?? string.Empty,
                Tablespace = p.Tablespace ?? string.Empty,
                Order = p.Order,
            }).ToList();
    }

    public async Task<TableDesignScriptResult> GenerateScriptsAsync(
        string connectionName,
        string databaseName,
        TableDesignInfo design,
        CancellationToken cancellationToken = default)
    {
        var connection = await _connectionService.FindSavedConnectionAsync(connectionName, cancellationToken);
        if (connection is null)
        {
            return new TableDesignScriptResult { ErrorMessage = $"未找到连接 '{connectionName}'。" };
        }

        if (string.IsNullOrWhiteSpace(design.Name))
        {
            return new TableDesignScriptResult { ErrorMessage = "表名不能为空。" };
        }

        try
        {
            if (design.Columns.Any(c => (design.IsNew || !c.IsExisting) && (c.IsIdentity || c.IsComputed)
                && !string.IsNullOrWhiteSpace(c.DefaultValue)))
                throw new NotSupportedException("新增的自增列或计算列不能同时设置默认值。");
            var interpreter = CreateInterpreter(connection, databaseName);
            var scriptGenerator = DbScriptGeneratorHelper.GetDbScriptGenerator(interpreter);

            using var db = interpreter.CreateConnection();
            string endpoint = GetEndpointKey(interpreter, db);
            List<string> scriptContents;
            TableDesignBaseline? baseline = null;
            if (design.IsNew)
            {
                if (design.Baseline is not null)
                    throw new InvalidOperationException(DriftMessage);
                scriptContents = BuildCreateScripts(scriptGenerator, design);
            }
            else
            {
                baseline = design.Baseline;
                if (baseline is null || baseline.ConnectionName != connectionName || baseline.Endpoint != endpoint
                    || baseline.DatabaseName != databaseName
                    || (baseline.Schema ?? "") != (design.Schema ?? ""))
                    throw new InvalidOperationException(DriftMessage);

                var current = await LoadTableAsync(connectionName, databaseName, baseline.TableName, baseline.Schema,
                    isNew: false, cancellationToken);
                RequireBaseline(current, baseline);

                bool isRename = !TableDesignCapabilities.NameComparer(interpreter.DatabaseType)
                    .Equals(baseline.TableName, design.Name);
                if (isRename)
                {
                    await EnsureRenameTargetAvailableAsync(interpreter, baseline, design.Name, cancellationToken);
                    var oldTable = ToTable(current.Design);
                    AddScript(scriptContents = new List<string>(), scriptGenerator.RenameTable(oldTable, design.Name));
                    // 改名完成后，同批次的删除约束/索引等操作必须指向新表名。
                    current.Design.Name = design.Name;
                    scriptContents.AddRange(BuildAlterScripts(interpreter, scriptGenerator, current.Design, design));
                }
                else
                {
                    scriptContents = BuildAlterScripts(interpreter, scriptGenerator, current.Design, design);
                }
            }

            string delimiter = interpreter.ScriptsDelimiter;
            string script = delimiter.Trim() == ";"
                ? string.Join(Environment.NewLine, scriptContents.Select(sql => sql.TrimEnd().TrimEnd(';') + ";"))
                : string.Join(Environment.NewLine + delimiter.Trim() + Environment.NewLine, scriptContents);

            return new TableDesignScriptResult
            {
                IsSuccess = true,
                HasScripts = scriptContents.Count > 0,
                Script = script,
                Plan = new TableDesignExecutionPlan(connectionName, databaseName, endpoint, baseline,
                    Array.AsReadOnly(scriptContents.ToArray())),
            };
        }
        catch (Exception ex)
        {
            return new TableDesignScriptResult { ErrorMessage = ex.Message };
        }
    }

    public async Task<TableDesignSaveResult> ExecuteScriptAsync(
        string connectionName,
        string databaseName,
        string script,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(script))
            return new TableDesignSaveResult { IsSuccess = true, ScriptCount = 0 };

        var connection = await _connectionService.FindSavedConnectionAsync(connectionName, cancellationToken);
        if (connection is null)
            return new TableDesignSaveResult { IsSuccess = false, ErrorMessage = $"未找到连接 '{connectionName}'。" };

        var interpreter = CreateInterpreter(connection, databaseName);
        var statements = SplitScript(script, interpreter.ScriptsDelimiter);
        if (statements.Count == 0)
            return new TableDesignSaveResult { IsSuccess = true, ScriptCount = 0 };

        try
        {
            using var dbConnection = interpreter.CreateConnection();
            if (dbConnection.State != ConnectionState.Open)
                await dbConnection.OpenAsync(cancellationToken);

            var transaction = await dbConnection.BeginTransactionAsync(cancellationToken);
            int count = 0;
            try
            {
                foreach (string sql in statements)
                {
                    var commandInfo = new CommandInfo
                    {
                        CommandText = sql,
                        Transaction = transaction,
                        CancellationToken = cancellationToken,
                    };

                    var exec = await interpreter.ExecuteNonQueryAsync(dbConnection, commandInfo);
                    if (exec is not null && exec.HasError)
                        throw new Exception(exec.Message);
                    count++;
                }

                await transaction.CommitAsync(cancellationToken);
                return new TableDesignSaveResult { IsSuccess = true, ScriptCount = count };
            }
            catch
            {
                try { await transaction.RollbackAsync(cancellationToken); } catch { /* 忽略 */ }
                throw;
            }
        }
        catch (Exception ex)
        {
            return new TableDesignSaveResult { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }

    /// <summary>
    /// 按方言分隔符词法切分脚本：忽略字符串、带引号标识符与注释中的分隔符；GO 分隔符在行首匹配。
    /// </summary>
    internal static List<string> SplitScript(string script, string delimiter)
    {
        var result = new List<string>();
        bool isSemicolon = string.IsNullOrWhiteSpace(delimiter) || delimiter.Trim() == ";";
        var current = new StringBuilder();
        char quote = '\0';
        bool lineComment = false;
        bool blockComment = false;
        bool atLineStart = true;
        string pendingPrologue = string.Empty;

        for (int i = 0; i < script.Length; i++)
        {
            char c = script[i];
            char next = i + 1 < script.Length ? script[i + 1] : '\0';

            if (lineComment)
            {
                current.Append(c);
                if (c is '\r' or '\n')
                {
                    lineComment = false;
                    atLineStart = true;
                }
                continue;
            }
            if (blockComment)
            {
                current.Append(c);
                atLineStart = false;
                if (c == '*' && next == '/')
                {
                    current.Append(next);
                    i++;
                    blockComment = false;
                }
                continue;
            }
            if (quote != '\0')
            {
                current.Append(c);
                atLineStart = false;
                if (c == quote)
                {
                    if (next == quote) { current.Append(next); i++; }
                    else quote = '\0';
                }
                else if (quote == '[' && c == ']')
                {
                    if (next == ']') { current.Append(next); i++; }
                    else quote = '\0';
                }
                continue;
            }

            if (c == '-' && next == '-')
            {
                lineComment = true;
                current.Append(c);
                continue;
            }
            if (c == '/' && next == '*')
            {
                blockComment = true;
                current.Append(c);
                continue;
            }
            if (c is '\'' or '"' or '`' or '[')
            {
                quote = c;
                current.Append(c);
                continue;
            }

            if (isSemicolon && c == ';')
            {
                AddPart(current.ToString());
                current.Clear();
                atLineStart = true;
                continue;
            }
            if (!isSemicolon && atLineStart
                && script.AsSpan(i).StartsWith(delimiter.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                AddPart(current.ToString());
                current.Clear();
                i += delimiter.Length - 1;
                atLineStart = true;
                continue;
            }

            current.Append(c);
            atLineStart = c is '\r' or '\n';
        }
        AddPart(current.ToString());
        return result;

        void AddPart(string raw)
        {
            string sql = raw.Trim();
            if (sql.Length == 0) return;
            if (isSemicolon) sql = sql.TrimEnd(';');

            // 仅含注释/空白的片段不是可执行语句，作为下一条语句的前导注释保留。
            if (!HasSqlCode(sql))
            {
                pendingPrologue = pendingPrologue.Length == 0 ? sql : pendingPrologue + Environment.NewLine + sql;
                return;
            }
            if (pendingPrologue.Length > 0)
            {
                sql = pendingPrologue + Environment.NewLine + sql;
                pendingPrologue = string.Empty;
            }
            result.Add(sql);
        }
    }

    private static bool HasSqlCode(string sql)
    {
        bool lineComment = false;
        bool blockComment = false;
        char quote = '\0';
        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];
            char next = i + 1 < sql.Length ? sql[i + 1] : '\0';
            if (lineComment)
            {
                if (c is '\r' or '\n') lineComment = false;
                continue;
            }
            if (blockComment)
            {
                if (c == '*' && next == '/') { i++; blockComment = false; }
                continue;
            }
            if (quote != '\0') return true;
            if (c == '-' && next == '-') { lineComment = true; continue; }
            if (c == '/' && next == '*') { blockComment = true; continue; }
            if (!char.IsWhiteSpace(c)) return true;
        }
        return false;
    }

    private const string DriftMessage = "表结构或连接已变化，或缺少原始结构。未执行任何变更；请重新打开表设计器后再修改。";

    private static async Task EnsureRenameTargetAvailableAsync(DbInterpreter interpreter,
        TableDesignBaseline baseline, string newName, CancellationToken cancellationToken)
    {
        var filter = new SchemaInfoFilter { Schema = baseline.Schema, TableNames = new[] { newName } };
        using var db = interpreter.CreateConnection();
        await db.OpenAsync(cancellationToken);
        var tables = await interpreter.GetTablesAsync(db, filter);
        var comparer = TableDesignCapabilities.NameComparer(interpreter.DatabaseType);
        if (tables.Any(table => comparer.Equals(table.Name, newName)
            && (string.IsNullOrEmpty(baseline.Schema) || string.IsNullOrEmpty(table.Schema)
                || string.Equals(table.Schema, baseline.Schema, StringComparison.OrdinalIgnoreCase))))
        {
            throw new InvalidOperationException($"目标表 {newName} 已存在；重命名不会覆盖或合并另一张表。");
        }
    }

    private static void RequireBaseline(TableDesignLoadResult current, TableDesignBaseline baseline)
    {
        if (!current.IsSuccess)
            throw new InvalidOperationException($"{DriftMessage} {current.ErrorMessage}");
        if (current.Design.Baseline != baseline)
            throw new InvalidOperationException(DriftMessage);
    }

    public async Task<TableDesignSaveResult> SaveAsync(
        string connectionName, string databaseName, TableDesignInfo design, CancellationToken cancellationToken = default)
    {
        var preview = await GenerateScriptsAsync(connectionName, databaseName, design, cancellationToken);
        return await SavePreviewAsync(preview, cancellationToken);
    }

    public async Task<TableDesignSaveResult> SavePreviewAsync(
        TableDesignScriptResult preview, CancellationToken cancellationToken = default)
    {
        if (!preview.IsSuccess)
            return new TableDesignSaveResult { ErrorMessage = preview.ErrorMessage };
        if (preview.Plan is not { } plan)
            return new TableDesignSaveResult { ErrorMessage = "缺少有效的预览，请重新生成。" };
        if (plan.Statements.Count == 0)
            return new TableDesignSaveResult { IsSuccess = true };

        var connection = await _connectionService.FindSavedConnectionAsync(plan.ConnectionName, cancellationToken);
        if (connection is null)
            return new TableDesignSaveResult { ErrorMessage = $"未找到连接 '{plan.ConnectionName}'。" };

        try
        {
            var interpreter = CreateInterpreter(connection, plan.DatabaseName);
            using var db = interpreter.CreateConnection();
            if (GetEndpointKey(interpreter, db) != plan.Endpoint)
                throw new InvalidOperationException(DriftMessage);
            await db.OpenAsync(cancellationToken);

            bool lockTable = plan.Baseline is not null && interpreter is PostgresInterpreter;
            // Engines without a transactional DDL exclusion lock still recheck immediately before
            // execution. They never regenerate a plan from the current catalog.
            if (!lockTable && plan.Baseline is { } baseline)
                RequireBaseline(await ReadTableAsync(interpreter, db, null, plan.ConnectionName, plan.Endpoint,
                    plan.DatabaseName, baseline.TableName, baseline.Schema, cancellationToken), baseline);

            using var transaction = await db.BeginTransactionAsync(cancellationToken);
            try
            {
                if (lockTable && plan.Baseline is { } lockedBaseline)
                {
                    using var command = db.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = "SET LOCAL lock_timeout = '3s'";
                    await command.ExecuteNonQueryAsync(cancellationToken);

                    var table = new Table { Name = lockedBaseline.TableName, Schema = lockedBaseline.Schema };
                    command.CommandText = $"LOCK TABLE {QuoteTable(interpreter, table)} IN ACCESS EXCLUSIVE MODE NOWAIT";
                    try
                    {
                        await command.ExecuteNonQueryAsync(cancellationToken);
                    }
                    catch (DbException ex)
                    {
                        throw new InvalidOperationException("无法锁定原表，可能有其他会话在使用或更改该表。未执行变更；请重试或重新打开设计器。", ex);
                    }

                    RequireBaseline(await ReadTableAsync(interpreter, db, transaction, plan.ConnectionName, plan.Endpoint,
                        plan.DatabaseName, lockedBaseline.TableName, lockedBaseline.Schema, cancellationToken), lockedBaseline);
                }

                int count = 0;
                foreach (var sql in plan.Statements)
                {
                    if (string.IsNullOrWhiteSpace(sql))
                        continue;

                    var exec = await interpreter.ExecuteNonQueryAsync(db, new CommandInfo
                    {
                        CommandText = sql.Trim().TrimEnd(';'),
                        Transaction = transaction,
                        CancellationToken = cancellationToken,
                    });
                    if (exec is not null && exec.HasError)
                        throw new InvalidOperationException(exec.Message);
                    count++;
                }

                await transaction.CommitAsync(cancellationToken);
                return new TableDesignSaveResult { IsSuccess = true, ScriptCount = count };
            }
            catch
            {
                try { await transaction.RollbackAsync(CancellationToken.None); } catch { /* 保留原始错误 */ }
                throw;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new TableDesignSaveResult { ErrorMessage = ex.Message };
        }
    }

    #region Script Building

    private static List<string> BuildCreateScripts(DbScriptGenerator scriptGenerator, TableDesignInfo design)
    {
        var table = ToTable(design);
        var columns = design.Columns.Select(col => ToTableColumn(table, col)).ToList();
        var pk = design.PrimaryKey is not null ? ToPrimaryKey(design) : null;
        var fks = design.ForeignKeys.Select(fk => ToForeignKey(design, fk)).ToList();
        var indexes = design.Indexes.Select(idx => ToIndex(design, idx)).ToList();
        var constraints = design.Constraints.Select(c => ToConstraint(design, c)).ToList();

        var builder = scriptGenerator.CreateTable(table, columns, pk, fks, indexes, constraints);

        var scripts = new List<string>();
        foreach (var item in builder.Scripts)
        {
            if (item is not SpliterScript and not NewLineScript)
                AddScript(scripts, item);
        }
        return scripts;
    }

    private static List<string> BuildAlterScripts(
        DbInterpreter interpreter,
        DbScriptGenerator scriptGenerator,
        TableDesignInfo oldDesign,
        TableDesignInfo newDesign)
    {
        var scripts = new List<string>();
        var table = ToTable(newDesign);

        var qualified = QuoteTable(interpreter, table);
        if (!string.Equals(oldDesign.Comment, newDesign.Comment, StringComparison.Ordinal))
        {
            if (!TableDesignCapabilities.SupportsComment(interpreter.DatabaseType))
                throw new NotSupportedException("当前方言不支持修改表注释，不会生成注释变更脚本。");
            AddComment(interpreter, scripts, table, null, newDesign.Comment);
        }

        var nameComparer = TableDesignCapabilities.NameComparer(interpreter.DatabaseType);
        if (interpreter.DatabaseType == DatabaseType.Sqlite &&
            (!string.Equals(oldDesign.PrimaryKey?.ColumnsDisplay, newDesign.PrimaryKey?.ColumnsDisplay, StringComparison.Ordinal)
                || oldDesign.PrimaryKey?.Name != newDesign.PrimaryKey?.Name
                || oldDesign.ForeignKeys.Count != newDesign.ForeignKeys.Count
                || oldDesign.ForeignKeys.Zip(newDesign.ForeignKeys).Any(f => f.First.Name != f.Second.Name || !IsForeignKeySame(f.First, f.Second))
                || oldDesign.Constraints.Count != newDesign.Constraints.Count
                || oldDesign.Constraints.Zip(newDesign.Constraints).Any(c => c.First.Name != c.Second.Name || c.First.Definition != c.Second.Definition)))
            throw new NotSupportedException("SQLite 不支持直接修改现有表的主键、外键或检查约束，表设计器不会自动重建表。");
        var oldCols = oldDesign.Columns.ToDictionary(c => c.Name, nameComparer);
        var newCols = newDesign.Columns.ToDictionary(c => c.Name, nameComparer);

        foreach (var col in newDesign.Columns)
        {
            if (col.OriginalName is not null && !string.Equals(col.OriginalName, col.Name, StringComparison.Ordinal))
                throw new NotSupportedException("现有列不能在此处重命名；请使用数据库的重命名语句，避免丢失列数据。");
            if (!oldCols.TryGetValue(col.Name, out var oldCol))
            {
                var added = ToTableColumn(table, col);
                AddScript(scripts, scriptGenerator.AddTableColumn(table, added));
                if (interpreter.DatabaseType == DatabaseType.SqlServer && added.DefaultValue is not null)
                    scripts.Add($"ALTER TABLE {qualified} ADD DEFAULT ({added.DefaultValue}) FOR {QuoteIdentifier(interpreter, col.Name)}");
                if (!string.IsNullOrEmpty(col.Comment) && interpreter.DatabaseType != DatabaseType.MySql)
                    AddComment(interpreter, scripts, table, col, col.Comment);
            }
            else
                BuildColumnChanges(interpreter, scripts, table, oldCol, col);
        }

        foreach (var oldCol in oldDesign.Columns)
        {
            if (newCols.ContainsKey(oldCol.Name))
                continue;
            if (interpreter.DatabaseType == DatabaseType.SqlServer && oldCol.DefaultConstraintName is { Length: > 0 } constraint)
                scripts.Add($"ALTER TABLE {qualified} DROP CONSTRAINT {QuoteIdentifier(interpreter, constraint)}");
            scripts.Add($"ALTER TABLE {qualified} DROP COLUMN {QuoteIdentifier(interpreter, oldCol.Name)}");
        }

        // 主键差异。
        BuildPrimaryKeyScripts(interpreter, scriptGenerator, oldDesign, newDesign, scripts);

        // 索引差异。
        BuildIndexScripts(scriptGenerator, oldDesign, newDesign, scripts, nameComparer);

        // 外键差异。
        BuildForeignKeyScripts(scriptGenerator, oldDesign, newDesign, scripts, nameComparer);

        // 约束差异。
        BuildConstraintScripts(scriptGenerator, oldDesign, newDesign, scripts, nameComparer);

        return scripts;
    }

    private static void BuildPrimaryKeyScripts(
        DbInterpreter interpreter,
        DbScriptGenerator scriptGenerator,
        TableDesignInfo oldDesign,
        TableDesignInfo newDesign,
        List<string> scripts)
    {
        var oldPk = oldDesign.PrimaryKey;
        var newPk = newDesign.PrimaryKey;

        if (oldPk is null && newPk is null)
            return;

        if (oldPk is not null && newPk is not null
            && oldPk.Columns.SequenceEqual(newPk.Columns, StringComparer.Ordinal)
            && oldPk.Clustered == newPk.Clustered)
        {
            string newName = ToPrimaryKey(newDesign).Name;
            if (string.Equals(oldPk.Name, newName, StringComparison.Ordinal))
                return;
            if (!TableDesignCapabilities.SupportsPrimaryKeyRename(interpreter.DatabaseType))
                throw new NotSupportedException("当前方言不在表设计器中直接重命名主键，以免影响引用它的外键。");
            var table = ToTable(newDesign);
            scripts.Add($"ALTER TABLE {QuoteTable(interpreter, table)} RENAME CONSTRAINT {QuoteIdentifier(interpreter, oldPk.Name)} TO {QuoteIdentifier(interpreter, newName)}");
            return;
        }

        // 有旧主键先删除，再按新定义添加。
        if (oldPk is not null)
        {
            AddScript(scripts, scriptGenerator.DropPrimaryKey(ToPrimaryKey(oldDesign)));
        }

        if (newPk is not null && newPk.Columns.Count > 0)
        {
            AddScript(scripts, scriptGenerator.AddPrimaryKey(ToPrimaryKey(newDesign)));
        }
    }

    private static void BuildIndexScripts(
        DbScriptGenerator scriptGenerator,
        TableDesignInfo oldDesign,
        TableDesignInfo newDesign,
        List<string> scripts, StringComparer nameComparer)
    {
        var oldIndexes = oldDesign.Indexes.ToDictionary(i => i.Name, nameComparer);
        var newIndexes = newDesign.Indexes.ToDictionary(i => i.Name, nameComparer);

        // 新增 / 修改索引。
        foreach (var idx in newDesign.Indexes)
        {
            if (string.IsNullOrWhiteSpace(idx.Name))
                continue;

            if (!oldIndexes.ContainsKey(idx.Name) || !IsIndexSame(oldIndexes[idx.Name], idx))
            {
                if (oldIndexes.ContainsKey(idx.Name))
                {
                    AddScript(scripts, scriptGenerator.DropIndex(ToIndex(oldDesign, oldIndexes[idx.Name])));
                }

                AddScript(scripts, scriptGenerator.AddIndex(ToIndex(newDesign, idx)));
            }
        }

        // 删除索引。
        foreach (var oldIdx in oldDesign.Indexes)
        {
            if (string.IsNullOrWhiteSpace(oldIdx.Name))
                continue;

            if (!newIndexes.ContainsKey(oldIdx.Name))
            {
                AddScript(scripts, scriptGenerator.DropIndex(ToIndex(oldDesign, oldIdx)));
            }
        }
    }

    private static void BuildForeignKeyScripts(
        DbScriptGenerator scriptGenerator,
        TableDesignInfo oldDesign,
        TableDesignInfo newDesign,
        List<string> scripts, StringComparer nameComparer)
    {
        var oldFks = oldDesign.ForeignKeys.ToDictionary(f => f.Name, nameComparer);
        var newFks = newDesign.ForeignKeys.ToDictionary(f => f.Name, nameComparer);

        foreach (var fk in newDesign.ForeignKeys)
        {
            if (string.IsNullOrWhiteSpace(fk.Name))
                continue;

            if (!oldFks.ContainsKey(fk.Name) || !IsForeignKeySame(oldFks[fk.Name], fk))
            {
                if (oldFks.ContainsKey(fk.Name))
                {
                    AddScript(scripts, scriptGenerator.DropForeignKey(ToForeignKey(oldDesign, oldFks[fk.Name])));
                }

                AddScript(scripts, scriptGenerator.AddForeignKey(ToForeignKey(newDesign, fk)));
            }
        }

        foreach (var oldFk in oldDesign.ForeignKeys)
        {
            if (string.IsNullOrWhiteSpace(oldFk.Name))
                continue;

            if (!newFks.ContainsKey(oldFk.Name))
            {
                AddScript(scripts, scriptGenerator.DropForeignKey(ToForeignKey(oldDesign, oldFk)));
            }
        }
    }

    private static void BuildConstraintScripts(
        DbScriptGenerator scriptGenerator,
        TableDesignInfo oldDesign,
        TableDesignInfo newDesign,
        List<string> scripts, StringComparer nameComparer)
    {
        var oldC = oldDesign.Constraints.ToDictionary(c => c.Name, nameComparer);
        var newC = newDesign.Constraints.ToDictionary(c => c.Name, nameComparer);

        foreach (var c in newDesign.Constraints)
        {
            if (string.IsNullOrWhiteSpace(c.Name))
                continue;

            if (!oldC.ContainsKey(c.Name) || !string.Equals(oldC[c.Name].Definition, c.Definition, StringComparison.Ordinal))
            {
                if (oldC.ContainsKey(c.Name))
                {
                    AddScript(scripts, scriptGenerator.DropCheckConstraint(ToConstraint(oldDesign, oldC[c.Name])));
                }

                AddScript(scripts, scriptGenerator.AddCheckConstraint(ToConstraint(newDesign, c)));
            }
        }

        foreach (var oldCc in oldDesign.Constraints)
        {
            if (string.IsNullOrWhiteSpace(oldCc.Name))
                continue;

            if (!newC.ContainsKey(oldCc.Name))
            {
                AddScript(scripts, scriptGenerator.DropCheckConstraint(ToConstraint(oldDesign, oldCc)));
            }
        }
    }

    private static string FormatLoadedDefault(DatabaseType type, TableColumn column)
    {
        var value = column.DefaultValue;
        if (value is null)
            return string.Empty;
        // MySQL exposes literal character defaults without SQL quotes. Expressions
        // are identified by EXTRA in the catalog and are left intact.
        if (type == DatabaseType.Oracle && value.Trim().Equals("NULL", StringComparison.OrdinalIgnoreCase))
            return string.Empty;
        if (type != DatabaseType.MySql || column.IsDefaultSqlLiteral)
            return value;
        if (column.IsDefaultExpression)
            return value.StartsWith('(') || value.StartsWith("CURRENT_TIMESTAMP", StringComparison.OrdinalIgnoreCase)
                ? value : $"({value})";
        return value.Length == 0 || !string.IsNullOrEmpty(column.CharacterSet)
            || DatabaseInterpreter.Utility.DataTypeHelper.IsDateOrTimeType(column.DataType)
            ? MySqlLiteral(value) : value;
    }

    private static bool CanModifyMySqlColumn(string? extra) =>
        string.IsNullOrWhiteSpace(extra) || extra.Trim().Equals("DEFAULT_GENERATED", StringComparison.OrdinalIgnoreCase);

    private static string QuoteIdentifier(DbInterpreter interpreter, string name)
    {
        var (left, right) = interpreter.DatabaseType switch
        {
            DatabaseType.SqlServer => ("[", "]"),
            DatabaseType.MySql => ("`", "`"),
            _ => ("\"", "\""),
        };
        return left + name.Replace(right, right + right, StringComparison.Ordinal) + right;
    }

    private static string QuoteTable(DbInterpreter interpreter, Table table) =>
        string.IsNullOrEmpty(table.Schema) || interpreter.DatabaseType == DatabaseType.Sqlite
            ? QuoteIdentifier(interpreter, table.Name)
            : $"{QuoteIdentifier(interpreter, table.Schema)}.{QuoteIdentifier(interpreter, table.Name)}";

    private static string MySqlLiteral(string value) =>
        SqlLiteral(value.Replace("\\", "\\\\", StringComparison.Ordinal));

    private static string SqlLiteral(string value) => $"'{value.Replace("'", "''", StringComparison.Ordinal)}'";

    internal static void BuildColumnChanges(DbInterpreter interpreter,
        List<string> scripts, Table table, TableDesignColumn oldCol, TableDesignColumn newCol)
    {
        var previous = ToTableColumn(table, oldCol);
        var next = ToTableColumn(table, newCol);
        string? oldDefault = previous.DefaultValue, newDefault = next.DefaultValue;
        bool defaultChanged = oldDefault != newDefault;
        bool commentChanged = oldCol.Comment != newCol.Comment;
        bool nullableChanged = oldCol.IsNullable != newCol.IsNullable;
        bool identityChanged = oldCol.IsIdentity != newCol.IsIdentity;
        bool charsetChanged = !string.Equals(oldCol.CharacterSet ?? string.Empty, newCol.CharacterSet ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(oldCol.Collation ?? string.Empty, newCol.Collation ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        bool computedExpressionChanged = !string.Equals(oldCol.ComputeExp ?? string.Empty, newCol.ComputeExp ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            || oldCol.IsComputedPersisted != newCol.IsComputedPersisted;
        string oldType = interpreter.ParseDataType(previous);
        string newType = interpreter.ParseDataType(next);
        // SQLite type declarations are case-insensitive; other dialects can have quoted type names.
        var typeComparison = interpreter.DatabaseType == DatabaseType.Sqlite
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        bool typeChanged = !string.Equals(oldType, newType, typeComparison);
        if (!(defaultChanged || commentChanged || typeChanged || nullableChanged || identityChanged || charsetChanged || computedExpressionChanged))
            return;

        var dialect = interpreter.DatabaseType;
        var label = $"{table.Schema}.{table.Name}.{newCol.Name}";
        if (computedExpressionChanged)
            throw new NotSupportedException($"{label}：不直接修改现有计算列的表达式或持久化属性，请使用对应数据库的专用 DDL。");
        if (charsetChanged && !TableDesignCapabilities.SupportsColumnCharset(dialect))
            throw new NotSupportedException($"{label}：当前方言不支持通过表设计器修改列字符集或排序规则。");
        if (identityChanged)
            throw new NotSupportedException($"{label}：表设计器不直接切换现有列的自增属性，请使用对应数据库的专用 DDL。");
        if ((previous.IsIdentity || previous.IsComputed || oldCol.GeneratedAlways) && (defaultChanged || typeChanged || nullableChanged))
            throw new NotSupportedException($"{label}：不直接修改计算列或自增列的类型、默认值或可空性。");
        string qualified = QuoteTable(interpreter, table);
        string col = QuoteIdentifier(interpreter, newCol.Name);
        string alter = $"ALTER TABLE {qualified} ALTER COLUMN {col}";

        switch (dialect)
        {
            case DatabaseType.Postgres:
            case DatabaseType.KingbaseES:
                if (typeChanged && defaultChanged && oldDefault is not null)
                    scripts.Add($"{alter} DROP DEFAULT");
                if (typeChanged)
                    scripts.Add($"{alter} TYPE {newType}");
                if (nullableChanged)
                    scripts.Add($"{alter} {(newCol.IsNullable ? "DROP" : "SET")} NOT NULL");
                if (defaultChanged && (newDefault is not null || !typeChanged || oldDefault is null))
                    scripts.Add(newDefault is null ? $"{alter} DROP DEFAULT" : $"{alter} SET DEFAULT {newDefault}");
                break;
            case DatabaseType.SqlServer:
                var constraint = oldCol.DefaultConstraintName;
                // SQL Server 的 ALTER COLUMN 不能与默认约束共存；即使默认值未变，
                // 类型/可空性变更也需要先删除约束，完成后按原约束名回加相同默认值。
                bool mustDropConstraint = defaultChanged
                    || ((typeChanged || nullableChanged) && (oldDefault is not null || constraint is not null));
                if (mustDropConstraint)
                {
                    if (string.IsNullOrEmpty(constraint))
                        throw new NotSupportedException($"{label}：找不到默认约束名称，可能使用旧式绑定默认值，未执行修改。");
                    scripts.Add($"ALTER TABLE {qualified} DROP CONSTRAINT {QuoteIdentifier(interpreter, constraint)}");
                }
                if (typeChanged || nullableChanged)
                    scripts.Add($"{alter} {newType} {(newCol.IsNullable ? "NULL" : "NOT NULL")}");
                if (mustDropConstraint && newDefault is not null)
                    scripts.Add($"ALTER TABLE {qualified} ADD {(constraint is null ? "" : $"CONSTRAINT {QuoteIdentifier(interpreter, constraint)} ")}DEFAULT ({newDefault}) FOR {col}");
                break;
            case DatabaseType.MySql:
                if (typeChanged || nullableChanged || commentChanged || charsetChanged)
                {
                    if (!CanModifyMySqlColumn(oldCol.ColumnExtra) || string.IsNullOrEmpty(oldCol.NativeColumnType))
                        throw new NotSupportedException($"{label}：此 MySQL 列含特殊属性，请使用完整的 MODIFY COLUMN DDL，以免丢失属性。");
                    string type = typeChanged ? newType : oldCol.NativeColumnType;
                    bool hasCharset = !string.IsNullOrEmpty(newCol.CharacterSet) &&
                        (!typeChanged || DatabaseInterpreter.Utility.DataTypeHelper.IsCharType(next.DataType, dialect)
                            || DatabaseInterpreter.Utility.DataTypeHelper.IsTextType(next.DataType));
                    string character = hasCharset
                        ? $" CHARACTER SET {QuoteIdentifier(interpreter, newCol.CharacterSet!)}"
                            + (string.IsNullOrEmpty(newCol.Collation) ? "" : $" COLLATE {QuoteIdentifier(interpreter, newCol.Collation)}")
                        : "";
                    scripts.Add($"ALTER TABLE {qualified} MODIFY COLUMN {col} {type}{character}" +
                        (newCol.IsNullable ? " NULL" : " NOT NULL") +
                        (newDefault is null ? "" : $" DEFAULT {newDefault}") +
                        $" COMMENT {MySqlLiteral(newCol.Comment)}");
                    return;
                }
                if (defaultChanged)
                    scripts.Add(newDefault is null ? $"{alter} DROP DEFAULT" : $"{alter} SET DEFAULT {newDefault}");
                break;
            case DatabaseType.Oracle:
                if (typeChanged || nullableChanged || defaultChanged)
                {
                    string parts = (typeChanged ? $" {newType}" : "")
                        + (defaultChanged ? $" DEFAULT {newDefault ?? "NULL"}" : "")
                        + (nullableChanged ? (newCol.IsNullable ? " NULL" : " NOT NULL") : "");
                    scripts.Add($"ALTER TABLE {qualified} MODIFY ({col}{parts})");
                }
                break;
            default:
                throw new NotSupportedException($"{label}：当前方言不支持在表设计器中修改现有列属性，不会自动重建表。");
        }

        if (commentChanged)
            AddComment(interpreter, scripts, table, newCol, newCol.Comment);
    }

    private static void AddComment(DbInterpreter interpreter, List<string> scripts, Table table, TableDesignColumn? column, string comment)
    {
        string tableName = QuoteTable(interpreter, table);
        string value = string.IsNullOrEmpty(comment) ? "NULL" : SqlLiteral(comment);
        switch (interpreter.DatabaseType)
        {
            case DatabaseType.Postgres:
            case DatabaseType.KingbaseES:
            case DatabaseType.Oracle:
                scripts.Add(column is null ? $"COMMENT ON TABLE {tableName} IS {value}"
                    : $"COMMENT ON COLUMN {tableName}.{QuoteIdentifier(interpreter, column.Name)} IS {value}");
                break;
            case DatabaseType.MySql when column is null:
                scripts.Add($"ALTER TABLE {tableName} COMMENT = {MySqlLiteral(comment)}");
                break;
            case DatabaseType.SqlServer:
                string schema = SqlLiteral(table.Schema ?? interpreter.DefaultSchema);
                string tableArg = SqlLiteral(table.Name);
                string levels = $"N'SCHEMA', N{schema}, N'TABLE', N{tableArg}";
                string minorId = "0";
                if (column is not null)
                {
                    string col = SqlLiteral(column.Name);
                    levels += $", N'COLUMN', N{col}";
                    minorId = $"COLUMNPROPERTY(OBJECT_ID(N{SqlLiteral(tableName)}), N{col}, 'ColumnId')";
                }
                string exists = $"EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 1 AND major_id = OBJECT_ID(N{SqlLiteral(tableName)}) AND minor_id = {minorId} AND name = N'MS_Description')";
                scripts.Add(string.IsNullOrEmpty(comment)
                    ? $"IF {exists} EXEC sys.sp_dropextendedproperty N'MS_Description', {levels}"
                    : $"IF {exists} EXEC sys.sp_updateextendedproperty N'MS_Description', N{value}, {levels}\nELSE EXEC sys.sp_addextendedproperty N'MS_Description', N{value}, {levels}");
                break;
            default:
                throw new NotSupportedException("当前方言不支持修改此注释。");
        }
    }

    private static bool IsIndexSame(TableDesignIndex a, TableDesignIndex b)
    {
        if (a.IsUnique != b.IsUnique
            || !string.Equals(a.IndexType, b.IndexType, StringComparison.OrdinalIgnoreCase)
            || !a.Columns.SequenceEqual(b.Columns, StringComparer.Ordinal)
            || !a.IncludedColumns.SequenceEqual(b.IncludedColumns, StringComparer.OrdinalIgnoreCase))
            return false;

        return a.Columns.All(c => a.DescendingColumns.Contains(c, StringComparer.OrdinalIgnoreCase)
            == b.DescendingColumns.Contains(c, StringComparer.OrdinalIgnoreCase));
    }

    private static bool IsForeignKeySame(TableDesignForeignKey a, TableDesignForeignKey b)
    {
        return string.Equals(NormalizeAction(a.UpdateAction), NormalizeAction(b.UpdateAction), StringComparison.Ordinal)
            && string.Equals(NormalizeAction(a.DeleteAction), NormalizeAction(b.DeleteAction), StringComparison.Ordinal)
            && string.Equals(a.ReferencedSchema, b.ReferencedSchema, StringComparison.Ordinal)
            && string.Equals(a.ReferencedTableName, b.ReferencedTableName, StringComparison.Ordinal)
            && a.Columns.Count == b.Columns.Count
            && a.Columns.Zip(b.Columns, (x, y) =>
                string.Equals(x.ColumnName, y.ColumnName, StringComparison.Ordinal)
                && string.Equals(x.ReferencedColumnName, y.ReferencedColumnName, StringComparison.Ordinal))
                .All(ok => ok);
    }

    private static string NormalizeAction(string? action)
    {
        string value = string.IsNullOrWhiteSpace(action) ? "NO ACTION" : action.Trim().ToUpperInvariant();
        return value is "NO ACTION" or "RESTRICT" or "CASCADE" or "SET NULL" or "SET DEFAULT"
            ? value
            : "NO ACTION";
    }

    private static void AddScript(List<string> scripts, Script script)
    {
        if (script is null)
            return;

        var content = script.Content;
        if (string.IsNullOrWhiteSpace(content))
            return;

        content = content.Trim();
        if (string.IsNullOrWhiteSpace(content) || content == ";")
            return;

        scripts.Add(content);
    }

    #endregion

    #region Model Mapping

    private static Table ToTable(TableDesignInfo design)
    {
        return new Table
        {
            Schema = design.Schema,
            Name = design.Name,
            Comment = design.Comment,
            IdentitySeed = design.IdentitySeed,
            IdentityIncrement = design.IdentityIncrement,
        };
    }

    private static TableColumn ToTableColumn(Table table, TableDesignColumn col)
    {
        return new TableColumn
        {
            Name = col.Name,
            Schema = table.Schema,
            TableName = table.Name,
            DataType = col.DataType,
            MaxLength = col.MaxLength,
            Precision = col.Precision,
            Scale = col.Scale,
            IsNullable = col.IsNullable,
            IsIdentity = col.IsIdentity,
            DefaultValue = string.IsNullOrWhiteSpace(col.DefaultValue) ? null : col.DefaultValue.Trim(),
            UseRawDefaultExpression = true,
            ComputeExp = col.ComputeExp,
            IsPersisted = col.IsComputedPersisted,
            CharacterSet = string.IsNullOrWhiteSpace(col.CharacterSet) ? null : col.CharacterSet.Trim(),
            Collation = string.IsNullOrWhiteSpace(col.Collation) ? null : col.Collation.Trim(),
            Comment = col.Comment,
        };
    }

    private static TablePrimaryKey ToPrimaryKey(TableDesignInfo design)
    {
        var pk = design.PrimaryKey ?? new TableDesignKey();
        return new TablePrimaryKey
        {
            Schema = design.Schema,
            TableName = design.Name,
            Name = string.IsNullOrEmpty(pk.Name) ? $"PK_{design.Name}" : pk.Name,
            Clustered = pk.Clustered,
            Columns = pk.Columns.Select(c => new IndexColumn { ColumnName = c }).ToList(),
        };
    }

    private static TableIndex ToIndex(TableDesignInfo design, TableDesignIndex idx)
    {
        return new TableIndex
        {
            Schema = design.Schema,
            TableName = design.Name,
            Name = idx.Name,
            IsUnique = string.IsNullOrWhiteSpace(idx.IndexType)
                ? idx.IsUnique
                : idx.IndexType.Equals("UNIQUE", StringComparison.OrdinalIgnoreCase) || idx.IsUnique,
            Type = string.IsNullOrWhiteSpace(idx.IndexType) ? null : idx.IndexType,
            Columns = idx.Columns.Select(c => new IndexColumn
            {
                ColumnName = c,
                IsDesc = idx.DescendingColumns.Contains(c, StringComparer.OrdinalIgnoreCase),
            })
            .Concat(idx.IncludedColumns.Select(c => new IndexColumn { ColumnName = c, IsInclude = true }))
            .ToList(),
        };
    }

    private static TableForeignKey ToForeignKey(TableDesignInfo design, TableDesignForeignKey fk)
    {
        return new TableForeignKey
        {
            Schema = design.Schema,
            TableName = design.Name,
            Name = fk.Name,
            ReferencedSchema = fk.ReferencedSchema,
            ReferencedTableName = fk.ReferencedTableName,
            UpdateCascade = fk.UpdateCascade,
            DeleteCascade = fk.DeleteCascade,
            UpdateAction = string.IsNullOrWhiteSpace(fk.UpdateAction) ? null : fk.UpdateAction.Trim().ToUpperInvariant(),
            DeleteAction = string.IsNullOrWhiteSpace(fk.DeleteAction) ? null : fk.DeleteAction.Trim().ToUpperInvariant(),
            Columns = fk.Columns.Select(c => new ForeignKeyColumn
            {
                ColumnName = c.ColumnName,
                ReferencedColumnName = c.ReferencedColumnName,
            }).ToList(),
        };
    }

    private static TableConstraint ToConstraint(TableDesignInfo design, TableDesignConstraint c)
    {
        return new TableConstraint
        {
            Schema = design.Schema,
            TableName = design.Name,
            Name = c.Name,
            Definition = c.Definition,
        };
    }

    #endregion

    private DbInterpreter CreateInterpreter(ConnectionItem connection, string? databaseOverride = null)
    {
        var dbType = ParseDatabaseType(connection.DatabaseType);

        var connectionInfo = ConnectionHelper.ToConnectionInfo(connection);
        connectionInfo.Database = string.IsNullOrEmpty(databaseOverride) ? connection.Database : databaseOverride;

        var option = new DbInterpreterOption
        {
            ObjectFetchMode = DatabaseObjectFetchMode.Details,
            ShowTextForGeometry = true,
        };

        return DbInterpreterHelper.GetDbInterpreter(dbType, connectionInfo, option);
    }

    private static DatabaseType ParseDatabaseType(string databaseType)
    {
        if (Enum.TryParse<DatabaseType>(databaseType, true, out var type))
            return type;
        return DatabaseType.Unknown;
    }
}
