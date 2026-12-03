using System.Data.Common;
using System.Globalization;
using System.Text;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseInterpreter.Utility;
using DatabaseManager.AppCore.Models;

namespace DatabaseManager.AppCore.Services;

/// <summary>
/// 转换后数据校验：逐表比较行数，并可进一步比较与数据库方言无关的内容校验和。
/// 能力设计参考 DBConvertDB 的迁移校验思路（MIT License），
/// 实现基于本项目 <see cref="DbInterpreter"/> 与 SchemaInfo 模型重写，未复制其代码。
/// </summary>
internal sealed class ConvertVerifier
{
    private const string NullToken = "\u0001NULL";
    private const ulong FnvOffset = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;
    private const int MaxRowScan = 200_000;

    private readonly DbInterpreter _source;
    private readonly DbInterpreter _target;
    private readonly SchemaInfo _sourceSchema;
    private readonly IReadOnlyList<SchemaMappingInfo> _schemaMappings;
    private readonly ConvertVerifyMode _mode;
    private readonly Action<string>? _onFeedback;
    private readonly CancellationToken _cancellationToken;
    private readonly bool _emptyStringAsNull;

    public ConvertVerifier(
        DbInterpreter source,
        DbInterpreter target,
        SchemaInfo sourceSchema,
        IReadOnlyList<SchemaMappingInfo> schemaMappings,
        ConvertVerifyMode mode,
        Action<string>? onFeedback,
        CancellationToken cancellationToken)
    {
        _source = source;
        _target = target;
        _sourceSchema = sourceSchema;
        _schemaMappings = schemaMappings ?? Array.Empty<SchemaMappingInfo>();
        _mode = mode;
        _onFeedback = onFeedback;
        _cancellationToken = cancellationToken;

        // Oracle/达梦把空串当作 NULL，校验时保持同一语义，避免“看着不同其实相同”的误报。
        _emptyStringAsNull = target.DatabaseType is DatabaseType.Oracle or DatabaseType.DM;
    }

    public async Task<List<ConvertTableVerification>> VerifyAsync()
    {
        var results = new List<ConvertTableVerification>();

        if (_mode == ConvertVerifyMode.None || _sourceSchema.Tables.Count == 0)
        {
            return results;
        }

        var targetSchema = await _target.GetSchemaInfoAsync(new SchemaInfoFilter
        {
            DatabaseObjectType = DatabaseObjectType.Table | DatabaseObjectType.Column | DatabaseObjectType.PrimaryKey,
        });

        using var sourceConnection = _source.CreateConnection();
        using var targetConnection = _target.CreateConnection();

        await OpenAsync(sourceConnection);
        await OpenAsync(targetConnection);

        foreach (var sourceTable in _sourceSchema.Tables)
        {
            _cancellationToken.ThrowIfCancellationRequested();

            var entry = new ConvertTableVerification { SourceTable = DisplayName(sourceTable) };

            try
            {
                await VerifyTableAsync(sourceConnection, targetConnection, targetSchema, sourceTable, entry);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                entry.IsVerified = false;
                entry.Message = $"校验失败：{ex.Message}";
            }

            results.Add(entry);
            _onFeedback?.Invoke(FormatFeedback(entry));
        }

        return results;
    }

