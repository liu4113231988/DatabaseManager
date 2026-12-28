using DatabaseConverter.Core.Model;
using DatabaseConverter.Model;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseInterpreter.Utility;
using SqlAnalyser.Model;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace DatabaseConverter.Core
{
    public class ScriptTokenProcessor : IDisposable
    {
        private DatabaseType sourceDbType;
        private DatabaseType targetDbType;
        private DataTypeTranslator dataTypeTranslator;
        private Dictionary<string, string> dictChangedValues = new Dictionary<string, string>();
        private List<IEnumerable<VariableMapping>> triggerVariableMappings;
        private List<string> charTokenSymbols = new List<string>();
        private List<TokenInfo> tokensWithConcatChars = new List<TokenInfo>();
        private readonly HashSet<TokenInfo> loopIteratorTokens = new HashSet<TokenInfo>(ReferenceEqualityComparer.Instance);
        private readonly HashSet<string> cursorRecordNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private IEnumerable<string> sourceFunctions;
        private IEnumerable<string> targetFunctions;
        public CommonScript Script { get; set; }
        public ScriptDbObject DbObject { get; set; }
        public DbInterpreter SourceDbInterpreter { get; set; }
        public DbInterpreter TargetDbInterpreter { get; set; }
        public List<UserDefinedType> UserDefinedTypes { get; set; } = new List<UserDefinedType>();
        public DbConverterOption Option { get; set; }

        public char[] TrimChars
        {
            get
            {
                List<char> chars = new List<char>() { '"'};

                if(this.SourceDbInterpreter.QuotationLeftChar.HasValue)
                {
                    chars.Add(this.SourceDbInterpreter.QuotationLeftChar.Value);
                    chars.Add(this.SourceDbInterpreter.QuotationRightChar.Value);
                }

                if (this.TargetDbInterpreter.QuotationLeftChar.HasValue)
                {
                    chars.Add(this.TargetDbInterpreter.QuotationLeftChar.Value);
                    chars.Add(this.TargetDbInterpreter.QuotationRightChar.Value);
                }

                return chars.ToArray();
            }
        }

        public ScriptTokenProcessor(CommonScript script, ScriptDbObject dbObject, DbInterpreter sourceInterpreter, DbInterpreter targetInterpreter)
        {
            this.triggerVariableMappings = TriggerVariableMappingManager.GetVariableMappings();
            this.Script = script;
            this.DbObject = dbObject;
            this.SourceDbInterpreter = sourceInterpreter;
            this.TargetDbInterpreter = targetInterpreter;
            this.sourceDbType = sourceInterpreter.DatabaseType;
            this.targetDbType = targetInterpreter.DatabaseType;

            this.sourceFunctions = FunctionManager.GetFunctionSpecifications(this.sourceDbType).Select(item => item.Name);
            this.targetFunctions = FunctionManager.GetFunctionSpecifications(this.targetDbType).Select(item => item.Name);
        }

        public void Process()
        {
            this.ProcessTokens();
        }

        private void ProcessTokens()
        {
            IEnumerable<string> keywords = KeywordManager.GetKeywords(this.targetDbType);

            this.dataTypeTranslator = new DataTypeTranslator(this.SourceDbInterpreter, this.TargetDbInterpreter);
            dataTypeTranslator.LoadMappings();

            Action<TokenInfo> changeParaVarName = (pv) =>
            {
                this.RestoreValue(pv);

                string name = pv.Symbol;

                if (this.targetDbType != DatabaseType.SqlServer)
                {
                    if (keywords.Contains(name.ToUpper()) || this.targetFunctions.Contains(name.ToUpper()))
                    {
                        pv.Symbol = "V_" + name;
                    }
                    else
                    {
                        pv.Symbol = name.Replace("@", "V_");

                        if (pv.Parent != null)
                        {
                            pv.Parent.Symbol = pv.Parent.Symbol.Replace(name, pv.Symbol);
                        }
                    }
                }
                else
                {
                    if (!pv.Symbol.StartsWith("@"))
                    {
                        pv.Symbol = "@" + pv.Symbol;
                    }
                }

                this.AddChangedValue(this.dictChangedValues, name, pv.Symbol);
            };

            Action<Statement, TokenInfo> changeDataType = (statement, token) =>
            {
                if (token.Symbol != null)
                {
                    if (this.sourceDbType == DatabaseType.SqlServer)
                    {
                        if (token.Symbol.ToUpper() == "DOUBLEPRECISION")
                        {
                            token.Symbol = "FLOAT";
                        }
                    }

                    TableColumn column = TranslateHelper.SimulateTableColumn(this.SourceDbInterpreter, token.Symbol, this.Option, this.UserDefinedTypes, this.TrimChars);

                    TranslateHelper.TranslateTableColumnDataType(this.dataTypeTranslator, column);

                    if (this.targetDbType == DatabaseType.SqlServer)
                    {
                        if (DataTypeHelper.IsTextType(column.DataType) && statement is DeclareVariableStatement)
                        {
                            column.DataType = "NVARCHAR";
                        }
                    }

                    token.Symbol = this.TargetDbInterpreter.ParseDataType(column);

                    if ((statement is DeclareVariableStatement) && DataTypeHelper.IsCharType(column.DataType, this.sourceDbType))
                    {
                        this.charTokenSymbols.Add((statement as DeclareVariableStatement).Name.Symbol);
                    }
                }
            };

            if (this.Script is RoutineScript routineScript)
            {
                var parameters = routineScript.Parameters;

                foreach (var parameter in parameters)
                {
                    changeParaVarName(parameter.Name);
                    changeDataType(null, parameter.DataType);
                }

                if (routineScript.ReturnDataType != null)
                {
                    changeDataType(null, routineScript.ReturnDataType);
                }
                else if (routineScript.ReturnTable != null)
                {
                    foreach (var column in routineScript.ReturnTable.Columns)
                        changeDataType(null, column.DataType);
                    if (routineScript.ReturnTable.Name != null && routineScript.ReturnTable.Name.Type == TokenType.VariableName)
                    {
                        changeParaVarName(routineScript.ReturnTable.Name);
                    }
                }

                // 循环迭代变量在目标库里是变量而不是列名。不登记的话，正文里引用它会被当成列
                // 加引用符（Oracle 的 "v_i" 会变成另一个标识符，MySQL 的 `v_i` 直接报错）。
                // 迭代变量 token 本身保持裸名字：T-SQL 生成器会自己加 @，改写后会变成 @@v_i。
                foreach (TokenInfo iterator in GetLoopIteratorTokens(routineScript.Statements))
                {
                    this.loopIteratorTokens.Add(iterator);

                    string name = iterator.Symbol;

                    if (!string.IsNullOrEmpty(name) && !this.dictChangedValues.ContainsKey(name))
                    {
                        this.dictChangedValues.Add(name,
                            this.targetDbType == DatabaseType.SqlServer ? "@" + name : name);
                    }
                }

                // FOR rec IN SELECT ... 的记录变量是隐式声明的：正文里的 rec.col 只能改字段，
                // 记录名本身要保持裸名字。
                foreach (string recordName in GetCursorRecordNames(routineScript.Statements))
                {
                    this.cursorRecordNames.Add(recordName);
                }
            }

            this.ProcessFunctions();
            this.ProcessSequences();

            foreach (Statement statement in this.Script.Statements)
            {
                ScriptTokenExtracter tokenExtracter = new ScriptTokenExtracter(statement);
                List<TokenInfo> tokens = tokenExtracter.Extract().ToList();

                this.ReplaceTokens(tokens);

                foreach (TokenInfo token in tokens)
                {
                    if (string.IsNullOrEmpty(token.Symbol))
                    {
                        continue;
                    }

                    if (this.loopIteratorTokens.Contains(token))
                    {
                        // 迭代变量的裸名字由生成器补齐目标写法（T-SQL 的 @），这里既不改名也不加引用符。
                        continue;
                    }

                    if ((token.Type == TokenType.TableName || token.Type == TokenType.TableAlias)
                        && this.cursorRecordNames.Contains(token.Symbol))
                    {
                        // 游标 FOR 的记录变量：rec.col 里的 rec 不是表也不是别名，加引用符会找不到对象。
                        continue;
                    }

                    if (token.Type == TokenType.OrderBy)
                    {
                        // 排序键带着 ASC/DESC（甚至 NULLS FIRST）后缀，整体加引用符会变成
                        // ORDER BY "id DESC"。这里只给排序键里的标识符加引用符，方向关键字原样保留。
                        token.Symbol = this.QuoteOrderByKey(token.Symbol);
                        // PostgreSQL (and Oracle) default NULLS LAST for ASC and
                        // NULLS FIRST for DESC; SQLite defaults to the opposite.
                        // Preserve the source order, particularly before LIMIT/OFFSET.
                        if (this.sourceDbType is DatabaseType.Postgres or DatabaseType.Oracle
                            && this.targetDbType == DatabaseType.Sqlite
                            && !Regex.IsMatch(token.Symbol, @"\s+NULLS\s+(?:FIRST|LAST)\s*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                            token.Symbol += Regex.IsMatch(token.Symbol, @"\s+DESC\s*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                                ? " NULLS FIRST" : " NULLS LAST";

                        continue;
                    }

                    var tokenType = token.Type;

                    if (tokenType == TokenType.RoutineName
                        || tokenType == TokenType.TableName
                        || tokenType == TokenType.ViewName
                        || tokenType == TokenType.TypeName
                        || tokenType == TokenType.SequenceName
                        || tokenType == TokenType.FunctionName
                        || tokenType == TokenType.ProcedureName
                        || tokenType == TokenType.TriggerName
                        || tokenType == TokenType.ColumnName
                        || tokenType == TokenType.ConstraintName
                        || tokenType == TokenType.TableAlias
                        || tokenType == TokenType.ColumnAlias)
                    {
                        if (tokenType == TokenType.ColumnName)
                        {
                            if (statement is SelectStatement select)
                            {
                                if (select.TableName == null && select.FromItems == null && this.dictChangedValues.ContainsKey(token.Symbol))
                                {
                                    changeParaVarName(token);
                                }
                            }
                            else if (token.Symbol?.StartsWith("@") == true && token.Children.Count == 0)
                            {
                                if (this.dictChangedValues.ContainsKey(token.Symbol))
                                {
                                    changeParaVarName(token);

                                    continue;
                                }
                            }
                            else if (this.IsVariableReferenceStatement(statement))
                            {
                                // RETURN、赋值和条件里的裸标识符是变量引用，不是列引用。
                                // 与参数或局部变量同名时必须按变量改写，否则会被当成列名加上引用符
                                // （例如 PostgreSQL 的 RETURN a + b 生成 [a] + [b]，目标库直接报错）。
                                this.ReplaceTokenSymbol(this.dictChangedValues, token);
                            }
                        }
                        else if (tokenType == TokenType.TableName)
                        {
                            if (token.Symbol?.StartsWith("@") == true)
                            {
                                changeParaVarName(token);

                                continue;
                            }
                        }

                        this.HandleQuotationChar(statement, token, tokens);
                    }
                    else if (tokenType == TokenType.VariableName || tokenType == TokenType.UserVariableName
                        || (tokenType == TokenType.CursorName && token.Symbol?.StartsWith("@") == true)
                      )
                    {
                        if (token.Symbol?.StartsWith("@@") == false)
                        {
                            changeParaVarName(token);
                        }
                    }
                    else if (token.Type == TokenType.DataType)
                    {
                        if (statement is DeclareVariableStatement && this.IsCopyingType(token.Symbol)
                            && (this.targetDbType == DatabaseType.Oracle || this.targetDbType == DatabaseType.Postgres))
                        {
                            continue;
                        }

                        changeDataType(statement, token);
                    }
                    else
                    {
                        this.ReplaceTokenSymbol(this.dictChangedValues, token);

                        this.HandleQuotationChar(statement, token, tokens);
                    }

                    if (token.Symbol != null && !string.IsNullOrWhiteSpace(this.SourceDbInterpreter.STR_CONCAT_CHARS)
                        && token.Symbol.Contains(this.SourceDbInterpreter.STR_CONCAT_CHARS))
                    {
                        this.tokensWithConcatChars.Add(token);
                    }

                    // 表达式型列（函数调用、算术运算）不进入上面的逐标识符分支，
                    // 其内部仍带着源方言引用符（例如 MySQL 的反引号），必须在输出前统一替换。
                    token.Symbol = this.ReplaceEmbeddedQuotationChars(token.Symbol);
                    token.Symbol = this.ReplaceBareFunction(token);
                    token.Symbol = this.UnquoteCursorRecordQualifier(token.Symbol);
                    token.Symbol = this.UnquoteTriggerRecordQualifier(token.Symbol);
                }
            }

            this.tokensWithConcatChars.ForEach(item => this.HandleConcatChars(item));

            this.Script.Schema = this.GetNewQuotedString(this.DbObject.Schema);

            if (this.Script.Name != null)
            {
                this.Script.Name.Symbol = this.GetNewQuotedString(this.DbObject.Name);
            }

            #region Handle Trigger
            if (this.Script is TriggerScript ts)
            {
                this.RestoreValue(ts.TableName);
                ts.TableName.Symbol = this.GetQuotedDbObjectNameWithSchema(ts.TableName.Symbol);

                if (ts.OtherTriggerName != null)
                {
                    this.RestoreValue(ts.OtherTriggerName);
                    ts.OtherTriggerName.Symbol = this.GetQuotedDbObjectNameWithSchema(ts.OtherTriggerName?.Symbol);
                }

                if (ts.FunctionName != null)
                {
                    this.RestoreValue(ts.FunctionName);
                    ts.FunctionName.Symbol = this.GetQuotedDbObjectNameWithSchema(ts.FunctionName?.Symbol);
                }
            }
            #endregion
        }

        /// <summary>递归收集 FOR 循环的迭代变量 token（含嵌套在 IF / 循环里的）。</summary>
        private static IEnumerable<TokenInfo> GetLoopIteratorTokens(IEnumerable<Statement> statements)
        {
            foreach (Statement statement in statements)
            {
                switch (statement)
                {
                    case LoopStatement loop:
                        if (loop.LoopCursorInfo?.IteratorName != null)
                        {
                            yield return loop.LoopCursorInfo.IteratorName;
                        }

                        foreach (TokenInfo nested in GetLoopIteratorTokens(loop.Statements))
                        {
                            yield return nested;
                        }

                        break;

                    case WhileStatement @while:
                        foreach (TokenInfo nested in GetLoopIteratorTokens(@while.Statements))
                        {
                            yield return nested;
                        }

                        break;

                    case IfStatement @if:
                        foreach (IfStatementItem item in @if.Items)
                        {
                            foreach (TokenInfo nested in GetLoopIteratorTokens(item.Statements))
                            {
                                yield return nested;
                            }
                        }

                        break;

                    case TryCatchStatement handler:
                        foreach (TokenInfo nested in GetLoopIteratorTokens(handler.TryStatements))
                        {
                            yield return nested;
                        }

                        foreach (TokenInfo nested in GetLoopIteratorTokens(handler.CatchStatements))
                        {
                            yield return nested;
                        }

                        break;
                }
            }
        }

        /// <summary>
        /// 排序键（可选方向的）标识符加引用符：<c>a.id DESC</c> → <c>"a"."id" DESC</c>。
        /// 表达式型排序键（函数调用、算术、CASE 等）逐词扫描：函数名、关键字与字面量保持原样，
        /// 只给其中的列引用加引用符（限定符保持裸名，与 FROM 别名一致）：<c>LOWER(a.name) DESC</c> → <c>LOWER(a."name") DESC</c>。
        /// 遇到无法安全改写的结构（如 :: 后置转换）时保持原文。
        /// </summary>
        private string QuoteOrderByKey(string symbol)
        {
            if (string.IsNullOrEmpty(symbol))
                return symbol;

            string original = this.ReplaceEmbeddedQuotationChars(symbol);

            string text = original;

            var tails = new List<string>();

            while (true)
            {
                Match suffix = OrderByDirectionSuffix.Match(text);

                if (!suffix.Success)
                    break;

                tails.Insert(0, suffix.Value.Trim());
                text = text.Substring(0, suffix.Index).TrimEnd();
            }

            string quotedExpression = this.QuoteOrderByExpression(text.Trim());

            if (quotedExpression == null)
                return original;

            return tails.Count == 0 ? quotedExpression : quotedExpression + " " + string.Join(" ", tails);
        }

        private static readonly HashSet<string> OrderByExpressionKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ASC", "DESC", "NULLS", "FIRST", "LAST", "USING",
            "CASE", "WHEN", "THEN", "ELSE", "END",
            "AND", "OR", "NOT", "IS", "NULL", "IN", "LIKE", "ILIKE", "BETWEEN", "EXISTS",
            "TRUE", "FALSE", "DISTINCT", "ALL", "ANY", "SOME", "AS", "CAST", "INTERVAL", "COLLATE",
            "OVER", "PARTITION", "BY", "ORDER", "ROWS", "RANGE", "GROUPS", "UNBOUNDED", "PRECEDING",
            "FOLLOWING", "CURRENT", "ROW", "FILTER", "WITHIN", "GROUP", "EXTRACT", "FROM", "FOR", "AT",
            "TIME", "ZONE", "SIMILAR", "TO", "ESCAPE", "BINARY", "DATE", "TIMESTAMP"
        };

        /// <summary>
        /// 返回 null 表示表达式含有当前扫描器无法安全处理的结构，调用方应保持原文。
        /// </summary>
        private string QuoteOrderByExpression(string expression)
        {
            if (string.IsNullOrEmpty(expression))
                return expression;

            var builder = new System.Text.StringBuilder(expression.Length + 16);
            int index = 0;
            string previousKeyword = string.Empty;

            while (index < expression.Length)
            {
                char current = expression[index];

                if (char.IsWhiteSpace(current))
                {
                    builder.Append(current);
                    index++;
                    continue;
                }

                // 字符串字面量原样复制（'' 转义）。
                if (current == '\'')
                {
                    int end = SkipSingleQuotedLiteral(expression, index);
                    if (end < 0)
                        return null;
                    builder.Append(expression, index, end - index);
                    index = end;
                    continue;
                }

                // 源方言后置类型转换留在原文，由 SourceSyntaxGuard 给出明确诊断。
                if (current == ':' && index + 1 < expression.Length && expression[index + 1] == ':')
                    return null;

                if (current == '@')
                {
                    // 变量引用（如 T-SQL @var）原样保留。
                    int end = index + 1;
                    while (end < expression.Length && IsOrderByWordChar(expression[end]))
                        end++;
                    builder.Append(expression, index, end - index);
                    index = end;
                    previousKeyword = string.Empty;
                    continue;
                }

                if (char.IsDigit(current))
                {
                    // 数值字面量：整数、小数与科学计数法原样复制。
                    int end = index + 1;
                    while (end < expression.Length && (char.IsDigit(expression[end]) || expression[end] == '.'))
                        end++;
                    if (end < expression.Length && (expression[end] == 'e' || expression[end] == 'E'))
                    {
                        int exponent = end + 1;
                        if (exponent < expression.Length && (expression[exponent] == '+' || expression[exponent] == '-'))
                            exponent++;
                        if (exponent < expression.Length && char.IsDigit(expression[exponent]))
                        {
                            end = exponent;
                            while (end < expression.Length && char.IsDigit(expression[end]))
                                end++;
                        }
                    }
                    builder.Append(expression, index, end - index);
                    index = end;
                    previousKeyword = string.Empty;
                    continue;
                }

                // 标识符链：a.b.c，可能以目标方言引用符开头。
                if (IsOrderByIdentifierStart(expression, index))
                {
                    var segments = new List<(string Name, bool Quoted)>();

                    while (true)
                    {
                        if (IsTargetQuoteStart(expression, index))
                        {
                            (string name, int end) = ReadTargetQuotedIdentifier(expression, index);
                            if (end < 0)
                                return null;
                            segments.Add((name, true));
                            index = end;
                        }
                        else if (expression[index] == '*')
                        {
                            segments.Add(("*", true));
                            index++;
                        }
                        else if (char.IsLetter(expression[index]) || expression[index] == '_')
                        {
                            int end = index + 1;
                            while (end < expression.Length && IsOrderByWordChar(expression[end]))
                                end++;
                            segments.Add((expression.Substring(index, end - index), false));
                            index = end;
                        }
                        else
                        {
                            break;
                        }

                        int lookahead = SkipWhitespace(expression, index);

                        if (lookahead < expression.Length && expression[lookahead] == '.')
                        {
                            index = SkipWhitespace(expression, lookahead + 1);
                            continue;
                        }

                        break;
                    }

                    string firstWord = segments[0].Name;
                    bool followedByCall = !segments[0].Quoted && segments.Count == 1
                        && SkipWhitespace(expression, index) < expression.Length
                        && expression[SkipWhitespace(expression, index)] == '(';

                    if (followedByCall)
                    {
                        // 函数调用名（LOWER / CAST / COALESCE ...）保持原样。
                        builder.Append(firstWord);
                        previousKeyword = firstWord.ToUpperInvariant() == "CAST" ? "CAST" : string.Empty;
                        continue;
                    }

                    if (segments.Count == 1 && !segments[0].Quoted && OrderByExpressionKeywords.Contains(firstWord))
                    {
                        builder.Append(firstWord);
                        previousKeyword = string.Equals(firstWord, "AS", StringComparison.OrdinalIgnoreCase)
                            ? "AS"
                            : string.Equals(firstWord, "COLLATE", StringComparison.OrdinalIgnoreCase)
                                ? "COLLATE"
                                : string.Empty;
                        continue;
                    }

                    if (segments.Count == 1 && !segments[0].Quoted
                        && (previousKeyword == "AS" || previousKeyword == "COLLATE"))
                    {
                        // CAST(... AS type) 的类型名与 COLLATE 排序规则名不能加列引用符。
                        builder.Append(firstWord);
                        if (previousKeyword == "AS" && SkipWhitespace(expression, index) < expression.Length
                            && expression[SkipWhitespace(expression, index)] == '(')
                        {
                            // 类型精度（DECIMAL(10,2)）由后续扫描原样复制。
                        }
                        previousKeyword = string.Empty;
                        continue;
                    }

                    for (int s = 0; s < segments.Count; s++)
                    {
                        if (s > 0)
                            builder.Append('.');

                        bool isLast = s == segments.Count - 1;
                        string name = segments[s].Name;

                        if (!segments[s].Quoted && !Regex.IsMatch(name, @"\A[A-Za-z_][A-Za-z0-9_$]*\z"))
                            return null;

                        if (name == "*")
                        {
                            builder.Append('*');
                        }
                        else if (!isLast)
                        {
                            // 限定符（表名 / 别名）保持裸名，与 FROM 里不带引用符的别名一致。
                            builder.Append(name);
                        }
                        else
                        {
                            builder.Append(this.GetNewQuotedString(name));
                        }
                    }

                    previousKeyword = string.Empty;
                    continue;
                }

                builder.Append(current);
                index++;
                previousKeyword = string.Empty;
            }

            return builder.ToString();
        }

        private bool IsTargetQuoteStart(string text, int index)
        {
            char? left = this.TargetDbInterpreter.QuotationLeftChar;
            char? right = this.TargetDbInterpreter.QuotationRightChar;

            if (left.HasValue && right.HasValue && text[index] == left.Value)
                return true;

            return text[index] == '"' || text[index] == '`' || text[index] == '[';
        }

        private (string Name, int End) ReadTargetQuotedIdentifier(string text, int index)
        {
            char left = text[index];
            char right = left switch
            {
                '[' => ']',
                _ => left
            };

            var builder = new System.Text.StringBuilder();
            int i = index + 1;

            while (i < text.Length)
            {
                if (text[i] == right)
                {
                    // 成对右引号是转义。
                    if (i + 1 < text.Length && text[i + 1] == right)
                    {
                        builder.Append(right);
                        i += 2;
                        continue;
                    }

                    return (builder.ToString(), i + 1);
                }

                builder.Append(text[i]);
                i++;
            }

            return (string.Empty, -1);
        }

        private static int SkipSingleQuotedLiteral(string text, int index)
        {
            int i = index + 1;

            while (i < text.Length)
            {
                if (text[i] == '\'')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\'')
                    {
                        i += 2;
                        continue;
                    }

                    return i + 1;
                }

                i++;
            }

            return -1;
        }

        private static bool IsOrderByWordChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '$';

        private static bool IsOrderByIdentifierStart(string text, int index)
        {
            char c = text[index];
            return char.IsLetter(c) || c == '_' || c == '"' || c == '`' || c == '[';
        }

        private static int SkipWhitespace(string text, int index)
        {
            while (index < text.Length && char.IsWhiteSpace(text[index]))
                index++;
            return index;
        }

        private static readonly Regex OrderByDirectionSuffix = new Regex(
            @"\s+(?:ASC|DESC|USING\s+\S+|NULLS\s+(?:FIRST|LAST))\s*\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// 游标 FOR 的记录变量是隐式声明的，不在目标库的对象命名空间里：
        /// 引用符会把它变成另一个标识符（Oracle 的 "r" 找不到记录），
        /// 因此 <c>"r".amount</c> 必须还原成 <c>r.amount</c>。字段部分保留引用符。
        /// </summary>
        private string UnquoteCursorRecordQualifier(string symbol)
        {
            if (string.IsNullOrEmpty(symbol) || this.cursorRecordNames.Count == 0)
            {
                return symbol;
            }

            char? left = this.TargetDbInterpreter.QuotationLeftChar;

            foreach (string recordName in this.cursorRecordNames)
            {
                if (left.HasValue)
                {
                    char right = this.TargetDbInterpreter.QuotationRightChar ?? left.Value;

                    symbol = symbol.Replace($"{left}{recordName}{right}.", recordName + ".",
                        StringComparison.OrdinalIgnoreCase);
                }

                symbol = symbol.Replace($"[{recordName}].", recordName + ".", StringComparison.OrdinalIgnoreCase);
                symbol = symbol.Replace($"`{recordName}`.", recordName + ".", StringComparison.OrdinalIgnoreCase);
            }

            return symbol;
        }

        /// <summary>
        /// MySQL 触发器的 NEW/OLD 在解析前被包成 `NEW`.`col` 才能通过语法包；引用符换成目标方言后，
        /// 记录名不能带引用符（"NEW"."col" 会被当成表 NEW 的列），这里把记录限定符还原成裸 NEW/OLD，
        /// 列名保留目标方言引用符；Oracle 的 :NEW 前缀由后续 TriggerVariableMapping 补上。
        /// </summary>
        private string UnquoteTriggerRecordQualifier(string symbol)
        {
            if (string.IsNullOrEmpty(symbol) || !(this.Script is TriggerScript) || !symbol.Contains('.'))
            {
                return symbol;
            }

            foreach (IEnumerable<VariableMapping> mapping in this.triggerVariableMappings)
            {
                VariableMapping sourceVariable = mapping.FirstOrDefault(t => t.DbType == this.SourceDbInterpreter.DatabaseType.ToString());
                string name = sourceVariable?.Variable?.TrimStart(':');

                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                symbol = symbol.Replace($"\"{name}\".", name + ".", StringComparison.OrdinalIgnoreCase);
                symbol = symbol.Replace($"`{name}`.", name + ".", StringComparison.OrdinalIgnoreCase);
                symbol = symbol.Replace($"[{name}].", name + ".", StringComparison.OrdinalIgnoreCase);
            }

            return symbol;
        }

        /// <summary>
        /// 递归收集隐式游标循环（FOR rec IN SELECT ...）的记录变量名。这些名字在目标库里是
        /// 隐式声明的记录，不是表或别名，加引用符会变成另一个标识符（Oracle 的 "r" 找不到记录）。
        /// </summary>
        private static IEnumerable<string> GetCursorRecordNames(IEnumerable<Statement> statements)
        {
            foreach (Statement statement in statements)
            {
                switch (statement)
                {
                    case LoopStatement loop:
                        if (loop.LoopCursorInfo?.SelectStatement != null
                            && !string.IsNullOrEmpty(loop.LoopCursorInfo.IteratorName?.Symbol))
                        {
                            yield return loop.LoopCursorInfo.IteratorName.Symbol;
                        }

                        foreach (string nested in GetCursorRecordNames(loop.Statements))
                        {
                            yield return nested;
                        }

                        break;

                    case WhileStatement @while:
                        foreach (string nested in GetCursorRecordNames(@while.Statements))
                        {
                            yield return nested;
                        }

                        break;

                    case IfStatement @if:
                        foreach (IfStatementItem item in @if.Items)
                        {
                            foreach (string nested in GetCursorRecordNames(item.Statements))
                            {
                                yield return nested;
                            }
                        }

                        break;

                    case TryCatchStatement handler:
                        foreach (string nested in GetCursorRecordNames(handler.TryStatements))
                        {
                            yield return nested;
                        }

                        foreach (string nested in GetCursorRecordNames(handler.CatchStatements))
                        {
                            yield return nested;
                        }

                        break;
                }
            }
        }

        private void HandleConcatChars(TokenInfo token)
        {
            if (!this.Option.ConvertConcatChar && !this.NeedsRoutineConcatConversion())
                return;

            string sourceConcatChars = this.SourceDbInterpreter.STR_CONCAT_CHARS;
            string targetConcatChars = this.TargetDbInterpreter.STR_CONCAT_CHARS;

            // || 在源方言里只有拼接一个含义，可以直接换成目标的运算符（T-SQL 的 +）。
            // + 既可能是拼接也可能是加法，只能交给 ConcatCharsHelper 依字面量判断；
            // 目标是 MySQL（没有拼接运算符，改用 CONCAT()）时同样只能走那个判断。
            if (sourceConcatChars == "||" && !string.IsNullOrEmpty(targetConcatChars))
            {
                token.Symbol = ReplaceOutsideLiterals(token.Symbol, @"\|\|", targetConcatChars);
                return;
            }

            token.Symbol = ConcatCharsHelper.ConvertConcatChars(this.SourceDbInterpreter, this.TargetDbInterpreter, token.Symbol, this.charTokenSymbols);

            // MySQL 没有拼接运算符，ConcatCharsHelper 只在有字符串字面量相邻时才改写，
            // 变量之间的 a || b 会原样留下（在 MySQL 里那是逻辑或）。例程表达式本身是一条
            // 完整的表达式，可以安全地整体改写成 CONCAT(a, b, ...)。
            if (sourceConcatChars == "||" && string.IsNullOrEmpty(targetConcatChars))
            {
                token.Symbol = RewriteConcatFunction(token.Symbol, "||");
            }
        }

        /// <summary>
        /// 把 <c>a || b || c</c> 改写成 <c>CONCAT(a, b, c)</c>：只在括号与字面量之外切分，
        /// 括号内的子表达式递归处理；字面量里出现的 || 是普通文本，原样保留。
        /// </summary>
        private static string RewriteConcatFunction(string expression, string concatChars)
        {
            if (string.IsNullOrEmpty(expression) || !expression.Contains(concatChars))
                return expression;

            List<string> parts = SplitTopLevel(expression, concatChars);

            if (parts == null)
                return RewriteConcatGroups(expression, concatChars);

            return "CONCAT(" + string.Join(", ", parts.Select(part => RewriteConcatGroups(part.Trim(), concatChars))) + ")";
        }

        private static string RewriteConcatGroups(string expression, string concatChars)
        {
            if (!expression.Contains(concatChars))
                return expression;

            var builder = new StringBuilder(expression.Length);

            for (int i = 0; i < expression.Length; i++)
            {
                char current = expression[i];

                if (current == '\'')
                {
                    int literalEnd = SkipConcatLiteral(expression, i);
                    builder.Append(expression, i, literalEnd - i);
                    i = literalEnd - 1;
                    continue;
                }

                if (current == '(')
                {
                    int close = SkipConcatGroup(expression, i);
                    builder.Append('(')
                        .Append(RewriteConcatFunction(expression.Substring(i + 1, close - i - 1), concatChars))
                        .Append(')');
                    i = close;
                    continue;
                }

                builder.Append(current);
            }

            return builder.ToString();
        }

        private static List<string> SplitTopLevel(string expression, string concatChars)
        {
            var parts = new List<string>();
            int depth = 0;
            int start = 0;

            for (int i = 0; i < expression.Length; i++)
            {
                char current = expression[i];

                if (current == '\'')
                {
                    i = SkipConcatLiteral(expression, i) - 1;
                    continue;
                }

                if (current is '(' or '[')
                {
                    depth++;
                    continue;
                }

                if (current is ')' or ']')
                {
                    depth--;
                    continue;
                }

                if (depth == 0 && string.CompareOrdinal(expression, i, concatChars, 0, concatChars.Length) == 0)
                {
                    parts.Add(expression.Substring(start, i - start));
                    i += concatChars.Length - 1;
                    start = i + 1;
                }
            }

            if (parts.Count == 0)
                return null;

            parts.Add(expression.Substring(start));

            return parts;
        }

        private static int SkipConcatLiteral(string text, int index)
        {
            for (int i = index + 1; i < text.Length; i++)
            {
                if (text[i] != '\'')
                    continue;

                if (i + 1 < text.Length && text[i + 1] == '\'')
                {
                    i++;
                    continue;
                }

                return i + 1;
            }

            return text.Length;
        }

        private static int SkipConcatGroup(string text, int index)
        {
            int depth = 0;

            for (int i = index; i < text.Length; i++)
            {
                if (text[i] == '\'')
                {
                    i = SkipConcatLiteral(text, i) - 1;
                    continue;
                }

                if (text[i] == '(')
                {
                    depth++;
                    continue;
                }

                if (text[i] == ')')
                {
                    depth--;

                    if (depth == 0)
                        return i;
                }
            }

            return text.Length - 1;
        }

        /// <summary>
        /// 例程正文由受限解析器逐语句翻译，不经过列翻译器，因此拼接符要在这里另外判断。
        /// 只有源和目标的拼接运算符不同才需要改写：T-SQL 的 + 与 PostgreSQL / Oracle 的 ||，
        /// MySQL 没有运算符（改用 CONCAT()），所以它的空拼接符同样算"不同"。
        /// 源端没有运算符时不做转换：MySQL 的 CONCAT() 不能被拆成运算符形式。
        /// </summary>
        private bool NeedsRoutineConcatConversion()
        {
            if (this.Script is not RoutineScript || this.targetDbType == this.sourceDbType)
                return false;

            string sourceConcatChars = this.SourceDbInterpreter.STR_CONCAT_CHARS;

            if (string.IsNullOrEmpty(sourceConcatChars))
                return false;

            return !string.Equals(sourceConcatChars, this.TargetDbInterpreter.STR_CONCAT_CHARS, StringComparison.Ordinal);
        }

        private void HandleQuotationChar(Statement statement, TokenInfo token, List<TokenInfo> tokens)
        {
            this.ReplaceQuotationChar(statement, token, tokens);
        }

        private static readonly string[] BareFunctionNames = ["SYSDATE", "SYSTIMESTAMP", "CURRENT_DATE"];

        /// <summary>
        /// 这些语句里出现的裸标识符只能是变量或表达式，不会是列引用，
        /// 因此可以直接按参数/局部变量的映射改写。
        /// </summary>
        private bool IsVariableReferenceStatement(Statement statement)
        {
            return this.dictChangedValues.Count > 0
                && statement is ReturnStatement or SetStatement or IfStatement or WhileStatement
                    or LoopExitStatement or PrintStatement or RaiseErrorStatement or DeclareVariableStatement
                    or CaseStatement;
        }

        /// <summary>
        /// Oracle 的 SYSDATE / SYSTIMESTAMP / CURRENT_DATE 是不带括号的函数，解析阶段会被当成标识符，
        /// 生成时又被加上引用符变成列名（如 "SYSDATE"），目标库执行即报错。
        /// 这里换成目标方言的等价写法；带括号的函数调用仍走 FunctionTranslator。
        /// 整个符号是函数名时直接替换；嵌在表达式里（例如 WHERE created &lt; SYSDATE）时按词扫描替换，
        /// 字符串字面量、注释与无关标识符保持原样。
        /// </summary>
        private string ReplaceBareFunction(TokenInfo token)
        {
            string symbol = token.Symbol;
            if (string.IsNullOrEmpty(symbol) || this.sourceDbType != DatabaseType.Oracle ||
                this.targetDbType == DatabaseType.Oracle ||
                token.Type is TokenType.TableName or TokenType.TableAlias or TokenType.ColumnAlias or TokenType.ViewName
                    or TokenType.RoutineName or TokenType.ProcedureName or TokenType.TriggerName or TokenType.FunctionName)
                return symbol;

            // Only map names that really were bare, unqualified Oracle expressions. The
            // quotation pass can add the same quotes to a keyword and to an actual column.
            string source = token.StartIndex.HasValue && token.StopIndex.HasValue
                ? this.GetOriginalValue(token) : symbol;
            if (!BareFunctionNames.Any(name => source.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0))
                return symbol;
            var occurrences = new Dictionary<string, Queue<bool>>(StringComparer.OrdinalIgnoreCase);
            this.ReplaceBareFunctionInExpression(source, (name, quoted, qualified) =>
            {
                if (!occurrences.TryGetValue(name, out var flags))
                    occurrences[name] = flags = new Queue<bool>();
                flags.Enqueue(!quoted && !qualified);
                return null;
            });
            return this.ReplaceBareFunctionInExpression(symbol, (name, quoted, qualified) =>
                occurrences.TryGetValue(name, out var flags) && flags.Count > 0 && flags.Dequeue() && !qualified
                    ? this.MapBareFunction(name) : null);
        }

        private string MapBareFunction(string name)
        {
            // 目标写法直接给出，避免只取 FunctionMapping 的函数名而丢掉 SQLite 的参数。
            return name.ToUpperInvariant() switch
            {
                "SYSDATE" => this.targetDbType switch
                {
                    DatabaseType.SqlServer => "GETDATE()",
                    DatabaseType.MySql => "CURRENT_TIMESTAMP",
                    DatabaseType.Postgres => "CURRENT_TIMESTAMP",
                    DatabaseType.Sqlite => "DATETIME('NOW', 'LOCALTIME')",
                    _ => null,
                },
                "CURRENT_DATE" => this.targetDbType switch
                {
                    DatabaseType.SqlServer => "GETDATE()",
                    DatabaseType.MySql => "CURRENT_TIMESTAMP",
                    DatabaseType.Postgres => "DATE_TRUNC('second', CAST(STATEMENT_TIMESTAMP() AS timestamp))",
                    DatabaseType.Sqlite => "DATETIME('NOW', 'LOCALTIME')",
                    _ => null,
                },
                "SYSTIMESTAMP" => this.targetDbType switch
                {
                    DatabaseType.SqlServer => "SYSDATETIMEOFFSET()",
                    DatabaseType.MySql => "CURRENT_TIMESTAMP(6)",
                    DatabaseType.Postgres => "CURRENT_TIMESTAMP",
                    DatabaseType.Sqlite => "DATETIME('NOW', 'LOCALTIME')",
                    _ => null,
                },
                _ => null,
            };
        }

        private string ReplaceBareFunctionInExpression(string expression, Func<string, bool, bool, string> map)
        {
            if (string.IsNullOrEmpty(expression))
            {
                return expression;
            }

            string MapWord(string name, bool quoted, int start, int end)
            {
                if (!BareFunctionNames.Contains(name, StringComparer.OrdinalIgnoreCase)) return null;
                int before = start - 1, after = end;
                while (before >= 0 && char.IsWhiteSpace(expression[before])) before--;
                while (after < expression.Length && char.IsWhiteSpace(expression[after])) after++;
                return map(name, quoted, before >= 0 && expression[before] == '.' ||
                    after < expression.Length && expression[after] == '.');
            }

            var builder = new System.Text.StringBuilder(expression.Length);
            int index = 0;

            while (index < expression.Length)
            {
                char current = expression[index];

                if (current == '\'')
                {
                    int end = SkipSqlLiteral(expression, index);
                    builder.Append(expression, index, end - index);
                    index = end;
                    continue;
                }

                if (current == '-' && index + 1 < expression.Length && expression[index + 1] == '-')
                {
                    int end = expression.IndexOf('\n', index);
                    end = end < 0 ? expression.Length : end + 1;
                    builder.Append(expression, index, end - index);
                    index = end;
                    continue;
                }

                if (current == '/' && index + 1 < expression.Length && expression[index + 1] == '*')
                {
                    int end = expression.IndexOf("*/", index + 2, StringComparison.Ordinal);
                    end = end < 0 ? expression.Length : end + 2;
                    builder.Append(expression, index, end - index);
                    index = end;
                    continue;
                }

                if (current == '"' || current == '`' || current == '[')
                {
                    char right = current == '[' ? ']' : current;
                    int end = expression.IndexOf(right, index + 1);

                    if (end > index)
                    {
                        string mapped = MapWord(expression.Substring(index + 1, end - index - 1), true, index, end + 1);

                        if (mapped != null)
                        {
                            builder.Append(mapped);
                        }
                        else
                        {
                            builder.Append(expression, index, end - index + 1);
                        }

                        index = end + 1;
                        continue;
                    }
                }

                if (char.IsLetter(current) || current == '_')
                {
                    int end = index + 1;

                    while (end < expression.Length
                        && (char.IsLetterOrDigit(expression[end]) || expression[end] == '_' || expression[end] == '$' || expression[end] == '#'))
                    {
                        end++;
                    }

                    string word = expression.Substring(index, end - index);
                    builder.Append(MapWord(word, false, index, end) ?? word);
                    index = end;
                    continue;
                }

                builder.Append(current);
                index++;
            }

            return builder.ToString();
        }

        private static int SkipSqlLiteral(string text, int index)
        {
            for (int i = index + 1; i < text.Length; i++)
            {
                if (text[i] != '\'')
                {
                    continue;
                }

                if (i + 1 < text.Length && text[i + 1] == '\'')
                {
                    i++;
                    continue;
                }

                return i + 1;
            }

            return text.Length;
        }

        /// <summary>
        /// 把表达式内部残留的源方言引用符替换为目标方言引用符。
        /// 复杂列（例如 MySQL 的 concat(`a`.`name`, 'x') 或 `a`.`amount` + 1）不会走到逐标识符处理分支，
        /// 若原样输出，目标库会因反引号/方括号报语法错误。字符串字面量保持原样，只改写标识符边界符。
        /// </summary>
        private string ReplaceEmbeddedQuotationChars(string symbol)
        {
            if (string.IsNullOrEmpty(symbol))
            {
                return symbol;
            }

            char? sourceLeft = this.SourceDbInterpreter.QuotationLeftChar;
            char? sourceRight = this.SourceDbInterpreter.QuotationRightChar;
            char? targetLeft = this.TargetDbInterpreter.QuotationLeftChar;
            char? targetRight = this.TargetDbInterpreter.QuotationRightChar;

            if (sourceLeft == null || sourceRight == null)
            {
                return symbol;
            }

            // 目标方言不使用引用符（SQLite：SupportQuotationChar = false），只能去掉源引用符。
            bool stripQuotes = targetLeft == null || targetRight == null;

            if (!stripQuotes && sourceLeft == targetLeft && sourceRight == targetRight)
            {
                return symbol;
            }

            if (!symbol.Contains(sourceLeft.Value))
            {
                return symbol;
            }

            StringBuilder builder = new StringBuilder(symbol.Length + 8);

            int index = 0;

            while (index < symbol.Length)
            {
                char current = symbol[index];

                if (current == '\'')
                {
                    builder.Append(current);
                    index++;

                    while (index < symbol.Length)
                    {
                        char inner = symbol[index];
                        builder.Append(inner);
                        index++;

                        if (inner == '\\' && index < symbol.Length)
                        {
                            builder.Append(symbol[index]);
                            index++;

                            continue;
                        }

                        if (inner != '\'')
                        {
                            continue;
                        }

                        if (index < symbol.Length && symbol[index] == '\'')
                        {
                            builder.Append(symbol[index]);
                            index++;

                            continue;
                        }

                        break;
                    }

                    continue;
                }

                if (current == sourceLeft.Value)
                {
                    int close = symbol.IndexOf(sourceRight.Value, index + 1);

                    if (close > index)
                    {
                        string inner = symbol.Substring(index + 1, close - index - 1);

                        if (!stripQuotes)
                        {
                            builder.Append(targetLeft.Value);
                            builder.Append(inner);
                            builder.Append(targetRight.Value);
                        }
                        else if (Regex.IsMatch(inner, @"^[A-Za-z_][A-Za-z0-9_$]*$"))
                        {
                            builder.Append(inner);
                        }
                        else
                        {
                            // 含空格或特殊字符的标识符去引号会改变语义，保留原文交由人工确认。
                            builder.Append(symbol, index, close - index + 1);
                        }

                        index = close + 1;

                        continue;
                    }
                }

                builder.Append(current);

                index++;
            }

            return builder.ToString();
        }

        private void ReplaceQuotationChar(Statement statement, TokenInfo token, List<TokenInfo> tokens)
        {
            string symbol = token.Symbol;

            if (symbol == null)
            {
                return;
            }

            bool canQuote = this.CanQuote(statement, token);

            if (!canQuote)
            {
                return;
            }

            bool isFunction = this.IsFunctionToken(token);

            if (isFunction)
            {
                string functionName = TranslateHelper.ExtractNameFromParenthesis(symbol);

                if (token.Children.Count == 0)
                {
                    if (this.sourceFunctions.Contains(functionName.ToUpper()))
                    {
                        return;
                    }
                }
            }

            Action procToken = () =>
            {
                if (token.Type == TokenType.SearchCondition)
                {
                    return;
                }

                if (!symbol.Contains("."))
                {
                    if (token.Type == TokenType.UpdateSetValue)
                    {
                        return;
                    }

                    bool isTableAlias = this.IsAlias(token, tokens, TokenType.TableAlias);

                    if (!isTableAlias && !isFunction)
                    {
                        if (!this.IsTriggerInteralTable(token))
                        {
                            bool handled = false;

                            if (statement is SelectStatement select)
                            {
                                TokenInfo intoTableName = this.GetIntoTableName(select);

                                if (intoTableName?.Symbol == token.Symbol)
                                {
                                    if (this.dictChangedValues.Keys.Contains(token.Symbol))
                                    {
                                        token.Symbol = this.dictChangedValues[token.Symbol];
                                        handled = true;
                                    }
                                }
                            }

                            if (!handled)
                            {
                                token.Symbol = this.GetNewQuotedString(token.Symbol);
                            }
                        }
                    }
                }
                else
                {
                    Func<TokenSymbolNameInfo, string> getNewSymbol = (nameInfo) =>
                    {
                        string schema = null;

                        if (nameInfo.Type == TokenSymbolNameType.SchemaTableColumn)
                        {
                            bool isTableNameAlias = this.IsAlias(token, tokens, TokenType.TableAlias, nameInfo);
                            bool isColumnNameAlias = this.IsAlias(token, tokens, TokenType.ColumnAlias, nameInfo);

                            if (nameInfo.Schema != null)
                            {
                                schema = this.GetMappedSchema(nameInfo.Schema);
                            }

                            return this.GetQuotedFullColumnName(schema, nameInfo.TableName, nameInfo.ColumnName, isTableNameAlias, isColumnNameAlias);
                        }
                        else if (nameInfo.Type == TokenSymbolNameType.SchemaTable)
                        {
                            if (nameInfo.TableName != null)
                            {
                                if (this.IsTriggerVariable(token))
                                {
                                    return $"{nameInfo.Schema}.{this.GetNewQuotedString(nameInfo.TableName)}";
                                }
                            }

                            bool isAlias = this.IsAlias(token, tokens, TokenType.TableAlias, nameInfo);

                            if (nameInfo.Schema != null && !isAlias)
                            {
                                schema = this.GetMappedSchema(nameInfo.Schema);
                            }

                            return this.GetQuotedFullTableName(schema, nameInfo.TableName, isAlias);
                        }

                        return null;
                    };

                    string[] items = token.Symbol.Split('.');

                    if (items.Length <= 3)
                    {
                        TokenSymbolNameInfo nameInfo = this.GetTokenSymbolNameInfo(token);

                        string newSymbol = nameInfo == null ? null : getNewSymbol(nameInfo);

                        if (!string.IsNullOrEmpty(newSymbol))
                        {
                            token.Symbol = this.RemoveRepeatedQuotationChars(newSymbol);
                        }
                    }
                }
            };

            if (!this.HasChildren(token))
            {
                procToken();
            }
            else
            {
                string parentOldSymbol = token.Symbol;

                int aliasCount = 0;

                //replace with child whose symbol has '.' first
                var children = token.Children.Where(item => item.Symbol?.Contains(".") == true).Union(token.Children.Where(item => item.Symbol?.Contains(".") == false));

                foreach (var child in children)
                {
                    string oldSymbol = child.Symbol;

                    if (this.HasBeenQuoted(oldSymbol))
                    {
                        continue;
                    }

                    string oldAliasSymbol = null;
                    NameToken nt = null;

                    if (child is NameToken)
                    {
                        nt = child as NameToken;
                        oldAliasSymbol = nt.Alias?.Symbol;
                    }

                    this.ReplaceQuotationChar(statement, child, tokens);

                    child.Parent.Symbol = this.ReplaceSymbol(child.Parent.Symbol, oldSymbol, child.Symbol);

                    if (nt != null)
                    {
                        // this.ChangeNameTokenAlias(child);

                        if (oldAliasSymbol != nt.Alias?.Symbol)
                        {
                            child.Parent.Symbol = this.ReplaceSymbol(child.Parent.Symbol, oldAliasSymbol, nt.Alias.Symbol);
                        }
                    }

                    child.Parent.Symbol = this.RemoveRepeatedQuotationChars(child.Parent.Symbol);

                    if (child.Type == TokenType.TableAlias || child.Type == TokenType.ColumnAlias)
                    {
                        aliasCount++;
                    }
                }

                if (parentOldSymbol == token.Symbol)
                {
                    if (aliasCount == token.Children.Count)
                    {
                        string[] items = parentOldSymbol.Split('.');

                        if (items.Length <= 3 && items.All(item => Regex.IsMatch(this.GetTrimedName(item), RegexHelper.NameRegexPattern)))
                        {
                            procToken();
                        }
                    }
                }
            }

            this.ChangeNameTokenAlias(token);
        }

        private TokenInfo GetIntoTableName(SelectStatement statement)
        {
            if (statement.Intos == null || statement.Intos.Count == 0)
            {
                return null;
            }

            return statement.Intos.FirstOrDefault(item => item.Type == TokenType.TableName);
        }

        private void ChangeNameTokenAlias(TokenInfo token)
        {
            if (token is NameToken)
            {
                var t = token as NameToken;

                this.ChangeAliasQuotationChar(t);
            }
        }

        private bool HasChildren(TokenInfo token)
        {
            if (token == null || token.Children == null || token.Children.Count == 0)
            {
                return false;
            }

            if (token.Children.Count == 1)
            {
                var child = token.Children[0];

                if (child.StartIndex == token.StartIndex && child.StopIndex == token.StopIndex)
                {
                    return false;
                }
            }

            return token.Children.Count > 0;
        }

        private TokenSymbolNameInfo GetTokenSymbolNameInfo(TokenInfo token)
        {
            string symbol = token.Symbol;
            string[] items = symbol.Split('.');

            if (items.Any(item => !TranslateHelper.IsValidName(item, this.TrimChars)))
            {
                return null;
            }

            string schema = null, tableName = null, columnName = null;
            TokenSymbolNameType type = TokenSymbolNameType.Unknown;

            if (token.Type == TokenType.ColumnName
                || token.Type == TokenType.OrderBy
                || token.Type == TokenType.GroupBy
                || token.Type == TokenType.SearchCondition
                || token.Type == TokenType.UpdateSetValue)
            {
                type = TokenSymbolNameType.SchemaTableColumn;

                if (items.Length == 2)
                {
                    tableName = items[0].Trim();
                    columnName = items[1].Trim();
                }
                else if (items.Length == 3)
                {
                    schema = items[0].Trim();
                    tableName = items[1].Trim();
                    columnName = items[2].Trim();
                }
            }
            else
            {
                type = TokenSymbolNameType.SchemaTable;

                if (items.Length == 1)
                {
                    tableName = items[0].Trim();
                }
                else if (items.Length == 2)
                {
                    schema = items[0].Trim();
                    tableName = items[1].Trim();
                }
            }

            return new TokenSymbolNameInfo() { Schema = schema, TableName = tableName, ColumnName = columnName, Type = type };
        }

        private bool ChangeAliasQuotationChar(NameToken token)
        {
            if (token.Alias != null)
            {
                if (this.SourceDbInterpreter.QuotationLeftChar.HasValue && token.Alias.Symbol.StartsWith(this.SourceDbInterpreter.QuotationLeftChar.Value))
                {
                    string oldAliasSymbol = token.Alias.Symbol;

                    token.Alias.Symbol = this.GetAppropriateAlias(token.Alias.Symbol);

                    return true;
                }
                else if (token is ColumnName)
                {
                    if (!this.TargetDbInterpreter.QuotationLeftChar.HasValue || !token.Alias.Symbol.StartsWith(this.TargetDbInterpreter.QuotationLeftChar.Value))
                    {
                        token.Alias.Symbol = this.GetNewQuotedString(token.Alias.Symbol);

                        return true;
                    }
                }
            }

            return false;
        }

        private bool IsTriggerInteralTable(TokenInfo token)
        {
            if (this.Script is TriggerScript)
            {
                return this.triggerVariableMappings.Any(item => item.Any(t => t.DbType == this.SourceDbInterpreter.DatabaseType.ToString() && t.Variable.ToUpper() == token.Symbol));
            }

            return false;
        }

        private bool IsTriggerVariable(TokenInfo token)
        {
            return this.Script is TriggerScript && (token.Type == TokenType.UpdateSetValue || token.Type == TokenType.InsertValue);
        }

        private string ReplaceSymbol(string value, string oldSymbol, string newSymbol)
        {
            if (string.IsNullOrEmpty(oldSymbol))
            {
                return value;
            }

            string pattern = null;
            string oldSymbolPattern = oldSymbol;

            oldSymbolPattern = Regex.Escape(oldSymbolPattern);

            if (Regex.IsMatch(oldSymbol, RegexHelper.NameRegexPattern))
            {
                pattern = $"\\b{oldSymbolPattern}\\b";
            }
            else
            {
                if (this.SourceDbInterpreter.QuotationRightChar.HasValue && oldSymbol.EndsWith(this.SourceDbInterpreter.QuotationRightChar.Value))
                {
                    pattern = $"({oldSymbolPattern})";
                }
                else
                {
                    pattern = $"({oldSymbolPattern})\\b";
                }
            }

            string result = Regex.Replace(value, pattern, RegexHelper.CheckReplacement(newSymbol), RegexOptions.Multiline);

            if (value.Contains("@" + oldSymbol)) //restore variable name
            {
                result = result.Replace("@" + newSymbol, "@" + oldSymbol);
            }

            return this.ValidateValue(result);
        }

        private bool CanQuote(Statement statement, TokenInfo token)
        {
            if (token.Type == TokenType.General || token.Type == TokenType.VariableName ||
               token.Type == TokenType.ParameterName || token.Type == TokenType.CursorName)
            {
                return false;
            }

            if (token.Type == TokenType.InsertValue)
            {
                return false;
            }

            if (token.Type == TokenType.IfCondition || token.Type == TokenType.ExitCondition)
            {
                return false;
            }

            if (ValueHelper.IsStringValue(token.Symbol) && token.Children.Count == 0)
            {
                if (token is ColumnName && (token as ColumnName).Alias != null)
                {
                    return true;
                }
                else
                {
                    return false;
                }
            }

            if (token.Type == TokenType.ColumnName && (token.IsConst))
            {
                if (token is ColumnName && (token as ColumnName).Alias != null)
                {
                    return true;
                }

                return false;
            }

            if (this.dictChangedValues.ContainsValue(token.Symbol))
            {
                return false;
            }

            if (token.Type == TokenType.ColumnName && statement is SelectStatement select)
            {
                if (select.TableName == null && select.FromItems == null && select.Where == null && token.Children.Count == 0)
                {
                    return false;
                }
            }

            if (token.Type == TokenType.UpdateSetValue)
            {
                if (ValueHelper.IsStringValue(token.Symbol) || decimal.TryParse(token.Symbol, out _))
                {
                    return false;
                }
            }

            if (this.HasBeenQuoted(token.Symbol))
            {
                return false;
            }

            string upperCase = token.Symbol.Trim().ToUpper();

            // 数字字面量不是标识符：RETURN 1、CASE ... THEN 1 这类表达式加引用符会变成 [1]。
            if (token.Children.Count == 0 && decimal.TryParse(token.Symbol, out _))
            {
                return false;
            }

            if (upperCase == "NULL" 
                || (upperCase.EndsWith(")") && token.Children.Count ==0 ) 
                || (token.Symbol.StartsWith("@") && token.Children.Count == 0))
            {
                return false;
            }

            // 表达式不是标识符：`IF 1 = 1 THEN`、`IF TRUE THEN` 的条件是整个表达式，
            // 加引用符会变成 "1 = 1" / "TRUE" 这种非法写法。条件本身没有列名可加。
            if (token.Type == TokenType.ColumnName && token.Children.Count == 0
                && !Regex.IsMatch(token.Symbol, @"\A[\w$]+(\.[\w$]+)*\z"))
            {
                return false;
            }

            return true;
        }


        private string RemoveRepeatedQuotationChars(string symbol)
        {
            if(this.TargetDbInterpreter.QuotationLeftChar.HasValue)
            {
                string repeatedQuotationLeftChars = this.TargetDbInterpreter.QuotationLeftChar.ToString().PadLeft(2, this.TargetDbInterpreter.QuotationLeftChar.Value);
                string repeatedQuotationRightChars = this.TargetDbInterpreter.QuotationRightChar.ToString().PadLeft(2, this.TargetDbInterpreter.QuotationRightChar.Value);

                return symbol.Replace(repeatedQuotationLeftChars, this.TargetDbInterpreter.QuotationLeftChar.ToString())
                             .Replace(repeatedQuotationRightChars, this.TargetDbInterpreter.QuotationRightChar.ToString());
            }
            else
            {
                return symbol;
            }            
        }

        private bool IsAlias(TokenInfo token, IEnumerable<TokenInfo> tokens, TokenType tokenType, TokenSymbolNameInfo nameInfo = null)
        {
            string symbol = token.Symbol;
            bool isAlias = false;

            if (nameInfo == null)
            {
                nameInfo = this.GetTokenSymbolNameInfo(token);
            }

            if (nameInfo != null)
            {
                if (tokenType == TokenType.TableAlias)
                {
                    isAlias = tokens.Any(item => item.Type == tokenType && item.Symbol == nameInfo.TableName);
                }
                else if (tokenType == TokenType.ColumnAlias)
                {
                    isAlias = tokens.Any(item => item.Type == tokenType && item.Symbol == nameInfo.ColumnName);
                }
            }

            if (isAlias && tokenType == TokenType.ColumnAlias)
            {
                if (token.Parent is ColumnName cn)
                {
                    if (cn != null && cn.Alias?.Symbol == symbol)
                    {
                        return false; //column alias can't be as same as its parent's alias
                    }
                }
            }

            return isAlias;
        }

        private bool IsQuoted(TokenInfo token)
        {
            if (token != null && (this.SourceDbInterpreter.QuotationLeftChar.HasValue && token.Symbol?.StartsWith(this.SourceDbInterpreter.QuotationLeftChar.Value) == true))
            {
                return true;
            }

            return false;
        }

        private bool IsQuotationCharSame()
        {
            return this.SourceDbInterpreter.QuotationLeftChar == this.TargetDbInterpreter.QuotationLeftChar;
        }

        private bool IsCopyingType(string symbol)
        {
            return symbol.EndsWith("%TYPE");
        }

        private string GetNewQuotedString(string value)
        {
            if (value == null)
            {
                return String.Empty;
            }

            if (value == "*" || value?.EndsWith("'") == true)
            {
                return value;
            }

            if (this.HasBeenQuoted(value))
            {
                return value;
            }

            return this.GetQuotedString(this.GetTrimedName(value));
        }

        private bool HasBeenQuoted(string symbol)
        {
            if (this.TargetDbInterpreter.QuotationLeftChar.HasValue && (symbol?.StartsWith(this.TargetDbInterpreter.QuotationLeftChar.Value) == true && symbol?.EndsWith(this.TargetDbInterpreter.QuotationRightChar.Value) == true))
            {
                return true;
            }

            return false;
        }

        private string GetQuotedString(string value)
        {
            return this.TargetDbInterpreter.GetQuotedString(value);
        }

        private string GetQuotedDbObjectNameWithSchema(string value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                if (value.Contains("."))
                {
                    string[] items = value.Split('.');
                    string schema = this.GetTrimedName(items[0]).Trim();

                    string mappedSchema = this.GetMappedSchema(schema);

                    if (!string.IsNullOrEmpty(mappedSchema))
                    {
                        items[0] = mappedSchema;

                        return string.Join(".", items.Select(item => this.GetNewQuotedString(item)));
                    }
                    else
                    {
                        return string.Join(".", items.Skip(1).Select(item => this.GetNewQuotedString(item)));
                    }
                }
                else
                {
                    return this.GetQuotedString(value.Trim());
                }
            }

            return string.Empty;
        }

        private string GetQuotedFullTableName(string schema, string tableName, bool isAlias = false)
        {
            string quotedTableName = isAlias ? this.GetAppropriateAlias(tableName) : this.GetNewQuotedString(tableName);

            if (!string.IsNullOrEmpty(schema))
            {
                return $"{this.GetNewQuotedString(schema)}.{quotedTableName}";
            }
            else
            {
                return quotedTableName;
            }
        }

        private string GetQuotedFullColumnName(string schema, string tableName, string columnName, bool isTableNameAlias = false, bool isColumnNameAlias = false)
        {
            string quotedTableName = isTableNameAlias ? this.GetAppropriateAlias(tableName) : this.GetNewQuotedString(tableName);
            //string quotedColumnName = isColumnNameAlias ? this.GetAppropriateAlias(columnName) : this.GetNewQuotedString(columnName);
            string quotedColumnName = this.GetNewQuotedString(columnName);

            if (!string.IsNullOrEmpty(schema))
            {
                return $"{this.GetNewQuotedString(schema)}.{quotedTableName}.{quotedColumnName}";
            }
            else
            {
                return $"{quotedTableName}.{quotedColumnName}";
            }
        }

        private void AddChangedValue(Dictionary<string, string> dict, string key, string value)
        {
            if (!dict.ContainsKey(key))
            {
                dict.Add(key, value);
            }
        }

        private string GetAppropriateAlias(string alias)
        {
            if (this.SourceDbInterpreter.QuotationLeftChar.HasValue && alias.StartsWith(this.SourceDbInterpreter.QuotationLeftChar.Value))
            {
                return this.GetNewQuotedString(alias);
            }

            return alias;
        }

        private void ReplaceTokenSymbol(Dictionary<string, string> dict, TokenInfo token)
        {
            if (token.Symbol == null)
            {
                return;
            }

            foreach (var pv in dict)
            {
                string key = this.FindKeyIgnoreCase(dict, token.Symbol);

                if (!string.IsNullOrEmpty(key))
                {
                    token.Symbol = token.Symbol.Replace(key, pv.Value, StringComparison.OrdinalIgnoreCase);
                }
                else if (token.Symbol.Contains(pv.Key, StringComparison.OrdinalIgnoreCase))
                {
                    string pattern = pv.Key.StartsWith("@") ? $"({pv.Key})" : $"\\b{pv.Key}\\b";

                    // 只替换字面量之外的标识符：RAISE EXCEPTION 'p_id 不能为空' 里的 p_id
                    // 是消息文本，替换成 @p_id 会改写错误消息本身。
                    token.Symbol = ReplaceOutsideLiterals(token.Symbol, pattern, pv.Value);
                }
            }
        }

        /// <summary>
        /// 只在字符串字面量之外按标识符边界替换：<c>'p_id 不能为空'</c> 里的 p_id 是消息文本，
        /// 被改写成 @p_id 会把错误消息本身改掉。单引号内的 '' 转义按原样跳过。
        /// </summary>
        private static string ReplaceOutsideLiterals(string text, string pattern, string replacement)
        {
            var builder = new StringBuilder(text.Length);
            int index = 0;

            while (index < text.Length)
            {
                if (text[index] == '\'')
                {
                    int start = index;
                    index++;

                    while (index < text.Length)
                    {
                        if (text[index] != '\'')
                        {
                            index++;
                            continue;
                        }

                        if (index + 1 < text.Length && text[index + 1] == '\'')
                        {
                            index += 2;
                            continue;
                        }

                        index++;
                        break;
                    }

                    builder.Append(text, start, index - start);
                    continue;
                }

                int segmentStart = index;

                while (index < text.Length && text[index] != '\'')
                    index++;

                builder.Append(Regex.Replace(text.Substring(segmentStart, index - segmentStart), pattern,
                    replacement, RegexOptions.Multiline | RegexOptions.IgnoreCase));
            }

            return builder.ToString();
        }

        private string FindKeyIgnoreCase(Dictionary<string, string> dict, string symbol)        {
            var keys = dict.Keys;

            var key = keys.FirstOrDefault(item => item.ToUpper() == symbol.ToLower());

            return key;
        }

        private string GetTrimedName(string name)
        {
            if(this.SourceDbInterpreter.QuotationLeftChar.HasValue)
            {
                return name?.Trim(this.SourceDbInterpreter.QuotationLeftChar.Value, this.SourceDbInterpreter.QuotationRightChar.Value, '"');
            }

            return name;
        }

        private string GetOriginalValue(TokenInfo token)
        {
            return this.DbObject.Definition.Substring(token.StartIndex.Value, token.Length);
        }

        private void RestoreValue(TokenInfo token)
        {
            TranslateHelper.RestoreTokenValue(this.DbObject.Definition, token);
        }

        private void ReplaceTokens(IEnumerable<TokenInfo> tokens)
        {
            Action<TokenInfo> changeValue = (token) =>
             {
                 this.RestoreValue(token);
             };

            foreach (var token in tokens)
            {
                if (token.Symbol == null)
                {
                    continue;
                }

                if (token.StartIndex != null || token.StopIndex != null)
                {
                    changeValue(token);

                    foreach (TokenInfo function in this.Script.Functions)
                    {
                        if (function.StartIndex >= token.StartIndex && function.StopIndex <= token.StopIndex)
                        {
                            string oldValue = this.GetOriginalValue(function);

                            token.Symbol = this.ReplaceValue(token.Symbol, oldValue, function.Symbol);
                        }
                    }
                }
            }
        }

        private bool IsFunctionToken(TokenInfo token)
        {
            return this.Script.Functions.Any(item => item.StartIndex == token.StartIndex);
        }

        private string ReplaceValue(string source, string oldValue, string newValue)
        {
            return this.ValidateValue(RegexHelper.Replace(source, oldValue, newValue, RegexOptions.IgnoreCase | RegexOptions.Multiline));
        }

        private string ValidateValue(string value)
        {
            if (value != null)
            {
                while (value.Contains("()()"))
                {
                    value = value.Replace("()()", "()");
                }
            }

            return value;
        }

        private void ProcessFunctions()
        {
            this.Script.Functions.ForEach(item =>
            {
                if (item != null)
                {
                    this.RestoreValue(item);

                    if (item.Children != null)
                    {
                        item.Children.ForEach(t => this.RestoreValue(t));
                    }
                }
            });

            var functions = this.Script.Functions.Where(item => !item.Children.Any(t => t.Type == TokenType.SequenceName));

            var builtInFunctions = functions.Where(item => this.IsBuiltinFunction(item)).ToList();
            var userDefinedFunction = functions.Except(builtInFunctions).ToList();

            this.TranslateFunctions(builtInFunctions);

            foreach (var udf in userDefinedFunction)
            {
                if (!udf.Symbol.Contains("."))
                {
                    if (this.targetDbType == DatabaseType.SqlServer && udf.Symbol.Contains("("))
                    {
                        udf.Symbol = $"dbo.{this.ReplaceRoutineQuotationChar(udf.Symbol)}";
                    }
                    else
                    {
                        udf.Symbol = this.ReplaceRoutineQuotationChar(udf.Symbol);
                    }
                }
            }
        }

        private bool IsBuiltinFunction(TokenInfo token)
        {
            string symbol = token.Symbol;

            string name = TranslateHelper.ExtractNameFromParenthesis(symbol);

            bool isBuiltin = this.sourceFunctions.Any(item => item.ToUpper() == this.GetTrimedName(name.Trim()).ToUpper());

            return isBuiltin;
        }

        private void ProcessSequences()
        {
            var sequences = this.Script.Functions.Where(item => item.Children.Any(t => t.Type == TokenType.SequenceName));

            this.TranslateSequences(sequences);
        }

        private void TranslateFunctions(IEnumerable<TokenInfo> tokens)
        {
            // A vetted SQL Server sequential cursor must get wall-clock time on each
            // call, rather than PostgreSQL's transaction-start CURRENT_TIMESTAMP/NOW.
            var wallClockCalls = this.Script is RoutineScript { PostgreSqlCursorStatusVariable: not null }
                ? tokens.Where(token => Regex.IsMatch(token.Symbol, @"^GETDATE\s*\(\s*\)$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)).ToArray()
                : Array.Empty<TokenInfo>();
            FunctionTranslator functionTranslator = new FunctionTranslator(this.SourceDbInterpreter, this.TargetDbInterpreter,
                tokens.Except(wallClockCalls));
            functionTranslator.UserDefinedTypes = this.UserDefinedTypes;

            if (this.Script is RoutineScript rs)
            {
                functionTranslator.RoutineType = rs.Type;
            }
            else if (this.Script is TriggerScript ts)
            {
                functionTranslator.RoutineType = RoutineType.TRIGGER;
            }

            functionTranslator.Translate();
            foreach (var token in wallClockCalls)
                token.Symbol = "CAST(clock_timestamp() AS timestamp without time zone)";
        }

        private void TranslateSequences(IEnumerable<TokenInfo> tokens)
        {
            foreach (TokenInfo token in tokens)
            {
                NameToken seqNameToken = token.Children.FirstOrDefault(item => item.Type == TokenType.SequenceName) as NameToken;

                if (seqNameToken != null)
                {
                    string schema = seqNameToken.Schema;
                    string seqName = seqNameToken.Symbol;

                    string mappedSchema = this.GetMappedSchema(schema);

                    string trimedSeqName = this.GetTrimedName(seqName);

                    token.Symbol = SequenceTranslator.ConvertSequenceValue(this.TargetDbInterpreter, mappedSchema, trimedSeqName);
                }
            }
        }

        private string GetMappedSchema(string schema)
        {
            string mappedSchema = SchemaInfoHelper.GetMappedSchema(this.GetTrimedName(schema), this.Option.SchemaMappings);

            if (mappedSchema == null)
            {
                mappedSchema = this.TargetDbInterpreter.DefaultSchema;
            }

            return mappedSchema;
        }

        private string ReplaceRoutineQuotationChar(string symbol)
        {
            int index = symbol.IndexOf("(");

            if (index > 0)
            {
                string name = TranslateHelper.ExtractNameFromParenthesis(symbol);

                return $"{this.GetNewQuotedString(name)}{symbol.Substring(index)}";
            }
            else
            {
                return this.GetNewQuotedString(symbol.Trim());
            }            
        }

        public void Dispose()
        {
            this.dictChangedValues = null;
            this.charTokenSymbols = null;
            this.tokensWithConcatChars = null;
        }
    }
}
