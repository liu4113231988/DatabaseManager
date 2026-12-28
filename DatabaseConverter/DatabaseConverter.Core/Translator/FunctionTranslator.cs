using DatabaseConverter.Model;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseInterpreter.Utility;
using SqlAnalyser.Core;
using SqlAnalyser.Model;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using static TSqlParser;

namespace DatabaseConverter.Core
{
    public class FunctionTranslator : DbObjectTranslator
    {
        private IEnumerable<TokenInfo> functions;
        private List<FunctionSpecification> sourceFuncSpecs;
        private List<FunctionSpecification> targetFuncSpecs;

        public RoutineType RoutineType { get; set; }

        public FunctionTranslator(DbInterpreter sourceInterpreter, DbInterpreter targetInterpreter) : base(sourceInterpreter, targetInterpreter)
        {
        }

        public FunctionTranslator(DbInterpreter sourceInterpreter, DbInterpreter targetInterpreter, IEnumerable<TokenInfo> functions) : base(sourceInterpreter, targetInterpreter)
        {
            this.functions = functions;
        }

        public override void Translate()
        {
            if (this.sourceDbType == this.targetDbType)
            {
                return;
            }

            this.LoadMappings();
            this.LoadFunctionSpecifications();

            if (this.functions != null)
            {
                foreach (TokenInfo token in this.functions)
                {
                    token.Symbol = this.GetMappedFunction(token.Symbol);
                }
            }
        }

        public void LoadFunctionSpecifications()
        {
            this.sourceFuncSpecs = FunctionManager.GetFunctionSpecifications(this.sourceDbType);
            this.targetFuncSpecs = FunctionManager.GetFunctionSpecifications(this.targetDbType);
        }

