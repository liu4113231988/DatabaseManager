using System.Text.RegularExpressions;
using DatabaseInterpreter.Model;

namespace DatabaseManager.AppCore.Services;

/// <summary>集中处理本轮工具窗口所需的方言标识符与只读 SQL 规则。</summary>
public static class SqlDialectHelper
{
    public static string QuoteQualifiedIdentifier(DatabaseType databaseType, string identifier)
        => string.Join('.', SplitQualifiedIdentifier(identifier).Select(part => QuoteIdentifier(databaseType, part)));

    /// <summary>按 SQL 词法拆分限定名，保留引号标识符内部的点号（如 "my.schema"."my.table"）。</summary>
    internal static string[] SplitQualifiedIdentifier(string? identifier)
    {
        var parts = new List<string>();
        if (string.IsNullOrWhiteSpace(identifier)) return parts.ToArray();

        var current = new System.Text.StringBuilder();
        bool hasToken = false;
        char quote = '\0';
        for (int i = 0; i < identifier.Length; i++)
        {
            char c = identifier[i];
            if (quote != '\0')
            {
                if (c == quote)
                {
                    if (i + 1 < identifier.Length && identifier[i + 1] == quote)
                    {
                        current.Append(quote);
                        i++;
                    }
                    else quote = '\0';
                }
                else if (quote == '[' && c == ']')
                {
                    if (i + 1 < identifier.Length && identifier[i + 1] == ']')
                    {
                        current.Append(']');
                        i++;
                    }
                    else quote = '\0';
                }
                else current.Append(c);
                hasToken = true;
                continue;
            }

            if (c is '"' or '`' or '[')
            {
                quote = c;
                hasToken = true;
                continue;
            }
            if (c == '.')
            {
                if (hasToken) parts.Add(current.ToString().Trim());
                current.Clear();
                hasToken = false;
                continue;
            }
            current.Append(c);
            hasToken = true;
        }
        if (hasToken) parts.Add(current.ToString().Trim());
        return parts.ToArray();
    }

    public static string QuoteIdentifier(DatabaseType databaseType, string identifier) => databaseType switch
    {
        DatabaseType.SqlServer => "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]",
        DatabaseType.MySql => "`" + identifier.Replace("`", "``", StringComparison.Ordinal) + "`",
        _ => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"",
    };

    public static string EscapeLiteral(string value)
        => (value ?? string.Empty).Replace("'", "''", StringComparison.Ordinal);
}

/// <summary>性能剖析仅允许执行单条只读 SELECT，避免把写入操作重复执行。</summary>
public static class SqlSafety
{
    private static readonly Regex SelectStatement = new(@"^SELECT\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SelectInto = new(@"\bINTO\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <returns>安全时返回 null；否则返回面向用户的拒绝原因。</returns>
    public static string? ValidateProfilerStatement(string sql)
    {
        var statement = (sql ?? string.Empty).Trim();
        if (statement.EndsWith(';'))
        {
            statement = statement[..^1].TrimEnd();
        }

        if (statement.Length == 0 || statement.Contains(';', StringComparison.Ordinal))
        {
            return "性能剖析仅支持一条只读 SELECT 语句。";
        }

        if (!SelectStatement.IsMatch(statement) || SelectInto.IsMatch(statement))
        {
            return "性能剖析仅支持不含 SELECT INTO 的只读 SELECT 语句，不能执行写入、DDL 或多语句脚本。";
        }

        return null;
    }
}
