using DatabaseConverter.Core;
using DatabaseConverter.Model;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseInterpreter.Utility;
using DatabaseManager.AppCore.Models;

namespace DatabaseManager.AppCore.Services;

/// <summary>
/// 转换服务实现（阶段 4）。接入 <c>DatabaseConverter</c> 完成跨库结构/数据转换。
/// 支持 Schema 预览（NeedPreview → 目标 Schema 翻译）、Schema 映射加载（对应 frmSchemaMapping）。
/// </summary>
public class DefaultConvertService : IConvertService
{
    /// <summary>
    /// 跨库转换能力门控集合。连接和管理支持不代表已支持跨引擎迁移；未验证的方言不可静默执行。
    /// </summary>
    public static readonly IReadOnlySet<DatabaseType> UnverifiedConversionTypes =
        new HashSet<DatabaseType> { DatabaseType.KingbaseES, DatabaseType.DuckDB, DatabaseType.DM };

    public static string? GetConversionBlockReason(DatabaseType dbType)
        => UnverifiedConversionTypes.Contains(dbType)
            ? $"{dbType} 跨库转换尚未验证结构翻译、类型映射与数据回放，当前版本禁用，避免静默套用未验证的翻译规则。"
            : null;

    public IReadOnlyList<string> GetSupportedConverters()
    {
        // 所有非 Unknown 的数据库类型均可作为源/目标列出；未验证的类型由
        // <see cref="GetConversionBlockReason"/> 在转换入口明确拦截，而不是静默执行。
        var types = Enum.GetValues<DatabaseType>()
                        .Where(t => t != DatabaseType.Unknown)
                        .Select(t => t.ToString())
                        .ToList();

        return types;
    }

    public Task<ConvertResult> ConvertAsync(
        ConnectionItem source,
        ConnectionItem target,
        string mode,
        ConvertOptions? options = null,
        Action<string>? onFeedback = null,
        SchemaInfo? targetSchemaInfo = null,
        CancellationToken cancellationToken = default)
    {
        // 转换包含大量同步的元数据解析、结构翻译与脚本生成。整体放到线程池执行，
        // 避免这些同步计算占用 UI 线程导致窗口“无响应”；反馈由调用方封送回 UI 线程。
        return Task.Run(() => ConvertCoreAsync(source, target, mode, options, onFeedback, targetSchemaInfo, cancellationToken));
    }

