using DatabaseConverter.Model;
using DatabaseInterpreter.Model;
using SqlAnalyser.Model;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace DatabaseConverter.Core
{
    /// <summary>
    /// 触发器语义校验。触发器跨库不能只做文本替换：T-SQL 的 inserted/deleted 是整批行的伪表，
    /// PostgreSQL/MySQL 的 NEW/OLD 只描述当前行，SQL Server 也没有 BEFORE 触发器。
    /// 无法保持触发时机与可见行集时必须明确报错，不能生成"能建但语义已变"的触发器。
    /// </summary>
    internal static class TriggerCompatibility
    {
        /// <summary>
        /// MySQL 语法包不把触发器里的 <c>NEW.col</c>/<c>OLD.col</c> 当成合法列引用，
        /// 会在 <c>SET NEW.col = ...</c>、<c>VALUES (NEW.col)</c> 等位置直接报语法错误。
        /// 这里在解析前把记录名包成反引号标识符（`` `NEW`.`col` ``），让语法树能完整建立；
        /// 生成阶段再把记录名还原成目标的 NEW/OLD（见 ScriptTokenProcessor 的触发器列处理）。
        /// 只改写代码区，字符串、注释和已有的反引号标识符保持原样。
        /// </summary>
        public static string PreprocessMySqlTriggerDefinition(string definition)
        {
            if (string.IsNullOrEmpty(definition))
                return definition;

            var builder = new StringBuilder(definition.Length + 16);
            int index = 0;

            while (index < definition.Length)
            {
                char current = definition[index];

                if (current is '\'' or '"' or '`')
                {
                    int end = SkipQuoted(definition, index);
                    builder.Append(definition, index, end - index);
                    index = end;
                    continue;
                }

                if (current == '#' || (current == '-' && index + 1 < definition.Length && definition[index + 1] == '-'))
                {
                    int end = definition.IndexOf('\n', index);
                    if (end < 0)
                        end = definition.Length;
                    builder.Append(definition, index, end - index);
                    index = end;
                    continue;
                }

                if (current == '/' && index + 1 < definition.Length && definition[index + 1] == '*')
                {
                    int close = definition.IndexOf("*/", index + 2, StringComparison.Ordinal);
                    int end = close < 0 ? definition.Length : close + 2;
                    builder.Append(definition, index, end - index);
                    index = end;
                    continue;
                }

                if (IsIdentifierStart(current))
                {
                    int wordEnd = index + 1;

                    while (wordEnd < definition.Length && IsIdentifierPart(definition[wordEnd]))
                        wordEnd++;

                    string word = definition.Substring(index, wordEnd - index);

                    if (word.Equals("NEW", StringComparison.OrdinalIgnoreCase)
                        || word.Equals("OLD", StringComparison.OrdinalIgnoreCase))
                    {
                        int dot = SkipWhitespace(definition, wordEnd);

                        if (dot < definition.Length && definition[dot] == '.')
                        {
                            int columnStart = SkipWhitespace(definition, dot + 1);

                            if (columnStart < definition.Length
                                && (IsIdentifierStart(definition[columnStart]) || definition[columnStart] == '`'))
                            {
                                int columnEnd;
                                string columnText;

                                if (definition[columnStart] == '`')
                                {
                                    columnEnd = SkipQuoted(definition, columnStart);
                                    columnText = definition.Substring(columnStart, columnEnd - columnStart);
                                }
                                else
                                {
                                    columnEnd = columnStart + 1;
                                    while (columnEnd < definition.Length && IsIdentifierPart(definition[columnEnd]))
                                        columnEnd++;
                                    columnText = "`" + definition.Substring(columnStart, columnEnd - columnStart) + "`";
                                }

                                builder.Append('`').Append(word).Append("`.");
                                builder.Append(columnText);
                                index = columnEnd;
                                continue;
                            }
                        }
                    }

                    builder.Append(definition, index, wordEnd - index);
                    index = wordEnd;
                    continue;
                }

                builder.Append(current);
                index++;
            }

            return builder.ToString();
        }

        private static int SkipWhitespace(string text, int index)
        {
            while (index < text.Length && char.IsWhiteSpace(text[index]))
                index++;
            return index;
        }

        private static int SkipQuoted(string text, int index)
        {
            char quote = text[index];
            int i = index + 1;

            while (i < text.Length)
            {
                char current = text[i];

                if (quote != '`' && current == '\\' && i + 1 < text.Length)
                {
                    i += 2;
                    continue;
                }

                if (current != quote)
                {
                    i++;
                    continue;
                }

                if (i + 1 < text.Length && text[i + 1] == quote)
                {
                    i += 2;
                    continue;
                }

                return i + 1;
            }

            return text.Length;
        }

        private static bool IsIdentifierStart(char c) => char.IsLetter(c) || c == '_';

        private static bool AssignsRowRecord(string definition)
        {
            return Regex.IsMatch(definition, @"\bSET\s+(?:NEW|OLD)\s*\.", RegexOptions.IgnoreCase)
                || Regex.IsMatch(definition, @"(?:\b|:)(?:NEW|OLD)\s*\.[^;\r\n]*:=(?!=)", RegexOptions.IgnoreCase);
        }

        private static string StripStringLiterals(string text)
        {
            var builder = new StringBuilder(text.Length);
            int index = 0;

            while (index < text.Length)
            {
                if (text[index] == '\'')
                {
                    int end = SkipQuoted(text, index);
                    builder.Append(' ', end - index);
                    index = end;
                    continue;
                }

                builder.Append(text[index]);
                index++;
            }

            return builder.ToString();
        }

        /// <summary>
        /// 触发器行记录变量（NEW/OLD、:NEW/:OLD、INSERTED/DELETED）只能在代码位置替换：
        /// 字符串字面量、注释和带引用符的标识符中同样的文字不能改写，且标识符边界必须完整，
        /// 否则 <c>'old='</c> 会变成 <c>':OLD='</c>，<c>renewed</c> 会被拆成 <c>reNEWed</c>。
        /// </summary>
        public static string ReplaceRecordVariables(string script, List<IEnumerable<VariableMapping>> mappings, string sourceDbType, string targetDbType)
        {
            if (string.IsNullOrEmpty(script))
                return script;

            var pairs = new List<(string Source, string Target)>();

            foreach (IEnumerable<VariableMapping> mapping in mappings)
            {
                VariableMapping sourceVariable = mapping.FirstOrDefault(item => item.DbType == sourceDbType);
                VariableMapping targetVariable = mapping.FirstOrDefault(item => item.DbType == targetDbType);

                if (sourceVariable == null || string.IsNullOrEmpty(sourceVariable.Variable)
                    || targetVariable == null || string.IsNullOrEmpty(targetVariable.Variable)
                    || sourceVariable.Variable.Equals(targetVariable.Variable, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                pairs.Add((sourceVariable.Variable, targetVariable.Variable));
            }

            if (pairs.Count == 0)
                return script;

            var builder = new StringBuilder(script.Length + 16);
            int index = 0;

            while (index < script.Length)
            {
                char current = script[index];

                if (current is '\'' or '"' or '`')
                {
                    int end = SkipQuoted(script, index);
                    builder.Append(script, index, end - index);
                    index = end;
                    continue;
                }

                if (current == '[')
                {
                    int end = index + 1;
                    while (end < script.Length && script[end] != ']')
                        end++;
                    end = Math.Min(end + 1, script.Length);
                    builder.Append(script, index, end - index);
                    index = end;
                    continue;
                }

                if (current == '-' && index + 1 < script.Length && script[index + 1] == '-')
                {
                    int end = script.IndexOf('\n', index);
                    if (end < 0)
                        end = script.Length;
                    builder.Append(script, index, end - index);
                    index = end;
                    continue;
                }

                if (current == '/' && index + 1 < script.Length && script[index + 1] == '*')
                {
                    int close = script.IndexOf("*/", index + 2, StringComparison.Ordinal);
                    int end = close < 0 ? script.Length : close + 2;
                    builder.Append(script, index, end - index);
                    index = end;
                    continue;
                }

                bool replaced = false;

                foreach ((string source, string target) in pairs)
                {
                    if (index + source.Length > script.Length)
                        continue;
                    if (string.Compare(script, index, source, 0, source.Length, StringComparison.OrdinalIgnoreCase) != 0)
                        continue;
                    if (index > 0)
                    {
                        char previous = script[index - 1];
                        if (IsIdentifierPart(previous))
                            continue;
                        if (source[0] is not (':' or '@') && previous is ':' or '@')
                            continue;
                    }
                    if (index + source.Length < script.Length && IsIdentifierPart(script[index + source.Length]))
                        continue;

                    builder.Append(target);
                    index += source.Length;
                    replaced = true;
                    break;
                }

                if (!replaced)
                {
                    builder.Append(current);
                    index++;
                }
            }

            return builder.ToString();
        }

        private static bool IsIdentifierPart(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '$';

        public static void Prepare(TriggerScript script, DatabaseType source, DatabaseType target, string definition)
        {
            // MySQL 的 NEW/OLD 是行级记录：SQL Server 只有整批行的 inserted/deleted 伪表，
            // 改写过去会把逐行取值变成集合语义，不能声称等价。
            if (source == DatabaseType.MySql && target == DatabaseType.SqlServer
                && Regex.IsMatch(definition, @"(?:`(?:NEW|OLD)`|\b(?:NEW|OLD))\s*\.", RegexOptions.IgnoreCase))
            {
                throw new NotSupportedException(
                    "The MySQL trigger reads the row-level NEW/OLD record, but SQL Server only exposes the set-based inserted/deleted tables. "
                    + "Rewrite the trigger manually or convert to PostgreSQL/Oracle.");
            }

            if (target == DatabaseType.Sqlite && AssignsRowRecord(StripStringLiterals(definition)))
            {
                throw new NotSupportedException(
                    "SQLite triggers cannot assign to the NEW/OLD row directly; rewrite the body as an UPDATE statement or convert to PostgreSQL/Oracle/MySQL.");
            }

            if (source == DatabaseType.SqlServer && target != DatabaseType.SqlServer
                && Regex.IsMatch(definition, @"\b(inserted|deleted)\b", RegexOptions.IgnoreCase))
            {
                throw new NotSupportedException(
                    "The trigger body references the statement-level 'inserted'/'deleted' pseudo tables; "
                    + "row-level triggers in the target cannot preserve that row set. Rewrite the body manually.");
            }

            if (target == DatabaseType.SqlServer && script.Time == TriggerTime.BEFORE)
            {
                throw new NotSupportedException(
                    "SQL Server has no BEFORE triggers; an INSTEAD OF trigger would change the firing semantics.");
            }

            if (target == DatabaseType.Postgres && script.Time == TriggerTime.INSTEAD_OF)
            {
                throw new NotSupportedException(
                    "PostgreSQL only supports INSTEAD OF triggers on views; this table trigger requires a manual rewrite.");
            }

            if (script.Time == TriggerTime.INSTEAD_OF && target is DatabaseType.MySql)
            {
                throw new NotSupportedException(
                    "MySQL has no INSTEAD OF triggers; this trigger requires a manual rewrite.");
            }

            // 触发器正文为空时，生成结果要么是空 BEGIN END（静默不执行），要么把逻辑留在未转换的函数里。
            // 两种情况都不能当作成功。
            if (script.Statements.Count == 0)
            {
                throw new NotSupportedException(source == DatabaseType.Postgres
                    ? "The PostgreSQL trigger executes a separate function; convert that function and rewrite the trigger manually."
                    : "The trigger body could not be translated; refusing to emit an empty trigger.");
            }
        }
    }
}
