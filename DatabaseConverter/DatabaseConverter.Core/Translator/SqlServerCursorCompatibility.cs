using SqlAnalyser.Model;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using TSQL;
using TSQL.Tokens;

namespace DatabaseConverter.Core
{
    internal static partial class RoutineCompatibility
    {
        private static NotSupportedException UnsupportedCursor(string reason) =>
            new NotSupportedException("T-SQL cursor requires a manual PostgreSQL rewrite: " + reason + ".");

        private static bool EqualCursorText(string left, string right) =>
            string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

        private static string[] CursorTokens(string sql) => TSQLTokenizer.ParseTokens(sql, true, true)
            .Where(token => token.Type is not (TSQLTokenType.Whitespace or TSQLTokenType.SingleLineComment or TSQLTokenType.MultilineComment))
            .Select(token => token.Text).ToArray();

        private static string CursorForm(string value) => value?.TrimEnd(' ', ';');
        private static string BareIdentifier(string value) => value?.Trim('[', ']', '"');

        private static bool HasPositionedUpdate(string[] tokens)
        {
            for (int i = 0; i + 2 < tokens.Length; i++)
                if (EqualCursorText(tokens[i], "WHERE") && EqualCursorText(tokens[i + 1], "CURRENT") &&
                    EqualCursorText(tokens[i + 2], "OF"))
                    return true;
            return false;
        }

        public static void CheckSqlServerCursorParseFailure(string definition)
        {
            if (definition.IndexOf("CURRENT", StringComparison.OrdinalIgnoreCase) >= 0 &&
                HasPositionedUpdate(CursorTokens(definition)))
                throw UnsupportedCursor("positioned updates (WHERE CURRENT OF) are not supported");
        }

