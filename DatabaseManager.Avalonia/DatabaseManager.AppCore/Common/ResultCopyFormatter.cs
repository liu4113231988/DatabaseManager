using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DatabaseManager.AppCore.Models;

namespace DatabaseManager.AppCore.Common;

[JsonSourceGenerationOptions]
[JsonSerializable(typeof(string))]
internal partial class ResultCopyJsonContext : JsonSerializerContext;

/// <summary>查询结果网格"复制为"的目标格式。</summary>
public enum ResultCopyFormat
{
    Csv,
    Tsv,
    Json,
    Markdown,
    Insert,
}

/// <summary>
/// 查询结果"复制为格式"的纯文本格式化器（UI 无关）。
/// 输入为结果列名与行集合（QueryResultRow），输出可直接写入剪贴板的文本。
/// </summary>
public static class ResultCopyFormatter
{
    private const int MaxCapacityEstimate = 64 * 1024 * 1024;

    /// <summary>按指定格式把行集合格式化为文本。</summary>
    /// <param name="columns">列名（显示名）。</param>
    /// <param name="rows">行集合（取列索引位置的字符串值）。</param>
    /// <param name="tableName">INSERT 格式的目标表名（含 Schema 时传 Schema.Name）。</param>
    public static string Format(
        ResultCopyFormat format,
        IReadOnlyList<string> columns,
        IReadOnlyList<QueryResultRow> rows,
        string tableName = "TABLE_NAME")
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(rows);

        return format switch
        {
            ResultCopyFormat.Csv => FormatCsv(columns, rows),
            ResultCopyFormat.Tsv => FormatTsv(columns, rows),
            ResultCopyFormat.Json => FormatJson(columns, rows),
            ResultCopyFormat.Markdown => FormatMarkdown(columns, rows),
            ResultCopyFormat.Insert => FormatInsert(columns, rows, tableName),
            _ => throw new ArgumentOutOfRangeException(nameof(format)),
        };
    }

    /// <summary>粗略预估输出容量，避免 StringBuilder 在大量行时反复扩容。</summary>
    private static int EstimateCapacity(IReadOnlyList<string> columns, IReadOnlyList<QueryResultRow> rows, int perColumnOverhead)
    {
        long estimate = (long)(rows.Count + 1) * (columns.Count * (8L + perColumnOverhead) + 16);
        return (int)Math.Min(estimate, MaxCapacityEstimate);
    }

    private static string FormatCsv(IReadOnlyList<string> columns, IReadOnlyList<QueryResultRow> rows)
    {
        var sb = new StringBuilder(EstimateCapacity(columns, rows, 4));
        for (int i = 0; i < columns.Count; i++)
        {
            if (i > 0) sb.Append(',');
            AppendEscapedCsv(sb, columns[i]);
        }
        sb.AppendLine();
        for (int r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            for (int i = 0; i < columns.Count; i++)
            {
                if (i > 0) sb.Append(',');
                AppendEscapedCsv(sb, row[i]);
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static void AppendEscapedCsv(StringBuilder sb, string? value)
    {
        var text = value ?? string.Empty;
        if (text.Contains('"') || text.Contains(',') || text.Contains('\r') || text.Contains('\n'))
        {
            sb.Append('"');
            sb.Append(text.Replace("\"", "\"\""));
            sb.Append('"');
        }
        else
        {
            sb.Append(text);
        }
    }

    private static string FormatTsv(IReadOnlyList<string> columns, IReadOnlyList<QueryResultRow> rows)
    {
        // 制表符分隔：便于直接粘贴到 Excel；值内的制表符/换行替换为空格。
        var sb = new StringBuilder(EstimateCapacity(columns, rows, 4));
        for (int i = 0; i < columns.Count; i++)
        {
            if (i > 0) sb.Append('\t');
            sb.Append(columns[i]);
        }
        sb.AppendLine();
        for (int r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            for (int i = 0; i < columns.Count; i++)
            {
                if (i > 0) sb.Append('\t');
                AppendTsvCell(sb, row[i]);
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static void AppendTsvCell(StringBuilder sb, string? value)
    {
        var text = value ?? string.Empty;
        foreach (char c in text)
            sb.Append(c is '\t' or '\r' or '\n' ? ' ' : c);
    }

    private static string FormatJson(IReadOnlyList<string> columns, IReadOnlyList<QueryResultRow> rows)
    {
        // 列名与值统一走 JSON 字符串转义（值统一按字符串输出，避免类型猜测失真）。
        var sb = new StringBuilder(EstimateCapacity(columns, rows, 16) + 8);
        sb.Append('[').AppendLine();
        for (int r = 0; r < rows.Count; r++)
        {
            if (r > 0) sb.Append(',').AppendLine();
            var row = rows[r];
            sb.Append("  {");
            for (int i = 0; i < columns.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(JsonSerializer.Serialize(columns[i], ResultCopyJsonContext.Default.String))
                  .Append(": ")
                  .Append(JsonSerializer.Serialize(row[i] ?? string.Empty, ResultCopyJsonContext.Default.String));
            }
            sb.Append(" }");
        }
        sb.AppendLine().Append(']').AppendLine();
        return sb.ToString();
    }

    private static string FormatMarkdown(IReadOnlyList<string> columns, IReadOnlyList<QueryResultRow> rows)
    {
        var sb = new StringBuilder(EstimateCapacity(columns, rows, 8));
        sb.Append("| ");
        for (int i = 0; i < columns.Count; i++)
        {
            if (i > 0) sb.Append(" | ");
            AppendEscapedMarkdown(sb, columns[i]);
        }
        sb.AppendLine(" |");
        sb.Append("| ");
        for (int i = 0; i < columns.Count; i++)
        {
            if (i > 0) sb.Append(" | ");
            sb.Append("---");
        }
        sb.AppendLine(" |");
        for (int r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            sb.Append("| ");
            for (int i = 0; i < columns.Count; i++)
            {
                if (i > 0) sb.Append(" | ");
                AppendEscapedMarkdown(sb, row[i]);
            }
            sb.AppendLine(" |");
        }
        return sb.ToString();
    }

    private static void AppendEscapedMarkdown(StringBuilder sb, string? value)
    {
        var text = value ?? string.Empty;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '|') sb.Append("\\|");
            else if (c == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n') { sb.Append(' '); i++; }
                else sb.Append('\r');
            }
            else if (c == '\n') sb.Append(' ');
            else sb.Append(c);
        }
    }

    private static string FormatInsert(IReadOnlyList<string> columns, IReadOnlyList<QueryResultRow> rows, string tableName)
    {
        var sb = new StringBuilder(EstimateCapacity(columns, rows, 12));
        string columnList = string.Join(", ", columns);
        for (int r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            sb.Append($"INSERT INTO {tableName} ({columnList}) VALUES (");
            for (int i = 0; i < columns.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                AppendSqlLiteral(sb, row[i]);
            }
            sb.AppendLine(");");
        }
        return sb.ToString();
    }

    /// <summary>SQL 字面量：空值→NULL；可解析为数字→原样；否则单引号转义。</summary>
    private static void AppendSqlLiteral(StringBuilder sb, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            sb.Append("NULL");
            return;
        }
        if (double.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out _))
        {
            sb.Append(value);
            return;
        }
        sb.Append('\'').Append(value.Replace("'", "''")).Append('\'');
    }
}
