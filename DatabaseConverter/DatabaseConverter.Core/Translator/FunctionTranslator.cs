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
            // Oracle DECODE 是变参结构（expr, search, result, ..., default），
            // 无法用 FunctionMapping.xml 的固定函数名映射表达；先展开成 CASE 表达式，
            // 再由下方的通用流程翻译 CASE 内部嵌套的函数。
            value = this.RewriteOracleDecode(value);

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

            return value;
        }   
        
        /// <summary>
        /// Oracle DECODE(expr, search1, result1, ..., [default]) 展开为 CASE expr WHEN ... THEN ... [ELSE ...] END。
        /// 只展开参数个数合法且括号可配对的调用，其余保持原样交给后续诊断。
        /// </summary>
        private string RewriteOracleDecode(string value)
        {
            if (this.sourceDbType != DatabaseType.Oracle || this.targetDbType == DatabaseType.Oracle
                || string.IsNullOrEmpty(value))
                return value;

            const string name = "DECODE";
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
                            string caseExpression = this.BuildDecodeCase(value.Substring(cursor + 1, close - cursor - 1));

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

            // 递归展开参数里嵌套的 DECODE（从内到外也会在外层扫描时再次触发，二者幂等）。
            string expr = this.RewriteOracleDecode(items[0].Trim());
            var builder = new System.Text.StringBuilder("CASE ").Append(expr);

            int last = items.Count % 2 == 0 ? items.Count - 1 : items.Count;

            for (int i = 1; i + 1 < last; i += 2)
            {
                builder.Append(" WHEN ").Append(this.RewriteOracleDecode(items[i].Trim()))
                       .Append(" THEN ").Append(this.RewriteOracleDecode(items[i + 1].Trim()));
            }

            if (items.Count % 2 == 0)
                builder.Append(" ELSE ").Append(this.RewriteOracleDecode(items[^1].Trim()));

            return builder.Append(" END").ToString();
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
