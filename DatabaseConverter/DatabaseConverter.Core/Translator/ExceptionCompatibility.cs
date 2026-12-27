using DatabaseInterpreter.Model;
using SqlAnalyser.Model;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DatabaseConverter.Core
{
    /// <summary>
    /// 异常处理器条件（Oracle EXCEPTION / WHEN 条件、MySQL HANDLER 条件）的跨方言映射。
    /// 只映射有明确对应关系的错误条件，其余一律显式拒绝：把源库的异常名原样写进目标脚本
    /// 只会得到无法编译的代码（例如 PostgreSQL 的 WHEN DUP_VAL_ON_INDEX、
    /// MySQL 的 FOR OTHERS、SQL Server 的 IF OTHERS = ERROR_NUMBER()）。
    /// </summary>
    internal static class ExceptionCompatibility
    {
        private const string CatchAllConcept = "catch_all";

        private static readonly Dictionary<string, Dictionary<DatabaseType, string>> Conditions = BuildConditions();

        private static Dictionary<string, Dictionary<DatabaseType, string>> BuildConditions()
        {
            Dictionary<DatabaseType, string> Entry(string oracle, string postgres, string mySql) => new Dictionary<DatabaseType, string>
            {
                [DatabaseType.Oracle] = oracle,
                [DatabaseType.Postgres] = postgres,
                [DatabaseType.MySql] = mySql,
            };

            return new Dictionary<string, Dictionary<DatabaseType, string>>(StringComparer.OrdinalIgnoreCase)
            {
                // 捕获全部异常：Oracle OTHERS / PostgreSQL OTHERS / MySQL SQLEXCEPTION。
                [CatchAllConcept] = Entry("OTHERS", "OTHERS", "SQLEXCEPTION"),
                ["unique_violation"] = Entry("DUP_VAL_ON_INDEX", "unique_violation", "1062"),
                ["division_by_zero"] = Entry("ZERO_DIVIDE", "division_by_zero", "1365"),
                ["no_data_found"] = Entry("NO_DATA_FOUND", "no_data_found", "1329"),
                ["too_many_rows"] = Entry("TOO_MANY_ROWS", "too_many_rows", "1172"),
            };
        }

        public static void Prepare(RoutineScript routine, DatabaseType source, DatabaseType target)
        {
            if (source == target || source == DatabaseType.Postgres)
                return;

            if (source == DatabaseType.MySql && ContainsHandler(routine.Statements))
                throw new NotSupportedException("MySQL DECLARE ... HANDLER blocks cannot be converted: the generator does not keep the handler action (EXIT/CONTINUE) or condition, so the recovery would be silently dropped. Rewrite it with explicit checks, or keep the routine on MySQL.");

            TransformList(routine.Statements, source, target);
        }

        private static bool ContainsHandler(IEnumerable<Statement> statements)
        {
            foreach (Statement statement in statements)
            {
                if (statement is DeclareCursorHandlerStatement)
                    return true;

                foreach (List<Statement> children in GetChildLists(statement))
                {
                    if (ContainsHandler(children))
                        return true;
                }
            }

            return false;
        }

        private static IEnumerable<List<Statement>> GetChildLists(Statement statement)
        {
            switch (statement)
            {
                case IfStatement @if:
                    foreach (IfStatementItem item in @if.Items)
                        yield return item.Statements;
                    break;
                case CaseStatement @case:
                    foreach (IfStatementItem item in @case.Items)
                        yield return item.Statements;
                    break;
                case WhileStatement @while:
                    yield return @while.Statements;
                    break;
                case TryCatchStatement handler:
                    yield return handler.TryStatements;
                    yield return handler.CatchStatements;
                    break;
                case GotoStatement @goto:
                    yield return @goto.Statements;
                    break;
                case ExceptionStatement exception:
                    foreach (ExceptionItem item in exception.Items)
                        yield return item.Statements;
                    break;
                case DeclareCursorHandlerStatement handler:
                    yield return handler.Statements;
                    break;
            }
        }

        private static void TransformList(List<Statement> statements, DatabaseType source, DatabaseType target)
        {
            foreach (Statement statement in statements)
            {
                foreach (List<Statement> children in GetChildLists(statement))
                    TransformList(children, source, target);
            }

            if (target == DatabaseType.SqlServer)
                RewriteForSqlServer(statements, source);
            else
                MapConditions(statements, source, target);
        }

        private static void MapConditions(List<Statement> statements, DatabaseType source, DatabaseType target)
        {
            foreach (Statement statement in statements)
            {
                if (statement is not ExceptionStatement exception)
                    continue;

                foreach (ExceptionItem item in exception.Items)
                {
                    string condition = item.Name?.Symbol?.Trim() ?? string.Empty;

                    item.Name = new TokenInfo(MapCondition(condition, source, target)) { Type = TokenType.General };
                }
            }
        }

        /// <summary>
        /// SQL Server 没有具名异常条件：WHEN OTHERS 转成 TRY/CATCH 的全部捕获，
        /// 具名条件无法可靠映射到 ERROR_NUMBER() 集合时直接拒绝。
        /// </summary>
        private static void RewriteForSqlServer(List<Statement> statements, DatabaseType source)
        {
            int index = statements.FindIndex(statement => statement is ExceptionStatement);

            if (index < 0)
                return;

            if (index != statements.Count - 1)
                throw new NotSupportedException("An Oracle EXCEPTION section must be the last part of its block to be converted to SQL Server TRY/CATCH.");

            var exception = (ExceptionStatement)statements[index];

            if (exception.Items.Count != 1 || !IsCatchAll(exception.Items[0].Name?.Symbol, source))
            {
                string condition = exception.Items.FirstOrDefault()?.Name?.Symbol ?? string.Empty;

                throw new NotSupportedException($"The exception condition '{condition}' has no verified SQL Server equivalent; use WHEN OTHERS or rewrite the handler with explicit ERROR_NUMBER() checks.");
            }

            var tryCatch = new TryCatchStatement();

            tryCatch.TryStatements.AddRange(statements.Take(index));
            tryCatch.CatchStatements.AddRange(exception.Items[0].Statements);

            statements.Clear();
            statements.Add(tryCatch);
        }

        private static bool IsCatchAll(string condition, DatabaseType source)
        {
            string name = condition?.Trim() ?? string.Empty;

            return Conditions.TryGetValue(CatchAllConcept, out Dictionary<DatabaseType, string> names)
                && names.TryGetValue(source, out string sourceName)
                && string.Equals(sourceName, name, StringComparison.OrdinalIgnoreCase);
        }

        private static string MapCondition(string condition, DatabaseType source, DatabaseType target)
        {
            foreach (KeyValuePair<string, Dictionary<DatabaseType, string>> mapping in Conditions)
            {
                if (mapping.Value.TryGetValue(source, out string sourceName)
                    && string.Equals(sourceName, condition, StringComparison.OrdinalIgnoreCase))
                {
                    if (mapping.Value.TryGetValue(target, out string targetName))
                        return targetName;

                    throw UnknownCondition(condition, target);
                }
            }

            throw UnknownCondition(condition, target);
        }

        private static NotSupportedException UnknownCondition(string condition, DatabaseType target)
        {
            return new NotSupportedException($"The exception condition '{condition}' has no verified {target} equivalent; rewrite it as WHEN OTHERS or add an explicit check.");
        }
    }
}
