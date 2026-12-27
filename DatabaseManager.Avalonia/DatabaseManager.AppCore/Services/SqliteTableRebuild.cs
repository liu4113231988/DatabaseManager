using System;
using System.Collections.Generic;
using System.Text;

namespace DatabaseManager.AppCore.Services;

/// <summary>
/// SQLite 表重建所需的原始 DDL 解析工具：保留设计器元数据未表达的未命名唯一约束、
/// 列排序规则与表选项，并在同批重命名时改写触发器定义中的目标表名。
/// </summary>
internal static class SqliteTableRebuild
{
    internal const string TempTablePrefix = "__dbm_rebuild_";

    internal sealed class OriginalTableInfo
    {
        public Dictionary<string, string> ColumnCollations { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> UnnamedUniqueConstraints { get; } = new();
        public string TableOptions { get; set; } = string.Empty;
    }

    internal static OriginalTableInfo ParseOriginalTable(string? definition)
    {
        var info = new OriginalTableInfo();
        if (string.IsNullOrWhiteSpace(definition))
            return info;
        if (!TryGetDefinitionBody(definition, out string body, out string suffix))
            return info;

        info.TableOptions = CleanTableOptions(suffix);
        foreach (string rawSegment in SplitTopLevelSegments(body))
        {
            string segment = rawSegment.Trim();
            if (segment.Length == 0)
                continue;

            bool quotedStart = segment[0] is '"' or '`' or '[';
            string firstWord = quotedStart ? string.Empty : ReadWord(segment, 0, out _);
            if (IsKeyword(firstWord, "CONSTRAINT"))
                continue;

            if (IsKeyword(firstWord, "UNIQUE"))
            {
                info.UnnamedUniqueConstraints.Add(segment);
                continue;
            }
            if (IsKeyword(firstWord, "PRIMARY") || IsKeyword(firstWord, "CHECK") || IsKeyword(firstWord, "FOREIGN"))
                continue;

            string columnName = ReadIdentifier(segment, 0, out int nameEnd);
            if (columnName.Length == 0)
                continue;
            ScanColumnConstraints(segment, nameEnd, columnName, info);
        }
        return info;
    }

    internal static string QuoteIdentifier(string name) =>
        "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    internal static string RetargetTriggerDefinition(string definition, string oldTableName, string newTableName)
    {
        if (string.IsNullOrEmpty(definition) || string.IsNullOrEmpty(oldTableName)
            || string.Equals(oldTableName, newTableName, StringComparison.OrdinalIgnoreCase))
        {
            return definition;
        }

        var builder = new StringBuilder(definition.Length + 16);
        string lastKeyword = string.Empty;
        int index = 0;
        while (index < definition.Length)
        {
            char c = definition[index];
            char next = index + 1 < definition.Length ? definition[index + 1] : '\0';

            if (c == '\'')
            {
                int end = SkipQuoted(definition, index, '\'');
                builder.Append(definition, index, end - index);
                index = end;
                lastKeyword = string.Empty;
                continue;
            }
            if (c is '"' or '`' or '[')
            {
                int end = SkipQuoted(definition, index, c);
                string content = UnquoteIdentifier(definition, index, end);
                if (string.Equals(content, oldTableName, StringComparison.OrdinalIgnoreCase)
                    && IsTablePositionKeyword(lastKeyword))
                {
                    builder.Append(QuoteIdentifier(newTableName));
                }
                else
                {
                    builder.Append(definition, index, end - index);
                }
                index = end;
                lastKeyword = string.Empty;
                continue;
            }
            if (c == '-' && next == '-')
            {
                int end = definition.IndexOf('\n', index);
                end = end < 0 ? definition.Length : end + 1;
                builder.Append(definition, index, end - index);
                index = end;
                continue;
            }
            if (c == '/' && next == '*')
            {
                int end = definition.IndexOf("*/", index + 2, StringComparison.Ordinal);
                end = end < 0 ? definition.Length : end + 2;
                builder.Append(definition, index, end - index);
                index = end;
                continue;
            }
            if (IsIdentifierStart(c))
            {
                int start = index;
                index++;
                while (index < definition.Length && IsIdentifierPart(definition[index]))
                    index++;
                string word = definition.Substring(start, index - start);
                if (IsTablePositionKeyword(word))
                {
                    lastKeyword = word.ToUpperInvariant();
                    builder.Append(word);
                }
                else if (IsConflictModifier(word) && IsTablePositionKeyword(lastKeyword))
                {
                    builder.Append(word);
                }
                else if (string.Equals(word, oldTableName, StringComparison.OrdinalIgnoreCase)
                    && IsTablePositionKeyword(lastKeyword))
                {
                    builder.Append(QuoteIdentifier(newTableName));
                    lastKeyword = string.Empty;
                }
                else
                {
                    builder.Append(word);
                    lastKeyword = string.Empty;
                }
                continue;
            }

            if (!char.IsWhiteSpace(c))
                lastKeyword = string.Empty;
            builder.Append(c);
            index++;
        }
        return builder.ToString();
    }

