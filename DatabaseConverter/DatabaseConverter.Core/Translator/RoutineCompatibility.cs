using DatabaseInterpreter.Model;
using SqlAnalyser.Model;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace DatabaseConverter.Core
{
    // Keep target capabilities explicit. When a routine's result contract cannot
    // be represented, do not publish an executable-looking but incorrect script.
    internal static class RoutineCompatibility
    {
        // The PostgreSQL SQL grammar doesn't parse PL/pgSQL bodies. Support a
        // small, whole-body-matched subset until a PL/pgSQL parser is available.
        // Never split on newlines or silently keep an empty target body.
        private static readonly Regex PgSimpleRoutine = new Regex(
            @"\A\s*CREATE\s+(?:OR\s+REPLACE\s+)?(?:FUNCTION|PROCEDURE)\s+(?:[a-z_][a-z0-9_$]*|""(?:""""|[^""])*"")(?:\s*\.\s*(?:[a-z_][a-z0-9_$]*|""(?:""""|[^""])*""))?\s*\(\s*\)\s*(?:RETURNS\s+(?<type>smallint|integer|bigint|int[248]?|numeric(?:\s*\(\s*\d+(?:\s*,\s*\d+)?\s*\))?|decimal(?:\s*\(\s*\d+(?:\s*,\s*\d+)?\s*\))?)\s+)?(?:LANGUAGE\s+plpgsql\s+AS\s+|AS\s+)(?<tag>\$(?:[a-z_][a-z0-9_]*)?\$)(?<body>[\s\S]*?)\k<tag>\s*(?:LANGUAGE\s+plpgsql\s*)?;?\s*\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        private static readonly Regex PgSimpleReturn = new Regex(
            @"\A\s*BEGIN\s+RETURN\s+(?<value>[+-]?\d+(?:\.\d+)?)\s*;\s*END\s*;?\s*\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex PgSimpleAssignment = new Regex(
            @"\A\s*DECLARE\s+(?<name>[a-z_][a-z0-9_]*)\s+(?<type>smallint|integer|bigint|int[248]?)\s*;\s*BEGIN\s+\k<name>\s*:=\s*(?<value>[+-]?\d+)\s*;\s*END\s*;?\s*\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static void Prepare(RoutineScript routine, DatabaseType source, DatabaseType target, string definition)
        {
            if (target == DatabaseType.Sqlite)
                throw new NotSupportedException("SQLite does not support SQL-defined functions or stored procedures.");

            if (source == DatabaseType.Postgres)
            {
                TranslatePortablePostgresBody(routine, definition);
                return;
            }

            if (source == DatabaseType.SqlServer && routine.IsInlineTableFunction)
            {
                if (target != DatabaseType.Postgres || routine.Statements.Count != 1 ||
                    routine.Statements[0] is not SelectStatement select ||
                    select.UnionStatements?.Count > 0 || select.Columns.Count == 0)
                    throw new NotSupportedException("This inline table-valued function needs a target-specific result schema.");

                var columns = new List<ColumnInfo>();
                foreach (ColumnName column in select.Columns)
                {
                    if (column.DataType == null || column.Alias == null)
                        throw new NotSupportedException("The result type of an inline table-valued function column could not be inferred. Use an explicit CAST and column alias, or rewrite the target function with a declared return schema.");
                    columns.Add(new ColumnInfo { Name = column, DataType = new TokenInfo(column.DataType.Symbol) });
                }
                routine.ReturnTable = new TableInfo { Columns = columns };
            }
            else if (source == DatabaseType.SqlServer && routine.ReturnTable != null)
            {
                throw new NotSupportedException("Multi-statement table-valued functions need a target-specific rewrite.");
            }

            if (source == DatabaseType.SqlServer && target == DatabaseType.Postgres && routine.Type == RoutineType.PROCEDURE)
                ValidateSqlServerProcedure(routine.Statements);
        }

        private static void ValidateSqlServerProcedure(IEnumerable<Statement> statements)
        {
            foreach (var statement in statements)
            {
                switch (statement)
                {
                    case SelectStatement select when select.Columns.Any(column => !column.IsSqlServerVariableAssignment)
                                                     && !(select.Intos?.Count > 0):
                        throw new NotSupportedException("A SQL Server procedure result set is not a PostgreSQL CALL result. Rewrite it as a table-returning function or use an explicit refcursor contract.");
                    case ReturnStatement { Value: not null }:
                        throw new NotSupportedException("SQL Server procedure RETURN status is not a PostgreSQL CALL status. Use an explicit output parameter and update callers.");
                    case DeclareCursorStatement:
                        throw new NotSupportedException("T-SQL cursor options and @@FETCH_STATUS require an explicit PostgreSQL cursor/FOUND rewrite.");
                    case TransactionStatement:
                        throw new NotSupportedException("T-SQL nested transaction semantics require an explicit PostgreSQL rewrite.");
                    case CallStatement { IsExecuteSql: true }:
                        throw new NotSupportedException("T-SQL dynamic SQL requires target-specific conversion of the executed text.");
                    case IfStatement @if:
                        foreach (var arm in @if.Items) ValidateSqlServerProcedure(arm.Statements);
                        break;
                    case WhileStatement loop:
                        ValidateSqlServerProcedure(loop.Statements);
                        break;
                    case TryCatchStatement handler:
                        ValidateSqlServerProcedure(handler.TryStatements);
                        ValidateSqlServerProcedure(handler.CatchStatements);
                        break;
                }
            }
        }

        private static void TranslatePortablePostgresBody(RoutineScript routine, string definition)
        {
            var match = PgSimpleRoutine.Match(definition);
            if (!match.Success || !Regex.IsMatch(definition.Substring(0, match.Groups["tag"].Index) +
                    definition.Substring(match.Groups["body"].Index + match.Groups["body"].Length + match.Groups["tag"].Length),
                    @"\bLANGUAGE\s+plpgsql\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                throw new NotSupportedException("This PL/pgSQL routine requires a manual rewrite; the converter cannot preserve its body and attributes.");

            string body = match.Groups["body"].Value;
            var scalar = PgSimpleReturn.Match(body);
            if (routine.Type == RoutineType.FUNCTION && match.Groups["type"].Success && scalar.Success)
            {
                routine.ReturnDataType = new TokenInfo(CanonicalPostgresType(match.Groups["type"].Value)) { Type = TokenType.DataType };
                routine.Statements.Add(new ReturnStatement { Value = new TokenInfo(scalar.Groups["value"].Value) });
                return;
            }

            var assignment = PgSimpleAssignment.Match(body);
            if (routine.Type == RoutineType.PROCEDURE && assignment.Success)
            {
                string name = assignment.Groups["name"].Value;
                routine.Statements.Add(new DeclareVariableStatement
                {
                    Name = new TokenInfo(name) { Type = TokenType.VariableName },
                    DataType = new TokenInfo(CanonicalPostgresType(assignment.Groups["type"].Value))
                });
                routine.Statements.Add(new SetStatement
                {
                    Key = new TokenInfo(name) { Type = TokenType.VariableName },
                    Value = new TokenInfo(assignment.Groups["value"].Value)
                });
                return;
            }

            throw new NotSupportedException("The PL/pgSQL body is outside the supported portable subset; use a target-specific routine.");
        }

        private static string CanonicalPostgresType(string name) => name.ToLowerInvariant() switch
        {
            "int" or "int4" => "integer",
            "int2" => "smallint",
            "int8" => "bigint",
            var value => value
        };
    }
}
