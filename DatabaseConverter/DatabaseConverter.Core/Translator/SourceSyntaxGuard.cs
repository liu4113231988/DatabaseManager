using DatabaseInterpreter.Model;
using System;
using System.Text;
using System.Text.RegularExpressions;

namespace DatabaseConverter.Core
{
    /// <summary>
    /// 生成结果里仍然残留源方言专有语法时的兜底检查。
    /// 这类语法在目标库不是"报错就是静默改变语义"（例如 ROWNUM 被当成列名），
    /// 必须转成明确诊断，而不是把看起来可执行的脚本交给目标库。
    /// </summary>
    internal static class SourceSyntaxGuard
    {
        // Inspect Oracle source before the writer quotes bare identifiers. On the target text
        // an actual ROWNUM cannot otherwise be distinguished from a legitimate quoted column.
        public static void ValidateOracleSource(string definition, DatabaseType target)
        {
            if (target == DatabaseType.Oracle) return;
            if (MatchesOutsideLiterals(definition, @"\bROWNUM\b", DatabaseType.Oracle))
                throw new NotSupportedException("Oracle ROWNUM requires a target-specific LIMIT/OFFSET or ROW_NUMBER() rewrite.");
            if (MatchesOutsideLiterals(definition, @"\bCONNECT\s+BY\b", DatabaseType.Oracle))
                throw new NotSupportedException("Oracle hierarchical queries (CONNECT BY) require a recursive CTE rewrite.");

            // Oracle adds numbers as days to DATEs; engines disagree on numeric datetime
            // arithmetic (SQLite/MySQL may silently coerce it to a number). Do not emit it.
            if (MatchesOutsideLiterals(definition, @"\b(?:SYSDATE|SYSTIMESTAMP|CURRENT_DATE)\s*[+-]\s*[+-]?(?:\d|\.\d)", DatabaseType.Oracle))
                throw new NotSupportedException("Oracle numeric day arithmetic on a datetime requires an explicit target-specific interval expression.");
        }

        /// <summary>
        /// Oracle 顶层集合运算由分析器转换；嵌套在 JOIN / WHERE / IN 等表达式 token 里的
        /// 子查询不会重新走集合运算分析，MINUS 会随原文留在目标脚本里。
        /// 在残留检查前把这部分 MINUS 改写为各目标都支持的 EXCEPT，避免生成非法 SQL。
        /// </summary>
        public static void ValidatePostgresSource(string definition, DatabaseType target, bool routineBody = false)
        {
            if (target == DatabaseType.Postgres) return;

            // Recursive and materialization semantics are not carried by WithStatement;
            // emitting an ordinary WITH would silently change the CTE contract.
            if (MatchesOutsideLiterals(definition, @"\bWITH\s+RECURSIVE\b", DatabaseType.Postgres, routineBody))
                throw new NotSupportedException("PostgreSQL WITH RECURSIVE requires a target-specific recursive CTE rewrite.");
            if (MatchesOutsideLiterals(definition, @"\bAS\s+(?:NOT\s+)?MATERIALIZED\s*\(", DatabaseType.Postgres, routineBody))
                throw new NotSupportedException("PostgreSQL CTE MATERIALIZED/NOT MATERIALIZED requires a target-specific rewrite.");
            if (target is DatabaseType.SqlServer or DatabaseType.MySql && MatchesOutsideLiterals(definition, @"\bNULLS\s+(?:FIRST|LAST)\b", DatabaseType.Postgres, routineBody))
                throw new NotSupportedException("Explicit NULLS FIRST/LAST ordering requires a target-specific NULL ordering expression.");

            // DISTINCT ON (keys) 选的是每组第一行，简单改写为 DISTINCT 会静默改变结果集。
            if (MatchesOutsideLiterals(definition, @"\bDISTINCT\s+ON\s*\(", DatabaseType.Postgres, routineBody))
                throw new NotSupportedException(
                    "PostgreSQL DISTINCT ON requires a ROW_NUMBER() OVER (PARTITION BY ... ORDER BY ...) rewrite; it cannot be represented by plain DISTINCT in the target.");

            // ILIKE 在 SQL Server / MySQL / Oracle / SQLite 都不是合法运算符；
            // 简单改成 LIKE 会丢失大小写不敏感语义（依赖排序规则）。
            if (MatchesOutsideLiterals(definition, @"\bILIKE\b", DatabaseType.Postgres, routineBody))
                throw new NotSupportedException(
                    "PostgreSQL ILIKE has no portable LIKE equivalent in the target; rewrite it as LOWER(<expression>) LIKE LOWER(<pattern>) or use a case-insensitive collation.");

            // LIMIT ALL 表示无行数上限；目标生成器会输出非法 LIMIT 0,ALL / FETCH NEXT ALL ROWS ONLY。
            if (MatchesOutsideLiterals(definition, @"\bLIMIT\s+ALL\b", DatabaseType.Postgres, routineBody))
                throw new NotSupportedException(
                    "PostgreSQL LIMIT ALL needs a target-specific unbounded limit rewrite; omit LIMIT or use the target's maximum row count instead.");

            // WITH TIES 会返回与末行并列的全部记录，截断成 LIMIT n 会静默改变结果集。
            if (MatchesOutsideLiterals(definition, @"\bWITH\s+TIES\b", DatabaseType.Postgres, routineBody))
                throw new NotSupportedException(
                    "WITH TIES requires a RANK()/DENSE_RANK() rewrite in the target; plain LIMIT/FETCH would silently drop tied rows.");
        }

