using DatabaseConverter.Model;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseInterpreter.Utility;
using SqlAnalyser.Core;
using SqlAnalyser.Core.Model;
using SqlAnalyser.Model;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using TSQL.Tokens;

namespace DatabaseConverter.Core
{
    public class ScriptTranslator<T> : DbObjectTokenTranslator
        where T : ScriptDbObject
    {
        private IEnumerable<T> scripts;
        private ScriptBuildFactory scriptBuildFactory;
        public bool AutoMakeupSchemaName { get; set; } = true;
        public bool IsCommonScript { get; set; }
        internal ConversionFailureContext FailureContext { get; set; }
        public int FailureCount { get; private set; }


        public ScriptTranslator(DbInterpreter sourceDbInterpreter, DbInterpreter targetDbInterpreter, IEnumerable<T> scripts) : base(sourceDbInterpreter, targetDbInterpreter)
        {
            this.scripts = scripts;            
        }

        public override void Translate()
        {
            if (this.sourceDbInterpreter.DatabaseType == this.targetDbInterpreter.DatabaseType)
            {
                return;
            }

            if (this.hasError)
            {
                return;
            }

            this.LoadMappings();

            this.scriptBuildFactory = this.GetScriptBuildFactory();

            int total = this.scripts.Count();
            int count = 0;
            int successCount = 0;

            foreach (T dbObj in this.scripts)
            {
                if (this.hasError)
                {
                    break;
                }

                count++;

                Type type = typeof(T);

                string percent = total == 1 ? "" : $"({count}/{total})";

                this.FeedbackInfo($"Begin to translate {type.Name}: \"{dbObj.Name}\"{percent}.");

                TranslateResult result = this.TranslateScript(dbObj);

                if (this.Option.CollectTranslateResultAfterTranslated)
                {
                    this.TranslateResults.Add(result);
                }

                if (result.HasError)
                    this.FailureCount++;
                else
                    successCount++;
            }

            if (total > 1)
            {
                this.FeedbackInfo($"Translated {total} script(s): {successCount} succeeded, {(total - successCount)} failed.");
            }            
        }

        private TranslateResult TranslateScript(ScriptDbObject dbObj)
        {
            var result = new TranslateResult
            {
                DbObjectType = DbObjectHelper.GetDatabaseObjectType(dbObj), DbObjectSchema = dbObj.Schema, DbObjectName = dbObj.Name
            };
            string original = dbObj.Definition;
            try
            {
                if (string.IsNullOrWhiteSpace(original))
                    throw new NotSupportedException("The source definition is unavailable (for example, missing metadata permissions).");
                string definition = original.Trim();
                if (this.Option.RemoveCarriagRreturnChar)
                    definition = definition.Replace("\r\n", "\n");

                if (this.sourceDbType == DatabaseType.Oracle)
                    SourceSyntaxGuard.ValidateOracleSource(definition, this.targetDbType);
                if (this.sourceDbType == DatabaseType.Postgres)
                    SourceSyntaxGuard.ValidatePostgresSource(definition, this.targetDbType, typeof(T) == typeof(Function) || typeof(T) == typeof(Procedure));
                if (this.sourceDbType == DatabaseType.SqlServer)
                    SourceSyntaxGuard.ValidateSqlServerSource(definition, this.targetDbType);

                // The MySQL grammar accepts unqualified CREATE VIEW names.
                // Strip the current database qualifier only from that identifier,
                // not from any literals or table references in the query.
                if (this.sourceDbType == DatabaseType.MySql && typeof(T) == typeof(View))
                    definition = this.RemoveMySqlViewHeaderQualifier(definition);
                if (this.sourceDbType == DatabaseType.MySql && typeof(T) == typeof(TableTrigger))
                    definition = TriggerCompatibility.PreprocessMySqlTriggerDefinition(definition);
                if (this.sourceDbType == DatabaseType.Postgres && definition.Contains("::"))
                    definition = new PostgreSqlRuleAnalyser(definition).NormalizePostfixCasts();
                if (this.sourceDbType == DatabaseType.Oracle && this.targetDbType != DatabaseType.Oracle)
                    definition = new PlSqlRuleAnalyser(definition).NormalizeOuterJoins();

                dbObj.Definition = definition;
                var analysed = this.GetSqlAnalyser(this.sourceDbType, definition).Analyse<T>();
                if (analysed.HasError)
                {
                    if (typeof(T) == typeof(Procedure) && this.sourceDbType == DatabaseType.SqlServer
                        && this.targetDbType == DatabaseType.Postgres)
                        RoutineCompatibility.CheckSqlServerCursorParseFailure(definition);
                    throw new FormatException(this.ParseSqlSyntaxError(analysed.Error, definition).ToString());
                }
                if (analysed.Script == null)
                    throw new NotSupportedException("The source definition could not be parsed as the selected database object.");

                var script = analysed.Script;
                if (script is ViewScript view)
                {
                    if (!string.IsNullOrEmpty(view.UnsupportedOptions))
                        throw new NotSupportedException($"View options require a target-specific rewrite: {view.UnsupportedOptions}.");
                    if (view.Statements.Count == 0)
                        throw new NotSupportedException("The view query could not be translated.");
                    for (int i = 0; i < view.ColumnNames.Count; i++)
                    {
                        string name = view.ColumnNames[i];
                        var right = this.targetDbInterpreter.QuotationRightChar;
                        if (name.Length >= 2 && (name[0], name[name.Length - 1]) is ('"', '"') or ('[', ']') or ('`', '`'))
                        {
                            string delimiter = name[name.Length - 1].ToString();
                            name = name.Substring(1, name.Length - 2).Replace(delimiter + delimiter, delimiter);
                        }
                        if (right.HasValue)
                        {
                            string delimiter = right.Value.ToString();
                            name = name.Replace(delimiter, delimiter + delimiter);
                        }
                        view.ColumnNames[i] = this.targetDbInterpreter.GetQuotedString(name);
                    }
                }
                if (script is RoutineScript routine)
                    definition = RoutineCompatibility.Prepare(routine, this.sourceDbType, this.targetDbType, definition);

                if (script is TriggerScript trigger)
                    TriggerCompatibility.Prepare(trigger, this.sourceDbType, this.targetDbType, definition);

                // 例程正文里的后置类型转换会被改写成 CAST(...)，定义文本随之变化；
                // 后续 token 坐标恢复必须读取改写后的文本。
                dbObj.Definition = definition;

                if (string.IsNullOrEmpty(dbObj.Name) && !string.IsNullOrEmpty(script.Name?.Symbol))
                {
                    if (this.AutoMakeupSchemaName)
                        dbObj.Schema = script.Schema;
                    TranslateHelper.RestoreTokenValue(definition, script.Name);
                    dbObj.Name = script.Name.Symbol;
                }

                this.ProcessTokens(dbObj, script);
                if (this.sourceDbType == DatabaseType.SqlServer && this.targetDbType == DatabaseType.Postgres)
                    dbObj.Definition = this.RemoveResidualSqlServerVariables(dbObj.Definition);
                dbObj.Definition = this.ReplaceVariables(dbObj.Definition, this.variableMappings);
                if (script is TriggerScript)
                {
                    dbObj.Definition = TriggerCompatibility.ReplaceRecordVariables(dbObj.Definition,
                        TriggerVariableMappingManager.GetVariableMappings(), this.sourceDbType.ToString(), this.targetDbType.ToString());
                }
                dbObj.Definition = this.RemoveResidualSqlServerVariables(dbObj.Definition);
                dbObj.Definition = TranslateHelper.TranslateComments(this.sourceDbInterpreter, this.targetDbInterpreter, dbObj.Definition);
                dbObj.Definition = SourceSyntaxGuard.RewriteOracleResidualMinus(dbObj.Definition, this.sourceDbType, this.targetDbType);
                SourceSyntaxGuard.Validate(dbObj.Definition, this.sourceDbType, this.targetDbType);
                if (string.IsNullOrWhiteSpace(dbObj.Definition))
                    throw new NotSupportedException("The converter did not produce a target definition.");

                result.Data = dbObj.Definition;
                this.FeedbackInfo($"End translate {typeof(T).Name}: {dbObj.Name}, translate result: OK.");
                return result;
            }
            catch (Exception ex)
            {
                dbObj.Definition = original; // Diagnostic only. Failed definitions never reach execution.
                result.Error = ex;
                var context = this.FailureContext ?? new ConversionFailureContext(this.sourceDbInterpreter, null);
                var sourceObject = this.FailureContext == null ? dbObj : context.FindSource(dbObj);
                if (sourceObject != null)
                    this.FeedbackSourceDiagnostic(context.Format(sourceObject, this.FailureContext == null ? original : null));
                var error = new ScriptConvertException<T>(ex)
                {
                    SourceServer = this.sourceDbInterpreter.ConnectionInfo.Server,
                    SourceDatabase = this.sourceDbInterpreter.ConnectionInfo.Database,
                    SourceObject = string.IsNullOrEmpty(sourceObject?.Name) ? null : this.sourceDbInterpreter.GetQuotedDbObjectNameWithSchema(sourceObject.Schema, sourceObject.Name),
                    TargetServer = this.targetDbInterpreter.ConnectionInfo.Server,
                    TargetDatabase = this.targetDbInterpreter.ConnectionInfo.Database,
                    TargetObject = dbObj.Name
                };
                if (!this.ContinueWhenErrorOccurs)
                {
                    this.hasError = true;
                    throw error;
                }

                this.FeedbackError($"Unable to translate {typeof(T).Name} {dbObj.Schema}.{dbObj.Name}: {ex.Message}", true);
                return result;
            }
        }

        private string RemoveMySqlViewHeaderQualifier(string definition)
        {
            var tokens = this.GetTokens(definition).Where(t => t.Type is not
                (TSQLTokenType.Whitespace or TSQLTokenType.SingleLineComment or TSQLTokenType.MultilineComment)).ToList();
            if (tokens.Count == 0 || !tokens[0].Text.Equals("CREATE", StringComparison.OrdinalIgnoreCase))
                return definition;
            int view = tokens.FindIndex(t => t.Type == TSQLTokenType.Keyword && t.Text.Equals("VIEW", StringComparison.OrdinalIgnoreCase));
            if (view < 0 || view + 3 >= tokens.Count)
                return definition;
            string database = tokens[view + 1].Text.Trim('`').Replace("``", "`");
            if (tokens[view + 2].Text != "." || !database.Equals(this.sourceDbInterpreter.ConnectionInfo.Database, StringComparison.OrdinalIgnoreCase))
                return definition;
            return definition.Remove(tokens[view + 1].BeginPosition,
                tokens[view + 2].EndPosition - tokens[view + 1].BeginPosition + 1);
        }

        private void ProcessTokens(ScriptDbObject dbObj, CommonScript script)
        {
            using (ScriptTokenProcessor tokenProcessor = new ScriptTokenProcessor(script, dbObj, this.sourceDbInterpreter, this.targetDbInterpreter))
            {
                tokenProcessor.UserDefinedTypes = this.UserDefinedTypes;
                tokenProcessor.Option = this.Option;

                tokenProcessor.Process();

                string anotherDefinition = null;

                if (typeof(T) == typeof(TableTrigger))
                {
                    //make up a trigger function
                    if (this.targetDbType == DatabaseType.Postgres)
                    {
                        string name = this.targetDbInterpreter.GetQuotedString($"func_{dbObj.Name}");
                        // name 已带有目标方言的引用符，不能再套一层引用，否则会生成 ""func_x""。
                        string nameWithSchema = string.IsNullOrEmpty(script.Schema) ? name : $"{script.Schema}.{name}";

                        NameToken triggerFunctionName = new NameToken(nameWithSchema);

                        RoutineScript rs = new RoutineScript() { Name = triggerFunctionName, Type = RoutineType.FUNCTION, ReturnDataType = new TokenInfo("trigger") };
                        rs.Statements.AddRange(script.Statements);

                        (script as TriggerScript).FunctionName = triggerFunctionName;

                        anotherDefinition = StringHelper.FormatScript(this.scriptBuildFactory.GenerateScripts(rs).Script);
                    }
                }

                ScriptBuildResult scriptBuildResult = this.scriptBuildFactory.GenerateScripts(script);

                dbObj.Definition = StringHelper.FormatScript(scriptBuildResult.Script);

                if (anotherDefinition != null)
                {
                    dbObj.Definition = anotherDefinition + Environment.NewLine + dbObj.Definition;
                }
            };
        }

        /// <summary>
        /// T-SQL 兜底清理：目标库不是 SqlServer 时，把翻译后仍残留的 @@ 全局变量与 @ 局部变量
        /// 转换为目标库可接受的文本，避免生成脚本在目标库执行时报语法错误（例如 PostgreSQL 42601）。
        /// 跳过单引号字符串、双引号与方括号标识符内容，避免误改其中的 @（如邮箱地址或含 @ 的列名）。
        /// </summary>
        private string RemoveResidualSqlServerVariables(string definition)
        {
            if (this.sourceDbType != DatabaseType.SqlServer || this.targetDbType == DatabaseType.SqlServer || string.IsNullOrEmpty(definition))
            {
                return definition;
            }

            StringBuilder sb = new StringBuilder(definition.Length);
            bool inSingleQuote = false;
            bool inDoubleQuote = false;
            bool inBracket = false;

            for (int i = 0; i < definition.Length; i++)
            {
                char c = definition[i];

                if (inSingleQuote || inDoubleQuote || inBracket)
                {
                    sb.Append(c);

                    char quoteChar = inSingleQuote ? '\'' : (inDoubleQuote ? '"' : ']');

                    // 成对引号（''、""、]]）表示转义，继续停留在当前引用块内。
                    if (c == quoteChar && i + 1 < definition.Length && definition[i + 1] == quoteChar)
                    {
                        sb.Append(definition[i + 1]);
                        i++;
                        continue;
                    }

                    if (c == quoteChar)
                    {
                        inSingleQuote = false;
                        inDoubleQuote = false;
                        inBracket = false;
                    }

                    continue;
                }

                if (c == '\'')
                {
                    inSingleQuote = true;
                    sb.Append(c);
                    continue;
                }

                if (c == '"')
                {
                    inDoubleQuote = true;
                    sb.Append(c);
                    continue;
                }

                if (c == '[')
                {
                    inBracket = true;
                    sb.Append(c);
                    continue;
                }

                if (c == '@')
                {
                    bool isGlobal = i + 1 < definition.Length && definition[i + 1] == '@';
                    int nameStart = i + (isGlobal ? 2 : 1);
                    int nameEnd = nameStart;

                    while (nameEnd < definition.Length && (char.IsLetterOrDigit(definition[nameEnd]) || definition[nameEnd] == '_' || definition[nameEnd] == '#' || definition[nameEnd] == '$'))
                    {
                        nameEnd++;
                    }

                    if (nameEnd > nameStart)
                    {
                        string name = definition.Substring(nameStart, nameEnd - nameStart);

                        if (isGlobal)
                            throw new NotSupportedException($"T-SQL global variable @@{name} has no validated equivalent in {this.targetDbType}.");
                        sb.Append($"V_{name}");

                        i = nameEnd - 1;
                        continue;
                    }
                }

                sb.Append(c);
            }

            return sb.ToString();
        }

        private SqlSyntaxError ParseSqlSyntaxError(SqlSyntaxError error, string definition)
        {
            foreach (SqlSyntaxErrorItem item in error.Items)
            {
                if (item.StartIndex >= 0 && item.StopIndex >= item.StartIndex && item.StopIndex < definition.Length)
                    item.Text = definition.Substring(item.StartIndex, item.StopIndex - item.StartIndex + 1);
            }

            return error;
        }

        public SqlAnalyserBase GetSqlAnalyser(DatabaseType dbType, string content)
        {
            SqlAnalyserBase sqlAnalyser = TranslateHelper.GetSqlAnalyser(dbType, content) ?? throw new NotSupportedException($"No SQL parser for {dbType}.");

            sqlAnalyser.RuleAnalyser.Option.ParseTokenChildren = true;
            sqlAnalyser.RuleAnalyser.Option.ExtractFunctions = true;
            sqlAnalyser.RuleAnalyser.Option.ExtractFunctionChildren = false;
            sqlAnalyser.RuleAnalyser.Option.IsCommonScript = this.IsCommonScript;            

            return sqlAnalyser;
        }

        public ScriptBuildFactory GetScriptBuildFactory()
        {
            ScriptBuildFactory factory = TranslateHelper.GetScriptBuildFactory(this.targetDbType) ?? throw new NotSupportedException($"No SQL generator for {this.targetDbType}.");

            factory.ScriptBuilderOption.OutputRemindInformation = this.Option.OutputRemindInformation;

            return factory;
        }
    }
}
