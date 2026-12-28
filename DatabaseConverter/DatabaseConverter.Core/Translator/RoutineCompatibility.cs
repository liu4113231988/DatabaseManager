using DatabaseInterpreter.Model;
using SqlAnalyser.Core;
using SqlAnalyser.Model;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

namespace DatabaseConverter.Core
{
    // Keep target capabilities explicit. When a routine's result contract cannot
    // be represented, do not publish an executable-looking but incorrect script.
    internal static partial class RoutineCompatibility
    {
        private const string ExpressionPrefix = "SELECT ";

        private static readonly Regex LanguageClause = new Regex(
            @"\bLANGUAGE\s+(?<lang>[A-Za-z_][A-Za-z0-9_]*)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // PostgreSQL argument modes are dropped by the grammar, so they have to be
        // rejected from the raw text before the signature is regenerated.
        private static readonly Regex ParameterMode = new Regex(
            @"\b(?:OUT|INOUT|VARIADIC)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex Assignment = new Regex(
            @"\A(?<name>[A-Za-z_][A-Za-z0-9_$]*)\s*:=\s*(?<value>[\s\S]+)\z",
            RegexOptions.CultureInvariant);

        private static readonly Regex DeclarationHead = new Regex(
            @"\A(?<name>[A-Za-z_][A-Za-z0-9_$]*)\s+(?<type>[\s\S]+)\z",
            RegexOptions.CultureInvariant);

        private static readonly Regex DeclarationModifier = new Regex(
            @"\b(?:CONSTANT|COLLATE|CURSOR|ALIAS)\b|%TYPE|%ROWTYPE",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Clauses that either map to the target default or are preserved by the
        // generated script. Anything else left in the header/trailer is rejected.
        private static readonly Regex[] DroppedClauses =
        {
            new Regex(@"\bLANGUAGE\s+[A-Za-z_][A-Za-z0-9_]*\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            new Regex(@"\bSECURITY\s+INVOKER\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            new Regex(@"\bCALLED\s+ON\s+NULL\s+INPUT\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            new Regex(@"\bPARALLEL\s+UNSAFE\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            new Regex(@"\bVOLATILE\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
        };

        // 块结构的终止关键字：普通块只认 END，IF 分支还认 ELSIF / ELSE，CASE 分支还认 WHEN / ELSE。
        private static readonly string[] BlockEnd = { "END" };
        private static readonly string[] IfBranchEnd = { "ELSIF", "ELSEIF", "ELSE", "END" };
        private static readonly string[] CaseBranchEnd = { "WHEN", "ELSE", "END" };
        private static readonly string[] ExceptionHandlerEnd = { "WHEN", "END" };

        private static readonly ConditionalWeakTable<RoutineScript, RoutineDefinitionBuilder> DefinitionBuilders = new();

        /// <summary>
        /// PL/pgSQL 正文里的 <c>::</c> 在解析前要改写成 <c>CAST(... AS ...)</c>，
        /// 改写会改变文本长度；同时 ScriptTokenProcessor 依赖 token 坐标从定义原文恢复符号。
        /// 这里记录每个被改写表达式/语句的区间，一边解析一边把 token 坐标平移到改写后的定义上，
        /// 最后把同一批改写应用到定义文本，保证坐标与文本一致。
        /// </summary>
        private sealed class RoutineDefinitionBuilder
        {
            private readonly string original;
            private readonly List<DefinitionEdit> edits = new();

            public RoutineDefinitionBuilder(string original)
            {
                this.original = original;
            }

            private readonly record struct DefinitionEdit(int Start, int Length, string Replacement);

            private int DeltaBefore(int position)
            {
                int delta = 0;

                foreach (DefinitionEdit edit in this.edits)
                {
                    if (edit.Start < position)
                        delta += edit.Replacement.Length - edit.Length;
                }

                return delta;
            }

            public int NormalizeStatement(int originalStart, string text, out string normalized)
            {
                normalized = text;

                if (text.Contains("::", StringComparison.Ordinal))
                {
                    try
                    {
                        normalized = new PostgreSqlRuleAnalyser(text).NormalizePostfixCasts();
                    }
                    catch (FormatException)
                    {
                        // 语法错误交给常规解析返回诊断；未改写时 :: 会被残留检查拦下。
                        normalized = text;
                    }
                }

                return this.Register(originalStart, text, normalized);
            }

            public int NormalizeExpression(int originalStart, string expression, out string normalized)
            {
                normalized = NormalizePostfixCastText(expression);

                return this.Register(originalStart, expression, normalized);
            }

            private int Register(int originalStart, string originalText, string normalized)
            {
                int newStart = originalStart + this.DeltaBefore(originalStart);

                if (!string.Equals(normalized, originalText, StringComparison.Ordinal))
                    this.edits.Add(new DefinitionEdit(originalStart, originalText.Length, normalized));

                return newStart;
            }

            public string Build()
            {
                if (this.edits.Count == 0)
                    return this.original;

                var builder = new StringBuilder(this.original.Length);

                int cursor = 0;

                foreach (DefinitionEdit edit in this.edits.OrderBy(item => item.Start))
                {
                    if (edit.Start < cursor)
                        throw new InvalidOperationException("PL/pgSQL expression rewrites overlap; token positions cannot be preserved.");

                    builder.Append(this.original, cursor, edit.Start - cursor);
                    builder.Append(edit.Replacement);
                    cursor = edit.Start + edit.Length;
                }

                builder.Append(this.original, cursor, this.original.Length - cursor);

                return builder.ToString();
            }
        }

        private static RoutineDefinitionBuilder GetDefinitionBuilder(RoutineScript routine)
        {
            return DefinitionBuilders.TryGetValue(routine, out RoutineDefinitionBuilder builder) ? builder : null;
        }

        public static string Prepare(RoutineScript routine, DatabaseType source, DatabaseType target, string definition)
        {
            if (target == DatabaseType.Sqlite)
                throw new NotSupportedException("SQLite does not support SQL-defined functions or stored procedures.");

            // 隐式记录循环只有 Oracle / PostgreSQL 有等价写法。PostgreSQL 源的正文要等解析完
            // 正文才知道有没有这种循环，那条检查在 TranslatePortablePostgresRoutine 里；
            // 其他源（Oracle / MySQL / SQL Server）在这里就能判断。
            if (source != DatabaseType.Postgres
                && target is not (DatabaseType.Oracle or DatabaseType.Postgres)
                && routine.Statements.Any(HasCursorForLoop))
                throw new NotSupportedException("A FOR <record> IN <query> loop has no equivalent in the target: it needs one variable per selected column with its declared type. Rewrite the loop as an explicit cursor with typed variables, or convert it to PostgreSQL / Oracle.");

            // MySQL 的 DECLARE ... HANDLER 必须出现在块的第一个语句位置，而生成器是按语句
            // 原位置输出的：处理器会被放到受保护语句之后（实际还会被声明区重复输出一遍），
            // 生成出来的例程既不能编译也不是原来的语义。任何来源的异常块都拒绝
            // （PostgreSQL 源的正文要等解析完才看得见，那条在下面单独查）。
            if (source != DatabaseType.Postgres && target == DatabaseType.MySql
                && routine.Statements.Any(HasExceptionBlock))
                throw new NotSupportedException("MySQL requires DECLARE ... HANDLER as the first statement of a block; the generator emits the handler in place, so the exception block cannot be reproduced. Rewrite the recovery as explicit checks, or convert to Oracle / PostgreSQL.");

            // MySQL 的例程生成器不输出参数默认值，静默丢弃会改变调用方的可选参数契约。
            if (target == DatabaseType.MySql && routine.Parameters.Any(parameter => parameter.DefaultValue != null))
                throw new NotSupportedException("The MySQL generator cannot keep parameter default values; make the default explicit at every call site or use a target that supports it.");

            ExceptionCompatibility.Prepare(routine, source, target);

            if (source == DatabaseType.Postgres)
            {
                return TranslatePortablePostgresRoutine(routine, target, definition);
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
            {
                PrepareSqlServerCursor(routine, definition);
                ValidateSqlServerProcedure(routine.Statements);
            }

            return definition;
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
                    case DeclareCursorStatement { SqlServerCursorSyntax: null }:
                        throw UnsupportedCursor("the declaration has no verified source syntax");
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

        /// <summary>
        /// The PostgreSQL grammar parses the signature but not the routine body: it is a
        /// dollar-quoted literal. Translate the portable subset of that literal and reject
        /// everything else, so no routine is emitted with a silently changed contract.
        /// </summary>
        private static string TranslatePortablePostgresRoutine(RoutineScript routine, DatabaseType target, string definition)
        {
            PostgresRoutineText text = ReadDollarQuotedBody(definition);
            (string parameters, int afterParameters) = ReadParameterList(text.Header);

            if (ParameterMode.IsMatch(parameters))
                throw Unsupported("OUT, INOUT and VARIADIC parameters lose their direction during conversion; use an explicit result contract.");

            if (parameters.Contains('"'))
                throw Unsupported("Quoted parameter names cannot be mapped to every target; rename them to unquoted lowercase identifiers.");

            string residue = StripReturnClause(routine, text.Header.Substring(afterParameters));
            ValidateRoutineOptions(residue + " " + text.Trailer);

            string language = ReadLanguage(text.Header + " " + text.Trailer);

            routine.Statements.Clear();

            var builder = new RoutineDefinitionBuilder(definition);
            DefinitionBuilders.Add(routine, builder);

            string normalizedDefinition;

            try
            {
                if (string.Equals(language, "sql", StringComparison.OrdinalIgnoreCase))
                    AddSqlLanguageBody(routine, text.Body, text.BodyStart);
                else if (string.Equals(language, "plpgsql", StringComparison.OrdinalIgnoreCase))
                    AddPlPgSqlBody(routine, text.Body, text.BodyStart);
                else
                    throw Unsupported($"The body language '{language ?? "unspecified"}' is not converted; only SQL and PL/pgSQL bodies are supported.");

                normalizedDefinition = builder.Build();
            }
            finally
            {
                DefinitionBuilders.Remove(routine);
            }

            // PL/pgSQL 的 SELECT INTO 取首行，无结果时把变量置空；目标方言的 SELECT INTO 语义不同
            // （Oracle 无数据抛 NO_DATA_FOUND，T-SQL/MySQL 保留旧值且 T-SQL 多行取最后一行），
            // 统一改写为：先把目标变量置空，再用单行查询赋值。
            RewriteSelectIntoStatements(routine.Statements);

            // 隐式记录循环（FOR rec IN SELECT ...）只有 PostgreSQL / Oracle 有等价写法：
            // T-SQL 与 MySQL 必须按结果列逐个声明带类型的变量，而列类型不在例程定义里，
            // 得先读源库元数据 —— 没有把握就不生成。
            if (target is DatabaseType.SqlServer or DatabaseType.MySql
                && routine.Statements.Any(HasCursorForLoop))
                throw new NotSupportedException("A FOR <record> IN <query> loop has no equivalent in the target: it needs one variable per selected column with its declared type, and that type is not in the routine definition. Rewrite the loop as an explicit cursor with typed variables, or convert it to PostgreSQL / Oracle.");

            // PL/pgSQL 进入异常处理器前回滚整个受保护块。Oracle 和 SQL Server 的处理器不会做这一步。
            if (routine.Statements.Any(HasExceptionBlock))
            {
                if (target is DatabaseType.Oracle or DatabaseType.SqlServer)
                    throw new NotSupportedException($"A PL/pgSQL EXCEPTION block rolls back all changes made by its guarded statements before running the handler. {target} does not automatically roll back the guarded block. Rewrite the recovery with explicit transaction handling or use PostgreSQL.");

                if (target == DatabaseType.MySql)
                    throw new NotSupportedException("MySQL requires DECLARE ... HANDLER as the first statement of a block; the generator emits the handler in place, so the exception block cannot be reproduced. Rewrite the recovery as explicit checks, or convert to Oracle / PostgreSQL.");
            }

            if (routine.Type == RoutineType.FUNCTION)
            {
                if (!EndsWithReturn(routine.Statements))
                    throw Unsupported("A function body must end with RETURN <expression> on every path so the converted routine still returns a value.");

                if (target == DatabaseType.SqlServer && routine.Statements.Any(IsSqlServerFunctionRestricted))
                    throw new NotSupportedException("A SQL Server scalar function cannot contain data modification or query statements; move that logic to a procedure and keep the function to a single RETURN expression.");

                // RAISERROR 在 T-SQL 标量函数里被拒绝（side-effecting operator），
                // 所以 RAISE EXCEPTION 只能转成过程或由调用方校验。
                if (target == DatabaseType.SqlServer && routine.Statements.Any(RaisesError))
                    throw new NotSupportedException("A SQL Server scalar function cannot raise errors (RAISERROR is not allowed inside a user-defined function); move the validation to the caller or to a procedure.");

                // PRINT 在 T-SQL 标量函数里同样是 side-effecting operator（Msg 443），
                // MySQL 存储函数不允许返回结果集（SELECT 会报 Error 1415）。
                if (target == DatabaseType.SqlServer && routine.Statements.Any(PrintsMessage))
                    throw new NotSupportedException("A SQL Server scalar function cannot print messages (PRINT is not allowed inside a user-defined function); move the notice to the caller or to a procedure.");

                if (target == DatabaseType.MySql && routine.Statements.Any(PrintsMessage))
                    throw new NotSupportedException("A MySQL stored function cannot emit messages reliably (RETURN clears its diagnostics); move the notice to the caller or to a procedure.");

                // SQL Server 要求标量函数的最后一条语句字面上就是 RETURN（Msg 455），
                // 它不做控制流分析：IF / CASE 分支里的 RETURN 不算数。
                // 这里补一条不可达的 RETURN NULL，满足编译期约束（所有路径都已经返回过）。
                if (target == DatabaseType.SqlServer && routine.Statements[^1] is not ReturnStatement)
                {
                    routine.Statements.Add(new ReturnStatement
                    {
                        Value = new TokenInfo("NULL") { Type = TokenType.General }
                    });
                }
            }

            if (target is DatabaseType.SqlServer or DatabaseType.MySql)
            {
                int messageIndex = 0;
                int rangeIndex = 0;
                var iteratorNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (Statement statement in EnumerateStatements(routine.Statements))
                {
                    if (target == DatabaseType.SqlServer && statement is CaseStatement @case
                        && @case.Items[^1].Type != IfStatementType.ELSE)
                        throw Unsupported("A CASE statement without ELSE raises CASE_NOT_FOUND when no branch matches. Add an explicit ELSE branch before converting to SQL Server.");

                    if (statement is PrintStatement { Level: not null } notice && target == DatabaseType.MySql)
                    {
                        // SIGNAL MESSAGE_TEXT is limited to 128 characters. A longer or unbounded
                        // message must never turn a non-fatal notice into a runtime error.
                        long width = 0;
                        foreach (var (literal, argument) in notice.FormatParts)
                        {
                            if (literal?.Any(char.IsSurrogate) == true)
                                throw Unsupported("MySQL diagnostic MESSAGE_TEXT uses utf8mb3; a supplementary Unicode character cannot be represented without changing the message.");
                            int? bound = argument == null
                                ? literal[1..^1].Replace("''", "'").Length
                                : GetIntegralMessageWidth(routine, argument.Symbol);
                            if (bound == null || (width += bound.Value) > 128)
                                throw Unsupported("MySQL diagnostic MESSAGE_TEXT has a 128-character limit. The message exceeds it or an argument has no proven length bound; shorten it or explicitly redesign the diagnostic. A SELECT would add a result set.");
                        }
                        notice.MessageVariableName = GetGeneratedVariableName(definition, "__dbm_notice_", ref messageIndex);
                    }

                    if (statement is RaiseErrorStatement raise)
                        raise.MessageVariableName = GetGeneratedVariableName(definition, "__dbm_raise_", ref messageIndex);

                    if (statement is LoopStatement { LoopCursorInfo: { IsIntegerIterate: true } range })
                    {
                        if (target == DatabaseType.SqlServer && routine.Type == RoutineType.FUNCTION)
                            throw Unsupported("SQL Server scalar functions cannot raise the error required for a null integer FOR bound. Use a procedure or rewrite the loop with explicit null handling.");

                        if (!iteratorNames.Add(range.IteratorName.Symbol))
                            throw Unsupported($"The FOR iterator '{range.IteratorName.Symbol}' is used by more than one loop. Use a distinct iterator name for each loop before converting to {target}.");

                        range.EndVariableName = GetGeneratedVariableName(definition, "__dbm_for_end_", ref rangeIndex);
                    }
                }
            }

            return normalizedDefinition;
        }

        private static string GetGeneratedVariableName(string definition, string prefix, ref int index)
        {
            string name;
            do
            {
                name = prefix + (++index).ToString(CultureInfo.InvariantCulture);
            } while (definition.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0);

            return name;
        }

        private static IEnumerable<Statement> EnumerateStatements(IEnumerable<Statement> statements)
        {
            foreach (Statement statement in statements)
            {
                yield return statement;

                IEnumerable<Statement> children = statement switch
                {
                    IfStatement @if => @if.Items.SelectMany(item => item.Statements),
                    CaseStatement @case => @case.Items.SelectMany(item => item.Statements),
                    WhileStatement loop => loop.Statements,
                    _ => Enumerable.Empty<Statement>()
                };

                foreach (Statement child in EnumerateStatements(children))
                    yield return child;
            }
        }

        /// <summary>
        /// 函数返回值的完整性检查：最后一条要么是 RETURN 表达式，要么是带 ELSE 的 IF
        /// 且每个分支都以 RETURN 结束。只认能静态确认的形态，其余一律拒绝。
        /// </summary>
        private static bool EndsWithReturn(IReadOnlyList<Statement> statements)
        {
            return statements.Count > 0 && EndsWithReturn(statements[^1]);
        }

        private static bool EndsWithReturn(Statement statement) => statement switch
        {
            ReturnStatement { Value: not null } => true,
            ReturnStatement { Query: not null } => true,
            // 抛出异常后不会继续往下走，函数不会带着未赋值的返回离开。
            RaiseErrorStatement => true,
            IfStatement @if when @if.Items.Count > 0 && @if.Items[^1].Type == IfStatementType.ELSE =>
                @if.Items.All(item => EndsWithReturn(item.Statements)),
            // CASE 语句只有带 ELSE 时才覆盖全部取值；否则没匹配到 WHEN 会继续往下执行。
            CaseStatement @case when @case.Items.Count > 0 && @case.Items[^1].Type == IfStatementType.ELSE =>
                @case.Items.All(item => EndsWithReturn(item.Statements)),
            // 异常块的两条出口都要返回：被保护语句正常走完，或者处理器接住异常。
            TryCatchStatement handler => EndsWithReturn(handler.TryStatements)
                                         && EndsWithReturn(handler.CatchStatements),
            _ => false
        };

        private static readonly Regex VariableNamePattern = new Regex(
            @"\A[A-Za-z_][A-Za-z0-9_$]*\z", RegexOptions.CultureInvariant);

        /// <summary>
        /// 把 PL/pgSQL 的 <c>SELECT ... INTO 变量</c> 改写为「变量置空 + 单行查询赋值」：
        /// 无结果时变量是 NULL（而不是保留旧值或抛 NO_DATA_FOUND），多行时只取第一行
        /// （而不是抛 TOO_MANY_ROWS 或取最后一行）。目标生成器负责把单行限制翻译成
        /// TOP 1 / LIMIT 1 / FETCH NEXT 1 ROWS ONLY。
        /// </summary>
        private static void RewriteSelectIntoStatements(List<Statement> statements)
        {
            for (int i = 0; i < statements.Count; i++)
            {
                Statement statement = statements[i];

                switch (statement)
                {
                    case SelectStatement select when select.Intos?.Count > 0:
                        RewriteSelectInto(statements, i, select);
                        // 改写后当前位置是 NULL 初始化，随后才是单行查询；跳过它们，避免重复改写。
                        i += select.Intos.Count;
                        break;
                    case IfStatement @if:
                        foreach (IfStatementItem item in @if.Items)
                            RewriteSelectIntoStatements(item.Statements);
                        break;
                    case CaseStatement @case:
                        foreach (IfStatementItem item in @case.Items)
                            RewriteSelectIntoStatements(item.Statements);
                        break;
                    case WhileStatement @while:
                        RewriteSelectIntoStatements(@while.Statements);
                        break;
                    case TryCatchStatement handler:
                        RewriteSelectIntoStatements(handler.TryStatements);
                        RewriteSelectIntoStatements(handler.CatchStatements);
                        break;
                }
            }
        }

        private static void RewriteSelectInto(List<Statement> statements, int index, SelectStatement select)
        {
            if (select.UnionStatements?.Count > 0 || select.WithStatements?.Count > 0)
                throw Unsupported("SELECT ... INTO with a CTE or set operation is not converted; rewrite it as a scalar subquery assignment.");

            if (select.Intos.Count != select.Columns.Count)
                throw Unsupported("SELECT ... INTO needs one target variable per selected column.");

            if (select.Columns.Any(column => column.Symbol?.Trim() == "*"))
                throw Unsupported("SELECT ... INTO with a wildcard column cannot be converted; list the selected columns explicitly.");

            // PG 语法包不保留 OFFSET 的表达式（StartRowIndex.Symbol 为空），不能确认首行位置，宁可不转。
            if (select.LimitInfo?.StartRowIndex?.Symbol is { Length: > 0 } start && start != "0")
                throw Unsupported("SELECT ... INTO with OFFSET changes which row is read; rewrite it as a scalar subquery assignment.");

            string rowCount = select.LimitInfo?.RowCount?.Symbol?.Trim();
            if (select.LimitInfo != null && rowCount != null && !rowCount.Equals("ALL", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(rowCount, NumberStyles.None, CultureInfo.InvariantCulture, out int limit) || limit <= 0)
                    throw Unsupported("SELECT ... INTO needs a positive literal LIMIT to preserve first-row semantics.");
            }

            var assignments = new List<Statement>();

            foreach (TokenInfo into in select.Intos)
            {
                string name = into.Symbol?.Trim();

                if (string.IsNullOrEmpty(name) || !VariableNamePattern.IsMatch(name))
                    throw Unsupported("SELECT ... INTO target must be a plain PL/pgSQL variable.");

                into.Symbol = name;
                // 语法包把 INTO 变量标成 TableName；不改回 VariableName 会被当成建临时表。
                into.Type = TokenType.VariableName;

                assignments.Add(new SetStatement
                {
                    Key = new TokenInfo(name) { Type = TokenType.VariableName },
                    Value = new TokenInfo("NULL") { Type = TokenType.General }
                });
            }

            select.LimitInfo = null;
            select.TopInfo = new SelectTopInfo
            {
                TopCount = new TokenInfo("1") { Type = TokenType.General }
            };

            statements.RemoveAt(index);
            statements.InsertRange(index, assignments);
            statements.Insert(index + assignments.Count, select);
        }

        private static bool IsSqlServerFunctionRestricted(Statement statement) => statement switch
        {
            InsertStatement or UpdateStatement or DeleteStatement or TruncateStatement => true,
            SelectStatement => true,
            IfStatement @if => @if.Items.Any(item => item.Statements.Any(IsSqlServerFunctionRestricted)),
            CaseStatement @case => @case.Items.Any(item => item.Statements.Any(IsSqlServerFunctionRestricted)),
            WhileStatement @while => @while.Statements.Any(IsSqlServerFunctionRestricted),
            _ => false
        };

        private static bool RaisesError(Statement statement) => statement switch
        {
            RaiseErrorStatement => true,
            IfStatement @if => @if.Items.Any(item => item.Statements.Any(RaisesError)),
            CaseStatement @case => @case.Items.Any(item => item.Statements.Any(RaisesError)),
            WhileStatement @while => @while.Statements.Any(RaisesError),
            TryCatchStatement handler => handler.TryStatements.Any(RaisesError) || handler.CatchStatements.Any(RaisesError),
            _ => false
        };

        private static bool PrintsMessage(Statement statement) => statement switch
        {
            PrintStatement => true,
            IfStatement @if => @if.Items.Any(item => item.Statements.Any(PrintsMessage)),
            CaseStatement @case => @case.Items.Any(item => item.Statements.Any(PrintsMessage)),
            WhileStatement @while => @while.Statements.Any(PrintsMessage),
            TryCatchStatement handler => handler.TryStatements.Any(PrintsMessage) || handler.CatchStatements.Any(PrintsMessage),
            _ => false
        };

        /// <summary>嵌套在任意分支里的 PL/pgSQL 异常块。</summary>
        private static bool HasExceptionBlock(Statement statement)
        {
            if (statement is TryCatchStatement)
                return true;

            return statement switch
            {
                IfStatement @if => @if.Items.Any(item => item.Statements.Any(HasExceptionBlock)),
                CaseStatement @case => @case.Items.Any(item => item.Statements.Any(HasExceptionBlock)),
                WhileStatement @while => @while.Statements.Any(HasExceptionBlock),
                _ => false
            };
        }

        /// <summary>嵌套在任意分支里的隐式记录循环（FOR rec IN SELECT ...）。</summary>
        private static bool HasCursorForLoop(Statement statement)
        {
            // LoopStatement 是 WhileStatement 的子类，整数区间 FOR 与 WHILE 在这里都不能命中。
            if (statement is LoopStatement { LoopCursorInfo.IsIntegerIterate: false })
                return true;

            return statement switch
            {
                IfStatement @if => @if.Items.Any(item => item.Statements.Any(HasCursorForLoop)),
                CaseStatement @case => @case.Items.Any(item => item.Statements.Any(HasCursorForLoop)),
                WhileStatement @while => @while.Statements.Any(HasCursorForLoop),
                TryCatchStatement handler => handler.TryStatements.Any(HasCursorForLoop)
                                              || handler.CatchStatements.Any(HasCursorForLoop),
                _ => false
            };
        }

        #region definition text

        private readonly record struct PostgresRoutineText(string Header, string Body, int BodyStart, string Trailer);

        private static PostgresRoutineText ReadDollarQuotedBody(string definition)
        {
            Match open = Regex.Match(definition, @"\bAS\b\s*(?<tag>\$(?:[A-Za-z_][A-Za-z0-9_]*)?\$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            if (!open.Success)
                throw Unsupported("The routine body must be a dollar-quoted string literal.");

            string tag = open.Groups["tag"].Value;
            int bodyStart = open.Groups["tag"].Index + tag.Length;
            int close = definition.IndexOf(tag, bodyStart, StringComparison.Ordinal);

            if (close < 0)
                throw Unsupported("The dollar-quote tag that closes the routine body is missing.");

            return new PostgresRoutineText(
                definition.Substring(0, open.Index),
                definition.Substring(bodyStart, close - bodyStart),
                bodyStart,
                definition.Substring(close + tag.Length));
        }

        private static (string Parameters, int End) ReadParameterList(string header)
        {
            int open = header.IndexOf('(');

            if (open < 0)
                throw Unsupported("The routine parameter list could not be read.");

            int depth = 0;

            for (int i = open; i < header.Length; i++)
            {
                char c = header[i];

                if (c == '\'' || c == '"')
                {
                    i = SkipQuoted(header, i) - 1;
                    continue;
                }

                if (c == '(')
                {
                    depth++;
                    continue;
                }

                if (c != ')')
                    continue;

                depth--;

                if (depth == 0)
                    return (header.Substring(open + 1, i - open - 1), i + 1);
            }

            throw Unsupported("The routine parameter list is not closed.");
        }

        private static string StripReturnClause(RoutineScript routine, string afterParameters)
        {
            Match returns = Regex.Match(afterParameters, @"\s*RETURNS\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            if (!returns.Success)
                return afterParameters;

            string returnType = routine.ReturnDataType?.Symbol?.Trim();

            if (string.IsNullOrEmpty(returnType))
                throw Unsupported($"The RETURNS clause '{Shorten(afterParameters.Trim())}' cannot be represented; only scalar return types are converted.");

            if (Regex.IsMatch(returnType, @"\ASETOF\b", RegexOptions.IgnoreCase))
                throw Unsupported("A set-returning function has no equivalent in the supported subset; rewrite it as a table-returning routine.");

            int index = afterParameters.IndexOf(returnType, returns.Index + returns.Length, StringComparison.Ordinal);

            if (index < 0)
                throw Unsupported("The declared return type could not be matched against the routine header.");

            return afterParameters.Substring(index + returnType.Length);
        }

        private static void ValidateRoutineOptions(string text)
        {
            string residue = text;

            foreach (Regex clause in DroppedClauses)
                residue = clause.Replace(residue, " ");

            residue = residue.Trim().Trim(';').Trim();

            if (residue.Length > 0)
                throw Unsupported($"The routine attribute '{Shorten(residue)}' has no target equivalent and would be silently dropped.");
        }

        private static string ReadLanguage(string text)
        {
            Match match = LanguageClause.Match(text);

            return match.Success ? match.Groups["lang"].Value : null;
        }

        #endregion

        #region body

        private static void AddSqlLanguageBody(RoutineScript routine, string body, int bodyStart)
        {
            List<Statement> statements = ParseSqlStatements(routine, body, bodyStart);

            if (routine.Type != RoutineType.FUNCTION)
            {
                routine.Statements.AddRange(statements);
                return;
            }

            if (statements.Count > 0 && statements[^1] is SelectStatement select
                && select.Columns.Count == 1)
            {
                if (IsScalarSelect(select))
                {
                    statements.RemoveAt(statements.Count - 1);
                    routine.Statements.AddRange(statements);
                    routine.Statements.Add(new ReturnStatement { Value = select.Columns[0] });
                    return;
                }

                if (select.TableName != null || select.FromItems?.Count > 0)
                {
                    if (select.Intos?.Count > 0)
                        throw Unsupported("SELECT ... INTO inside a SQL-language function does not return a value; rewrite it as a PL/pgSQL assignment.");

                    if (select.UnionStatements?.Count > 0 || select.WithStatements?.Count > 0)
                        throw Unsupported("A SQL-language function query with a CTE or set operation is not converted; rewrite it as a PL/pgSQL body.");

                    if (select.Columns[0].Symbol?.TrimEnd().EndsWith("*") == true)
                        throw Unsupported("A SQL-language function query with a wildcard column cannot be converted; list the selected column explicitly.");

                    statements.RemoveAt(statements.Count - 1);
                    routine.Statements.AddRange(statements);
                    // PostgreSQL 的 LANGUAGE sql 函数把末条单列查询的标量结果作为返回值：
                    // 无行返回 NULL、多行报错。各目标方言的标量子查询规则相同，统一生成 RETURN (SELECT ...)。
                    routine.Statements.Add(new ReturnStatement { Query = select });
                    return;
                }
            }

            throw Unsupported("A SQL-language function body must end with a single-column SELECT over its own expressions or over tables; rewrite other shapes as a PL/pgSQL body.");
        }

        /// <summary>
        /// 只有不读取表的单列 SELECT 才能直接当作 RETURN 值；带 FROM 的查询走 RETURN (SELECT ...)。
        /// </summary>
        private static bool IsScalarSelect(SelectStatement select)
        {
            return select.TableName == null
                && !(select.FromItems?.Count > 0)
                && !(select.UnionStatements?.Count > 0)
                && !(select.WithStatements?.Count > 0)
                && !(select.Intos?.Count > 0)
                && !(select.GroupBy?.Count > 0)
                && select.Where == null
                && select.Having == null;
        }

        private static void AddPlPgSqlBody(RoutineScript routine, string body, int bodyStart)
        {
            int start = SkipTrivia(body, 0);
            int declareStart = -1;
            int beginStart;

            if (IsKeywordAt(body, start, "DECLARE"))
            {
                declareStart = start + "DECLARE".Length;
                beginStart = FindKeyword(body, declareStart, "BEGIN");

                if (beginStart < 0)
                    throw Unsupported("The PL/pgSQL body is missing its BEGIN block.");
            }
            else if (IsKeywordAt(body, start, "BEGIN"))
            {
                beginStart = start;
            }
            else
            {
                throw Unsupported("The PL/pgSQL body must start with DECLARE or BEGIN.");
            }

            int end = body.Length - 1;

            while (end >= 0 && (char.IsWhiteSpace(body[end]) || body[end] == ';'))
                end--;

            int endStart = end - ("END".Length - 1);

            if (endStart < beginStart
                || !body.AsSpan(endStart, "END".Length).Equals("END", StringComparison.OrdinalIgnoreCase)
                || (endStart > 0 && IsWordChar(body[endStart - 1])))
                throw Unsupported("The PL/pgSQL body must end with a single END statement.");

            if (declareStart >= 0)
                AddDeclarations(routine, body, declareStart, beginStart, bodyStart);

            int index = beginStart + "BEGIN".Length;

            routine.Statements.AddRange(ParsePlPgSqlBlock(routine, body, bodyStart, ref index, endStart, null));
        }

        /// <summary>
        /// 按块结构读取 PL/pgSQL 正文：IF / ELSIF / ELSE / END IF 与嵌套 BEGIN ... END 需要递归，
        /// 其余语句仍走逐语句的受限翻译。terminators 为 null 表示读到正文末尾为止。
        /// </summary>
        private static List<Statement> ParsePlPgSqlBlock(RoutineScript routine, string body, int bodyStart,
            ref int index, int end, string[] terminators)
        {
            var statements = new List<Statement>();

            while (true)
            {
                index = SkipTrivia(body, index);

                if (index >= end || IsAnyKeywordAt(body, index, terminators))
                    return statements;

                string word = LeadingWordAt(body, index);

                if (word.Equals("IF", StringComparison.OrdinalIgnoreCase))
                {
                    statements.Add(ParsePlPgSqlIf(routine, body, bodyStart, ref index, end));
                    continue;
                }

                if (word.Equals("WHILE", StringComparison.OrdinalIgnoreCase))
                {
                    statements.Add(ParsePlPgSqlWhile(routine, body, bodyStart, ref index, end));
                    continue;
                }

                if (word.Equals("FOR", StringComparison.OrdinalIgnoreCase))
                {
                    statements.Add(ParsePlPgSqlFor(routine, body, bodyStart, ref index, end));
                    continue;
                }

                if (word.Equals("LOOP", StringComparison.OrdinalIgnoreCase))
                {
                    statements.Add(ParsePlPgSqlLoop(routine, body, bodyStart, ref index, end));
                    continue;
                }

                if (word.Equals("CASE", StringComparison.OrdinalIgnoreCase))
                {
                    statements.Add(ParsePlPgSqlCase(routine, body, bodyStart, ref index, end));
                    continue;
                }

                if (word.Equals("EXCEPTION", StringComparison.OrdinalIgnoreCase))
                {
                    // 只有例程最外层的 BEGIN ... EXCEPTION ... END 能直接对上生成器的块结构：
                    // 处理器会把整段输出成「受保护语句 + EXCEPTION 段」，嵌套块里这样做会把后面的
                    // 兄弟语句卷进异常处理器。嵌套形态一律拒绝。
                    if (terminators != null)
                        throw Unsupported("An EXCEPTION section is only converted on the routine's outermost BEGIN ... END. A nested exception block changes which statements the handler wraps; move it to the top level or split the routine.");

                    TryCatchStatement handler = ParsePlPgSqlException(routine, body, bodyStart, ref index, end, statements);

                    statements.Clear();
                    statements.Add(handler);

                    continue;
                }

                if (word.Equals("DECLARE", StringComparison.OrdinalIgnoreCase))
                {
                    throw Unsupported("A DECLARE inside a nested block introduces a scope that has no portable equivalent; move the declaration to the routine header.");
                }

                if (word.Equals("BEGIN", StringComparison.OrdinalIgnoreCase))
                {
                    // 嵌套块只是多一层作用域，展开成同一条语句序列；块内 DECLARE 仍不支持。
                    index += "BEGIN".Length;

                    statements.AddRange(ParsePlPgSqlBlock(routine, body, bodyStart, ref index, end, BlockEnd));

                    if (!IsAnyKeywordAt(body, index, BlockEnd))
                        throw Unsupported("A nested BEGIN block is not closed by END.");

                    index = SkipOptionalSemicolon(body, index + "END".Length, end);
                    continue;
                }

                int statementEnd = FindStatementEnd(body, index, end);

                AddPlPgSqlStatement(routine, body.Substring(index, statementEnd - index), bodyStart + index, statements);

                index = SkipOptionalSemicolon(body, statementEnd, end);
            }
        }

        /// <summary>
        /// 只转换 <c>WHEN OTHERS THEN</c>：具名条件（<c>unique_violation</c>、<c>SQLSTATE 'xxxxx'</c>）
        /// 需要跨方言的错误码映射，各目标对不上。处理器语句仍走同一个受限语句翻译。
        /// </summary>
        private static TryCatchStatement ParsePlPgSqlException(RoutineScript routine, string body, int bodyStart,
            ref int index, int end, List<Statement> guarded)
        {
            index += "EXCEPTION".Length;

            var handler = new TryCatchStatement();

            handler.TryStatements.AddRange(guarded);

            int handlers = 0;

            while (true)
            {
                index = SkipTrivia(body, index);

                if (index >= end || IsKeywordAt(body, index, "END"))
                    break;

                if (!IsKeywordAt(body, index, "WHEN"))
                    throw Unsupported("The EXCEPTION section must consist of WHEN <condition> THEN <statements> handlers.");

                int conditionStart = index + "WHEN".Length;
                int thenIndex = FindKeyword(body, conditionStart, "THEN");

                if (thenIndex < 0 || thenIndex >= end)
                    throw Unsupported("A WHEN clause in the EXCEPTION section has no THEN.");

                string condition = body.Substring(conditionStart, thenIndex - conditionStart).Trim();

                if (!condition.Equals("OTHERS", StringComparison.OrdinalIgnoreCase))
                    throw Unsupported($"The exception condition '{Shorten(condition)}' needs a cross-dialect error-code mapping (for example PostgreSQL unique_violation versus Oracle DUP_VAL_ON_INDEX); only WHEN OTHERS is converted.");

                if (++handlers > 1)
                    throw Unsupported("Only a single WHEN OTHERS handler is converted: PostgreSQL requires it to be the last handler and there is nothing left to add after it.");

                index = thenIndex + "THEN".Length;

                handler.CatchStatements.AddRange(
                    ParsePlPgSqlBlock(routine, body, bodyStart, ref index, end, ExceptionHandlerEnd));
            }

            if (handlers == 0)
                throw Unsupported("The EXCEPTION section has no WHEN handler.");

            return handler;
        }

        private static IfStatement ParsePlPgSqlIf(RoutineScript routine, string body, int bodyStart, ref int index, int end)
        {
            var statement = new IfStatement();

            index += "IF".Length;

            while (true)
            {
                index = SkipTrivia(body, index);

                int thenIndex = FindKeyword(body, index, "THEN");

                if (thenIndex < 0 || thenIndex >= end)
                    throw Unsupported("The IF statement has no THEN clause.");

                statement.Items.Add(new IfStatementItem
                {
                    Type = statement.Items.Count == 0 ? IfStatementType.IF : IfStatementType.ELSEIF,
                    Condition = TranslateCondition(routine, body.Substring(index, thenIndex - index), bodyStart + index)
                });

                index = thenIndex + "THEN".Length;

                statement.Items[^1].Statements.AddRange(
                    ParsePlPgSqlBlock(routine, body, bodyStart, ref index, end, IfBranchEnd));

                index = SkipTrivia(body, index);

                if (IsKeywordAt(body, index, "ELSIF") || IsKeywordAt(body, index, "ELSEIF"))
                {
                    index += IsKeywordAt(body, index, "ELSIF") ? "ELSIF".Length : "ELSEIF".Length;
                    continue;
                }

                if (IsKeywordAt(body, index, "ELSE"))
                {
                    index += "ELSE".Length;

                    statement.Items.Add(new IfStatementItem { Type = IfStatementType.ELSE });
                    statement.Items[^1].Statements.AddRange(
                        ParsePlPgSqlBlock(routine, body, bodyStart, ref index, end, BlockEnd));

                    index = SkipTrivia(body, index);
                }

                if (!IsKeywordAt(body, index, "END"))
                    throw Unsupported("The IF statement is not closed by END IF.");

                index = SkipTrivia(body, index + "END".Length);

                if (!IsKeywordAt(body, index, "IF"))
                    throw Unsupported("The IF statement is not closed by END IF.");

                index = SkipOptionalSemicolon(body, index + "IF".Length, end);

                return statement;
            }
        }

        private static TokenInfo TranslateCondition(RoutineScript routine, string expression, int offset,
            TokenType type = TokenType.IfCondition)
        {
            string text = expression.Trim();

            if (text.Length == 0)
                throw Unsupported("The condition is empty.");

            int leading = expression.Length - expression.TrimStart().Length;
            TokenInfo condition = TranslateExpression(routine, text, offset + leading);

            // 条件不是列引用：标成条件类型，处理器就不会给它套引用符（否则会生成 IF [a > b]）。
            condition.Type = type;

            return condition;
        }

        private static WhileStatement ParsePlPgSqlWhile(RoutineScript routine, string body, int bodyStart,
            ref int index, int end)
        {
            index += "WHILE".Length;

            index = SkipTrivia(body, index);

            int loopIndex = FindKeyword(body, index, "LOOP");

            if (loopIndex < 0 || loopIndex >= end)
                throw Unsupported("The WHILE statement has no LOOP clause.");

            var statement = new WhileStatement
            {
                Condition = TranslateCondition(routine, body.Substring(index, loopIndex - index), bodyStart + index,
                    TokenType.SearchCondition)
            };

            index = loopIndex + "LOOP".Length;

            statement.Statements.AddRange(ParsePlPgSqlBlock(routine, body, bodyStart, ref index, end, BlockEnd));

            if (!IsAnyKeywordAt(body, index, BlockEnd))
                throw Unsupported("The WHILE statement is not closed by END LOOP.");

            index = SkipTrivia(body, index + "END".Length);

            if (!IsKeywordAt(body, index, "LOOP"))
                throw Unsupported("The WHILE statement is not closed by END LOOP.");

            index = SkipOptionalSemicolon(body, index + "LOOP".Length, end);

            return statement;
        }

        /// <summary>
        /// 支持 `FOR i IN [REVERSE] a..b LOOP`（整数区间）与 `FOR rec IN SELECT ... LOOP`
        /// （隐式游标）。前者在四个目标里都能展开成 WHILE；后者只有 PostgreSQL / Oracle
        /// 有等价的隐式记录循环，其余目标需要按列声明带类型的变量，见 Prepare 的拒绝分支。
        /// </summary>
        private static LoopStatement ParsePlPgSqlFor(RoutineScript routine, string body, int bodyStart,
            ref int index, int end)
        {
            index += "FOR".Length;

            index = SkipTrivia(body, index);

            string iterator = LeadingWordAt(body, index);

            if (iterator.Length == 0)
                throw Unsupported("The FOR statement has no iterator variable.");

            index = SkipTrivia(body, index + iterator.Length);

            if (!IsKeywordAt(body, index, "IN"))
                throw Unsupported("The FOR statement must use the FOR <variable> IN <range or query> LOOP form.");

            // 迭代变量在目标库会被展开成显式声明（T-SQL / MySQL），与已有变量同名会重复声明。
            if (routine.Parameters.Any(parameter =>
                    string.Equals(parameter.Name.Symbol, iterator, StringComparison.OrdinalIgnoreCase))
                || routine.Statements.Any(statement => statement is DeclareVariableStatement declared
                    && string.Equals(declared.Name.Symbol, iterator, StringComparison.OrdinalIgnoreCase)))
            {
                throw Unsupported($"The FOR iterator '{iterator}' shadows an existing parameter or variable; rename it so the target can declare it explicitly.");
            }

            index = SkipTrivia(body, index + "IN".Length);

            if (IsKeywordAt(body, index, "EXECUTE"))
                throw Unsupported("FOR ... IN EXECUTE <dynamic SQL> is outside the converted subset: the query text is built at run time and cannot be translated.");

            bool isReverse = IsKeywordAt(body, index, "REVERSE");

            if (isReverse)
                index = SkipTrivia(body, index + "REVERSE".Length);

            int rangeIndex = FindRangeOperator(body, index, end);
            int loopIndex = FindKeyword(body, rangeIndex < 0 ? index : rangeIndex + 2, "LOOP");

            if (loopIndex < 0 || loopIndex >= end)
                throw Unsupported("The FOR statement has no LOOP clause.");

            var statement = new LoopStatement { Type = LoopType.FOR };

            if (rangeIndex < 0)
            {
                statement.LoopCursorInfo = new LoopCursorInfo
                {
                    // 隐式游标：记录变量名保持裸名字，Oracle / PostgreSQL 的 FOR 会隐式声明它。
                    IteratorName = new TokenInfo(iterator) { Type = TokenType.VariableName },
                    IsIntegerIterate = false,
                    SelectStatement = ReadCursorForQuery(routine, body, index, loopIndex, bodyStart, iterator)
                };
            }
            else
            {
                TokenInfo firstBound = TranslateExpression(routine, body.Substring(index, rangeIndex - index), bodyStart + index);
                TokenInfo lastBound = TranslateExpression(routine, body.Substring(rangeIndex + 2, loopIndex - rangeIndex - 2),
                    bodyStart + rangeIndex + 2);
                statement.LoopCursorInfo = new LoopCursorInfo
                {
                    // 迭代变量保持不带目标前缀的裸名字：T-SQL 生成器会自己加 @，
                    // 这里若先改成 @i 就会生成 @@i。
                    IteratorName = new TokenInfo(iterator),
                    IsIntegerIterate = true,
                    IsReverse = isReverse,
                    // PL/pgSQL 写 REVERSE 上界..下界，模型按下界..上界存储。
                    StartValue = isReverse ? lastBound : firstBound,
                    StopValue = isReverse ? firstBound : lastBound
                };
            }

            index = loopIndex + "LOOP".Length;

            statement.Statements.AddRange(ParsePlPgSqlBlock(routine, body, bodyStart, ref index, end, BlockEnd));

            if (!IsAnyKeywordAt(body, index, BlockEnd))
                throw Unsupported("The FOR statement is not closed by END LOOP.");

            index = SkipTrivia(body, index + "END".Length);

            if (!IsKeywordAt(body, index, "LOOP"))
                throw Unsupported("The FOR statement is not closed by END LOOP.");

            index = SkipOptionalSemicolon(body, index + "LOOP".Length, end);

            return statement;
        }

        /// <summary>
        /// `FOR rec IN SELECT ... LOOP` 的查询部分：必须是单条 SELECT，
        /// 且每一列都能在隐式记录里有确定的名字（裸列或显式别名），
        /// 否则正文里的 `rec.字段` 在目标库没法对应。
        /// </summary>
        private static SelectStatement ReadCursorForQuery(RoutineScript routine, string body, int start, int loopIndex,
            int bodyStart, string iterator)
        {
            string query = body.Substring(start, loopIndex - start);
            string leading = LeadingWordAt(body, start);

            if (!leading.Equals("SELECT", StringComparison.OrdinalIgnoreCase)
                && !leading.Equals("WITH", StringComparison.OrdinalIgnoreCase))
                throw Unsupported("Only FOR ... IN SELECT ... LOOP is converted; a FOR over a cursor variable needs the cursor's declared result type.");

            List<Statement> statements = ParseSqlStatements(routine, query, bodyStart + start);
            SelectStatement select = statements.Count == 1 ? statements[0] as SelectStatement : null;

            if (select == null || select.Columns.Count == 0)
                throw Unsupported("The FOR query must be a single SELECT statement with an explicit column list.");


            foreach (ColumnName column in select.Columns)
            {
                if (column.Symbol == "*")
                    throw Unsupported("FOR rec IN SELECT * FROM ... cannot be converted: the record fields depend on the table's column names and order. List the columns explicitly.");

                if (column.Alias != null)
                    continue;

                // 表达式列没有名字，正文里的 rec.<字段> 无从对应（Oracle 会拒绝无名成员）。
                if (!Regex.IsMatch(column.Symbol ?? "", @"\A[A-Za-z_][A-Za-z0-9_$]*(?:\.[A-Za-z_][A-Za-z0-9_$]*)?\z"))
                    throw Unsupported($"The FOR query column '{Shorten(column.Symbol)}' has no name; add an explicit alias so '{iterator}.<column>' resolves in the target.");
            }

            return select;
        }

        private static LoopStatement ParsePlPgSqlLoop(RoutineScript routine, string body, int bodyStart,
            ref int index, int end)
        {
            var statement = new LoopStatement { Type = LoopType.LOOP };

            index += "LOOP".Length;

            statement.Statements.AddRange(ParsePlPgSqlBlock(routine, body, bodyStart, ref index, end, BlockEnd));

            if (!IsAnyKeywordAt(body, index, BlockEnd))
                throw Unsupported("The LOOP block is not closed by END LOOP.");

            index = SkipTrivia(body, index + "END".Length);

            if (!IsKeywordAt(body, index, "LOOP"))
                throw Unsupported("The LOOP block is not closed by END LOOP.");

            index = SkipOptionalSemicolon(body, index + "LOOP".Length, end);

            return statement;
        }

        /// <summary>
        /// CASE 语句：简单式 <c>CASE &lt;操作数&gt; WHEN &lt;值&gt; THEN ... END CASE</c> 与
        /// 搜索式 <c>CASE WHEN &lt;条件&gt; THEN ... END CASE</c>。四个目标都有 CASE 语句，
        /// 差别只在 T-SQL 没有该语句形态（由生成器展开成 IF / ELSE IF）。
        /// </summary>
        private static CaseStatement ParsePlPgSqlCase(RoutineScript routine, string body, int bodyStart,
            ref int index, int end)
        {
            index += "CASE".Length;

            int afterCase = SkipTrivia(body, index);
            int whenIndex = afterCase;
            TokenInfo operand = null;

            if (!IsKeywordAt(body, whenIndex, "WHEN"))
            {
                whenIndex = FindKeyword(body, afterCase, "WHEN");

                if (whenIndex < 0 || whenIndex >= end)
                    throw Unsupported("The CASE statement has no WHEN branch.");

                string operandText = body.Substring(afterCase, whenIndex - afterCase);
                operand = TranslateExpression(routine, operandText, bodyStart + afterCase);

                // PL/pgSQL 里 CASE 的操作数处在表达式上下文，裸标识符是变量而不是列：
                // 标成 VariableName 才会按变量改写（否则会被加引用符变成列名）。
                // 字面量保持原样，避免被当成变量加上目标前缀（'a' → @'a'）。
                if (IsBareIdentifier(operandText.Trim()))
                    operand.Type = TokenType.VariableName;
            }

            var statement = new CaseStatement { VariableName = operand };

            index = whenIndex;

            while (true)
            {
                if (!IsKeywordAt(body, index, "WHEN"))
                    throw Unsupported("The CASE statement is missing a WHEN branch.");

                int branchStart = index + "WHEN".Length;
                int thenIndex = FindKeyword(body, branchStart, "THEN");

                if (thenIndex < 0 || thenIndex >= end)
                    throw Unsupported("A CASE branch has no THEN clause.");

                string valueText = body.Substring(branchStart, thenIndex - branchStart);

                if (HasTopLevelComma(valueText))
                    throw Unsupported("A CASE branch with several values (WHEN a, b THEN) needs a rewrite: split it into separate WHEN branches.");

                statement.Items.Add(new IfStatementItem
                {
                    Type = statement.Items.Count == 0 ? IfStatementType.IF : IfStatementType.ELSEIF,
                    // 简单式 CASE 的 WHEN 后面是比较值而不是条件；标成 IfCondition 只是为了让
                    // 处理器既不套引用符、又能按参数/变量映射改写里面的标识符。
                    Condition = TranslateCondition(routine, valueText, bodyStart + branchStart)
                });

                index = thenIndex + "THEN".Length;

                statement.Items[^1].Statements.AddRange(
                    ParsePlPgSqlBlock(routine, body, bodyStart, ref index, end, CaseBranchEnd));

                index = SkipTrivia(body, index);

                if (IsKeywordAt(body, index, "WHEN"))
                    continue;

                if (IsKeywordAt(body, index, "ELSE"))
                {
                    index += "ELSE".Length;

                    statement.Items.Add(new IfStatementItem { Type = IfStatementType.ELSE });
                    statement.Items[^1].Statements.AddRange(
                        ParsePlPgSqlBlock(routine, body, bodyStart, ref index, end, BlockEnd));

                    index = SkipTrivia(body, index);
                }

                if (!IsKeywordAt(body, index, "END"))
                    throw Unsupported("The CASE statement is not closed by END CASE.");

                index = SkipTrivia(body, index + "END".Length);

                if (!IsKeywordAt(body, index, "CASE"))
                    throw Unsupported("The CASE statement is not closed by END CASE.");

                index = SkipOptionalSemicolon(body, index + "CASE".Length, end);

                return statement;
            }
        }

        private static bool IsBareIdentifier(string text)
        {
            if (text.Length == 0 || !char.IsLetter(text[0]) && text[0] != '_')
                return false;

            foreach (char c in text)
            {
                if (!IsWordChar(c))
                    return false;
            }

            return true;
        }

        private static List<(string Text, int Start)> SplitTopLevelCommas(string text)
        {
            var parts = new List<(string Text, int Start)>();
            int depth = 0;
            int start = 0;

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];

                if (c == '\'' || c == '"')
                {
                    i = SkipQuoted(text, i) - 1;
                    continue;
                }

                if (c == '(' || c == '[')
                {
                    depth++;
                }
                else if (c == ')' || c == ']')
                {
                    depth--;
                }
                else if (depth == 0 && c == ',')
                {
                    parts.Add((text.Substring(start, i - start), start));
                    start = i + 1;
                }
            }

            parts.Add((text.Substring(start), start));

            return parts;
        }

        private static bool HasTopLevelComma(string text)
        {
            int depth = 0;

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];

                if (c == '\'' || c == '"')
                {
                    i = SkipQuoted(text, i) - 1;
                    continue;
                }

                if (c == '(' || c == '[')
                {
                    depth++;
                }
                else if (c == ')' || c == ']')
                {
                    depth--;
                }
                else if (depth == 0 && c == ',')
                {
                    return true;
                }
            }

            return false;
        }

        private static int FindRangeOperator(string text, int start, int end)
        {
            int depth = 0;

            for (int i = start; i < end - 1; i++)
            {
                char c = text[i];

                if (c == '\'' || c == '"')
                {
                    i = SkipQuoted(text, i) - 1;
                    continue;
                }

                if (c == '(' || c == '[')
                {
                    depth++;
                }
                else if (c == ')' || c == ']')
                {
                    depth--;
                }
                else if (depth == 0 && c == '.' && text[i + 1] == '.')
                {
                    return i;
                }
            }

            return -1;
        }

        private static void AddDeclarations(RoutineScript routine, string body, int start, int end, int bodyStart)
        {
            foreach ((string text, int offset) in SplitStatements(body, start, end))
            {
                (int index, int length) = FindAssignmentOperator(text);
                string head = index < 0 ? text : text.Substring(0, index);
                string value = index < 0 ? null : text.Substring(index + length);

                Match match = DeclarationHead.Match(head);

                if (!match.Success)
                    throw Unsupported($"The declaration '{Shorten(text)}' is outside the converted PL/pgSQL subset.");

                string type = match.Groups["type"].Value.Trim();

                if (DeclarationModifier.IsMatch(type))
                    throw Unsupported($"The declaration '{Shorten(text)}' uses a modifier (CONSTANT, COLLATE, CURSOR, ALIAS, %TYPE, %ROWTYPE) that has no portable equivalent.");

                var declaration = new DeclareVariableStatement
                {
                    Name = new TokenInfo(match.Groups["name"].Value) { Type = TokenType.VariableName },
                    DataType = new TokenInfo(CanonicalPostgresType(type)) { Type = TokenType.DataType }
                };

                string defaultValue = value?.Trim();

                if (!string.IsNullOrEmpty(defaultValue))
                {
                    int valueOffset = text.IndexOf(defaultValue, index + length, StringComparison.Ordinal);

                    declaration.DefaultValue = TranslateExpression(routine, defaultValue, bodyStart + offset + valueOffset);
                }

                routine.Statements.Add(declaration);
            }
        }

        private static void AddPlPgSqlStatement(RoutineScript routine, string statement, int offset, List<Statement> target)
        {
            switch (LeadingWord(statement).ToUpperInvariant())
            {
                case "RETURN":
                    AddReturn(routine, statement, offset, target);
                    return;
                case "EXIT":
                    AddLoopExit(routine, statement, offset, target);
                    return;
                case "RAISE":
                    AddRaise(routine, statement, offset, target);
                    return;
                case "NULL":
                    return;
                case "SELECT":
                case "WITH":
                    List<Statement> queryStatements = ParseSqlStatements(routine, statement, offset);

                    // PostgreSQL 语法包不保留 OFFSET 值（LimitInfo.StartRowIndex.Symbol 为空），
                    // 带 OFFSET 时静默丢掉会改变读到的是哪一行，因此在原文上单独拦截。
                    if (queryStatements.Any(item => item is SelectStatement { Intos.Count: > 0 })
                        && FindKeyword(statement, 0, "OFFSET") >= 0)
                        throw Unsupported("SELECT ... INTO with OFFSET changes which row is read; rewrite it as a scalar subquery assignment.");

                    target.AddRange(queryStatements);
                    return;
                case "INSERT":
                case "UPDATE":
                case "DELETE":
                case "TRUNCATE":
                    target.AddRange(ParseSqlStatements(routine, statement, offset));
                    return;
            }

            Match assignment = Assignment.Match(statement);

            if (assignment.Success)
            {
                target.Add(new SetStatement
                {
                    Key = new TokenInfo(assignment.Groups["name"].Value) { Type = TokenType.VariableName },
                    Value = TranslateExpression(routine, assignment.Groups["value"].Value.Trim(),
                        offset + assignment.Groups["value"].Index)
                });

                return;
            }

            throw Unsupported($"The statement '{Shorten(statement)}' (EXECUTE, PERFORM, GET DIAGNOSTICS, cursors and dynamic SQL are outside the converted subset).");
        }

        /// <summary>
        /// 只转换「中断并抛错」且消息可移植的形态：四个目标都有等价写法
        /// （PG <c>RAISE EXCEPTION</c> / Oracle <c>RAISE_APPLICATION_ERROR</c> /
        /// MySQL <c>SIGNAL SQLSTATE</c> / T-SQL <c>THROW</c>）；非致命的
        /// <c>RAISE NOTICE / WARNING / INFO</c> 转成各目标的消息输出
        /// （Oracle <c>DBMS_OUTPUT.PUT_LINE</c> / T-SQL <c>PRINT</c> /
        /// MySQL <c>SELECT</c> / PostgreSQL 保留 <c>RAISE &lt;level&gt;</c>）。
        /// 支持字面量、<c>USING MESSAGE = 表达式</c> 与格式参数；SQLSTATE、
        /// <c>LOG</c>/<c>DEBUG</c> 与其它 USING 选项一律拒绝。
        /// </summary>
        private static void AddRaise(RoutineScript routine, string statement, int offset, List<Statement> target)
        {
            Match match = Regex.Match(statement, @"\ARAISE\b(?<rest>[\s\S]*)\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            string raw = match.Groups["rest"].Value;

            // raw[0] 在原始 definition 中的位置：后面算消息表达式偏移要用。
            int baseOffset = offset + match.Groups["rest"].Index;
            int cursor = SkipTrivia(raw, 0);

            if (cursor >= raw.Length)
                throw Unsupported("A bare RAISE re-raises the current exception. The statement carries no message of its own, so it is not converted yet; raise an explicit message instead.");

            string word = LeadingWordAt(raw, cursor);

            bool isNotice = word.Equals("NOTICE", StringComparison.OrdinalIgnoreCase)
                || word.Equals("WARNING", StringComparison.OrdinalIgnoreCase)
                || word.Equals("INFO", StringComparison.OrdinalIgnoreCase);

            // LOG / DEBUG 只写入 PostgreSQL 服务器日志，没有对应的客户端消息通道。
            if (!isNotice
                && (word.Equals("LOG", StringComparison.OrdinalIgnoreCase)
                    || word.Equals("DEBUG", StringComparison.OrdinalIgnoreCase)))
                throw Unsupported($"RAISE {word.ToUpperInvariant()} writes to the server log only and has no target equivalent; use RAISE NOTICE for a client-visible message.");

            if (word.Equals("SQLSTATE", StringComparison.OrdinalIgnoreCase))
                throw Unsupported("RAISE EXCEPTION SQLSTATE '<code>' depends on error codes that have no portable equivalent; raise a plain message instead.");

            if (word.Equals("EXCEPTION", StringComparison.OrdinalIgnoreCase) || isNotice)
            {
                cursor = SkipTrivia(raw, cursor + word.Length);

                if (cursor >= raw.Length)
                    throw Unsupported($"RAISE {(isNotice ? word.ToUpperInvariant() : "EXCEPTION")} needs a message expression.");
            }

            string raiseName = isNotice ? $"RAISE {word.ToUpperInvariant()}" : "RAISE EXCEPTION";

            string message = raw.Substring(cursor);
            int messageOffset = baseOffset + cursor;

            int usingIndex = FindKeyword(message, 0, "USING");
            bool usingMessageExpression = usingIndex == 0;
            if (usingIndex > 0 || (usingIndex < 0 && !message.StartsWith('\'')))
                throw Unsupported("A RAISE condition name or SQLSTATE sets a specific SQLSTATE; an untyped target exception cannot preserve that contract. Use a target-specific error mapping.");

            if (usingMessageExpression)
            {
                messageOffset = messageOffset + usingIndex + "USING".Length;
                message = raw.Substring(messageOffset - baseOffset);

                // 只认 USING MESSAGE = <表达式>：ERRCODE / DETAIL / HINT / COLUMN 在目标里没有对应物，
                // 多个选项的组合更是无法一一映射。
                if (HasTopLevelComma(message))
                    throw Unsupported("The RAISE ... USING clause with several options (ERRCODE / DETAIL / HINT / COLUMN) has no portable equivalent; fold the extra information into the message text.");

                Match usingMessage = Regex.Match(message, @"\A\s*MESSAGE\s*=\s*(?<expr>[\s\S]+)\z",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

                if (!usingMessage.Success)
                    throw Unsupported("Only RAISE ... USING MESSAGE = <expression> is converted; ERRCODE, DETAIL, HINT and COLUMN have no portable equivalent.");

                message = usingMessage.Groups["expr"].Value;
                messageOffset = messageOffset + usingMessage.Groups["expr"].Index;
            }

            if (!usingMessageExpression && (HasTopLevelComma(message) || message.Contains('%')))
            {
                List<(string Literal, TokenInfo Argument)> parts = ParseFormattedRaise(routine, message, messageOffset, raiseName, isNotice);

                if (isNotice)
                    target.Add(new PrintStatement { Level = word.ToUpperInvariant(), FormatParts = parts });
                else
                    target.Add(new RaiseErrorStatement { FormatParts = parts });

                return;
            }

            if (isNotice)
            {
                var parts = new List<(string Literal, TokenInfo Argument)>();
                bool strict = false;

                if (!usingMessageExpression)
                {
                    // Even plain messages are target literals (Unicode on SQL Server,
                    // independent of NO_BACKSLASH_ESCAPES on MySQL).
                    string literal = message.Trim();
                    if (!IsPlainMessageLiteral(literal))
                        throw Unsupported($"{raiseName} requires a plain single-quoted message.");
                    parts.Add((literal, null));
                }
                else
                {
                    // Only literal text and named integer parameters have a common, proven
                    // textual and NULL contract across all targets. Never guess the meaning
                    // of '+' or accidentally turn a nullable expression into an empty string.
                    int pos = 0;
                    while (true)
                    {
                        pos = SkipTrivia(message, pos);
                        if (pos >= message.Length) throw Unsupported("Incomplete USING MESSAGE expression.");
                        if (message[pos] == '\'')
                        {
                            int end = SkipQuoted(message, pos);
                            string literal = message[pos..end];
                            if (!IsPlainMessageLiteral(literal)) throw Unsupported("Invalid USING MESSAGE literal.");
                            parts.Add((literal, null));
                            pos = end;
                        }
                        else
                        {
                            int end = pos;
                            while (end < message.Length && IsWordChar(message[end])) end++;
                            string operand = message[pos..end];
                            if (GetIntegralMessageWidth(routine, operand) == null)
                                throw Unsupported("A computed USING MESSAGE needs explicit target handling of text conversion and NULL. Supported operands are string literals and named integer input parameters joined by ||.");
                            parts.Add((null, TranslateExpression(routine, operand, messageOffset + pos)));
                            strict = true;
                            pos = end;
                        }

                        pos = SkipTrivia(message, pos);
                        if (pos == message.Length) break;
                        if (!message.AsSpan(pos).StartsWith("||", StringComparison.Ordinal))
                            throw Unsupported("A computed USING MESSAGE needs explicit target handling of text conversion and NULL. Only || between supported operands is portable.");
                        pos += 2;
                    }
                }
                target.Add(new PrintStatement { Level = word.ToUpperInvariant(), FormatParts = parts, RequireNonNullArguments = strict });
                return;
            }

            string text = message.Trim();
            TokenInfo content = TranslateExpression(routine, text,
                messageOffset + (message.Length - message.TrimStart().Length));

            target.Add(new RaiseErrorStatement { Content = content });
        }

        private static bool IsPlainMessageLiteral(string value) =>
            value.Length >= 2 && value[0] == '\'' && value[^1] == '\'' && SkipQuoted(value, 0) == value.Length;

        private static int? GetIntegralMessageWidth(RoutineScript routine, string name)
        {
            var parameter = routine.Parameters.FirstOrDefault(p =>
                string.Equals(p.Name?.Symbol, name, StringComparison.OrdinalIgnoreCase));
            return parameter?.DataType?.Symbol?.Trim().ToUpperInvariant() switch
            {
                "SMALLINT" or "INT2" => 6, // -32768 and <NULL> both fit
                "INTEGER" or "INT" or "INT4" => 11,
                "BIGINT" or "INT8" => 20,
                _ => null
            };
        }

        /// <summary>
        /// Keep literals separate from parsed argument tokens until the target writer can
        /// render PostgreSQL's literal &lt;NULL&gt; without losing data or evaluating an argument twice.
        /// </summary>
        private static List<(string Literal, TokenInfo Argument)> ParseFormattedRaise(RoutineScript routine, string message, int messageOffset, string raiseName, bool isNotice)
        {
            List<(string Text, int Start)> arguments = SplitTopLevelCommas(message);
            string format = arguments[0].Text.Trim();

            if (format.Length < 2 || format[0] != '\'' || SkipQuoted(format, 0) != format.Length)
                throw Unsupported($"{raiseName} format arguments require a plain single-quoted format string; use USING MESSAGE = <expression> for a computed message.");

            var parts = new List<(string Literal, TokenInfo Argument)>();
            var buffer = new StringBuilder();
            int placeholders = 0;
            string content = format.Substring(1, format.Length - 2);

            for (int i = 0; i < content.Length;)
            {
                char c = content[i];

                if (c == '\'' && i + 1 < content.Length && content[i + 1] == '\'')
                {
                    buffer.Append("''");
                    i += 2;
                    continue;
                }

                if (c == '%')
                {
                    if (i + 1 < content.Length && content[i + 1] == '%')
                    {
                        buffer.Append('%');
                        i += 2;
                        continue;
                    }

                    if (buffer.Length > 0)
                    {
                        parts.Add(("'" + buffer + "'", null));
                        buffer.Clear();
                    }

                    int argumentIndex = placeholders + 1;

                    if (argumentIndex >= arguments.Count)
                        throw Unsupported($"The {raiseName} format string has fewer arguments than '%' placeholders; supply one expression per placeholder or escape a literal percent sign as '%%'.");

                    string argument = arguments[argumentIndex].Text.Trim();

                    if (argument.Length == 0)
                        throw Unsupported($"{raiseName} format arguments cannot be empty.");

                    var rawArg = arguments[argumentIndex];
                    int argumentOffset = messageOffset + rawArg.Start + rawArg.Text.Length - rawArg.Text.TrimStart().Length;
                    // These constant arguments need neither an implicit character-set conversion
                    // nor a runtime length guess. In particular, an empty string is not <NULL>.
                    if (isNotice && IsPlainMessageLiteral(argument))
                        parts.Add((argument, null));
                    else if (isNotice && argument.Equals("NULL", StringComparison.OrdinalIgnoreCase))
                        parts.Add(("'<NULL>'", null));
                    else
                        parts.Add((null, TranslateExpression(routine, argument, argumentOffset)));
                    placeholders++;
                    i++;
                    continue;
                }

                buffer.Append(c);
                i++;
            }

            if (placeholders != arguments.Count - 1)
                throw Unsupported($"The {raiseName} format string has {placeholders} '%' placeholder(s) but {arguments.Count - 1} argument(s) were supplied; PostgreSQL requires them to match.");

            if (buffer.Length > 0)
                parts.Add(("'" + buffer + "'", null));

            if (parts.Count == 0)
                throw Unsupported($"The {raiseName} message is empty.");

            return parts;
        }

        /// <summary>
        /// EXIT / EXIT WHEN &lt;条件&gt; 对应目标库的 BREAK / LEAVE / EXIT。
        /// 带标签的 EXIT 会跳到外层循环，没有可移植写法，直接拒绝。
        /// </summary>
        private static void AddLoopExit(RoutineScript routine, string statement, int offset, List<Statement> target)
        {
            Match match = Regex.Match(statement, @"\AEXIT\b(?<value>[\s\S]*)\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            string raw = match.Groups["value"].Value;
            string value = raw.Trim();

            if (value.Length == 0)
            {
                target.Add(new BreakStatement());
                return;
            }

            Match when = Regex.Match(value, @"\AWHEN\b(?<condition>[\s\S]*)\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            if (!when.Success)
                throw Unsupported("Only EXIT and EXIT WHEN <condition> are converted; an exit with a label targets an outer loop that has no portable equivalent.");

            int conditionOffset = offset + match.Groups["value"].Index
                + (raw.Length - raw.TrimStart().Length) + when.Groups["condition"].Index;

            target.Add(new LoopExitStatement
            {
                Condition = TranslateCondition(routine, when.Groups["condition"].Value, conditionOffset,
                    TokenType.ExitCondition)
            });
        }

        private static void AddReturn(RoutineScript routine, string statement, int offset, List<Statement> target)
        {
            Match match = Regex.Match(statement, @"\ARETURN\b(?<value>[\s\S]*)\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            string raw = match.Groups["value"].Value;
            string value = raw.Trim();

            if (Regex.IsMatch(value, @"^(?:QUERY|NEXT)\b", RegexOptions.IgnoreCase))
                throw Unsupported("RETURN QUERY and RETURN NEXT produce a result set, which the supported subset cannot express.");

            if (value.Length == 0)
            {
                if (routine.Type == RoutineType.FUNCTION)
                    throw Unsupported("A function must return a value.");

                target.Add(new ReturnStatement());
                return;
            }

            int valueOffset = offset + match.Groups["value"].Index + (raw.Length - raw.TrimStart().Length);

            target.Add(new ReturnStatement { Value = TranslateExpression(routine, value, valueOffset) });
        }

        private static List<Statement> ParseSqlStatements(RoutineScript routine, string sql, int offset)
        {
            int start = SkipTrivia(sql, 0);
            string text = sql.Substring(start);
            int position = offset + start;

            RoutineDefinitionBuilder builder = GetDefinitionBuilder(routine);

            if (builder != null)
            {
                position = builder.NormalizeStatement(position, text, out string normalized);
                text = normalized;
            }

            AnalyseResult result = AnalyseCommon(text);

            if (result.HasError || result.Script == null)
                throw Unsupported($"The body statement '{Shorten(text.Trim())}' could not be parsed as SQL.");

            if (result.Script.Statements.Count == 0)
                throw Unsupported($"The body statement '{Shorten(text.Trim())}' produced no convertible statement.");

            foreach (Statement statement in result.Script.Statements)
                ShiftStatement(statement, position);

            AddFunctions(routine, result.Script.Functions, position);

            return result.Script.Statements;
        }

        private static AnalyseResult AnalyseCommon(string content)
        {
            SqlAnalyserBase analyser = TranslateHelper.GetSqlAnalyser(DatabaseType.Postgres, content)
                ?? throw Unsupported("No PostgreSQL parser is available.");

            analyser.RuleAnalyser.Option.ParseTokenChildren = true;
            analyser.RuleAnalyser.Option.ExtractFunctions = true;
            analyser.RuleAnalyser.Option.ExtractFunctionChildren = false;

            return analyser.AnalyseCommon();
        }

        private static string NormalizePostfixCastText(string expression)
        {
            if (!expression.Contains("::", StringComparison.Ordinal))
                return expression;

            try
            {
                string wrapped = ExpressionPrefix + expression;
                string result = new PostgreSqlRuleAnalyser(wrapped).NormalizePostfixCasts();

                return result.StartsWith(ExpressionPrefix, StringComparison.Ordinal)
                    ? result.Substring(ExpressionPrefix.Length) : expression;
            }
            catch (FormatException)
            {
                return expression;
            }
        }

        private static TokenInfo TranslateExpression(RoutineScript routine, string expression, int offset)
        {
            int expressionPosition = offset;
            RoutineDefinitionBuilder builder = GetDefinitionBuilder(routine);

            if (builder != null)
            {
                expressionPosition = builder.NormalizeExpression(offset, expression, out string normalized);
                expression = normalized;
            }

            AnalyseResult result = AnalyseCommon(ExpressionPrefix + expression);

            if (result.HasError || result.Script == null)
                throw Unsupported($"The expression '{Shorten(expression)}' could not be parsed.");

            SelectStatement select = result.Script.Statements.OfType<SelectStatement>().FirstOrDefault();
            ColumnName column = select?.Columns.FirstOrDefault();

            if (column == null || select.Columns.Count != 1)
                throw Unsupported($"The expression '{Shorten(expression)}' is not a scalar expression.");

            int shift = expressionPosition - ExpressionPrefix.Length;

            if (shift < 0)
                throw Unsupported($"The expression '{Shorten(expression)}' could not be located in the routine definition.");

            // The analysed text is prefixed with "SELECT ", so every index is that much
            // larger than the offset of the same text inside the routine definition.
            ShiftToken(column, shift);
            AddFunctions(routine, result.Script.Functions, shift);

            return column;
        }

        #endregion

        #region token indices

        private static void ShiftStatement(Statement statement, int shift)
        {
            if (shift == 0)
                return;

            // Extract() 与 Children 递归会覆盖到同一批 token，必须去重，否则索引会被平移两次。
            var visited = new HashSet<TokenInfo>(ReferenceEqualityComparer.Instance);

            foreach (TokenInfo token in new ScriptTokenExtracter(statement).Extract())
                ShiftToken(token, shift, visited);
        }

        private static void ShiftToken(TokenInfo token, int shift, HashSet<TokenInfo> visited)
        {
            if (token == null || !visited.Add(token))
                return;

            ShiftIndices(token, shift);

            foreach (TokenInfo child in token.Children)
                ShiftToken(child, shift, visited);
        }

        private static void ShiftToken(TokenInfo token, int shift)
        {
            if (token == null)
                return;

            ShiftIndices(token, shift);

            foreach (TokenInfo child in token.Children)
                ShiftToken(child, shift);
        }

        private static void ShiftIndices(TokenInfo token, int shift)
        {
            if (shift == 0)
                return;

            if (token.StartIndex.HasValue)
                token.StartIndex += shift;

            if (token.StopIndex.HasValue)
                token.StopIndex += shift;
        }

        private static void AddFunctions(RoutineScript routine, IEnumerable<TokenInfo> functions, int shift)
        {
            foreach (TokenInfo function in functions)
            {
                ShiftToken(function, shift);

                if (!routine.Functions.Any(item => item.StartIndex == function.StartIndex && item.StopIndex == function.StopIndex))
                    routine.Functions.Add(function);
            }
        }

        #endregion

        #region scanning helpers

        private static int SkipTrivia(string text, int index)
        {
            while (index < text.Length)
            {
                if (char.IsWhiteSpace(text[index]))
                {
                    index++;
                    continue;
                }

                if (text[index] == '-' && index + 1 < text.Length && text[index + 1] == '-')
                {
                    int end = text.IndexOf('\n', index);
                    index = end < 0 ? text.Length : end + 1;
                    continue;
                }

                if (text[index] == '/' && index + 1 < text.Length && text[index + 1] == '*')
                {
                    int end = text.IndexOf("*/", index + 2, StringComparison.Ordinal);
                    index = end < 0 ? text.Length : end + 2;
                    continue;
                }

                break;
            }

            return index;
        }

        private static int SkipQuoted(string text, int index)
        {
            char quote = text[index];
            int i = index + 1;

            while (i < text.Length)
            {
                if (text[i] != quote)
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

        private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '$';

        private static bool IsKeywordAt(string text, int index, string keyword)
        {
            if (index < 0 || index + keyword.Length > text.Length)
                return false;

            if (!text.AsSpan(index, keyword.Length).Equals(keyword, StringComparison.OrdinalIgnoreCase))
                return false;

            if (index > 0 && IsWordChar(text[index - 1]))
                return false;

            return index + keyword.Length >= text.Length || !IsWordChar(text[index + keyword.Length]);
        }

        private static int FindKeyword(string text, int start, string keyword)
        {
            int depth = 0;

            for (int i = start; i < text.Length;)
            {
                char c = text[i];

                if (c == '\'' || c == '"')
                {
                    i = SkipQuoted(text, i);
                    continue;
                }

                int trivia = SkipTrivia(text, i);

                if (trivia > i)
                {
                    i = trivia;
                    continue;
                }

                if (c == '(' || c == '[')
                {
                    depth++;
                }
                else if (c == ')' || c == ']')
                {
                    depth--;
                }
                else if (depth == 0 && char.IsLetter(c) && IsKeywordAt(text, i, keyword))
                {
                    return i;
                }

                i++;
            }

            return -1;
        }

        private static string LeadingWord(string text)
        {
            int start = SkipTrivia(text, 0);

            return LeadingWordAt(text, start);
        }

        private static string LeadingWordAt(string text, int index)
        {
            if (index < 0 || index >= text.Length || !char.IsLetter(text[index]))
                return string.Empty;

            int end = index;

            while (end < text.Length && IsWordChar(text[end]))
                end++;

            return text.Substring(index, end - index);
        }

        private static bool IsAnyKeywordAt(string text, int index, string[] keywords)
        {
            if (keywords == null)
                return false;

            foreach (string keyword in keywords)
            {
                if (IsKeywordAt(text, index, keyword))
                    return true;
            }

            return false;
        }

        /// <summary>定位语句结束的分号；字符串、注释与括号内的分号不算。</summary>
        private static int FindStatementEnd(string text, int start, int end)
        {
            int depth = 0;

            for (int i = start; i < end; i++)
            {
                char c = text[i];

                if (c == '\'' || c == '"')
                {
                    i = SkipQuoted(text, i) - 1;
                    continue;
                }

                if (c == '-' || c == '/')
                {
                    int trivia = SkipTrivia(text, i);

                    if (trivia > i)
                    {
                        i = trivia - 1;
                        continue;
                    }
                }

                if (c == '(' || c == '[')
                {
                    depth++;
                }
                else if (c == ')' || c == ']')
                {
                    depth--;
                }
                else if (c == ';' && depth == 0)
                {
                    return i;
                }
            }

            throw Unsupported($"The statement '{Shorten(text.Substring(start, Math.Min(80, end - start)))}' is not terminated by a semicolon.");
        }

        private static int SkipOptionalSemicolon(string text, int index, int end)
        {
            index = SkipTrivia(text, index);

            if (index < end && text[index] == ';')
                index++;

            return index;
        }

        private static List<(string Text, int Offset)> SplitStatements(string text, int start, int end)
        {
            var statements = new List<(string, int)>();
            int depth = 0;
            int segment = start;

            for (int i = start; i < end; i++)
            {
                char c = text[i];

                if (c == '\'' || c == '"')
                {
                    i = SkipQuoted(text, i) - 1;
                    continue;
                }

                if ((c == '-' || c == '/') && i + 1 < end)
                {
                    int trivia = SkipTrivia(text, i);

                    if (trivia > i)
                    {
                        i = trivia - 1;
                        continue;
                    }
                }

                if (c == '(' || c == '[')
                {
                    depth++;
                }
                else if (c == ')' || c == ']')
                {
                    depth--;
                }
                else if (c == ';' && depth == 0)
                {
                    AddSegment(statements, text, segment, i);
                    segment = i + 1;
                }
            }

            AddSegment(statements, text, segment, end);

            return statements;
        }

        private static void AddSegment(List<(string, int)> statements, string text, int start, int end)
        {
            int from = SkipTrivia(text, start);
            int to = end;

            while (to > from && char.IsWhiteSpace(text[to - 1]))
                to--;

            if (to <= from)
                return;

            statements.Add((text.Substring(from, to - from), from));
        }

        private static (int Index, int Length) FindAssignmentOperator(string text)
        {
            int depth = 0;

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];

                if (c == '\'' || c == '"')
                {
                    i = SkipQuoted(text, i) - 1;
                    continue;
                }

                if (c == '(' || c == '[') depth++;
                else if (c == ')' || c == ']') depth--;

                if (depth != 0)
                    continue;

                if (c == ':' && i + 1 < text.Length && text[i + 1] == '=')
                    return (i, 2);

                if (c == '=' && (i == 0 || text[i - 1] is not (':' or '<' or '>' or '!' or '=')))
                    return (i, 1);

                if (char.IsLetter(c) && IsKeywordAt(text, i, "DEFAULT"))
                    return (i, "DEFAULT".Length);
            }

            return (-1, 0);
        }

        private static string CanonicalPostgresType(string name) => name.ToLowerInvariant() switch
        {
            "int" or "int4" => "integer",
            "int2" => "smallint",
            "int8" => "bigint",
            var value => value
        };

        private static string Shorten(string text)
        {
            string value = Regex.Replace(text, @"\s+", " ").Trim();

            return value.Length <= 120 ? value : value.Substring(0, 117) + "...";
        }

        private static NotSupportedException Unsupported(string message) =>
            new NotSupportedException("This PL/pgSQL routine requires a manual rewrite; " + message);

        #endregion
    }
}