        public string GetMappedFunction(string value)
        {
            if (this.sourceDbType == DatabaseType.Postgres)
            {
                value = value.Replace(@"""substring""", "substring", System.StringComparison.OrdinalIgnoreCase);
            }

            List<FunctionFormula> formulas = GetFunctionFormulas(this.sourceDbInterpreter, value);

            foreach (FunctionFormula formula in formulas)
            {
                string name = formula.Name;

                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                var sourceFuncSpec = this.sourceFuncSpecs.FirstOrDefault(item => item.Name == name.ToUpper());

                if (sourceFuncSpec == null)
                {
                    continue;
                }

                if (this.sourceDbType == DatabaseType.SqlServer && this.targetDbType == DatabaseType.Postgres
                    && name.Equals("CONVERT", StringComparison.OrdinalIgnoreCase))
                {
                    var args = formula.GetArgs();
                    if (args.Count == 3 && args[2].Trim() == "102"
                        && Regex.IsMatch(args[0].Trim(), @"^(?:date|datetime|datetime2|smalldatetime)(?:\s*\(\d+\))?$",
                            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    {
                        string mappedType = this.GetNewDataType(this.dataTypeMappings, args[0], true);
                        // Style 102 is yyyy.MM.dd. Normalize only the date prefix, preserving
                        // any time and fractional seconds and avoiding DateStyle-dependent casts.
                        string expression = $"CAST(regexp_replace(CAST({args[1]} AS text), '^([0-9]{{4}})[.]([0-9]{{2}})[.]([0-9]{{2}})', E'\\\\1-\\\\2-\\\\3') AS {mappedType})";
                        value = ReplaceValue(value, formula.Expression, expression);
                        continue;
                    }
                }

                bool useBrackets = false;

                MappingFunctionInfo targetFunctionInfo = this.GetMappingFunctionInfo(name, formula.Body, out useBrackets);

                if (!string.IsNullOrEmpty(targetFunctionInfo.Name))
                {
                    if (targetFunctionInfo.Name.ToUpper().Trim() != name.ToUpper().Trim())
                    {
                        bool noParenthesess = false;
                        bool hasArgs = false;

                        var targetFuncSpec = this.targetFuncSpecs.FirstOrDefault(item => item.Name == targetFunctionInfo.Name);

                        if (targetFuncSpec != null)
                        {
                            #region Handle specials
                            if (!string.IsNullOrEmpty(targetFunctionInfo.Specials))
                            {
                                List<FunctionArgumentItemInfo> sourceArgItems = GetFunctionArgumentTokens(sourceFuncSpec, null);
                                List<FunctionArgumentItemInfo> targetArgItems = GetFunctionArgumentTokens(targetFuncSpec, targetFunctionInfo.Args);

                                var args = formula.GetArgs();

                                Func<string, string> getTrimedContent = (content) =>
                                {
                                    return content.Trim('\'');
                                };

                                foreach (var tai in targetArgItems)
                                {
                                    string upperContent = tai.Content.ToUpper();

                                    if (upperContent == "UNIT" || upperContent == "'UNIT'")
                                    {
                                        var sourceItem = sourceArgItems.FirstOrDefault(item => getTrimedContent(item.Content) == getTrimedContent(tai.Content));

                                        if (sourceItem != null && args.Count > sourceItem.Index)
                                        {
                                            string arg = args[sourceItem.Index];

                                            string[] specials = targetFunctionInfo.Specials.Split(';');

                                            foreach (var special in specials)
                                            {
                                                string[] items = special.Split(':');

                                                string[] subItems = items[0].Split('=');

                                                string k = subItems[0];
                                                string v = subItems[1];

                                                if (k.ToUpper() == upperContent)
                                                {
                                                    string mappedUnit = DatetimeHelper.GetMappedUnit(this.sourceDbType, this.targetDbType, arg);

                                                    if (mappedUnit == v)
                                                    {
                                                        targetFunctionInfo = new MappingFunctionInfo() { Name = items[1] };

                                                        targetFuncSpec = this.targetFuncSpecs.FirstOrDefault(item => item.Name == targetFunctionInfo.Name);
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                            } 
                            #endregion

                            noParenthesess = targetFuncSpec.NoParenthesess;

                            hasArgs = !string.IsNullOrEmpty(targetFuncSpec.Args);
                        }

                        string oldExp = formula.Expression;
                        //string newExp = ReplaceValue(formula.Expression, name, targetFunctionInfo.Name);
                        string newExp = $"{targetFunctionInfo.Name}{(formula.HasParentheses ? "(" : "")}{formula.Body}{(formula.HasParentheses ? ")" : "")}";

                        if (!hasArgs && !string.IsNullOrEmpty(formula.Body))
                        {
                            newExp = $"{targetFunctionInfo.Name}()";
                        }

                        if (noParenthesess)
                        {
                            newExp = newExp.Replace("()", "");
                        }
                        else
                        {
                            if (sourceFuncSpec.NoParenthesess && targetFuncSpec != null && string.IsNullOrEmpty(targetFuncSpec.Args))
                            {
                                newExp += "()";
                            }
                        }

                        newExp = newExp.Replace("()()", "()");

                        formula.Expression = newExp;

                        value = ReplaceValue(value, oldExp, newExp);
                    }
                }

                Dictionary<string, string> dictDataType = null;

                string newExpression = this.ParseFormula(this.sourceFuncSpecs, this.targetFuncSpecs, formula, targetFunctionInfo, out dictDataType, this.RoutineType);

                if (newExpression != formula.Expression)
                {
                    value = ReplaceValue(value, formula.Expression, newExpression);
                }
            }

            // 日期格式改写放在通用函数映射之后，避免生成的目标函数（如 SQL Server FORMAT）
            // 被误当作源函数再走一次映射；此时参数里的源方言函数也已完成翻译。
            // Build dialect-specific CASE predicates only after source function analysis;
            // otherwise the Oracle grammar tries to parse PostgreSQL/MySQL null-safe operators.
            value = this.RewriteOracleCaseFunctions(value);
            value = this.RewriteDateFormats(value);
            value = this.RewriteStringAggregates(value);

            return value;
        }

        /// <summary>
        /// Oracle DECODE(expr, search1, result1, ..., [default]) 展开为 CASE expr WHEN ... THEN ... [ELSE ...] END。
        /// 只展开参数个数合法且括号可配对的调用，其余保持原样交给后续诊断。
        /// </summary>
        private string RewriteOracleCaseFunctions(string value)
        {
            if (this.sourceDbType != DatabaseType.Oracle || this.targetDbType == DatabaseType.Oracle
                || string.IsNullOrEmpty(value))
                return value;

            var builder = new System.Text.StringBuilder(value.Length);
            int index = 0;
            bool changed = false;

            while (index < value.Length)
            {
                char current = value[index];

                if (current == '\'' || current == '"')
                {
                    int end = SkipQuoted(value, index);
                    builder.Append(value, index, end - index);
                    index = end;
                    continue;
                }

                if (current == '-' && index + 1 < value.Length && value[index + 1] == '-')
                {
                    int end = value.IndexOf('\n', index);
                    end = end < 0 ? value.Length : end + 1;
                    builder.Append(value, index, end - index);
                    index = end;
                    continue;
                }

                if (current == '/' && index + 1 < value.Length && value[index + 1] == '*')
                {
                    int end = value.IndexOf("*/", index + 2, StringComparison.Ordinal);
                    end = end < 0 ? value.Length : end + 2;
                    builder.Append(value, index, end - index);
                    index = end;
                    continue;
                }

                string name = null;

                if (string.Compare(value, index, "DECODE", 0, "DECODE".Length, StringComparison.OrdinalIgnoreCase) == 0)
                    name = "DECODE";
                else if (string.Compare(value, index, "NVL2", 0, "NVL2".Length, StringComparison.OrdinalIgnoreCase) == 0)
                    name = "NVL2";

                if (name != null
                    && (index == 0 || !char.IsLetterOrDigit(value[index - 1]) && value[index - 1] != '_'))
                {
                    int cursor = index + name.Length;
                    while (cursor < value.Length && char.IsWhiteSpace(value[cursor])) cursor++;

                    if (cursor < value.Length && value[cursor] == '(')
                    {
                        int close = FindMatchingParen(value, cursor);

                        if (close > cursor)
                        {
                            string arguments = value.Substring(cursor + 1, close - cursor - 1);
                            string caseExpression = name == "DECODE"
                                ? this.BuildDecodeCase(arguments)
                                : this.BuildNvl2Case(arguments);

                            if (caseExpression != null)
                            {
                                builder.Append(caseExpression);
                                index = close + 1;
                                changed = true;
                                continue;
                            }
                        }
                    }
                }

                builder.Append(current);
                index++;
            }

            return changed ? builder.ToString() : value;
        }

        private string BuildDecodeCase(string arguments)
        {
            List<string> items = SplitTopLevelCommas(arguments);

            // expr 之后必须是成对的 search/result，末尾可再多一个 default。
            if (items.Count < 3)
                return null;

            // DECODE treats two NULLs as equal. Keep a simple CASE when every search
            // is a non-null literal (evaluates the selector once); otherwise emit
            // null-safe tests, never duplicate a possibly volatile selector.
            string expr = OracleCaseArg(items[0]);
            int last = items.Count % 2 == 0 ? items.Count - 1 : items.Count;
            var searches = new List<string>();
            for (int i = 1; i + 1 < last; i += 2) searches.Add(OracleCaseArg(items[i]));
            bool simple = searches.All(NonNullLiteral);
            if (!simple && searches.Count > 1 && !RepeatableOperand(expr))
                throw new NotSupportedException("Oracle DECODE with nullable searches cannot safely repeat this selector; evaluate it once in a derived table.");

            var builder = new System.Text.StringBuilder(simple ? "CASE " + expr : "CASE");
            for (int i = 0; i < searches.Count; i++)
            {
                string search = searches[i];
                string condition;
                if (simple) condition = search;
                else if (search.Equals("NULL", StringComparison.OrdinalIgnoreCase)) condition = $"({expr}) IS NULL";
                else if (NonNullLiteral(search)) condition = $"({expr}) = ({search})";
                else condition = this.targetDbType switch
                {
                    DatabaseType.Postgres => $"({expr}) IS NOT DISTINCT FROM ({search})",
                    DatabaseType.MySql => $"({expr}) <=> ({search})",
                    DatabaseType.Sqlite => $"({expr}) IS ({search})",
                    DatabaseType.SqlServer when RepeatableOperand(expr) && RepeatableOperand(search)
                        => $"(({expr}) = ({search}) OR (({expr}) IS NULL AND ({search}) IS NULL))",
                    _ => throw new NotSupportedException("Oracle DECODE nullable operands need a verified single-evaluation null-safe comparison."),
                };
                builder.Append(" WHEN ").Append(condition).Append(" THEN ").Append(OracleCaseArg(items[2 + 2 * i]));
            }
            if (items.Count % 2 == 0) builder.Append(" ELSE ").Append(OracleCaseArg(items[^1]));

            return builder.Append(" END").ToString();
        }

        private string OracleCaseArg(string arg)
            => arg.Trim() == "''" ? "NULL" : this.RewriteOracleCaseFunctions(arg.Trim());

        private static bool NonNullLiteral(string arg)
            => (IsSingleQuoted(arg) && arg != "''") || Regex.IsMatch(arg, @"^[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?$");

        private static bool RepeatableOperand(string arg)
        {
            const string id = @"(?:[a-zA-Z_][a-zA-Z0-9_$#]*|""(?:[^""]|"""")+""|\[(?:[^\]]|\]\])+\]|\x60(?:[^\x60]|\x60\x60)+\x60)";
            // Oracle sequence pseudocolumns look like qualified identifiers but are not stable.
            return NonNullLiteral(arg) || (Regex.IsMatch(arg, "^" + id + @"(?:\s*\.\s*" + id + ")*$")
                && !Regex.IsMatch(arg, @"(?:^|\.)\s*(?:NEXTVAL|CURRVAL)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
        }

        private string BuildNvl2Case(string arguments)
        {
            List<string> items = SplitTopLevelCommas(arguments);

            if (items.Count != 3)
                return null;

            return "(CASE WHEN " + OracleCaseArg(items[0]) + " IS NOT NULL THEN "
                + OracleCaseArg(items[1]) + " ELSE "
                + OracleCaseArg(items[2]) + " END)";
        }

        /// <summary>
        /// Oracle TO_CHAR(日期, 格式) 与 MySQL DATE_FORMAT(日期, 格式) 的格式串方言不同，
        /// 原样输出在 SQL Server / MySQL / Oracle / SQLite 目标库会直接报错或格式化出错。
        /// 这里只转换有明确一一对应关系的日期格式符；不认识的格式符保留原文，交给守卫拒绝。
        /// </summary>
        private string RewriteDateFormats(string value)
        {
            if (string.IsNullOrEmpty(value))
                return value;

            // PostgreSQL 的 TO_CHAR 与 Oracle 日期格式基本兼容，不需要改写；
            // SQL Server / MySQL / SQLite 没有 TO_CHAR，必须换成目标写法或显式拒绝。
            bool fromOracle = this.sourceDbType == DatabaseType.Oracle
                && this.targetDbType != DatabaseType.Oracle
                && this.targetDbType != DatabaseType.Postgres;
            bool fromMySql = this.sourceDbType == DatabaseType.MySql && this.targetDbType != DatabaseType.MySql;

            if (!fromOracle && !fromMySql)
                return value;

            string name = fromOracle ? "TO_CHAR" : "DATE_FORMAT";
            var builder = new System.Text.StringBuilder(value.Length);
            int index = 0;
            bool changed = false;

            while (index < value.Length)
            {
                char current = value[index];

                if (current == '\'' || current == '"')
                {
                    int end = SkipQuoted(value, index);
                    builder.Append(value, index, end - index);
                    index = end;
                    continue;
                }

                if (current == '-' && index + 1 < value.Length && value[index + 1] == '-')
                {
                    int end = value.IndexOf('\n', index);
                    end = end < 0 ? value.Length : end + 1;
                    builder.Append(value, index, end - index);
                    index = end;
                    continue;
                }

                if (current == '/' && index + 1 < value.Length && value[index + 1] == '*')
                {
                    int end = value.IndexOf("*/", index + 2, StringComparison.Ordinal);
                    end = end < 0 ? value.Length : end + 2;
                    builder.Append(value, index, end - index);
                    index = end;
                    continue;
                }

                if (string.Compare(value, index, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) == 0
                    && (index == 0 || !char.IsLetterOrDigit(value[index - 1]) && value[index - 1] != '_'))
                {
                    int cursor = index + name.Length;
                    while (cursor < value.Length && char.IsWhiteSpace(value[cursor])) cursor++;

                    if (cursor < value.Length && value[cursor] == '(')
                    {
                        int close = FindMatchingParen(value, cursor);

                        if (close > cursor)
                        {
                            List<string> args = SplitTopLevelCommas(value.Substring(cursor + 1, close - cursor - 1));

                            // TO_CHAR 带第三个 NLS 参数时语义另议；DATE_FORMAT 固定两个参数。
                            if (args.Count == 2 && IsSingleQuoted(args[1]))
                            {
                                string format = UnquoteSingleSqlString(args[1]);
                                List<DateFormatPart> parts = fromOracle
                                    ? ParseOracleDateFormat(format)
                                    : ParseMySqlDateFormat(format);
                                string rendered = parts == null ? null : this.RenderDateFormat(parts, args[0].Trim());

                                // 解析或渲染失败时不能保留源方言函数名：目标库没有 Oracle TO_CHAR
                                // 或 MySQL DATE_FORMAT，原样输出就是非法 SQL。
                                if (rendered == null)
                                    throw new NotSupportedException(
                                        $"{name}(..., '{format}') has no verified {this.targetDbType} equivalent; rewrite the date format string explicitly.");

                                builder.Append(rendered);
                                index = close + 1;
                                changed = true;
                                continue;
                            }
                            throw new NotSupportedException($"{name} requires a single literal format and no locale override for {this.targetDbType}; rewrite explicitly.");
                        }
                    }
                }

                builder.Append(current);
                index++;
            }

            return changed ? builder.ToString() : value;
        }

        private static bool IsSingleQuoted(string text)
        {
            string value = text?.Trim();
            return value != null && value.Length >= 2 && value[0] == '\'' && value[^1] == '\''
                && SkipQuoted(value, 0) == value.Length;
        }

        private static string UnquoteSingleSqlString(string text)
            => text.Trim().Substring(1, text.Trim().Length - 2).Replace("''", "'");

        private static List<DateFormatPart> ParseMySqlDateFormat(string format)
        {
            var parts = new List<DateFormatPart>();
            var literal = new System.Text.StringBuilder();

            for (int i = 0; i < format.Length; i++)
            {
                if (format[i] != '%')
                {
                    literal.Append(format[i]);
                    continue;
                }

                if (i + 1 >= format.Length)
                    return null;

                DateFormatPartKind kind;
                bool noLeadingZero = false;

                switch (format[++i])
                {
                    case 'Y': kind = DateFormatPartKind.Year4; break;
                    case 'y': kind = DateFormatPartKind.Year2; break;
                    case 'm': kind = DateFormatPartKind.Month; break;
                    case 'c': kind = DateFormatPartKind.Month; noLeadingZero = true; break;
                    case 'd': kind = DateFormatPartKind.Day; break;
                    case 'e': kind = DateFormatPartKind.Day; noLeadingZero = true; break;
                    case 'H': kind = DateFormatPartKind.Hour24; break;
                    case 'h':
                    case 'I': kind = DateFormatPartKind.Hour12; break;
                    case 'i': kind = DateFormatPartKind.Minute; break;
                    case 's':
                    case 'S': kind = DateFormatPartKind.Second; break;
                    case 'p': kind = DateFormatPartKind.AmPm; break;
                    case 'f': kind = DateFormatPartKind.MicroSecond; break;
                    case '%': literal.Append('%'); continue;
                    default: return null;
                }

                if (literal.Length > 0)
                {
                    parts.Add(new DateFormatPart { Kind = DateFormatPartKind.Literal, Text = literal.ToString() });
                    literal.Clear();
                }

                parts.Add(new DateFormatPart { Kind = kind, NoLeadingZero = noLeadingZero });
            }

            if (literal.Length > 0)
                parts.Add(new DateFormatPart { Kind = DateFormatPartKind.Literal, Text = literal.ToString() });

            return parts.Count > 0 ? parts : null;
        }

        private static List<DateFormatPart> ParseOracleDateFormat(string format)
        {
            var parts = new List<DateFormatPart>();
            var literal = new System.Text.StringBuilder();

            int i = 0;

            while (i < format.Length)
            {
                char current = format[i];

                if (current == '"')
                {
                    int end = format.IndexOf('"', i + 1);
                    if (end < 0) return null;
                    literal.Append(format, i + 1, end - i - 1);
                    i = end + 1;
                    continue;
                }

                string four = i + 4 <= format.Length ? format.Substring(i, 4).ToUpperInvariant() : null;
                int length = 0;
                DateFormatPartKind kind = DateFormatPartKind.Literal;

                if (four == "YYYY")
                {
                    kind = DateFormatPartKind.Year4; length = 4;
                }
                else if (four == "HH24")
                {
                    kind = DateFormatPartKind.Hour24; length = 4;
                }
                else if (four == "HH12")
                {
                    kind = DateFormatPartKind.Hour12; length = 4;
                }
                else if (i + 2 <= format.Length)
                {
                    string two = format.Substring(i, 2).ToUpperInvariant();

                    switch (two)
                    {
                        case "YY": kind = DateFormatPartKind.Year2; length = 2; break;
                        case "MM": kind = DateFormatPartKind.Month; length = 2; break;
                        case "DD": kind = DateFormatPartKind.Day; length = 2; break;
                        case "HH": kind = DateFormatPartKind.Hour12; length = 2; break;
                        case "MI": kind = DateFormatPartKind.Minute; length = 2; break;
                        case "SS": kind = DateFormatPartKind.Second; length = 2; break;
                        case "AM":
                        case "PM": kind = DateFormatPartKind.AmPm; length = 2; break;
                        case "FM": return null; // Oracle FM toggles fill mode for all subsequent elements.
                    }
                }

                if (length == 0)
                {
                    // 数字在 Oracle 日期格式串里是普通文本（如 HH24 余下的部分或固定年份），
                    // 只有无法识别的字母才是未知格式符。
                    if (char.IsLetter(current))
                        return null;

                    literal.Append(current);
                    i++;
                    continue;
                }

                if (kind == DateFormatPartKind.Literal)
                {
                    i += length;
                    continue;
                }

                if (literal.Length > 0)
                {
                    parts.Add(new DateFormatPart { Kind = DateFormatPartKind.Literal, Text = literal.ToString() });
                    literal.Clear();
                }

                parts.Add(new DateFormatPart { Kind = kind });
                i += length;
            }

            if (literal.Length > 0)
                parts.Add(new DateFormatPart { Kind = DateFormatPartKind.Literal, Text = literal.ToString() });

            return parts.Count > 0 ? parts : null;
        }

        private string RenderDateFormat(List<DateFormatPart> parts, string expression)
        {
            var builder = new System.Text.StringBuilder();

            switch (this.targetDbType)
            {
                case DatabaseType.Postgres:
                case DatabaseType.Oracle:
                    bool isOracle = this.targetDbType == DatabaseType.Oracle;
                    builder.Append("TO_CHAR(").Append(expression).Append(", '");
                    foreach (var part in parts)
                    {
                        if (isOracle && part.NoLeadingZero) return null; // Oracle FM is stateful, unlike PostgreSQL FM.
                        switch (part.Kind)
                        {
                            case DateFormatPartKind.Literal:
                                // In TO_CHAR a source literal such as YYYY is itself a
                                // formatting instruction unless enclosed in template quotes.
                                if (part.Text.IndexOfAny(new[] { '"', '\\' }) >= 0) return null;
                                string literal = part.Text.Replace("'", "''");
                                if (literal.Any(char.IsLetterOrDigit)) builder.Append('"').Append(literal).Append('"');
                                else builder.Append(literal);
                                break;
                            case DateFormatPartKind.Year4: builder.Append("YYYY"); break;
                            case DateFormatPartKind.Year2: builder.Append("YY"); break;
                            case DateFormatPartKind.Month: builder.Append(part.NoLeadingZero ? "FMMM" : "MM"); break;
                            case DateFormatPartKind.Day: builder.Append(part.NoLeadingZero ? "FMDD" : "DD"); break;
                            case DateFormatPartKind.Hour24: builder.Append("HH24"); break;
                            case DateFormatPartKind.Hour12: builder.Append("HH12"); break;
                            case DateFormatPartKind.Minute: builder.Append("MI"); break;
                            case DateFormatPartKind.Second: builder.Append("SS"); break;
                            case DateFormatPartKind.AmPm: builder.Append("AM"); break;
                            case DateFormatPartKind.MicroSecond:
                                if (isOracle) return null;
                                builder.Append("US");
                                break;
                        }
                    }
                    return builder.Append("')").ToString();

                case DatabaseType.MySql:
                    builder.Append("DATE_FORMAT(").Append(expression).Append(", '");
                    foreach (var part in parts)
                    {
                        switch (part.Kind)
                        {
                            case DateFormatPartKind.Literal:
                                builder.Append(part.Text.Replace("%", "%%").Replace("'", "''"));
                                break;
                            case DateFormatPartKind.Year4: builder.Append("%Y"); break;
                            case DateFormatPartKind.Year2: builder.Append("%y"); break;
                            case DateFormatPartKind.Month:
                                if (part.NoLeadingZero) return null;
                                builder.Append("%m");
                                break;
                            case DateFormatPartKind.Day:
                                if (part.NoLeadingZero) return null;
                                builder.Append("%d");
                                break;
                            case DateFormatPartKind.Hour24: builder.Append("%H"); break;
                            case DateFormatPartKind.Hour12: builder.Append("%h"); break;
                            case DateFormatPartKind.Minute: builder.Append("%i"); break;
                            case DateFormatPartKind.Second: builder.Append("%s"); break;
                            case DateFormatPartKind.AmPm: builder.Append("%p"); break;
                            case DateFormatPartKind.MicroSecond: builder.Append("%f"); break;
                        }
                    }
                    return builder.Append("')").ToString();

                case DatabaseType.Sqlite:
                    builder.Append("STRFTIME('");
                    foreach (var part in parts)
                    {
                        switch (part.Kind)
                        {
                            case DateFormatPartKind.Literal:
                                builder.Append(part.Text.Replace("%", "%%").Replace("'", "''"));
                                break;
                            case DateFormatPartKind.Year4: builder.Append("%Y"); break;
                            case DateFormatPartKind.Year2: return null; // SQLite has no %y; unsupported specifiers yield NULL.
                            case DateFormatPartKind.Month:
                                if (part.NoLeadingZero) return null;
                                builder.Append("%m");
                                break;
                            case DateFormatPartKind.Day:
                                if (part.NoLeadingZero) return null;
                                builder.Append("%d");
                                break;
                            case DateFormatPartKind.Hour24: builder.Append("%H"); break;
                            case DateFormatPartKind.Hour12: builder.Append("%I"); break;
                            case DateFormatPartKind.Minute: builder.Append("%M"); break;
                            case DateFormatPartKind.Second: builder.Append("%S"); break;
                            case DateFormatPartKind.AmPm: builder.Append("%p"); break;
                            case DateFormatPartKind.MicroSecond: return null; // SQLite %f means SS.SSS, not six microsecond digits.
                        }
                    }
                    return builder.Append("', ").Append(expression).Append(")").ToString();

                case DatabaseType.SqlServer:
                    // SQL Server FORMAT uses .NET datetime format syntax. Escape all
                    // literal metacharacters, retain Unicode, and fix culture (calendar
                    // and date/time separators must not vary with the target session).
                    builder.Append("FORMAT(").Append(expression).Append(", N'");
                    int patternStart = builder.Length;
                    foreach (var part in parts)
                    {
                        switch (part.Kind)
                        {
                            case DateFormatPartKind.Literal:
                                foreach (char ch in part.Text)
                                {
                                    if (char.IsLetter(ch) || ch is '\'' or '"' or '\\' or '%' or ':' or '/')
                                        builder.Append('\\');
                                    builder.Append(ch == '\'' ? "''" : ch.ToString());
                                }
                                break;
                            case DateFormatPartKind.Year4: builder.Append("yyyy"); break;
                            case DateFormatPartKind.Year2: builder.Append("yy"); break;
                            case DateFormatPartKind.Month: builder.Append(part.NoLeadingZero ? "M" : "MM"); break;
                            case DateFormatPartKind.Day: builder.Append(part.NoLeadingZero ? "d" : "dd"); break;
                            case DateFormatPartKind.Hour24: builder.Append(part.NoLeadingZero ? "H" : "HH"); break;
                            case DateFormatPartKind.Hour12: builder.Append(part.NoLeadingZero ? "h" : "hh"); break;
                            case DateFormatPartKind.Minute: builder.Append(part.NoLeadingZero ? "m" : "mm"); break;
                            case DateFormatPartKind.Second: builder.Append(part.NoLeadingZero ? "s" : "ss"); break;
                            case DateFormatPartKind.AmPm: builder.Append("tt"); break;
                            case DateFormatPartKind.MicroSecond: builder.Append("ffffff"); break;
                        }
                    }
                    // A one-letter .NET pattern such as M or d would otherwise be
                    // interpreted as a standard month/day or short-date format.
                    if (builder.Length == patternStart + 1 && char.IsLetter(builder[patternStart])) builder.Insert(patternStart, '%');
                    return builder.Append("', 'en-US')").ToString();

                default:
                    return null;
            }
        }

        /// <summary>
        /// 字符串聚合函数的名称与参数顺序在各方言不同，原样输出会在目标库直接报语法错误：
        /// PostgreSQL STRING_AGG(expr, delim [ORDER BY ...])、
        /// MySQL GROUP_CONCAT([DISTINCT] expr [ORDER BY ...] [SEPARATOR delim])、
        /// Oracle LISTAGG(expr, delim) [WITHIN GROUP (ORDER BY ...)]。
        /// 只转换结构明确的形式，无法保真（如 SQLite 的 ORDER BY/DISTINCT、SQL Server 的 DISTINCT）显式拒绝。
        /// </summary>
        private string RewriteStringAggregates(string value)
        {
            if (string.IsNullOrEmpty(value) || this.sourceDbType == this.targetDbType)
                return value;

            string name = this.sourceDbType switch
            {
                DatabaseType.Postgres => "STRING_AGG",
                DatabaseType.MySql => "GROUP_CONCAT",
                DatabaseType.Oracle => "LISTAGG",
                _ => null,
            };

            if (name == null)
                return value;

            var builder = new System.Text.StringBuilder(value.Length);
            int index = 0;
            bool changed = false;

            while (index < value.Length)
            {
                char current = value[index];

                if (current == '\'' || current == '"')
                {
                    int end = SkipQuoted(value, index);
                    builder.Append(value, index, end - index);
                    index = end;
                    continue;
                }

                if (current == '-' && index + 1 < value.Length && value[index + 1] == '-')
                {
                    int end = value.IndexOf('\n', index);
                    end = end < 0 ? value.Length : end + 1;
                    builder.Append(value, index, end - index);
                    index = end;
                    continue;
                }

                if (current == '/' && index + 1 < value.Length && value[index + 1] == '*')
                {
                    int end = value.IndexOf("*/", index + 2, StringComparison.Ordinal);
                    end = end < 0 ? value.Length : end + 2;
                    builder.Append(value, index, end - index);
                    index = end;
                    continue;
                }

                if (string.Compare(value, index, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) == 0
                    && (index == 0 || !IsWordChar(value[index - 1]))
                    && (index + name.Length == value.Length || !IsWordChar(value[index + name.Length])))
                {
                    int cursor = index + name.Length;
                    while (cursor < value.Length && char.IsWhiteSpace(value[cursor])) cursor++;

                    if (cursor < value.Length && value[cursor] == '(')
                    {
                        int close = FindMatchingParen(value, cursor);

                        if (close > cursor)
                        {
                            int end = close + 1;
                            string withinOrder = null;

                            // Oracle LISTAGG 的 WITHIN GROUP (ORDER BY ...) 写在函数括号外。
                            if (this.sourceDbType == DatabaseType.Oracle)
                            {
                                int p = end;
                                while (p < value.Length && char.IsWhiteSpace(value[p])) p++;

                                const string within = "WITHIN GROUP";

                                if (string.Compare(value, p, within, 0, within.Length, StringComparison.OrdinalIgnoreCase) == 0
                                    && (p == 0 || !IsWordChar(value[p - 1])))
                                {
                                    int groupOpen = value.IndexOf('(', p + within.Length);
                                    int groupClose = groupOpen < 0 ? -1 : FindMatchingParen(value, groupOpen);

                                    if (groupClose < 0)
                                        throw new NotSupportedException("Oracle LISTAGG WITHIN GROUP clause is incomplete and cannot be converted.");

                                    string groupBody = value.Substring(groupOpen + 1, groupClose - groupOpen - 1).Trim();
                                    const string order = "ORDER BY";

                                    if (!groupBody.StartsWith(order, StringComparison.OrdinalIgnoreCase)
                                        || (groupBody.Length > order.Length && IsWordChar(groupBody[order.Length])))
                                        throw new NotSupportedException("Oracle LISTAGG WITHIN GROUP requires an ORDER BY clause to be converted.");

                                    withinOrder = groupBody.Substring(order.Length).Trim();
                                    end = groupClose + 1;
                                }
                            }

                            string rendered = this.RenderStringAggregate(
                                name, value.Substring(cursor + 1, close - cursor - 1), withinOrder);

                            if (rendered == null)
                                throw new NotSupportedException(
                                    $"{name} expression has no verified {this.targetDbType} equivalent; rewrite the string aggregation explicitly.");

                            builder.Append(rendered);
                            index = end;
                            changed = true;
                            continue;
                        }
                    }
                }

                builder.Append(current);
                index++;
            }

            return changed ? builder.ToString() : value;
        }

        private string RenderStringAggregate(string sourceName, string inner, string withinOrder)
        {
            string expression;
            string delimiter;
            string orderBy;
            bool distinct = false;

            if (sourceName == "STRING_AGG")
            {
                // ORDER BY belongs to the aggregate, not to its argument list: it
                // can contain commas of its own. Extract it before splitting args.
                SplitTopLevelKeyword(inner, "ORDER BY", out string arguments, out orderBy);
                List<string> args = SplitTopLevelCommas(arguments);
                if (args.Count != 2) return null;
                expression = args[0].Trim();
                delimiter = args[1].Trim();
            }
            else if (sourceName == "GROUP_CONCAT")
            {
                string body = inner.Trim();
                const string distinctKeyword = "DISTINCT";

                if (body.StartsWith(distinctKeyword, StringComparison.OrdinalIgnoreCase)
                    && (body.Length == distinctKeyword.Length || !IsWordChar(body[distinctKeyword.Length])))
                {
                    distinct = true;
                    body = body.Substring(distinctKeyword.Length).Trim();
                }

                delimiter = "','";
                orderBy = null;

                if (SplitTopLevelKeyword(body, "SEPARATOR", out string beforeSep, out string afterSep))
                {
                    delimiter = afterSep.Trim();
                    body = beforeSep.Trim();
                }

                if (SplitTopLevelKeyword(body, "ORDER BY", out string beforeOrder, out string afterOrder))
                {
                    orderBy = afterOrder.Trim();
                    body = beforeOrder.Trim();
                }

                expression = body.Trim();
                if (string.IsNullOrEmpty(expression) || string.IsNullOrEmpty(delimiter)) return null;
            }
            else
            {
                List<string> args = SplitTopLevelCommas(inner);
                if (args.Count < 1 || args.Count > 2) return null;
                expression = args[0].Trim();
                // Oracle LISTAGG's omitted delimiter is NULL (no separator).
                delimiter = args.Count == 1 ? "''" : args[1].Trim();
                orderBy = withinOrder;
            }

            if (expression.StartsWith("DISTINCT", StringComparison.OrdinalIgnoreCase)
                && (expression.Length == 8 || !IsWordChar(expression[8])))
            {
                distinct = true;
                expression = expression.Substring(8).Trim();
            }
            if (expression.Length == 0 || SplitTopLevelCommas(expression).Count != 1) return null;
            if (this.targetDbType == DatabaseType.MySql && !IsSingleQuoted(delimiter)) return null;
            if (this.targetDbType == DatabaseType.Postgres && distinct && orderBy != null &&
                SplitTopLevelCommas(orderBy).Any(o => !Regex.Replace(o.Trim(), @"\s+(ASC|DESC)$", "",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Equals(expression, StringComparison.Ordinal)))
                return null; // PostgreSQL requires DISTINCT ordering keys among the aggregate arguments.

            if (orderBy != null)
            {
                orderBy = RewriteAggregateOrder(orderBy, distinct);
                if (orderBy == null) return null;
            }
            string orderSuffix = orderBy == null ? "" : " ORDER BY " + orderBy;
            string withinSuffix = orderBy == null ? "" : " WITHIN GROUP (ORDER BY " + orderBy + ")";

            return this.targetDbType switch
            {
                DatabaseType.SqlServer => distinct ? null : $"STRING_AGG({expression}, {delimiter}){withinSuffix}",
                DatabaseType.Postgres => $"STRING_AGG({(distinct ? "DISTINCT " : "")}{expression}, {delimiter}{orderSuffix})",
                DatabaseType.MySql => $"GROUP_CONCAT({(distinct ? "DISTINCT " : "")}{expression}{orderSuffix} SEPARATOR {delimiter})",
                DatabaseType.Oracle => $"LISTAGG({(distinct ? "DISTINCT " : "")}{expression}, {delimiter}){withinSuffix}",
                DatabaseType.Sqlite => distinct || orderBy != null ? null : $"GROUP_CONCAT({expression}, {delimiter})",
                _ => null,
            };
        }

        private string RewriteAggregateOrder(string order, bool distinct)
        {
            var rendered = new List<string>();
            bool sourceNullLow = this.sourceDbType == DatabaseType.MySql;
            bool targetNullLow = this.targetDbType is DatabaseType.SqlServer or DatabaseType.MySql or DatabaseType.Sqlite;
            foreach (string raw in SplitTopLevelCommas(order))
            {
                string key = raw.Trim();
                var nulls = Regex.Match(key, @"\s+NULLS\s+(FIRST|LAST)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (nulls.Success) key = key.Substring(0, nulls.Index).TrimEnd();
                var direction = Regex.Match(key, @"\s+(ASC|DESC)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                bool desc = direction.Success && direction.Groups[1].Value.Equals("DESC", StringComparison.OrdinalIgnoreCase);
                string operand = direction.Success ? key.Substring(0, direction.Index).TrimEnd() : key;
                if (operand.Length == 0 || Regex.IsMatch(operand, @"^[0-9]+$")) return null;
                bool first = nulls.Success ? nulls.Groups[1].Value.Equals("FIRST", StringComparison.OrdinalIgnoreCase) : sourceNullLow != desc;
                bool targetFirst = targetNullLow != desc;
                if (first != targetFirst && targetNullLow)
                {
                    // MySQL and SQL Server don't implement NULLS FIRST/LAST. A stable
                    // sort key may be used twice; don't duplicate a user's function call.
                    if (!RepeatableOperand(operand) || distinct) return null;
                    rendered.Add($"CASE WHEN {operand} IS NULL THEN {(first ? 0 : 1)} ELSE {(first ? 1 : 0)} END");
                }
                if (first != targetFirst && !targetNullLow) key += first ? " NULLS FIRST" : " NULLS LAST";
                rendered.Add(key);
            }
            return string.Join(", ", rendered);
        }

        private static bool SplitTopLevelKeyword(string text, string keyword, out string before, out string after)
        {
            before = text;
            after = null;
            int depth = 0;

            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];

                if (ch == '\'' || ch == '"' || ch == '`')
                {
                    i = SkipQuoted(text, i) - 1;
                    continue;
                }

                if (ch == '-' && i + 1 < text.Length && text[i + 1] == '-')
                {
                    int end = text.IndexOf('\n', i);
                    i = end < 0 ? text.Length : end;
                    continue;
                }

                if (ch == '/' && i + 1 < text.Length && text[i + 1] == '*')
                {
                    int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    i = end < 0 ? text.Length : end + 1;
                    continue;
                }

                if (ch == '(') { depth++; continue; }
                if (ch == ')') { depth--; continue; }
                if (depth != 0) continue;

                if (string.Compare(text, i, keyword, 0, keyword.Length, StringComparison.OrdinalIgnoreCase) == 0
                    && (i == 0 || !IsWordChar(text[i - 1]))
                    && (i + keyword.Length == text.Length || !IsWordChar(text[i + keyword.Length])))
                {
                    before = text.Substring(0, i).Trim();
                    after = text.Substring(i + keyword.Length).Trim();
                    return true;
                }
            }

            return false;
        }

        private static bool IsWordChar(char ch)
            => char.IsLetterOrDigit(ch) || ch == '_';

        private enum DateFormatPartKind
        {
            Literal,
            Year4,
            Year2,
            Month,
            Day,
            Hour24,
            Hour12,
            Minute,
            Second,
            AmPm,
            MicroSecond,
        }

        private sealed class DateFormatPart
        {
            public DateFormatPartKind Kind { get; set; }
            public bool NoLeadingZero { get; set; }
            public string Text { get; set; }
        }

        private static int SkipQuoted(string text, int index)
        {
            char quote = text[index];

            for (int i = index + 1; i < text.Length; i++)
            {
                if (text[i] != quote) continue;
                if (i + 1 < text.Length && text[i + 1] == quote)
                {
                    i++;
                    continue;
                }
                return i + 1;
            }

            return text.Length;
        }

        private static int FindMatchingParen(string text, int openIndex)
        {
            int depth = 0;

            for (int i = openIndex; i < text.Length; i++)
            {
                char current = text[i];

                if (current == '\'' || current == '"')
                {
                    i = SkipQuoted(text, i) - 1;
                    continue;
                }

                if (current == '-' && i + 1 < text.Length && text[i + 1] == '-')
                {
                    int end = text.IndexOf('\n', i);
                    i = end < 0 ? text.Length : end;
                    continue;
                }

                if (current == '/' && i + 1 < text.Length && text[i + 1] == '*')
                {
                    int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    i = end < 0 ? text.Length : end + 1;
                    continue;
                }

                if (current == '(') depth++;
                else if (current == ')' && --depth == 0) return i;
            }

            return -1;
        }

        private static List<string> SplitTopLevelCommas(string text)
        {
            var items = new List<string>();
            int start = 0;
            int depth = 0;

            for (int i = 0; i < text.Length; i++)
            {
                char current = text[i];

                if (current == '\'' || current == '"')
                {
                    i = SkipQuoted(text, i) - 1;
                    continue;
                }

                if (current == '-' && i + 1 < text.Length && text[i + 1] == '-')
                {
                    int end = text.IndexOf('\n', i);
                    i = end < 0 ? text.Length : end;
                    continue;
                }

                if (current == '/' && i + 1 < text.Length && text[i + 1] == '*')
                {
                    int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    i = end < 0 ? text.Length : end + 1;
                    continue;
                }

                if (current == '(') depth++;
                else if (current == ')') depth--;
                else if (current == ',' && depth == 0)
                {
                    items.Add(text.Substring(start, i - start));
                    start = i + 1;
                }
            }

            items.Add(text.Substring(start));
            return items;
        }

        public static List<FunctionFormula> GetFunctionFormulas(DbInterpreter dbInterpreter, string value, bool extractChildren = true)
        {
            value = StringHelper.GetBalanceParenthesisTrimedValue(value);

            var functionSpecifications = FunctionManager.GetFunctionSpecifications(dbInterpreter.DatabaseType);

            List<FunctionFormula> functions = new List<FunctionFormula>();

            var trimChars = TranslateHelper.GetTrimChars(dbInterpreter).ToArray();

            Func<string, bool> isValidFunction = (name) =>
            {
                return functionSpecifications.Any(item => item.Name.ToUpper() == name.Trim().Trim(trimChars).ToUpper());
            };

            if (value.IndexOf("(") < 0)
            {
                if (isValidFunction(value))
                {
                    functions.Add(new FunctionFormula(value, value));
                }
            }
            else
            {
                string select = "SELECT ";

                string sql = $"{select}{value}";

                if (dbInterpreter.DatabaseType == DatabaseType.Oracle)
                {
                    sql += " FROM DUAL";
                }

                SqlAnalyserBase sqlAnalyser = TranslateHelper.GetSqlAnalyser(dbInterpreter.DatabaseType, sql);

                sqlAnalyser.RuleAnalyser.Option.ParseTokenChildren = false;
                sqlAnalyser.RuleAnalyser.Option.ExtractFunctions = true;
                sqlAnalyser.RuleAnalyser.Option.ExtractFunctionChildren = extractChildren;
                sqlAnalyser.RuleAnalyser.Option.IsCommonScript = true;

                var result = sqlAnalyser.AnalyseCommon();

                if (!result.HasError)
                {
                    List<TokenInfo> tokens = result.Script.Functions;

                    foreach (TokenInfo token in tokens)
                    {
                        string symbol = token.Symbol;

                        string name = TranslateHelper.ExtractNameFromParenthesis(symbol);

                        if (isValidFunction(name))
                        {
                            TranslateHelper.RestoreTokenValue(sql, token);

                            FunctionFormula formula = new FunctionFormula(name, token.Symbol);

                            functions.Add(formula);
                        }
                    }
                }
            }

            return functions;
        }
    }
}
