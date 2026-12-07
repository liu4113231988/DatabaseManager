using DatabaseConverter.Core.Model;
using DatabaseConverter.Model;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseInterpreter.Utility;
using Newtonsoft.Json.Linq;
using SqlAnalyser.Core;
using SqlAnalyser.Model;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using TSQL.Tokens;

namespace DatabaseConverter.Core
{
    public class TranslateHelper
    {
        public static string ConvertNumberToPostgresMoney(string str)
        {
            var matches = Regex.Matches(str, RegexHelper.NumberRegexPattern);

            if (matches != null)
            {
                foreach (Match match in matches)
                {
                    if (!string.IsNullOrEmpty(match.Value))
                    {
                        str = str.Replace(match.Value, $"{match.Value}::money");
                    }
                }
            }

            return str;
        }

        internal static void RequirePortablePostgresExpression(string expression, string objectDescription)
        {
            if (expression == null || !expression.Contains("::"))
                return;

            // Parse the original expression in a SELECT so strings/comments
            // containing "::" are never mistaken for casts.
            string select = "SELECT " + expression;
            string normalized = new PostgreSqlRuleAnalyser(select).NormalizePostfixCasts();
            if (!string.Equals(select, normalized, StringComparison.Ordinal))
                throw new NotSupportedException($"The PostgreSQL cast in {objectDescription} needs an explicit target expression.");
        }

        public static IEnumerable<char> GetTrimChars(params DbInterpreter[] dbInterpreters)
        {
            foreach (var interpreter in dbInterpreters)
            {
                if(interpreter.QuotationLeftChar.HasValue)
                {
                    yield return interpreter.QuotationLeftChar.Value;
                    yield return interpreter.QuotationRightChar.Value;
                }               
            }
        }

        public static string ExtractNameFromParenthesis(string value)
        {
            if (value != null)
            {
                int index = value.IndexOf("(");

                if (index > 0)
                {
                    return value.Substring(0, index).Trim();
                }
            }

            return value;
        }

        public static TableColumn SimulateTableColumn(DbInterpreter dbInterpreter, string dataType, DbConverterOption option, List<UserDefinedType> userDefinedTypes, char[] trimChars)
        {
            TableColumn column = new TableColumn();

            if (userDefinedTypes != null && userDefinedTypes.Count > 0)
            {
                UserDefinedType userDefinedType = userDefinedTypes.FirstOrDefault(item => item.Name.Trim(trimChars).ToUpper() == dataType.Trim(trimChars).ToUpper());

                if (userDefinedType != null)
                {
                    var attr = userDefinedType.Attributes.First();

                    column.DataType = attr.DataType;
                    column.MaxLength = attr.MaxLength;

                    return column;
                }
            }

            DataTypeInfo dataTypeInfo = dbInterpreter.GetDataTypeInfo(dataType);

            // PostgreSQL 会把精度写在多词类型中间（timestamp(3) without time zone、time(6) with time zone），
            // 默认拆分只在括号位于结尾时生效，否则整串被当作类型名，后续找不到映射而被迫拒绝转换。
            if (dataTypeInfo.DataType != null && dataTypeInfo.DataType.Contains("(") && string.IsNullOrEmpty(dataTypeInfo.Args))
            {
                DataTypeInfo regexInfo = DataTypeHelper.GetDataTypeInfoByRegex(dataType);

                if (!string.IsNullOrEmpty(regexInfo.Args))
                {
                    dataTypeInfo = regexInfo;
                }
            }

            string dataTypeName = dataTypeInfo.DataType.Trim().ToLower();

            column.DataType = dataTypeName;

            bool isChar = DataTypeHelper.IsCharType(dataTypeName, dbInterpreter.DatabaseType);
            bool isBinary = DataTypeHelper.IsBinaryType(dataTypeName);

            string args = dataTypeInfo.Args;
            int? precision = default(int?);
            int? scale = default(int?);
            int maxLength = -1;

            if (!string.IsNullOrEmpty(args))
            {
                string[] argItems = args.Split(',');

                if (isChar || isBinary)
                {
                    maxLength = GetDataTypeArgumentValue(argItems[0].Trim(), true).Value;

                    if (isChar && DataTypeHelper.StartsWithN(dataTypeName) && maxLength > 0)
                    {
                        maxLength *= 2;
                    }
                }
                else
                {
                    int value = -1;

                    if (int.TryParse(argItems[0], out value))
                    {
                        if (value >= 0)
                        {
                            DataTypeSpecification dataTypeSpecification = dbInterpreter.GetDataTypeSpecification(dataTypeName);

                            if (dataTypeSpecification != null)
                            {
                                string specArgs = dataTypeSpecification.Args;

                                if (specArgs == "scale")
                                {
                                    scale = GetDataTypeArgumentValue(argItems[0]);
                                }
                                else if (specArgs == "precision,scale")
                                {
                                    precision = GetDataTypeArgumentValue(argItems[0]);

                                    if (argItems.Length > 1)
                                    {
                                        scale = GetDataTypeArgumentValue(argItems[1]);
                                    }
                                }
                            }
                        }
                    }
                }
            }

            column.Precision = precision;
            column.Scale = scale;
            column.MaxLength = maxLength;

            return column;
        }