        public static void ValidateSqlServerSource(string definition, DatabaseType target)
        {
            if (target == DatabaseType.SqlServer) return;

            // APPLY 的左右关联与 LATERAL 写法不同，直接输出会形成非法 JOIN。
            if (MatchesOutsideLiterals(definition, @"\b(?:CROSS|OUTER)\s+APPLY\b", DatabaseType.SqlServer))
                throw new NotSupportedException(
                    "SQL Server CROSS/OUTER APPLY requires a target-specific LATERAL rewrite; rewrite the applied subquery as a LATERAL join or a correlated scalar subquery.");

            // TOP (n) WITH TIES 会返回与末行并列的全部记录，转成 LIMIT n 会静默丢行。
            if (MatchesOutsideLiterals(definition, @"\bWITH\s+TIES\b", DatabaseType.SqlServer))
                throw new NotSupportedException(
                    "SQL Server TOP ... WITH TIES requires a RANK()/DENSE_RANK() rewrite in the target; plain LIMIT/FETCH would silently drop tied rows.");
        }

        public static string RewriteOracleResidualMinus(string definition, DatabaseType source, DatabaseType target)
        {
            if (source != DatabaseType.Oracle || target == DatabaseType.Oracle || string.IsNullOrEmpty(definition))
                return definition;

            return ReplaceOutsideLiterals(definition, @"\bMINUS\b(?=\s*(?:SELECT\b|WITH\b|\(\s*(?:SELECT\b|WITH\b)))", "EXCEPT", target);
        }

        public static void Validate(string definition, DatabaseType source, DatabaseType target)
        {
            if (string.IsNullOrEmpty(definition) || source == target)
            {
                return;
            }

            if (source == DatabaseType.Postgres)
            {
                // 后置类型转换（:: ）只被例程头以外的 SQL 解析器规范化过；
                // 例程正文里的表达式不经过那条路径，残留下来在目标库就是语法错误。
                if (target != DatabaseType.Postgres && ContainsOutsideLiterals(definition, "::", target))
                {
                    throw new NotSupportedException(
                        "The PostgreSQL postfix cast (::) survived the conversion; write it as CAST(<expression> AS <type>) in the source so the target dialect can translate the type.");
                }
            }

            // || 只存在于 PostgreSQL / Oracle / SQLite：T-SQL 里是语法错误，
            // MySQL 里是逻辑或（静默改变语义），都必须拦下来。
            if (target is DatabaseType.SqlServer or DatabaseType.MySql
                && ContainsOutsideLiterals(definition, "||", target))
            {
                throw new NotSupportedException(
                    "The '||' concatenation operator has no equivalent in the target (MySQL reads it as a logical OR); rewrite the expression with CONCAT(...) or cast the operands to text so the concatenation is explicit.");
            }

            if (source == DatabaseType.Oracle)
            {
                if (MatchesOutsideLiterals(definition, @"\bMINUS\b(?=\s*(?:SELECT\b|WITH\b|\(\s*(?:SELECT\b|WITH\b)))", target))
                {
                    throw new NotSupportedException(
                        "Oracle MINUS inside a nested subquery was not converted; lift the set operation to the outer query or split the query into separate steps.");
                }

                if (MatchesOutsideLiterals(definition, @"\(\s*\+\s*\)", target))
                {
                    throw new NotSupportedException(
                        "Oracle outer join (+) is not converted; rewrite it as LEFT JOIN / RIGHT JOIN ... ON (...).");
                }
            }
        }