        private static void PrepareSqlServerCursor(RoutineScript routine, string definition)
        {
            var statements = routine.Statements;
            var nested = EnumerateStatements(statements).ToArray();
            var declarations = nested.OfType<DeclareCursorStatement>().ToArray();
            bool hasCursorOperations = declarations.Length > 0 ||
                nested.Any(s => s is OpenCursorStatement or FetchCursorStatement or CloseCursorStatement or DeallocateCursorStatement);
            if (!hasCursorOperations && definition.IndexOf("@@FETCH_STATUS", StringComparison.OrdinalIgnoreCase) < 0)
                return;
            var tokens = CursorTokens(definition);
            if (!hasCursorOperations && !tokens.Any(t => EqualCursorText(t, "@@FETCH_STATUS")))
                return;

            if (declarations.Length != 1 || !statements.Contains(declarations[0]))
                throw UnsupportedCursor("exactly one top-level named cursor is supported");

            var cursor = declarations[0];
            var query = cursor.SelectStatement;
            var form = CursorForm(cursor.SqlServerCursorSyntax);
            bool implicitCursor = EqualCursorText(form, "DECLARE <cursor> CURSOR FOR <query>");
            bool staticCursor = EqualCursorText(form, "DECLARE <cursor> CURSOR LOCAL FORWARD_ONLY STATIC READ_ONLY FOR <query>");
            if (!implicitCursor && !staticCursor)
                throw UnsupportedCursor($"unsupported declaration options ({form ?? "unknown declaration"})");

            if (tokens.Count(t => EqualCursorText(t, "@@FETCH_STATUS")) != 1 ||
                tokens.Any(t => (t.StartsWith("@@", StringComparison.Ordinal) && !EqualCursorText(t, "@@FETCH_STATUS")) ||
                                EqualCursorText(t, "CURSOR_STATUS") ||
                                EqualCursorText(t, "GLOBAL") ||
                                EqualCursorText(t, "EXEC") || EqualCursorText(t, "EXECUTE")) || HasPositionedUpdate(tokens))
                throw UnsupportedCursor("global cursor state, positioned updates, nested calls, and additional status reads are not supported");

            if (tokens.Any(t => EqualCursorText(t, "OUTPUT") || EqualCursorText(t, "ROWLOCK") ||
                                EqualCursorText(t, "UPDLOCK") || EqualCursorText(t, "NOLOCK") ||
                                EqualCursorText(t, "HOLDLOCK") || EqualCursorText(t, "READPAST")))
                throw UnsupportedCursor("OUTPUT and SQL Server locking hints cannot be reproduced");

            if (routine.SqlServerCursorUnsupportedSyntax != null)
                throw UnsupportedCursor("unsupported statement in the cursor procedure (" + routine.SqlServerCursorUnsupportedSyntax + ")");

            // Restrict the query to one projected column and one base-table reference.
            if (query == null || query.Columns.Count != 1 || query.Columns[0].IsSqlServerVariableAssignment ||
                !IsCursorIdentifier(query.Columns[0].Symbol) || query.Columns[0].Alias != null ||
                query.Intos?.Count > 0 || query.WithStatements?.Count > 0 || query.UnionStatements?.Count > 0 ||
                query.TopInfo != null || query.LimitInfo != null || query.IsDistinct || query.GroupBy?.Count > 0 ||
                query.Having != null || query.Option != null || query.FromItems?.Count > 1 ||
                query.FromItems?.Any(item => item.Alias != null || item.HasJoinItems || item.SubSelectStatement != null) == true)
                throw UnsupportedCursor("the cursor query must select one named column from one table without joins or row limits");

            var sourceTable = query.TableName ?? query.FromItems?.SingleOrDefault()?.TableName;
            if (sourceTable == null)
                throw UnsupportedCursor("the cursor query must read from a table");

            var linear = statements.Where(s => s is not DeclareVariableStatement).ToArray();
            int start = Array.IndexOf(linear, cursor);
            if (start < 0 || start + 5 >= linear.Length ||
                linear[start + 1] is not OpenCursorStatement open || !EqualCursorText(CursorForm(open.SqlServerCursorSyntax), "OPEN <cursor>") ||
                linear[start + 2] is not FetchCursorStatement first ||
                linear[start + 3] is not WhileStatement loop ||
                !Regex.IsMatch(loop.Condition?.Symbol ?? "", @"\A\s*@@FETCH_STATUS\s*=\s*0\s*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
                loop.Statements.LastOrDefault() is not FetchCursorStatement last ||
                linear[start + 4] is not CloseCursorStatement close || !EqualCursorText(CursorForm(close.SqlServerCursorSyntax), "CLOSE <cursor>") ||
                linear[start + 5] is not DeallocateCursorStatement deallocate || !EqualCursorText(CursorForm(deallocate.SqlServerCursorSyntax), "DEALLOCATE <cursor>"))
                throw UnsupportedCursor("expected DECLARE, OPEN, FETCH NEXT, WHILE @@FETCH_STATUS = 0 with a final FETCH NEXT, CLOSE, DEALLOCATE");

            bool SameCursor(TokenInfo name) => EqualCursorText(name?.Symbol, cursor.CursorName?.Symbol);
            bool IsNext(FetchCursorStatement fetch) =>
                fetch.Variables.Count == 1 && SameCursor(fetch.CursorName) &&
                EqualCursorText(CursorForm(fetch.SqlServerCursorSyntax), "FETCH NEXT FROM <cursor> INTO " + fetch.Variables[0].Symbol);
            if (!IsCursorIdentifier(cursor.CursorName?.Symbol) || !SameCursor(open.CursorName) ||
                !SameCursor(close.CursorName) || !SameCursor(deallocate.CursorName) ||
                !IsNext(first) || !IsNext(last) || !EqualCursorText(first.Variables[0].Symbol, last.Variables[0].Symbol) ||
                !statements.TakeWhile(s => s != first).OfType<DeclareVariableStatement>()
                    .Any(s => EqualCursorText(s.Name?.Symbol, first.Variables[0].Symbol)))
                throw UnsupportedCursor("both FETCH NEXT statements must use the same cursor and one declared local variable");

            if (nested.Except(new Statement[] { cursor, open, first, loop, last, close, deallocate }).Any(s =>
                s is not (DeclareVariableStatement { DefaultValue: null } or SelectStatement or IfStatement or UpdateStatement)
                && s is not SetStatement { IsSetCursorVariable: false, Key.Type: TokenType.VariableName, Value: not null }))
                throw UnsupportedCursor("only declarations without defaults, scalar assignments, IF, and UPDATE are supported alongside the cursor");

            // A PostgreSQL cursor reads a snapshot. The bare T-SQL form can use a
            // dynamic plan, so reject changes to its projection, filter or ordering.
            // Concurrent DML, triggers and computed columns are outside what DDL alone can prove.
            if (implicitCursor)
            {
                var dependencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { BareIdentifier(query.Columns[0].Symbol) };
                foreach (var clause in (query.OrderBy ?? new List<TokenInfo>()).Append(query.Where).Where(t => t != null))
                {
                    var text = clause.StartIndex is int from && clause.StopIndex is int to
                        ? definition.Substring(from, to - from + 1) : clause.Symbol;
                    var clauseTokens = CursorTokens(text);
                    for (int i = 0; i < clauseTokens.Length; i++)
                    {
                        string keyword = BareIdentifier(clauseTokens[i]);
                        if (EqualCursorText(keyword, "SELECT") ||
                            (i + 1 < clauseTokens.Length && clauseTokens[i + 1] == "(" &&
                             IsCursorIdentifier(clauseTokens[i]) && !EqualCursorText(keyword, "IN") && !EqualCursorText(keyword, "NOT")
                             && !EqualCursorText(keyword, "AND") && !EqualCursorText(keyword, "OR")))
                            throw UnsupportedCursor("a default cursor cannot use subqueries or functions in its filter or ordering");
                        dependencies.Add(keyword);
                    }
                }

                if (nested.OfType<UpdateStatement>().Any(up => up.HasFromItems || up.TableNames.Count != 1 ||
                    (EqualCursorText(BareIdentifier(up.TableNames[0].Symbol), BareIdentifier(sourceTable.Symbol)) &&
                     up.SetItems.Any(item => !IsCursorIdentifier(item.Name?.Symbol) || dependencies.Contains(BareIdentifier(item.Name.Symbol))))))
                    throw UnsupportedCursor("an UPDATE may change the rows, projected value, or order of a default cursor");
            }

            int index = 0;
            string status = GetGeneratedVariableName(definition, "__dbm_cursor_found_", ref index);
            string buffer = GetGeneratedVariableName(definition, "__dbm_cursor_value_", ref index);
            first.PostgreSqlStatusVariable = last.PostgreSqlStatusVariable = status;
            first.PostgreSqlBufferVariable = last.PostgreSqlBufferVariable = buffer;
            routine.PostgreSqlCursorStatusVariable = status;
            cursor.PostgreSqlNoScroll = true;
            loop.Condition = new TokenInfo(status);
            statements.Remove(deallocate);
        }

        private static bool IsCursorIdentifier(string value) => value != null &&
            Regex.IsMatch(value, @"\A(?:[A-Za-z_][A-Za-z0-9_]*|\[[A-Za-z_][A-Za-z0-9_]*\])\z", RegexOptions.CultureInvariant);
    }
}