    private async Task VerifyTableAsync(
        DbConnection sourceConnection,
        DbConnection targetConnection,
        SchemaInfo targetSchema,
        Table sourceTable,
        ConvertTableVerification entry)
    {
        var targetTable = FindTargetTable(targetSchema, sourceTable);

        if (targetTable is null)
        {
            entry.IsSkipped = true;
            entry.Message = "目标库未找到同名表，跳过校验。";
            return;
        }

        entry.TargetTable = DisplayName(targetTable);

        var sourceColumns = GetTableColumns(_sourceSchema, sourceTable);
        var targetColumns = GetTableColumns(targetSchema, targetTable);
        var pairs = BuildColumnPairs(sourceColumns, targetColumns);

        if (pairs.Count == 0)
        {
            entry.IsSkipped = true;
            entry.Message = "源/目标没有可比较的公共列，跳过校验。";
            return;
        }

        string sourceRef = _source.GetQuotedDbObjectNameWithSchema(sourceTable);
        string targetRef = _target.GetQuotedDbObjectNameWithSchema(targetTable);

        entry.SourceRows = await CountAsync(sourceConnection, sourceRef);
        entry.TargetRows = await CountAsync(targetConnection, targetRef);

        if (entry.SourceRows != entry.TargetRows)
        {
            entry.Message = $"行数不一致：源 {entry.SourceRows}，目标 {entry.TargetRows}。";
            return;
        }

        if (_mode == ConvertVerifyMode.RowCount)
        {
            entry.IsVerified = true;
            entry.Message = $"行数一致（{entry.SourceRows} 行）。";
            return;
        }

        if (pairs.Any(pair => GetValueKind(pair.Target) == ValueKind.Unsupported))
        {
            entry.IsSkipped = true;
            entry.Message = $"行数一致（{entry.SourceRows} 行）；包含空间/复杂类型列，跳过内容校验。";
            return;
        }

        var orderColumns = GetOrderColumns(sourceTable, pairs);

        string sourceColumnsSql = string.Join(", ", pairs.Select(pair => _source.GetQuotedString(pair.Source.Name)));
        string targetColumnsSql = string.Join(", ", pairs.Select(pair => _target.GetQuotedString(pair.Target.Name)));

        // 行哈希按位累加，与行顺序无关，因此校验和查询不需要 ORDER BY。
        ulong sourceSum = await ComputeChecksumAsync(sourceConnection, $"SELECT {sourceColumnsSql} FROM {sourceRef}", pairs);
        ulong targetSum = await ComputeChecksumAsync(targetConnection, $"SELECT {targetColumnsSql} FROM {targetRef}", pairs);

        if (sourceSum == targetSum)
        {
            entry.IsVerified = true;
            entry.Message = $"行数与内容校验和一致（{entry.SourceRows} 行）。";
            return;
        }

        string detail = await FindFirstDifferenceAsync(
            sourceConnection,
            targetConnection,
            sourceRef,
            targetRef,
            pairs,
            orderColumns);

        entry.Message = $"内容校验和不一致（源 {sourceSum:X16} / 目标 {targetSum:X16}）。"
                        + (string.IsNullOrEmpty(detail) ? string.Empty : "；" + detail);
    }