        /// <summary>
        /// 按正则匹配字面量与注释之外的文本：字符串或带引号的标识符里出现关键字不算残留语法。
        /// 先把跳过区域替换成空格，再整体匹配。
        /// </summary>
        private static bool MatchesOutsideLiterals(string text, string pattern, DatabaseType dialect, bool routineBody = false)
        {
            return Regex.IsMatch(MaskOutsideLiterals(text, dialect, routineBody), pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        private static string ReplaceOutsideLiterals(string text, string pattern, string replacement, DatabaseType dialect)
        {
            string masked = MaskOutsideLiterals(text, dialect);
            var builder = new StringBuilder(text.Length);
            int last = 0;

            foreach (Match match in Regex.Matches(masked, pattern, RegexOptions.IgnoreCase))
            {
                builder.Append(text, last, match.Index - last);
                builder.Append(replacement);
                last = match.Index + match.Length;
            }

            if (last == 0)
                return text;

            builder.Append(text, last, text.Length - last);
            return builder.ToString();
        }

        /// <summary>
        /// 用等长空格遮住字符串字面量、带引号标识符与注释，保留原文坐标供替换使用。
        /// </summary>
        private static string MaskOutsideLiterals(string text, DatabaseType dialect, bool routineBody = false)
        {
            var masked = new StringBuilder(text.Length);
            int index = 0;

            while (index < text.Length)
            {
                char current = text[index];

                if (dialect == DatabaseType.Postgres && current == '$' &&
                    (index == 0 || !IsIdentifierChar(text[index - 1])) &&
                    TryDollarQuote(text, index, out int delimiterLength, out int closingIndex))
                {
                    // The outer AS $$...$$ is code for supported routines, not a
                    // value. Scan its contents, but leave nested dollar strings opaque.
                    bool scanBody = routineBody && Regex.IsMatch(masked.ToString(), @"\bAS\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    masked.Append(' ', delimiterLength);
                    int contentStart = index + delimiterLength;
                    int length = closingIndex - contentStart;
                    if (scanBody)
                        masked.Append(MaskOutsideLiterals(text.Substring(contentStart, length), dialect));
                    else
                        masked.Append(' ', length);
                    masked.Append(' ', delimiterLength);
                    index = closingIndex + delimiterLength;
                    continue;
                }

                if (current is '\'' or '"' or '`')
                {
                    bool backslashEscapes = current == '\'' && (dialect == DatabaseType.MySql ||
                        dialect == DatabaseType.Postgres && index > 0 && (text[index - 1] == 'E' || text[index - 1] == 'e') &&
                        (index < 2 || !IsIdentifierChar(text[index - 2])));
                    int end = SkipQuoted(text, index, backslashEscapes: backslashEscapes);
                    masked.Append(' ', end - index);
                    index = end;
                    continue;
                }

                if (current == '[' && dialect is DatabaseType.SqlServer or DatabaseType.Sqlite)
                {
                    int end = SkipQuoted(text, index, ']');
                    masked.Append(' ', end - index);
                    index = end;
                    continue;
                }

                if (current == '-' && index + 1 < text.Length && text[index + 1] == '-')
                {
                    int end = index + 2;
                    while (end < text.Length && text[end] != '\r' && text[end] != '\n') end++;
                    masked.Append(' ', end - index);
                    index = end;
                    continue;
                }

                if (current == '/' && index + 1 < text.Length && text[index + 1] == '*')
                {
                    int end = dialect is DatabaseType.Postgres or DatabaseType.SqlServer ? SkipBlockComment(text, index) : text.IndexOf("*/", index + 2, StringComparison.Ordinal) is int close && close >= 0 ? close + 2 : text.Length;
                    masked.Append(' ', end - index);
                    index = end;
                    continue;
                }

                masked.Append(current);
                index++;
            }

            return masked.ToString();
        }

        /// <summary>
        /// 只在字面量之外查找记号：字符串里的 || 或 :: 是普通文本，
        /// 不能因为注释或消息文本而误判成方言残留。
        /// </summary>
        private static bool ContainsOutsideLiterals(string text, string token, DatabaseType dialect)
        {
            return MaskOutsideLiterals(text, dialect).Contains(token, StringComparison.Ordinal);
        }

        private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '$';

        private static bool TryDollarQuote(string text, int index, out int delimiterLength, out int closingIndex)
        {
            delimiterLength = 0;
            closingIndex = -1;
            int end = index + 1;
            if (end >= text.Length) return false;
            if (text[end] != '$')
            {
                if (!(char.IsLetter(text[end]) || text[end] == '_')) return false;
                while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_')) end++;
            }
            if (end >= text.Length || text[end] != '$') return false;
            delimiterLength = end - index + 1;
            closingIndex = text.IndexOf(text.Substring(index, delimiterLength), end + 1, StringComparison.Ordinal);
            return closingIndex >= 0;
        }

        private static int SkipBlockComment(string text, int index)
        {
            int depth = 1;
            for (int i = index + 2; i < text.Length - 1; i++)
            {
                if (text[i] == '/' && text[i + 1] == '*') { depth++; i++; }
                else if (text[i] == '*' && text[i + 1] == '/')
                {
                    if (--depth == 0) return i + 2;
                    i++;
                }
            }
            return text.Length;
        }

        private static int SkipQuoted(string text, int index, char? closing = null, bool backslashEscapes = false)
        {
            char quote = closing ?? text[index];

            for (int i = index + 1; i < text.Length; i++)
            {
                if (backslashEscapes && text[i] == '\\') { i++; continue; }
                if (text[i] != quote)
                    continue;

                // 成对引号是转义（'' / "" / ``），不算结束。
                if (i + 1 < text.Length && text[i + 1] == quote)
                {
                    i++;
                    continue;
                }

                return i + 1;
            }

            return text.Length;
        }
    }
}