    private static void ScanColumnConstraints(string segment, int startIndex, string columnName, OriginalTableInfo info)
    {
        int depth = 0;
        bool pendingConstraintName = false;
        int index = startIndex;
        while (index < segment.Length)
        {
            char c = segment[index];
            char next = index + 1 < segment.Length ? segment[index + 1] : '\0';
            if (c == '\'')
            {
                index = SkipQuoted(segment, index, '\'');
                continue;
            }
            if (c is '"' or '`' or '[')
            {
                index = SkipQuoted(segment, index, c);
                continue;
            }
            if (c == '-' && next == '-')
            {
                int end = segment.IndexOf('\n', index);
                index = end < 0 ? segment.Length : end + 1;
                continue;
            }
            if (c == '/' && next == '*')
            {
                int end = segment.IndexOf("*/", index + 2, StringComparison.Ordinal);
                index = end < 0 ? segment.Length : end + 2;
                continue;
            }
            if (c == '(')
            {
                depth++;
                index++;
                continue;
            }
            if (c == ')')
            {
                depth = Math.Max(0, depth - 1);
                index++;
                continue;
            }
            if (depth > 0 || !IsIdentifierStart(c))
            {
                index++;
                continue;
            }

            string word = ReadWord(segment, index, out int wordEnd);
            index = wordEnd;
            if (IsKeyword(word, "CONSTRAINT"))
            {
                pendingConstraintName = true;
                continue;
            }
            if (IsKeyword(word, "COLLATE"))
            {
                while (index < segment.Length && char.IsWhiteSpace(segment[index]))
                    index++;
                if (index < segment.Length)
                {
                    int tokenEnd = index;
                    if (segment[tokenEnd] is '"' or '`' or '[')
                        tokenEnd = SkipQuoted(segment, tokenEnd, segment[tokenEnd]);
                    else
                        tokenEnd = ReadWord(segment, tokenEnd, out _).Length + tokenEnd;
                    if (tokenEnd > index)
                        info.ColumnCollations[columnName] = segment.Substring(index, tokenEnd - index);
                    index = tokenEnd;
                }
                pendingConstraintName = false;
                continue;
            }
            if (IsKeyword(word, "UNIQUE"))
            {
                if (!pendingConstraintName)
                    info.UnnamedUniqueConstraints.Add($"UNIQUE ({QuoteIdentifier(columnName)})");
                pendingConstraintName = false;
                continue;
            }
            if (IsKeyword(word, "CHECK") || IsKeyword(word, "PRIMARY") || IsKeyword(word, "REFERENCES"))
            {
                pendingConstraintName = false;
            }
        }
    }

    private static bool TryGetDefinitionBody(string definition, out string body, out string suffix)
    {
        body = string.Empty;
        suffix = string.Empty;
        int open = -1;
        for (int i = 0; i < definition.Length; i++)
        {
            char c = definition[i];
            if (c == '\'')
            {
                i = SkipQuoted(definition, i, '\'') - 1;
                continue;
            }
            if (c is '"' or '`' or '[')
            {
                i = SkipQuoted(definition, i, c) - 1;
                continue;
            }
            if (c == '(')
            {
                open = i;
                break;
            }
        }
        if (open < 0)
            return false;

        int depth = 0;
        for (int i = open; i < definition.Length; i++)
        {
            char c = definition[i];
            if (c == '\'')
            {
                i = SkipQuoted(definition, i, '\'') - 1;
                continue;
            }
            if (c is '"' or '`' or '[')
            {
                i = SkipQuoted(definition, i, c) - 1;
                continue;
            }
            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
                if (depth == 0)
                {
                    body = definition.Substring(open + 1, i - open - 1);
                    suffix = definition.Substring(i + 1);
                    return true;
                }
            }
        }
        return false;
    }

