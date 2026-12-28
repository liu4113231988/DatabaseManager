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
            if (MatchesOutsideLiterals(definition, @"\bROWNUM\b"))
                throw new NotSupportedException("Oracle ROWNUM requires a target-specific LIMIT/OFFSET or ROW_NUMBER() rewrite.");
            if (MatchesOutsideLiterals(definition, @"\bCONNECT\s+BY\b"))
                throw new NotSupportedException("Oracle hierarchical queries (CONNECT BY) require a recursive CTE rewrite.");

            // Oracle adds numbers as days to DATEs; engines disagree on numeric datetime
            // arithmetic (SQLite/MySQL may silently coerce it to a number). Do not emit it.
            if (MatchesOutsideLiterals(definition, @"\b(?:SYSDATE|SYSTIMESTAMP|CURRENT_DATE)\s*[+-]\s*[+-]?(?:\d|\.\d)"))
                throw new NotSupportedException("Oracle numeric day arithmetic on a datetime requires an explicit target-specific interval expression.");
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
                if (target != DatabaseType.Postgres && ContainsOutsideLiterals(definition, "::"))
                {
                    throw new NotSupportedException(
                        "The PostgreSQL postfix cast (::) survived the conversion; write it as CAST(<expression> AS <type>) in the source so the target dialect can translate the type.");
                }
            }

            // || 只存在于 PostgreSQL / Oracle / SQLite：T-SQL 里是语法错误，
            // MySQL 里是逻辑或（静默改变语义），都必须拦下来。
            if (target is DatabaseType.SqlServer or DatabaseType.MySql
                && ContainsOutsideLiterals(definition, "||"))
            {
                throw new NotSupportedException(
                    "The '||' concatenation operator has no equivalent in the target (MySQL reads it as a logical OR); rewrite the expression with CONCAT(...) or cast the operands to text so the concatenation is explicit.");
            }

            if (source == DatabaseType.Oracle)
            {
                if (MatchesOutsideLiterals(definition, @"\bMINUS\b"))
                {
                    throw new NotSupportedException(
                        "Oracle MINUS inside a nested subquery was not converted; lift the set operation to the outer query or split the query into separate steps.");
                }

                if (MatchesOutsideLiterals(definition, @"\(\s*\+\s*\)"))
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
        private static bool MatchesOutsideLiterals(string text, string pattern)
        {
            var masked = new StringBuilder(text.Length);
            int index = 0;

            while (index < text.Length)
            {
                char current = text[index];

                if (current is '\'' or '"' or '`')
                {
                    index = SkipQuoted(text, index);
                    masked.Append(' ');
                    continue;
                }

                if (current == '[')
                {
                    int end = text.IndexOf(']', index + 1);
                    index = end < 0 ? text.Length : end + 1;
                    masked.Append(' ');
                    continue;
                }

                if (current == '-' && index + 1 < text.Length && text[index + 1] == '-')
                {
                    int end = text.IndexOf('\n', index);
                    index = end < 0 ? text.Length : end + 1;
                    masked.Append(' ');
                    continue;
                }

                if (current == '/' && index + 1 < text.Length && text[index + 1] == '*')
                {
                    int end = text.IndexOf("*/", index + 2, StringComparison.Ordinal);
                    index = end < 0 ? text.Length : end + 2;
                    masked.Append(' ');
                    continue;
                }

                masked.Append(current);
                index++;
            }

            return Regex.IsMatch(masked.ToString(), pattern, RegexOptions.IgnoreCase);
        }

        /// <summary>
        /// 只在字面量之外查找记号：字符串里的 || 或 :: 是普通文本，
        /// 不能因为注释或消息文本而误判成方言残留。
        /// </summary>
        private static bool ContainsOutsideLiterals(string text, string token)
        {
            int index = 0;

            while (index < text.Length)
            {
                char current = text[index];

                if (current is '\'' or '"' or '`')
                {
                    index = SkipQuoted(text, index);
                    continue;
                }

                if (current == '-' && index + 1 < text.Length && text[index + 1] == '-')
                {
                    int end = text.IndexOf('\n', index);
                    index = end < 0 ? text.Length : end + 1;
                    continue;
                }

                if (current == '/' && index + 1 < text.Length && text[index + 1] == '*')
                {
                    int end = text.IndexOf("*/", index + 2, StringComparison.Ordinal);
                    index = end < 0 ? text.Length : end + 2;
                    continue;
                }

                if (index + token.Length <= text.Length
                    && string.CompareOrdinal(text, index, token, 0, token.Length) == 0)
                {
                    return true;
                }

                index++;
            }

            return false;
        }

        private static int SkipQuoted(string text, int index)
        {
            char quote = text[index];

            for (int i = index + 1; i < text.Length; i++)
            {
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
