using DatabaseInterpreter.Model;
using SqlAnalyser.Model;
using System;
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
        public static void Prepare(TriggerScript script, DatabaseType source, DatabaseType target, string definition)
        {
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