    private async Task<long> CountAsync(DbConnection connection, string tableReference)
    {
        using var command = CreateCommand(connection, $"SELECT COUNT(*) FROM {tableReference}");
        object? value = await command.ExecuteScalarAsync(_cancellationToken);
        return value is null or DBNull ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private async Task<ulong> ComputeChecksumAsync(
        DbConnection connection,
        string sql,
        IReadOnlyList<ColumnPair> columns)
    {
        using var command = CreateCommand(connection, sql);
        using DbDataReader reader = await command.ExecuteReaderAsync(_cancellationToken);

        ulong sum = 0;
        object?[] values = new object?[columns.Count];

        while (await reader.ReadAsync(_cancellationToken))
        {
            for (int i = 0; i < columns.Count; i++)
            {
                values[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            sum = unchecked(sum + HashRow(values, columns));
        }

        return sum;
    }

    private ulong HashRow(IReadOnlyList<object?> values, IReadOnlyList<ColumnPair> columns)
    {
        ulong hash = FnvOffset;

        for (int i = 0; i < columns.Count; i++)
        {
            ValueKind kind = GetValueKind(columns[i].Target);
            object? value = values[i];

            if (kind == ValueKind.Binary && value is byte[] bytes)
            {
                foreach (byte b in bytes)
                {
                    hash ^= b;
                    hash *= FnvPrime;
                }
            }
            else
            {
                string normalized = NormalizeValue(value, columns[i].Target, kind);
                foreach (byte b in Encoding.UTF8.GetBytes(normalized))
                {
                    hash ^= b;
                    hash *= FnvPrime;
                }
            }

            hash ^= 0x02;
            hash *= FnvPrime;
        }

        return hash;
    }

    private async Task<string> FindFirstDifferenceAsync(
        DbConnection sourceConnection,
        DbConnection targetConnection,
        string sourceRef,
        string targetRef,
        IReadOnlyList<ColumnPair> columns,
        IReadOnlyList<OrderColumn> orderColumns)
    {
        if (orderColumns.Count == 0)
        {
            return "无主键，无法逐行定位差异";
        }

        string sourceColumnsSql = string.Join(", ", columns.Select(pair => _source.GetQuotedString(pair.Source.Name)));
        string targetColumnsSql = string.Join(", ", columns.Select(pair => _target.GetQuotedString(pair.Target.Name)));
        string sourceOrderBy = " ORDER BY " + string.Join(", ", orderColumns.Select(order => _source.GetQuotedString(order.SourceName)));
        string targetOrderBy = " ORDER BY " + string.Join(", ", orderColumns.Select(order => _target.GetQuotedString(order.TargetName)));

        using var sourceCommand = CreateCommand(sourceConnection, $"SELECT {sourceColumnsSql} FROM {sourceRef}{sourceOrderBy}");
        using var targetCommand = CreateCommand(targetConnection, $"SELECT {targetColumnsSql} FROM {targetRef}{targetOrderBy}");
        using DbDataReader sourceReader = await sourceCommand.ExecuteReaderAsync(_cancellationToken);
        using DbDataReader targetReader = await targetCommand.ExecuteReaderAsync(_cancellationToken);

        var keyIndexes = orderColumns
            .Select(order => columns.ToList().FindIndex(pair =>
                Same(pair.Source.Name, order.SourceName)))
            .Where(index => index >= 0)
            .ToList();

        object?[] sourceValues = new object?[columns.Count];
        object?[] targetValues = new object?[columns.Count];

        long rowNumber = 0;

        while (await sourceReader.ReadAsync(_cancellationToken) && await targetReader.ReadAsync(_cancellationToken))
        {
            rowNumber++;

            if (rowNumber > MaxRowScan)
            {
                return $"前 {MaxRowScan} 行未发现差异，请按主键区间分批校验";
            }

            for (int i = 0; i < columns.Count; i++)
            {
                sourceValues[i] = sourceReader.IsDBNull(i) ? null : sourceReader.GetValue(i);
                targetValues[i] = targetReader.IsDBNull(i) ? null : targetReader.GetValue(i);
            }

            for (int i = 0; i < columns.Count; i++)
            {
                ValueKind kind = GetValueKind(columns[i].Target);
                string sourceValue = NormalizeValue(sourceValues[i], columns[i].Target, kind);
                string targetValue = NormalizeValue(targetValues[i], columns[i].Target, kind);

                if (sourceValue != targetValue)
                {
                    var builder = new StringBuilder();
                    builder.Append("第 ").Append(rowNumber).Append(" 行不一致，主键 ");

                    foreach (int keyIndex in keyIndexes)
                    {
                        builder.Append(columns[keyIndex].Source.Name)
                            .Append('=')
                            .Append(Truncate(NormalizeValue(sourceValues[keyIndex], columns[keyIndex].Source, GetValueKind(columns[keyIndex].Source))))
                            .Append(' ');
                    }

                    builder.Append("，列 ").Append(columns[i].Source.Name)
                        .Append("：源 ").Append(Truncate(sourceValue))
                        .Append(" / 目标 ").Append(Truncate(targetValue));

                    return builder.ToString();
                }
            }
        }

        if (await sourceReader.ReadAsync(_cancellationToken) || await targetReader.ReadAsync(_cancellationToken))
        {
            return "排序后行集不同";
        }

        return string.Empty;
    }

    private DbCommand CreateCommand(DbConnection connection, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;

        if (DbInterpreter.Setting.CommandTimeout > 0)
        {
            command.CommandTimeout = DbInterpreter.Setting.CommandTimeout;
        }

        return command;
    }

    private static async Task OpenAsync(DbConnection connection)
    {
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync();
        }
    }

    private static List<TableColumn> GetTableColumns(SchemaInfo schemaInfo, Table table)
    {
        return schemaInfo.TableColumns
            .Where(column => string.Equals(column.TableName, table.Name, StringComparison.OrdinalIgnoreCase)
                             && Same(column.Schema, table.Schema))
            .OrderBy(column => column.Order)
            .ToList();
    }

    private static List<ColumnPair> BuildColumnPairs(
        IReadOnlyList<TableColumn> sourceColumns,
        IReadOnlyList<TableColumn> targetColumns)
    {
        var pairs = new List<ColumnPair>();

        foreach (var sourceColumn in sourceColumns)
        {
            if (sourceColumn.IsComputed)
            {
                continue;
            }

            var targetColumn = targetColumns.FirstOrDefault(column =>
                string.Equals(column.Name, sourceColumn.Name, StringComparison.OrdinalIgnoreCase));

            // 生成列由目标库自行计算，不参与搬运，也不参与内容校验。
            if (targetColumn is null || targetColumn.IsComputed)
            {
                continue;
            }

            pairs.Add(new ColumnPair(sourceColumn, targetColumn));
        }

        return pairs;
    }

    private List<OrderColumn> GetOrderColumns(Table sourceTable, IReadOnlyList<ColumnPair> pairs)
    {
        var primaryKey = _sourceSchema.TablePrimaryKeys.FirstOrDefault(key =>
            string.Equals(key.TableName, sourceTable.Name, StringComparison.OrdinalIgnoreCase)
            && Same(key.Schema, sourceTable.Schema));

        if (primaryKey is null)
        {
            return new List<OrderColumn>();
        }

        var result = new List<OrderColumn>();

        foreach (var keyColumn in primaryKey.Columns.OrderBy(column => column.Order))
        {
            var pair = pairs.FirstOrDefault(item =>
                string.Equals(item.Source.Name, keyColumn.ColumnName, StringComparison.OrdinalIgnoreCase));

            if (pair is null)
            {
                return new List<OrderColumn>();
            }

            result.Add(new OrderColumn(pair.Source.Name, pair.Target.Name));
        }

        return result;
    }

    private Table? FindTargetTable(SchemaInfo targetSchema, Table sourceTable)
    {
        string? mappedSchema = null;

        var mapping = _schemaMappings.FirstOrDefault(item =>
            string.Equals(item.SourceSchema, sourceTable.Schema ?? string.Empty, StringComparison.OrdinalIgnoreCase));

        if (mapping is null && string.IsNullOrEmpty(sourceTable.Schema))
        {
            mapping = _schemaMappings.FirstOrDefault(item =>
                string.IsNullOrWhiteSpace(item.SourceSchema)
                && !string.IsNullOrWhiteSpace(item.TargetSchema));
        }

        if (!string.IsNullOrWhiteSpace(mapping?.TargetSchema))
        {
            mappedSchema = mapping.TargetSchema;
        }

        if (mappedSchema is not null)
        {
            var exact = targetSchema.Tables.FirstOrDefault(table =>
                string.Equals(table.Name, sourceTable.Name, StringComparison.OrdinalIgnoreCase)
                && Same(table.Schema, mappedSchema));

            if (exact is not null)
            {
                return exact;
            }
        }

        var candidates = targetSchema.Tables
            .Where(table => string.Equals(table.Name, sourceTable.Name, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return candidates.FirstOrDefault(table => Same(table.Schema, sourceTable.Schema))
               ?? candidates.FirstOrDefault();
    }

    private static ValueKind GetValueKind(TableColumn column)
    {
        string dataType = (column.DataType ?? string.Empty).ToLowerInvariant();
        string baseType = dataType.Split('(')[0].Split(' ')[0].Trim();

        if (column.IsUserDefined
            || DataTypeHelper.IsGeometryType(dataType)
            || DataTypeHelper.IsSpecialDataType(dataType)
            || baseType is "json" or "jsonb" or "xml" or "geometry" or "geography" or "hierarchyid" or "array")
        {
            return ValueKind.Unsupported;
        }

        if (baseType is "bit" or "bool" or "boolean")
        {
            return ValueKind.Boolean;
        }

        if (baseType is "tinyint" or "smallint" or "mediumint" or "int" or "integer"
            or "bigint" or "int2" or "int4" or "int8" or "serial" or "smallserial" or "bigserial")
        {
            return ValueKind.Integer;
        }

        if (baseType is "decimal" or "numeric" or "number" or "money" or "smallmoney" or "dec")
        {
            return ValueKind.Decimal;
        }

        if (baseType is "float" or "real" or "double" or "binary_double" or "binary_float")
        {
            return ValueKind.Float;
        }

        if (baseType is "datetime" or "datetime2" or "smalldatetime" or "timestamp" or "timestamptz")
        {
            return ValueKind.DateTime;
        }

        if (baseType == "date")
        {
            return ValueKind.Date;
        }

        if (baseType is "time" or "timetz")
        {
            return ValueKind.Time;
        }

        if (baseType is "binary" or "varbinary" or "blob" or "bytea" or "raw"
            or "longblob" or "mediumblob" or "tinyblob" or "image")
        {
            return ValueKind.Binary;
        }

        if (baseType is "uuid" or "uniqueidentifier")
        {
            return ValueKind.Guid;
        }

        return ValueKind.String;
    }

    private string NormalizeValue(object? value, TableColumn column, ValueKind kind)
    {
        if (value is null or DBNull)
        {
            return NullToken;
        }

        if (_emptyStringAsNull && value is string empty && empty.Length == 0)
        {
            return NullToken;
        }

        try
        {
            return kind switch
            {
                ValueKind.Boolean => NormalizeBoolean(value),
                ValueKind.Integer => ToDecimal(value).ToString("0", CultureInfo.InvariantCulture),
                ValueKind.Decimal => NormalizeDecimal(value, column),
                ValueKind.Float => Convert.ToDouble(value, CultureInfo.InvariantCulture).ToString("G15", CultureInfo.InvariantCulture),
                ValueKind.Date => ToDateTime(value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ValueKind.DateTime => FormatDateTime(ToDateTime(value), column),
                ValueKind.Time => FormatTime(ToTimeSpan(value), column),
                ValueKind.Binary => value is byte[] bytes ? Convert.ToHexString(bytes) : Convert.ToString(value, CultureInfo.InvariantCulture) ?? NullToken,
                ValueKind.Guid => Guid.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), out var guid)
                    ? guid.ToString("D")
                    : Convert.ToString(value, CultureInfo.InvariantCulture) ?? NullToken,
                _ => NormalizeString(value),
            };
        }
        catch
        {
            // 个别驱动会返回方言特有的字符串/结构，退化为字符串比较，避免整表校验中断。
            return NormalizeString(value);
        }
    }

    private static string NormalizeBoolean(object value)
    {
        if (value is bool flag)
        {
            return flag ? "1" : "0";
        }

        string text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        text = text.Trim().ToLowerInvariant();

        if (text is "1" or "true" or "t" or "yes" or "y")
        {
            return "1";
        }

        if (text is "0" or "false" or "f" or "no" or "n" or "")
        {
            return "0";
        }

        return ToDecimal(value) == 0 ? "0" : "1";
    }

    private static string NormalizeDecimal(object value, TableColumn column)
    {
        decimal number = ToDecimal(value);
        int scale = (int)(column.Scale ?? 0);

        if (scale is > 0 and <= 28)
        {
            number = decimal.Round(number, scale, MidpointRounding.AwayFromZero);
            return number.ToString("F" + scale, CultureInfo.InvariantCulture);
        }

        return number.ToString("0.############################", CultureInfo.InvariantCulture);
    }

    private static string NormalizeString(object value)
    {
        if (value is byte[] bytes)
        {
            return Convert.ToHexString(bytes);
        }

        if (value is DateTime dateTime)
        {
            return dateTime.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture);
        }

        if (value is bool flag)
        {
            return flag ? "1" : "0";
        }

        return Convert.ToString(value, CultureInfo.InvariantCulture) ?? NullToken;
    }

    private static string FormatDateTime(DateTime value, TableColumn column)
    {
        int precision = GetFractionPrecision(column);
        string text = value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

        if (precision <= 0)
        {
            return text;
        }

        return text + "." + value.ToString("fffffff", CultureInfo.InvariantCulture)[..Math.Min(precision, 7)];
    }

    private static string FormatTime(TimeSpan value, TableColumn column)
    {
        int precision = GetFractionPrecision(column);
        string text = value.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);

        if (precision <= 0)
        {
            return text;
        }

        return text + "." + value.ToString(@"fffffff", CultureInfo.InvariantCulture)[..Math.Min(precision, 7)];
    }

    private static int GetFractionPrecision(TableColumn column)
    {
        long? precision = column.Scale ?? column.Precision;
        return precision.HasValue ? (int)Math.Clamp(precision.Value, 0, 7) : 7;
    }

    private static decimal ToDecimal(object value)
    {
        return value switch
        {
            decimal number => number,
            byte number => number,
            sbyte number => number,
            short number => number,
            ushort number => number,
            int number => number,
            uint number => number,
            long number => number,
            ulong number => number,
            float number => (decimal)number,
            double number => (decimal)number,
            bool flag => flag ? 1m : 0m,
            _ => decimal.Parse(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "0",
                NumberStyles.Any, CultureInfo.InvariantCulture),
        };
    }

    private static DateTime ToDateTime(object value)
    {
        if (value is DateTime dateTime)
        {
            return dateTime;
        }

        if (value is DateTimeOffset offset)
        {
            return offset.DateTime;
        }

        string text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return parsed;
        }

        throw new FormatException($"无法解析日期时间：{text}");
    }