    private static List<string> SplitTopLevelSegments(string body)
    {
        var segments = new List<string>();
        int depth = 0;
        int start = 0;
        for (int i = 0; i < body.Length; i++)
        {
            char c = body[i];
            if (c == '\'')
            {
                i = SkipQuoted(body, i, '\'') - 1;
                continue;
            }
            if (c is '"' or '`' or '[')
            {
                i = SkipQuoted(body, i, c) - 1;
                continue;
            }
            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (c == ',' && depth == 0)
            {
                segments.Add(body.Substring(start, i - start));
                start = i + 1;
            }
        }
        segments.Add(body.Substring(start));
        return segments;
    }

    private static string CleanTableOptions(string suffix)
    {
        string options = suffix.Trim();
        while (options.EndsWith(';'))
            options = options[..^1].TrimEnd();
        return options;
    }

    private static int SkipQuoted(string text, int index, char quote)
    {
        char close = quote == '[' ? ']' : quote;
        int i = index + 1;
        while (i < text.Length)
        {
            if (text[i] == close)
            {
                if (quote != '[' && i + 1 < text.Length && text[i + 1] == close)
                {
                    i += 2;
                    continue;
                }
                return i + 1;
            }
            i++;
        }
        return text.Length;
    }

    private static string ReadIdentifier(string text, int index, out int end)
    {
        end = index;
        if (index >= text.Length)
            return string.Empty;
        if (text[index] is '"' or '`' or '[')
        {
            end = SkipQuoted(text, index, text[index]);
            return UnquoteIdentifier(text, index, end);
        }
        if (!IsIdentifierStart(text[index]))
            return string.Empty;
        end = index + 1;
        while (end < text.Length && IsIdentifierPart(text[end]))
            end++;
        return text.Substring(index, end - index);
    }

    private static string UnquoteIdentifier(string text, int index, int end)
    {
        if (end <= index + 1)
            return string.Empty;
        char quote = text[index];
        char close = quote == '[' ? ']' : quote;
        int innerLength = end - index - 2;
        if (innerLength <= 0)
            return string.Empty;
        string inner = text.Substring(index + 1, innerLength);
        return quote == '[' ? inner : inner.Replace(new string(close, 2), close.ToString(), StringComparison.Ordinal);
    }

    private static string ReadWord(string text, int index, out int end)
    {
        end = index;
        if (index >= text.Length || !IsIdentifierStart(text[index]))
            return string.Empty;
        end = index + 1;
        while (end < text.Length && IsIdentifierPart(text[end]))
            end++;
        return text.Substring(index, end - index);
    }

    private static bool IsKeyword(string word, string keyword) =>
        word.Length == keyword.Length && string.Equals(word, keyword, StringComparison.OrdinalIgnoreCase);

    private static bool IsTablePositionKeyword(string keyword) =>
        keyword is "ON" or "UPDATE" or "FROM" or "INTO" or "JOIN" or "TABLE";

    private static bool IsConflictModifier(string word) =>
        word.Equals("OR", StringComparison.OrdinalIgnoreCase)
        || word.Equals("IGNORE", StringComparison.OrdinalIgnoreCase)
        || word.Equals("ABORT", StringComparison.OrdinalIgnoreCase)
        || word.Equals("FAIL", StringComparison.OrdinalIgnoreCase)
        || word.Equals("REPLACE", StringComparison.OrdinalIgnoreCase)
        || word.Equals("ROLLBACK", StringComparison.OrdinalIgnoreCase);

    private static bool IsIdentifierStart(char c) =>
        char.IsLetter(c) || c == '_' || c >= 128;

    private static bool IsIdentifierPart(char c) =>
        char.IsLetterOrDigit(c) || c == '_' || c == '$' || c >= 128;
}