    private async Task<ConvertResult> ConvertCoreAsync(
        ConnectionItem source,
        ConnectionItem target,
        string mode,
        ConvertOptions? options,
        Action<string>? onFeedback,
        SchemaInfo? targetSchemaInfo,
        CancellationToken cancellationToken)
    {
        options ??= new ConvertOptions();
        var result = new ConvertResult { Mode = mode };
        DbConverter? activeConverter = null;
        bool targetPhaseCompleted = false;

        try
        {
            if (!ValidateConnections(source, target, result, out var sourceDbType, out var targetDbType))
                return result;

            // 转换模式。
            var scriptMode = ToGenerateScriptMode(mode);
            if (scriptMode == GenerateScriptMode.None)
            {
                result.ResultType = ConvertResultType.Error;
                result.Message = "请指定转换模式（结构 / 数据 / 结构+数据）。";
                return result;
            }

            // 构建源/目标解释器。
            var sourceInterpreter = CreateInterpreter(source, sourceDbType);
            var targetInterpreter = CreateInterpreter(target, targetDbType);

            // 获取源数据库完整 Schema（含表/视图/函数/过程等对象及子对象）。
            Feedback(result, onFeedback, "正在读取源数据库对象信息...");
            var schemaInfo = await ReadSourceSchemaAsync(sourceInterpreter, options.ObjectSelection, options.SourceSchema,
                scriptMode == GenerateScriptMode.Data, cancellationToken);

            Feedback(result, onFeedback, $"已读取源库对象：{schemaInfo.Tables.Count} 张表、{schemaInfo.Views.Count} 个视图、{schemaInfo.TableColumns.Count} 个列。");

            if (scriptMode == GenerateScriptMode.Data && schemaInfo.Tables.Count == 0)
            {
                result.ResultType = ConvertResultType.Warning;
                result.Message = "源库没有可转换的数据表。";
                return result;
            }

            var sourceInfo = new DbConveterInfo { DbInterpreter = sourceInterpreter };
            var targetInfo = new DbConveterInfo { DbInterpreter = targetInterpreter };

            using var converter = new DbConverter(sourceInfo, targetInfo);
            activeConverter = converter;
            var option = converter.Option;

            option.GenerateScriptMode = scriptMode;
            option.ExecuteScriptOnTargetServer = options.ExecuteScriptOnTargetServer;
            option.UseTransaction = options.UseTransaction;
            option.BulkCopy = options.BulkCopy;
            option.ContinueWhenErrorOccurs = options.ContinueWhenErrorOccurs;
            option.CreateSchemaIfNotExists = options.CreateSchemaIfNotExists;
            option.NcharToDoubleChar = options.NcharToDoubleChar;
            option.SplitScriptsToExecute = true;
            option.CollectTranslateResultAfterTranslated = false;
            option.NeedPreview = false;
            option.SchemaMappings = ResolveSchemaMappings(options);

            converter.Subscribe(new FeedbackObserver(result, onFeedback));

            Feedback(result, onFeedback, "开始转换...");
            var convertResult = await converter.Convert(cancellationToken, schemaInfo, null, targetSchemaInfo,
                useExactSourceSchema: SchemaInfoHelper.GetMigrationPreviewStamp(targetSchemaInfo) != null || options.ObjectSelection != null || options.SourceSchema != null);
            targetPhaseCompleted = options.ExecuteScriptOnTargetServer && convertResult.InfoType != DbConvertResultInfoType.Error;

            result.ResultType = convertResult.InfoType switch
            {
                DbConvertResultInfoType.Warnning => ConvertResultType.Warning,
                DbConvertResultInfoType.Error => ConvertResultType.Error,
                _ => ConvertResultType.Information,
            };
            result.Message = convertResult.Message;
            result.RequiresNewPreview = convertResult.RequiresNewPreview;
            // 数据写入目标库后再做逐表校验；只生成预览/脚本或仅结构模式没有可校验的数据。
            if (options.VerifyMode != ConvertVerifyMode.None
                && options.ExecuteScriptOnTargetServer
                && (scriptMode & GenerateScriptMode.Data) != 0
                && convertResult.InfoType != DbConvertResultInfoType.Error)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await ApplyVerificationAsync(result, sourceInterpreter, targetInterpreter, schemaInfo,
                    option.SchemaMappings, options.VerifyMode, onFeedback, cancellationToken);
            }

            if (result.ResultType != ConvertResultType.Information)
                ReportTargetOutcome(result, converter, onFeedback);
            return result;
        }
        catch (OperationCanceledException)
        {
            result.IsCanceled = true;
            result.ResultType = ConvertResultType.Warning;
            result.Message = targetPhaseCompleted
                ? "已取消转换后校验；目标端执行阶段已完成，请勿直接重跑。"
                : "转换已取消。";
            if (!targetPhaseCompleted) ReportTargetOutcome(result, activeConverter, onFeedback);
            return result;
        }
        catch (Exception ex)
        {
            result.ResultType = ConvertResultType.Error;
            result.RequiresNewPreview = ex is ConvertSourceScopeChangedException && SchemaInfoHelper.GetMigrationPreviewStamp(targetSchemaInfo) != null;
            result.Message = $"转换失败：{ex.Message}";
            ReportTargetOutcome(result, activeConverter, onFeedback);
            // 完整异常（含堆栈、内部异常）作为一条日志反馈，便于界面多行展示与定位。
            Feedback(result, onFeedback, ex.ToString());
            return result;
        }
    }

    private static void ReportTargetOutcome(ConvertResult result, DbConverter? converter, Action<string>? onFeedback)
    {
        var message = (converter?.TargetOutcome ?? TargetWriteOutcome.NotAttempted) switch
        {
            TargetWriteOutcome.NotAttempted => "本次未向目标库发送写入命令。",
            TargetWriteOutcome.RolledBack => "目标事务已确认回滚。",
            TargetWriteOutcome.Completed => "目标写入阶段已完成；后续错误不会撤销已提交的结果。",
            _ => "目标库可能已留下部分变更，或提交结果无法确认。请核对后再重试。",
        };
        result.Message = $"{result.Message}{Environment.NewLine}{message}";
        Feedback(result, onFeedback, message);
    }

    public Task<ConvertPreviewResult> PreviewAsync(
        ConnectionItem source,
        ConnectionItem target,
        ConvertOptions? options = null,
        Action<string>? onFeedback = null,
        CancellationToken cancellationToken = default)
    {
        // 与转换同理：预览也需要读取元数据并同步翻译结构，放到线程池避免阻塞 UI 线程。
        return Task.Run(() => PreviewCoreAsync(source, target, options, onFeedback, cancellationToken));
    }

    private async Task<ConvertPreviewResult> PreviewCoreAsync(
        ConnectionItem source,
        ConnectionItem target,
        ConvertOptions? options,
        Action<string>? onFeedback,
        CancellationToken cancellationToken)
    {
        options ??= new ConvertOptions();
        var result = new ConvertPreviewResult();

        try
        {
            if (!ValidateConnections(source, target, result, out var sourceDbType, out var targetDbType))
                return result;

            // 构建源/目标解释器（Details 模式 + 按引用排序）。
            var sourceInterpreter = CreateInterpreter(source, sourceDbType);
            var targetInterpreter = CreateInterpreter(target, targetDbType);

            Feedback(result, onFeedback, "正在读取源数据库对象信息...");
            var schemaInfo = await ReadSourceSchemaAsync(sourceInterpreter, options.ObjectSelection, options.SourceSchema, dataOnly: false, cancellationToken);

            Feedback(result, onFeedback, $"已读取源库对象：{schemaInfo.Tables.Count} 张表、{schemaInfo.Views.Count} 个视图、{schemaInfo.TableColumns.Count} 个列。");

            var sourceInfo = new DbConveterInfo { DbInterpreter = sourceInterpreter };
            var targetInfo = new DbConveterInfo { DbInterpreter = targetInterpreter };

            using var converter = new DbConverter(sourceInfo, targetInfo);
            var option = converter.Option;

            option.GenerateScriptMode = GenerateScriptMode.Schema;
            option.ExecuteScriptOnTargetServer = false;
            option.UseTransaction = false;
            option.BulkCopy = false;
            option.ContinueWhenErrorOccurs = true;
            option.CreateSchemaIfNotExists = options.CreateSchemaIfNotExists;
            option.NcharToDoubleChar = options.NcharToDoubleChar;
            option.SplitScriptsToExecute = true;
            option.CollectTranslateResultAfterTranslated = false;
            option.NeedPreview = true;   // 关键：仅翻译，不执行。
            option.SchemaMappings = ResolveSchemaMappings(options);

            var observer = new PreviewFeedbackObserver(result, onFeedback);
            converter.Subscribe(observer);

            Feedback(result, onFeedback, "正在生成目标 Schema 预览（翻译结构，不执行转换）...");
            var convertResult = await converter.Convert(cancellationToken, schemaInfo, useExactSourceSchema: true);

            if (convertResult.InfoType == DbConvertResultInfoType.Error)
            {
                result.IsSuccess = false;
                result.ResultType = ConvertResultType.Error;
                result.Message = convertResult.Message ?? "生成预览失败。";
                Feedback(result, onFeedback, result.Message);
                return result;
            }

            var translatedSchema = convertResult.TranslatedSchemaInfo;
            if (translatedSchema is null)
                throw new InvalidOperationException("未生成目标 Schema。");

            cancellationToken.ThrowIfCancellationRequested();
            if (targetDbType == DatabaseType.Postgres)
            {
                try
                {
                    var conflicts = await DbConverter.PreviewPostgresTargetConflictsAsync(targetInterpreter, translatedSchema, cancellationToken);
                    var dependencies = await DbConverter.CheckPostgresMigrationDependenciesAsync(sourceInterpreter, targetInterpreter,
                        translatedSchema, cancellationToken);
                    if (conflicts.Count > 0 || dependencies.Count > 0)
                    {
                        result.TargetPreflightSummary = $"目标有 {conflicts.Count} 个重名冲突、{dependencies.Count} 项依赖问题。详见转换日志。";
                        foreach (var warning in conflicts.Concat(dependencies)) Feedback(result, onFeedback, warning);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    result.TargetPreflightSummary = "无法完成目标库重名和依赖检查，仍可查看 SQL。详见转换日志。";
                    Feedback(result, onFeedback, $"目标预检未完成：{ex.Message}");
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            result.TargetSql = RenderPreviewSql(targetInterpreter, translatedSchema);
            result.TranslatedSchemaInfo = translatedSchema;
            result.IsSuccess = true;
            result.ResultType = convertResult.InfoType == DbConvertResultInfoType.Warnning || result.TargetPreflightSummary.Length > 0
                ? ConvertResultType.Warning : ConvertResultType.Information;
            result.Message = convertResult.Message ?? $"预览生成完成，共 {result.TranslatedSchemaInfo?.Tables?.Count ?? 0} 张表。";
            Feedback(result, onFeedback, result.Message);

            return result;
        }
        catch (OperationCanceledException)
        {
            result.IsCanceled = true;
            result.ResultType = ConvertResultType.Warning;
            result.Message = "预览已取消。";
            return result;
        }
        catch (Exception ex)
        {
            result.IsSuccess = false;
            result.ResultType = ConvertResultType.Error;
            result.Message = $"生成预览失败：{ex.Message}";
            // 完整异常（含堆栈、内部异常）作为一条日志反馈，便于界面多行展示与定位。
            Feedback(result, onFeedback, ex.ToString());
            return result;
        }
    }

    public string RenderPreviewSql(ConnectionItem target, SchemaInfo targetSchemaInfo) =>
        RenderPreviewSql(CreatePreviewInterpreter(target), targetSchemaInfo);

    private static string RenderPreviewSql(DbInterpreter interpreter, SchemaInfo targetSchemaInfo)
    {
        // Target generation may normalize index/constraint names. Keep the plan immutable.
        var previewSchema = SchemaInfoHelper.Clone(targetSchemaInfo);
        DbConverter.MakeMigrationScriptsCreateOnly(previewSchema);
        return DbScriptGeneratorHelper.GetDbScriptGenerator(interpreter).GenerateSchemaScripts(previewSchema).ToString();
    }

    private static DbInterpreter CreatePreviewInterpreter(ConnectionItem target)
    {
        if (!Enum.TryParse<DatabaseType>(target.DatabaseType, true, out var type) || !Enum.IsDefined(type))
            throw new NotSupportedException($"不支持目标数据库类型：{target.DatabaseType}");
        return CreateInterpreter(target, type);
    }

    public string? ValidatePreviewColumnEdit(ConnectionItem target, TableColumn original, TableColumn edited)
    {
        var interpreter = CreatePreviewInterpreter(target);
        string type = edited.DataType ?? "";
        bool typeChanged = !string.Equals(type, original.DataType, StringComparison.Ordinal);
        bool lengthChanged = original.MaxLength != edited.MaxLength;
        bool precisionChanged = original.Precision != edited.Precision;
        bool scaleChanged = original.Scale != edited.Scale;
        bool parametersChanged = lengthChanged || precisionChanged || scaleChanged;
        if (typeChanged || parametersChanged)
        {
            if (DataTypeHelper.IsUserDefinedType(original))
                return "自定义类型不能在转换预览中改写。";
            if (original.IsComputed || original.IsGeneratedAlways)
                return "生成列的类型及参数不能在转换预览中改写。";
            // If the existing dialect declaration embeds its own arguments, keep it intact
            // unless the user explicitly switches to a catalog base name and separate fields.
            var name = type.ToLowerInvariant();
            var spec = interpreter.GetDataTypeSpecification(name);
            if (spec is null)
                return "请输入目标库支持的基础类型名，长度、精度和小数位应填在对应列。";
            if (typeChanged && interpreter.DatabaseType == DatabaseType.MySql && name is "enum" or "set")
                return "ENUM/SET 需要定义取值清单，不能只修改类型名。";
            var args = (spec.Args ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            bool Has(string arg) => args.Contains(arg, StringComparer.OrdinalIgnoreCase);
            string? Check(bool changed, long? value, string arg, string label)
            {
                if (!changed) return null;
                if (!Has(arg)) return $"类型 {type} 不使用{label}。";
                if (!value.HasValue) return null;
                if (arg == "length" && value.Value == -1)
                    return spec.AllowMax || spec.Optional && interpreter.DatabaseType == DatabaseType.Postgres
                        ? null : $"类型 {type} 不支持无限长度。";
                var range = DataTypeManager.GetArgumentRange(spec, arg);
                long n = value.Value;
                if (arg == "length" && interpreter.DatabaseType == DatabaseType.SqlServer && name is "nchar" or "nvarchar")
                {
                    if ((n & 1) != 0) return "SQL Server Unicode 长度按字节保存，必须为偶数。";
                    n /= 2;
                }
                long min = range?.Min ?? (arg is "length" or "precision" ? 1L : 0L);
                long max = range?.Max ?? int.MaxValue;
                return n < min || n > max ? $"{label}超出类型 {type} 的范围（{min} 到 {max}）。" : null;
            }
            var error = Check(lengthChanged || typeChanged && Has("length"), edited.MaxLength, "length", "长度")
                ?? Check(precisionChanged || typeChanged && Has("precision"), edited.Precision, "precision", "精度")
                ?? Check(scaleChanged || typeChanged && Has("scale"), edited.Scale, "scale", "小数位");
            if (error != null) return error;
            if (Has("precision") && Has("scale") && edited.Scale > edited.Precision
                && interpreter.DatabaseType is not (DatabaseType.Postgres or DatabaseType.Oracle))
                return "小数位不能大于精度。";
            if (parametersChanged && !typeChanged &&
                string.Equals(interpreter.ParseDataType(original), interpreter.ParseDataType(edited), StringComparison.Ordinal))
                return "目标 SQL 不会使用这项参数；请填写该类型支持的参数。";
        }

        if (!string.Equals(original.DefaultValue, edited.DefaultValue, StringComparison.Ordinal))
        {
            if (edited.IsIdentity || edited.IsGeneratedAlways || !string.IsNullOrWhiteSpace(edited.ComputeExp))
                return "标识列或生成列的默认值不能在转换预览中修改。";
            if (!string.IsNullOrWhiteSpace(edited.DefaultValue))
            {
                if (!IsSingleDefaultExpression(edited.DefaultValue))
                    return "默认值应为单个 SQL 表达式，不能包含多条语句、注释或未配对的括号/引号。";
                // SQL Server emits defaults separately as table constraints. Other generators
                // can omit particular engine/type combinations; don't accept invisible overrides.
                if (interpreter.DatabaseType != DatabaseType.SqlServer &&
                    !interpreter.ParseColumn(new Table { Name = edited.TableName, Schema = edited.Schema }, edited)
                        .Contains(" DEFAULT ", StringComparison.OrdinalIgnoreCase))
                    return "当前目标类型或表达式不能在转换中生成默认值。";
            }
        }

        return null;
    }

    // This is a structural check, not a dialect compiler. Keep string literals (including
    // semicolons and escaped quotes) intact; defer engine-specific expression semantics.
    private static bool IsSingleDefaultExpression(string expression)
    {
        int depth = 0;
        char quote = '\0';
        for (int i = 0; i < expression.Length; i++)
        {
            char c = expression[i];
            char next = i + 1 < expression.Length ? expression[i + 1] : '\0';
            if (c == '\0') return false;
            if (quote != '\0')
            {
                if (c == quote)
                {
                    if (next == quote) i++;
                    else quote = '\0';
                }
                continue;
            }
            if (c is '\'' or '"' or '`') quote = c;
            else if (c == '[') quote = ']';
            else if (c == '(') depth++;
            else if (c == ')' && --depth < 0) return false;
            else if (c == ';' || c == ',' && depth == 0 || c == '-' && next == '-' || c == '/' && next == '*')
                return false;
            else if (depth == 0 && (char.IsLetter(c) || c == '_'))
            {
                int start = i;
                while (i + 1 < expression.Length && (char.IsLetterOrDigit(expression[i + 1]) || expression[i + 1] is '_' or '$'))
                    i++;
                // A paired expression may be followed by a second column clause even
                // without a semicolon, e.g. "(1) CHECK (...)". It isn't a default.
                var keyword = expression[start..(i + 1)].ToUpperInvariant();
                if (keyword is "ALTER" or "CREATE" or "DROP" or "ADD" or "CONSTRAINT" or "REFERENCES"
                    or "CHECK" or "PRIMARY" or "UNIQUE" or "FOREIGN" or "GENERATED" or "IDENTITY" or "COMMENT" or "COLLATE")
                    return false;
                if (keyword == "NOT" && expression.AsSpan(i + 1).TrimStart().StartsWith("NULL", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
        }
        return depth == 0 && quote == '\0';
    }

    public Task<IReadOnlyList<ConvertObjectKey>> LoadSourceObjectsAsync(ConnectionItem source,
        CancellationToken cancellationToken = default, string? schema = null) =>
        Task.Run(() => LoadSourceObjectsCoreAsync(source, cancellationToken, schema), cancellationToken);

    private static async Task<IReadOnlyList<ConvertObjectKey>> LoadSourceObjectsCoreAsync(ConnectionItem source,
        CancellationToken cancellationToken, string? sourceSchema)
    {
        var dbType = ParseDatabaseType(source.DatabaseType);
        if (dbType == DatabaseType.Unknown)
            throw new InvalidOperationException("源数据库类型无效。");

        var interpreter = CreateInterpreter(source, dbType);
        interpreter.Option.ObjectFetchMode = DatabaseObjectFetchMode.Simple;
        interpreter.Option.GetTableAllObjects = false;
        interpreter.Option.SortObjectsByReference = false;
        cancellationToken.ThrowIfCancellationRequested();
        var schema = await interpreter.GetSchemaInfoAsync(new SchemaInfoFilter
        {
            DatabaseObjectType = ConvertObjectSelection.Supported,
            UseStableRoutineIdentity = true,
            Schema = GetCatalogSchemaFilter(sourceSchema)
        }).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        return ConvertObjectScope.Enumerate(schema).Where(o => ConvertObjectScope.IsUserObject(dbType, o.Schema)
                && ConvertObjectScope.IsInSchema(sourceSchema, o.Schema))
            .Distinct().OrderBy(o => o.Kind)
            .ThenBy(o => o.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static async Task<SchemaInfo> ReadSourceSchemaAsync(DbInterpreter interpreter,
        ConvertObjectSelection? selection, string? sourceSchema, bool dataOnly, CancellationToken cancellationToken)
    {
        // Preserve the legacy default of not including triggers unless a scope was
        // explicitly chosen, but hydrate full table metadata for previews too.
        if (selection == null && sourceSchema == null)
            selection = new ConvertObjectSelection(ConvertObjectSelection.Supported & ~DatabaseObjectType.Trigger, null);

        cancellationToken.ThrowIfCancellationRequested();
        selection ??= new ConvertObjectSelection(ConvertObjectSelection.Supported, null);
        var types = ConvertObjectScope.GetTypes(selection, dataOnly);
        var fetchTypes = types;
        if (types.HasFlag(DatabaseObjectType.Table))
        {
            fetchTypes |= DatabaseObjectType.Column | DatabaseObjectType.ForeignKey;
            if (!dataOnly)
                fetchTypes |= DatabaseObjectType.PrimaryKey | DatabaseObjectType.Index | DatabaseObjectType.Constraint;
        }
        interpreter.Option.GetTableAllObjects = false;
        interpreter.Option.SortObjectsByReference = false;
        var schema = await interpreter.GetSchemaInfoAsync(new SchemaInfoFilter
        {
            DatabaseObjectType = fetchTypes,
            UseStableRoutineIdentity = true,
            Schema = GetCatalogSchemaFilter(sourceSchema)
        }).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        ConvertObjectScope.Apply(schema, interpreter.DatabaseType, types, selection.Objects, sourceSchema);
        if (!ConvertObjectScope.Enumerate(schema).Any())
            throw new ConvertSourceScopeChangedException("所选范围内没有可转换的源对象。");
        if (schema.Tables.Count > 1)
            schema.Tables = await TableReferenceHelper.ResortTables(schema.Tables, schema.TableForeignKeys, interpreter).ConfigureAwait(false);
        DbObjectHelper.Resort(schema.Views);
        DbObjectHelper.Resort(schema.Functions);
        DbObjectHelper.Resort(schema.Procedures);
        return schema;
    }

    // The legacy catalog provider uses a literal for its schema filter.
    // Only pass a conservative identifier to it, then enforce exact identity in memory.
    private static string? GetCatalogSchemaFilter(string? schema)
        => schema is { Length: > 0 } && schema.All(c => char.IsLetterOrDigit(c) || c == '_') ? schema : null;

    public Task<IReadOnlyList<string>> LoadDatabasesAsync(ConnectionItem connection,
        CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<string>>(async () =>
        {
            var dbType = ParseDatabaseType(connection.DatabaseType);
            if (dbType == DatabaseType.Unknown)
                throw new InvalidOperationException("连接的数据库类型无效。");
            var interpreter = CreateInterpreter(connection, dbType);
            interpreter.Option.IncludeBuiltinDatabases = true;
            var databases = await interpreter.GetDatabasesAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            return databases.Select(database => database.Name).Where(name => !string.IsNullOrEmpty(name))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        }, cancellationToken);

    public Task<IReadOnlyList<string>> LoadDatabaseSchemasAsync(ConnectionItem database,
        CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<string>>(async () =>
        {
            var dbType = ParseDatabaseType(database.DatabaseType);
            if (dbType == DatabaseType.Unknown || string.IsNullOrWhiteSpace(database.Database))
                throw new InvalidOperationException("请选择有效的数据库。");
            var interpreter = CreateInterpreter(database, dbType);
            // The explicit database must be accessible; never use a fallback account default.
            using var connection = interpreter.CreateConnection();
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            var schemas = await interpreter.GetDatabaseSchemasAsync(connection).WaitAsync(cancellationToken).ConfigureAwait(false);
            return schemas.Select(s => s.Name).Where(name => !string.IsNullOrEmpty(name)
                    && ConvertObjectScope.IsUserObject(dbType, name))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        }, cancellationToken);

    private static List<SchemaMappingInfo> ResolveSchemaMappings(ConvertOptions options)
    {
        if (options.SourceSchema is null && options.TargetSchema is null)
            return options.SchemaMappings.ToList();
        if (options.SourceSchema is not { } source || options.TargetSchema is not { } target)
            throw new InvalidOperationException("请同时指定源和目标 Schema。");
        return source.Length == 0 && target.Length == 0
            ? new List<SchemaMappingInfo>()
            : new List<SchemaMappingInfo> { new() { SourceSchema = source, TargetSchema = target } };
    }

    public async Task<SchemaMappingLoadResult> LoadSchemaMappingsAsync(
        ConnectionItem source,
        ConnectionItem target,
        CancellationToken cancellationToken = default)
    {
        var result = new SchemaMappingLoadResult();

        try
        {
            var sourceDbType = ParseDatabaseType(source.DatabaseType);
            var targetDbType = ParseDatabaseType(target.DatabaseType);

            if (sourceDbType == DatabaseType.Unknown || targetDbType == DatabaseType.Unknown)
            {
                result.IsSuccess = false;
                result.Message = "源/目标数据库类型无效。";
                return result;
            }

            var blockReason = sourceDbType == targetDbType ? null : GetConversionBlockReason(sourceDbType) ?? GetConversionBlockReason(targetDbType);
            if (blockReason != null)
            {
                result.IsSuccess = false;
                result.Message = blockReason;
                return result;
            }

            var sourceInterpreter = CreateInterpreter(source, sourceDbType);
            var targetInterpreter = CreateInterpreter(target, targetDbType);
            result.SourceSchemas = (await sourceInterpreter.GetDatabaseSchemasAsync()).Select(item => item.Name).ToList();
            result.TargetSchemas = (await targetInterpreter.GetDatabaseSchemasAsync()).Select(item => item.Name).ToList();
            cancellationToken.ThrowIfCancellationRequested();
            result.Mappings = sourceDbType == DatabaseType.Sqlite
                ? new List<SchemaMappingInfo>()
                : DbConverter.GetAutoMappedSchemas(result.SourceSchemas, result.TargetSchemas);
            if (result.SourceSchemas.Contains(sourceInterpreter.DefaultSchema)
                && result.TargetSchemas.Contains(targetInterpreter.DefaultSchema)
                && !result.Mappings.Any(item => item.SourceSchema == sourceInterpreter.DefaultSchema))
            {
                result.Mappings.Add(new SchemaMappingInfo
                {
                    SourceSchema = sourceDbType == DatabaseType.Sqlite ? string.Empty : sourceInterpreter.DefaultSchema,
                    TargetSchema = targetInterpreter.DefaultSchema,
                });
            }
            result.IsSuccess = true;

            return result;
        }
        catch (Exception ex)
        {
            result.IsSuccess = false;
            result.Message = $"加载 Schema 映射失败：{ex.Message}";
            return result;
        }
    }

    #region Helpers

    private static async Task ApplyVerificationAsync(
        ConvertResult result,
        DbInterpreter sourceInterpreter,
        DbInterpreter targetInterpreter,
        SchemaInfo sourceSchemaInfo,
        IReadOnlyList<SchemaMappingInfo> schemaMappings,
        ConvertVerifyMode verifyMode,
        Action<string>? onFeedback,
        CancellationToken cancellationToken)
    {
        try
        {
            Feedback(result, onFeedback, "正在校验转换结果（逐表行数/内容校验和）...");

            var verifier = new ConvertVerifier(
                sourceInterpreter,
                targetInterpreter,
                sourceSchemaInfo,
                schemaMappings,
                verifyMode,
                message => Feedback(result, onFeedback, message),
                cancellationToken);

            var tableResults = await verifier.VerifyAsync();
            result.TableVerifications.AddRange(tableResults);

            int verified = tableResults.Count(item => item.IsVerified);
            int skipped = tableResults.Count(item => item.IsSkipped);
            int failed = tableResults.Count(item => !item.IsVerified && !item.IsSkipped);
            string summary = $"数据校验完成：一致 {verified} 张，不一致 {failed} 张，跳过 {skipped} 张。";

            Feedback(result, onFeedback, summary);

            if (tableResults.Count > 0 && tableResults.All(item => item.TargetTable.Length == 0))
            {
                result.ResultType = ConvertResultType.Error;
                result.Message = $"目标库未找到本次转换的表。{summary}";
            }
            else if (tableResults.Any(item => item.SourceRows > 0) && tableResults.All(item => item.TargetRows == 0))
            {
                result.ResultType = ConvertResultType.Error;
                result.Message = $"源表包含数据，目标表仍为空。{summary}";
            }
            else if (failed > 0)
            {
                result.ResultType = ConvertResultType.Warning;
                result.Message = $"转换后发现数据差异。{summary}";
            }
            else
            {
                result.Message = $"{result.Message} {summary}";
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 校验失败不回滚已完成的转换，只标记为警告并保留完整错误日志。
            result.ResultType = ConvertResultType.Warning;
            string message = $"数据校验失败：{ex.Message}";
            Feedback(result, onFeedback, message);
            Feedback(result, onFeedback, ex.ToString());
            result.Message = message;
        }
    }

    private static bool ValidateConnections(
        ConnectionItem source,
        ConnectionItem target,
        ConvertResult result,
        out DatabaseType sourceDbType,
        out DatabaseType targetDbType)
    {
        sourceDbType = DatabaseType.Unknown;
        targetDbType = DatabaseType.Unknown;

        // 源/目标必须存在。
        if (string.IsNullOrEmpty(source.Database) || string.IsNullOrEmpty(target.Database))
        {
            result.ResultType = ConvertResultType.Error;
            result.Message = "源/目标数据库不能为空。";
            return false;
        }

        if (IsSameDatabase(source, target))
        {
            result.ResultType = ConvertResultType.Error;
            result.Message = "源数据库与目标数据库不能相同。";
            return false;
        }

        sourceDbType = ParseDatabaseType(source.DatabaseType);
        targetDbType = ParseDatabaseType(target.DatabaseType);

        if (sourceDbType == DatabaseType.Unknown || targetDbType == DatabaseType.Unknown)
        {
            result.ResultType = ConvertResultType.Error;
            result.Message = "源/目标数据库类型无效。";
            return false;
        }

        // 能力门控：未验证的数据库类型不得静默执行转换。
        var blockReason = sourceDbType == targetDbType ? null : GetConversionBlockReason(sourceDbType) ?? GetConversionBlockReason(targetDbType);
        if (blockReason != null)
        {
            result.ResultType = ConvertResultType.Error;
            result.Message = blockReason;
            return false;
        }

        return true;
    }

    private static bool ValidateConnections(
        ConnectionItem source,
        ConnectionItem target,
        ConvertPreviewResult result,
        out DatabaseType sourceDbType,
        out DatabaseType targetDbType)
    {
        sourceDbType = DatabaseType.Unknown;
        targetDbType = DatabaseType.Unknown;

        if (string.IsNullOrEmpty(source.Database) || string.IsNullOrEmpty(target.Database))
        {
            result.IsSuccess = false;
            result.ResultType = ConvertResultType.Error;
            result.Message = "源/目标数据库不能为空。";
            return false;
        }

        if (IsSameDatabase(source, target))
        {
            result.IsSuccess = false;
            result.ResultType = ConvertResultType.Error;
            result.Message = "源数据库与目标数据库不能相同。";
            return false;
        }

        sourceDbType = ParseDatabaseType(source.DatabaseType);
        targetDbType = ParseDatabaseType(target.DatabaseType);

        if (sourceDbType == DatabaseType.Unknown || targetDbType == DatabaseType.Unknown)
        {
            result.IsSuccess = false;
            result.ResultType = ConvertResultType.Error;
            result.Message = "源/目标数据库类型无效。";
            return false;
        }

        // 能力门控：未验证的数据库类型不得静默执行转换。
        var blockReason = sourceDbType == targetDbType ? null : GetConversionBlockReason(sourceDbType) ?? GetConversionBlockReason(targetDbType);
        if (blockReason != null)
        {
            result.IsSuccess = false;
            result.ResultType = ConvertResultType.Error;
            result.Message = blockReason;
            return false;
        }

        return true;
    }

    private static bool IsSameDatabase(ConnectionItem a, ConnectionItem b)
        => string.Equals(a.DatabaseType, b.DatabaseType, StringComparison.OrdinalIgnoreCase)
           && string.Equals(a.Server, b.Server, StringComparison.OrdinalIgnoreCase)
           && string.Equals(a.Port, b.Port, StringComparison.OrdinalIgnoreCase)
           && string.Equals(a.Database, b.Database, StringComparison.OrdinalIgnoreCase)
           && string.Equals(a.UserId ?? string.Empty, b.UserId ?? string.Empty, StringComparison.OrdinalIgnoreCase)
           && string.Equals(a.IntegratedSecurity ? "1" : "0", b.IntegratedSecurity ? "1" : "0", StringComparison.OrdinalIgnoreCase);

    private static GenerateScriptMode ToGenerateScriptMode(string mode)
        => mode switch
        {
            ConvertMode.Schema => GenerateScriptMode.Schema,
            ConvertMode.Data => GenerateScriptMode.Data,
            ConvertMode.SchemaAndData => GenerateScriptMode.Schema | GenerateScriptMode.Data,
            _ => GenerateScriptMode.None,
        };

    private static DbInterpreter CreateInterpreter(ConnectionItem connection, DatabaseType dbType)
    {
        var connectionInfo = ConnectionHelper.ToConnectionInfo(connection);

        var option = new DbInterpreterOption
        {
            ObjectFetchMode = DatabaseObjectFetchMode.Details,
            ScriptOutputMode = GenerateScriptOutputMode.WriteToString,
            SortObjectsByReference = true,
            GetTableAllObjects = true,
            ThrowExceptionWhenErrorOccurs = true,
            AllowSqlServerDefaultDatabaseFallback = false,
        };

        return DbInterpreterHelper.GetDbInterpreter(dbType, connectionInfo, option);
    }

    private static DatabaseType ParseDatabaseType(string databaseType)
    {
        if (Enum.TryParse<DatabaseType>(databaseType, true, out var type))
            return type;
        return DatabaseType.Unknown;
    }

    private static void Feedback(ConvertResult result, Action<string>? onFeedback, string message)
    {
        result.Logs.Add(message);
        onFeedback?.Invoke(message);
    }

    private static void Feedback(ConvertPreviewResult result, Action<string>? onFeedback, string message)
    {
        result.Logs.Add(message);
        onFeedback?.Invoke(message);
    }

    /// <summary>
    /// 转换过程反馈观察者：捕获 <see cref="DbConverter"/> 的反馈日志。
    /// </summary>
    private sealed class FeedbackObserver : IObserver<FeedbackInfo>
    {
        private readonly ConvertResult _result;
        private readonly Action<string>? _onFeedback;

        public FeedbackObserver(ConvertResult result, Action<string>? onFeedback)
        {
            _result = result;
            _onFeedback = onFeedback;
        }

        public void OnCompleted() { }

        public void OnError(Exception error)
            => Feedback(_result, _onFeedback, $"错误：{error.Message}");

        public void OnNext(FeedbackInfo value)
        {
            if (string.IsNullOrWhiteSpace(value.Message))
                return;
            Feedback(_result, _onFeedback, value.Message);
        }
    }

    /// <summary>
    /// 预览过程反馈观察者。
    /// </summary>
    private sealed class PreviewFeedbackObserver : IObserver<FeedbackInfo>
    {
        private readonly ConvertPreviewResult _result;
        private readonly Action<string>? _onFeedback;

        public PreviewFeedbackObserver(ConvertPreviewResult result, Action<string>? onFeedback)
        {
            _result = result;
            _onFeedback = onFeedback;
        }

        public void OnCompleted() { }

        public void OnError(Exception error)
            => Feedback(_result, _onFeedback, $"错误：{error.Message}");

        public void OnNext(FeedbackInfo value)
        {
            if (string.IsNullOrWhiteSpace(value.Message))
                return;
            Feedback(_result, _onFeedback, value.Message);
        }
    }

    #endregion
}
