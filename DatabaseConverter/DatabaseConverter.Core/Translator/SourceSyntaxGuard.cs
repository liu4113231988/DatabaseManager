using DatabaseInterpreter.Model;
using System;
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
        public static void Validate(string definition, DatabaseType source, DatabaseType target)
        {
            if (string.IsNullOrEmpty(definition) || source == target)
            {
                return;
            }

            if (source == DatabaseType.Oracle)
            {
                if (Regex.IsMatch(definition, @"\bROWNUM\b", RegexOptions.IgnoreCase))
                {
                    throw new NotSupportedException(
                        "Oracle ROWNUM has no direct equivalent in the target; rewrite it with LIMIT/OFFSET or ROW_NUMBER().");
                }

                if (Regex.IsMatch(definition, @"\bCONNECT\s+BY\b", RegexOptions.IgnoreCase))
                {
                    throw new NotSupportedException(
                        "Oracle hierarchical queries (CONNECT BY) have no direct equivalent in the target; rewrite them as a recursive CTE.");
                }
            }
        }
    }
}