        private static int? GetDataTypeArgumentValue(string value, bool isChar = false)
        {
            int intValue = -1;

            if (int.TryParse(value, out intValue))
            {
                return intValue;
            }

            return isChar ? -1 : default(int?);
        }

        public static void TranslateTableColumnDataType(DataTypeTranslator dataTypeTranslator, TableColumn column)
        {
            DataTypeInfo dataTypeInfo = DataTypeHelper.GetDataTypeInfoByTableColumn(column);

            dataTypeTranslator.Translate(dataTypeInfo);

            DataTypeHelper.SetDataTypeInfoToTableColumn(dataTypeInfo, column);
        }

        public static void RestoreTokenValue(string definition, TokenInfo token)
        {
            if (token != null && token.StartIndex.HasValue && token.Length > 0)
            {
                token.Symbol = definition.Substring(token.StartIndex.Value, token.Length);
            }
        }

        public static SqlAnalyserBase GetSqlAnalyser(DatabaseType databaseType, string content)
        {
            SqlAnalyserBase sqlAnalyser = null;

            if (databaseType == DatabaseType.SqlServer)
            {
                sqlAnalyser = new TSqlAnalyser(content);
            }
            else if (databaseType == DatabaseType.MySql)
            {
                sqlAnalyser = new MySqlAnalyser(content);
            }
            else if (databaseType == DatabaseType.Oracle)
            {
                sqlAnalyser = new PlSqlAnalyser(content);
            }
            else if (databaseType == DatabaseType.Postgres)
            {
                sqlAnalyser = new PostgreSqlAnalyser(content);
            }
            else if(databaseType == DatabaseType.Sqlite)
            {
                sqlAnalyser = new SqliteAnalyser(content);
            }

            return sqlAnalyser;
        }

        public static ScriptBuildFactory GetScriptBuildFactory(DatabaseType databaseType)
        {
            ScriptBuildFactory factory = null;

            if (databaseType == DatabaseType.SqlServer)
            {
                factory = new TSqlScriptBuildFactory();
            }
            else if (databaseType == DatabaseType.MySql)
            {
                factory = new MySqlScriptBuildFactory();
            }
            else if (databaseType == DatabaseType.Oracle)
            {
                factory = new PlSqlScriptBuildFactory();
            }
            else if (databaseType == DatabaseType.Postgres)
            {
                factory = new PostgreSqlScriptBuildFactory();
            }
            else if(databaseType == DatabaseType.Sqlite)
            {
                factory = new SqliteScriptBuildFactory();
            }

            return factory;
        }

        public static string TranslateComments(DbInterpreter sourceDbInterpreter, DbInterpreter targetDbInterpreter, string value)
        {
            StringBuilder sb = new StringBuilder();

            string[] lines = value.Split('\n');

            foreach (string line in lines)
            {
                int index = line.IndexOf(sourceDbInterpreter.CommentString);
                bool handled = false;

                if (index >= 0)
                {
                    int singleQuotationCharCount = line.Substring(0, index).Count(item => item == '\'');

                    if (singleQuotationCharCount % 2 == 0)
                    {
                        sb.Append($"{line.Substring(0, index)}{targetDbInterpreter.CommentString}{line.Substring(index + 2)}");

                        handled = true;
                    }
                }

                if (!handled)
                {
                    sb.Append(line);
                }

                sb.Append('\n');
            }

            return sb.ToString();
        }

        public static bool NeedConvertConcatChar(List<string> databaseTypes, DatabaseType databaseType)
        {
            return databaseTypes.Count == 0 ||  databaseTypes.Any(item => item == databaseType.ToString());
        }

        public static bool IsValidName(string name, char[] trimChars)
        {
            string trimedName = name.Trim().Trim(trimChars).Trim();

            if (trimedName.Contains(" ") && IsNameQuoted(name.Trim(), trimChars))
            {
                return true;
            }
            else
            {
                return Regex.IsMatch(trimedName, RegexHelper.NameRegexPattern);
            }
        }

        public static bool IsNameQuoted(string name, char[] trimChars)
        {
            return trimChars.Any(item => name.StartsWith(item) && name.EndsWith(item));
        }

        public static bool IsAssignClause(string value, char[] trimChars)
        {
            if (value.Contains("="))
            {
                string[] items = value.Split("=");

                string assignName = items[0].Trim(trimChars).Trim();

                if (Regex.IsMatch(assignName, RegexHelper.NameRegexPattern))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