    private static TimeSpan ToTimeSpan(object value)
    {
        if (value is TimeSpan timeSpan)
        {
            return timeSpan;
        }

        if (value is DateTime dateTime)
        {
            return dateTime.TimeOfDay;
        }

        string text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

        if (TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        throw new FormatException($"无法解析时间：{text}");
    }

    private static string Truncate(string value)
    {
        if (value == NullToken)
        {
            return "NULL";
        }

        return value.Length <= 80 ? $"'{value}'" : $"'{value[..80]}...'";
    }

    private static string DisplayName(Table table)
    {
        return string.IsNullOrEmpty(table.Schema) ? table.Name : $"{table.Schema}.{table.Name}";
    }

    private static string FormatFeedback(ConvertTableVerification entry)
    {
        string status = entry.IsVerified ? "一致" : entry.IsSkipped ? "跳过" : "不一致";
        return $"校验 {entry.SourceTable}：源 {entry.SourceRows} 行 / 目标 {entry.TargetRows} 行，{status}。{entry.Message}";
    }

    private static bool Same(string? left, string? right)
    {
        return string.Equals(left ?? string.Empty, right ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record ColumnPair(TableColumn Source, TableColumn Target);

    private sealed record OrderColumn(string SourceName, string TargetName);

    private enum ValueKind
    {
        String,
        Boolean,
        Integer,
        Decimal,
        Float,
        Date,
        DateTime,
        Time,
        Binary,
        Guid,
        Unsupported,
    }
}
