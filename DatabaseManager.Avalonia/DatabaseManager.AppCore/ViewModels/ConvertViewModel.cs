using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Common;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;

namespace DatabaseManager.AppCore.ViewModels;

/// <summary>
/// 数据库转换 ViewModel（阶段 4）。
/// 跨库结构/数据转换：选择源/目标连接、转换模式与选项，执行转换并展示反馈日志。
/// 支持：Schema 预览（翻译目标结构供编辑）与 Schema 映射。
/// 执行经任务中心登记（可脱离本窗口观测/取消）。
/// </summary>
public partial class ConvertViewModel : ToolViewModelBase
{
    private readonly IDbConnectionService _connectionService;
    private readonly IConvertService _convertService;
    private readonly ITaskCenterService _taskCenter;
    private TaskRun? _currentRun;
    private bool _schemaMappingsLoaded;
    private SchemaInfo? _previewSchema;
    private string _previewPreflightSummary = string.Empty;
    private ConnectionItem? _previewTarget;
    private int _previewGeneration;
    private CancellationTokenSource? _previewRenderDelay;
    private string _originalPreviewSql = "";
    private List<SchemaMappingInfo> _previewMappings = new();

    /// <summary>全部已保存连接（源/目标下拉共用）。</summary>
    public ObservableCollection<ConnectionItem> Connections { get; } = new();

    /// <summary>可用的转换模式。</summary>
    public IReadOnlyList<ConvertModeOption> Modes { get; }

    /// <summary>Schema 映射列表（源 Schema → 目标 Schema）。</summary>
    public ObservableCollection<SchemaMappingItem> SchemaMappings { get; } = new();

    /// <summary>Schema 预览表集合（预览后填充）。</summary>
    public ObservableCollection<SchemaPreviewTable> PreviewTables { get; } = new();

    [ObservableProperty]
    private ConnectionItem? _sourceConnection;

    [ObservableProperty]
    private ConnectionItem? _targetConnection;

    [ObservableProperty]
    private ConvertModeOption? _selectedMode;

    [ObservableProperty]
    private bool _useTransaction;

    [ObservableProperty]
    private bool _bulkCopy;

    [ObservableProperty]
    private bool _continueWhenErrorOccurs;

    [ObservableProperty]
    private bool _createSchemaIfNotExists;

    [ObservableProperty]
    private bool _verifyAfterConvert = true;

    [ObservableProperty]
    private bool _needPreview;

    [ObservableProperty]
    private bool _isPreviewing;

    /// <summary>是否正在执行转换（用于关闭窗口时的未完成确认）。</summary>
    [ObservableProperty]
    private bool _isConverting;

    [ObservableProperty]
    private bool _hasPreview;

    [ObservableProperty]
    private string _previewSql = string.Empty;

    [ObservableProperty]
    private string _previewMessage = "尚未生成预览。选好源库、目标库和对象后，点击「生成预览」。";

    [ObservableProperty]
    private SchemaPreviewTable? _selectedPreviewTable;

    public ConvertViewModel(IDbConnectionService connectionService, IConvertService convertService, ITaskCenterService taskCenter)
    {
        _connectionService = connectionService;
        _convertService = convertService;
        _taskCenter = taskCenter;
        SourceEndpoint = new ConvertEndpointChoice(convertService);
        TargetEndpoint = new ConvertEndpointChoice(convertService);
        SourceEndpoint.ScopeChanged += OnSourceScopeChanged;
        TargetEndpoint.ScopeChanged += ResetSchemaMappings;
        TargetEndpoint.ScopeChanged += NotifyOptionCapabilities;

        Modes = new[]
        {
            new ConvertModeOption(ConvertMode.Schema, "仅结构 (Schema)"),
            new ConvertModeOption(ConvertMode.Data, "仅数据 (Data)"),
            new ConvertModeOption(ConvertMode.SchemaAndData, "结构 + 数据"),
        };

        foreach (var kind in ObjectKinds) kind.PropertyChanged += ObjectSelectionChanged;
        SelectedMode = Modes.Last();
    }

    /// <summary>加载已保存的连接并刷新源/目标选择。</summary>
    public Task<bool> RefreshConnectionsAsync(CancellationToken cancellationToken = default)
    {
        var previousSourceId = SourceConnection?.Id;
        var previousTargetId = TargetConnection?.Id;

        return RefreshConnectionListAsync(_connectionService, Connections, () =>
        {
            SourceConnection = previousSourceId is null ? null : FindConnection(previousSourceId);
            TargetConnection = previousTargetId is null ? null : FindConnection(previousTargetId);
        }, cancellationToken);
    }

    private ConnectionItem? FindConnection(string? id)
        => Connections.FirstOrDefault(c => c.Id == id);

    partial void OnSourceConnectionChanged(ConnectionItem? oldValue, ConnectionItem? newValue)
    {
        SourceEndpoint.SetProfile(newValue);
        NotifyOptionCapabilities();
    }

    partial void OnTargetConnectionChanged(ConnectionItem? oldValue, ConnectionItem? newValue)
    {
        TargetEndpoint.SetProfile(newValue);
    }

    private static DatabaseType ConnectionType(ConnectionItem? connection) =>
        Enum.TryParse<DatabaseType>(connection?.DatabaseType, ignoreCase: true, out var type) ? type : DatabaseType.Unknown;
    public bool CanUseBulkCopy => CanVerifyAfterConvert && (ConnectionType(TargetConnection) is
        DatabaseType.SqlServer or DatabaseType.MySql or DatabaseType.Postgres or DatabaseType.Oracle ||
        ConnectionType(TargetConnection) == DatabaseType.Sqlite && ConnectionType(SourceConnection) == DatabaseType.Sqlite);
    public bool CanVerifyAfterConvert => SelectedMode?.Value is ConvertMode.Data or ConvertMode.SchemaAndData;
    public bool CanContinueOnObjectError => !IsDataOnly && !UseTransaction;
    public bool CanCreateTargetSchema => !IsDataOnly && UseAdvancedSchemaMappings &&
        ConnectionType(TargetConnection) is DatabaseType.SqlServer or DatabaseType.Postgres or DatabaseType.KingbaseES;

    partial void OnUseTransactionChanged(bool value) => OnPropertyChanged(nameof(CanContinueOnObjectError));

    private void NotifyOptionCapabilities()
    {
        OnPropertyChanged(nameof(CanUseBulkCopy));
        OnPropertyChanged(nameof(CanVerifyAfterConvert));
        OnPropertyChanged(nameof(CanContinueOnObjectError));
        OnPropertyChanged(nameof(CanCreateTargetSchema));
    }

    private void ResetSchemaMappings()
    {
        _schemaMappingsLoaded = false;
        SchemaMappings.Clear();
        InvalidatePreview();
    }

    public Task EnsureSchemaMappingsLoadedAsync()
        => _schemaMappingsLoaded ? Task.CompletedTask : LoadSchemaMappingsCommand.ExecuteAsync(null);

    /// <summary>加载 Schema 映射（自动映射 + 可编辑）。</summary>
    [RelayCommand]
    private async Task LoadSchemaMappingsAsync(CancellationToken cancellationToken)
    {
        if (IsBusy || !UseAdvancedSchemaMappings || !TryGetEndpoints(out var source, out var target))
            return;

        IsBusy = true;
        StatusMessage = string.Empty;

        try
        {
            var result = await _convertService.LoadSchemaMappingsAsync(source, target, cancellationToken);

            if (!result.IsSuccess)
            {
                StatusMessage = result.Message;
                return;
            }

            SchemaMappings.Clear();
            foreach (var mapping in result.Mappings)
            {
                SchemaMappings.Add(new SchemaMappingItem
                {
                    SourceSchema = mapping.SourceSchema,
                    TargetSchema = mapping.TargetSchema,
                });
            }

            _schemaMappingsLoaded = true;
            StatusMessage = $"已加载 Schema 映射：{SchemaMappings.Count} 条（源库 {result.SourceSchemas.Count} 个 Schema / 目标库 {result.TargetSchemas.Count} 个 Schema）。";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            StatusMessage = "已取消加载 Schema 映射。";
        }
        catch (Exception ex)
        {
            StatusMessage = $"加载 Schema 映射失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>新增一条空白 Schema 映射。</summary>
    [RelayCommand]
    private void AddSchemaMapping()
    {
        _schemaMappingsLoaded = true;
        SchemaMappings.Add(new SchemaMappingItem());
        StatusMessage = $"当前有 {SchemaMappings.Count} 条 Schema 映射。";
    }

    /// <summary>移除指定 Schema 映射。</summary>
    [RelayCommand]
    private void RemoveSchemaMapping(SchemaMappingItem? item)
    {
        if (item is not null && SchemaMappings.Remove(item))
        {
            StatusMessage = $"当前有 {SchemaMappings.Count} 条 Schema 映射。";
        }
    }

    /// <summary>防止重复预览的守卫（已成功执行过预览，即使 0 表也不再重复触发）。</summary>
    private bool _previewCompleted;

    partial void OnCreateSchemaIfNotExistsChanged(bool value) => InvalidatePreview();

    public void InvalidatePreviewIfMappingsChanged()
    {
        var current = GetSchemaMappings();
        if (!current.Select(m => (m.SourceSchema, m.TargetSchema))
                .SequenceEqual(_previewMappings.Select(m => (m.SourceSchema, m.TargetSchema))))
        {
            InvalidatePreview();
        }
    }

    private void InvalidatePreview()
    {
        _previewGeneration++;
        CancelPendingPreviewRender();
        _originalPreviewSql = "";
        _previewCompleted = false;
        _previewSchema = null;
        _previewPreflightSummary = string.Empty;
        _previewTarget = null;
        foreach (var column in PreviewTables.SelectMany(table => table.Columns))
            column.PropertyChanged -= OnPreviewColumnChanged;
        HasPreview = false;
        PreviewSql = string.Empty;
        PreviewMessage = IsDataOnly ? "仅数据模式没有结构预览。请选择「仅结构」或「结构 + 数据」。"
            : "尚未生成预览。选好源库、目标库和对象后，点击「生成预览」。";
        PreviewTables.Clear();
        SelectedPreviewTable = null;
    }

    /// <summary>生成转换预览（目标 Schema 结构，不执行转换）。</summary>
    [RelayCommand]
    private async Task PreviewAsync(CancellationToken cancellationToken)
    {
        if (IsBusy) return;
        if (!TryGetEndpoints(out var source, out var target))
        {
            PreviewMessage = StatusMessage;
            return;
        }
        if (IsDataOnly)
        {
            PreviewMessage = StatusMessage = "仅数据模式没有结构预览。请选择「仅结构」或「结构 + 数据」。";
            return;
        }
        if (!ValidateSchemaMappings() || !ValidateObjectScope())
        {
            PreviewMessage = StatusMessage;
            return;
        }

        IsBusy = true;
        IsPreviewing = true;
        StatusMessage = string.Empty;
        InvalidatePreview();
        var generation = _previewGeneration;
        PreviewMessage = "正在生成 Schema 预览...";

        // 预览在后台线程执行：Progress 在创建时捕获 UI 上下文，逐条封送回 UI 线程实时追加日志。
        IProgress<string> logProgress = new Progress<string>(AppendLog);
        void CollectFeedback(string message) => logProgress.Report(message);

        try
        {
            var options = BuildOptions();
            options.NeedPreview = true;

            _previewMappings = GetSchemaMappings();
            AppendLog("正在生成 Schema 预览...");
            var result = await _convertService.PreviewAsync(
                source,
                target,
                options,
                CollectFeedback,
                cancellationToken);

            if (generation != _previewGeneration) return;
            cancellationToken.ThrowIfCancellationRequested();
            if (result.IsCanceled) throw new OperationCanceledException(cancellationToken);
            if (!result.IsSuccess)
            {
                // 错误详情只写入转换日志（保持多行可读），状态栏只给简短提示，避免单独占据一块面板。
                StatusMessage = "生成预览失败，详见转换日志。";
                PreviewMessage = StatusMessage;
                if (!result.Logs.Contains(result.Message))
                    AppendLog(result.Message);
                return;
            }

            _previewSchema = result.TranslatedSchemaInfo;
            _previewPreflightSummary = result.TargetPreflightSummary;
            _previewTarget = target.Clone();
            PopulatePreviewTables(_previewSchema);
            SelectedPreviewTable = PreviewTables.FirstOrDefault();
            PreviewSql = _originalPreviewSql = result.TargetSql;
            PreviewMessage = PreviewTables.Count == 0
                ? "本次未选择表，请查看「目标 SQL」。预览不会写入目标库。"
                : "可编辑目标列定义；目标 SQL 随修改更新，列名不可修改。";
            AddPreflightSummary();
            // 即使 0 表也标记为预览成功（避免 NeedPreview 分支重复触发形成死循环）。
            _previewCompleted = true;
            HasPreview = true;
            StatusMessage = _previewPreflightSummary.Length > 0 ? _previewPreflightSummary : PreviewTables.Count == 0
                ? "已生成所选对象的结构预览；此范围没有表列可编辑。"
                : result.Message;
        }
        catch (OperationCanceledException)
        {
            if (generation != _previewGeneration) return;
            InvalidatePreview();
            StatusMessage = PreviewMessage = "已取消 Schema 预览。";
        }
        catch (Exception ex)
        {
            if (generation != _previewGeneration) return;
            StatusMessage = "生成预览失败，详见转换日志。";
            PreviewMessage = StatusMessage;
            AppendLog(ex.ToString());
        }
        finally
        {
            IsPreviewing = false;
            IsBusy = false;
        }
    }

    private void OnPreviewColumnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_previewTarget is not { } target || !HasPreview) return;
        CancelPendingPreviewRender();
        if (SynchronizationContext.Current is null)
        {
            UpdateEditedPreview(target, out _);
            return;
        }

        // Don't render an entire migration script for every keystroke, or leave
        // the old SQL visible while a draft has changed.
        PreviewSql = "";
        PreviewMessage = "正在检查修改并更新目标 SQL…";
        var delay = new CancellationTokenSource();
        _previewRenderDelay = delay;
        _ = RenderPreviewAfterPauseAsync(delay, target, _previewGeneration);
    }

    private void CancelPendingPreviewRender()
    {
        var pending = _previewRenderDelay;
        _previewRenderDelay = null;
        pending?.Cancel();
    }

    private async Task RenderPreviewAfterPauseAsync(CancellationTokenSource delay, ConnectionItem target, int generation)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(180), delay.Token);
            if (ReferenceEquals(delay, _previewRenderDelay) && generation == _previewGeneration)
                UpdateEditedPreview(target, out _);
        }
        catch (OperationCanceledException) when (delay.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(delay, _previewRenderDelay))
                _previewRenderDelay = null;
            delay.Dispose();
        }
    }

    // UI updates and Execute use the same renderer/validation. If a pending cell contains
    // invalid text, never carry forward a previously valid SQL or an older schema.
    private bool TryBuildEditedTargetSchema(ConnectionItem target, out SchemaInfo? schemaInfo)
    {
        CancelPendingPreviewRender();
        if (UpdateEditedPreview(target, out schemaInfo)) return true;
        StatusMessage = PreviewMessage;
        return false;
    }

    private bool UpdateEditedPreview(ConnectionItem target, out SchemaInfo? schemaInfo)
    {
        schemaInfo = null;
        if (_previewSchema is null) return true;

        try
        {
            var plan = SchemaInfoHelper.Clone(_previewSchema);
            var edits = PreviewTables.SelectMany(table => table.Columns)
                .ToDictionary(edit => (edit.SourceColumn.Schema, edit.SourceColumn.TableName, edit.Name));
            bool changed = false;
            foreach (var column in plan.TableColumns)
            {
                if (!edits.TryGetValue((column.Schema, column.TableName, column.Name), out var edit))
                    continue;

                var original = edit.SourceColumn;
                var identity = string.Join(".", new[] { column.Schema, column.TableName, column.Name }
                    .Where(value => !string.IsNullOrEmpty(value)));
                if (!TryReadPreviewInteger(edit.MaxLengthText, out var length)
                    || !TryReadPreviewInteger(edit.PrecisionText, out var precision)
                    || !TryReadPreviewInteger(edit.ScaleText, out var scale))
                    return SetInvalidPreview($"{identity}：长度、精度和小数位应为整数，留空表示采用默认值。");

                var type = edit.DataType?.Trim() ?? "";
                var defaultValue = string.IsNullOrWhiteSpace(edit.DefaultValue) ? null : edit.DefaultValue.Trim();
                if (string.Equals(type, original.DataType?.Trim() ?? "", StringComparison.Ordinal)
                    && length == original.MaxLength && precision == original.Precision && scale == original.Scale
                    && string.Equals(defaultValue, string.IsNullOrWhiteSpace(original.DefaultValue) ? null : original.DefaultValue.Trim(),
                        StringComparison.Ordinal))
                    continue;

                if (type.Length == 0 && !string.IsNullOrWhiteSpace(original.DataType))
                    return SetInvalidPreview($"{identity}：目标数据类型不能为空。");

                column.DataType = string.Equals(type, original.DataType?.Trim() ?? "", StringComparison.Ordinal)
                    ? original.DataType : type;
                column.MaxLength = length;
                column.Precision = precision;
                column.Scale = scale;
                if (!string.Equals(defaultValue, string.IsNullOrWhiteSpace(original.DefaultValue) ? null : original.DefaultValue.Trim(),
                    StringComparison.Ordinal))
                {
                    column.DefaultValue = defaultValue;
                    // A manual override is target SQL, not source catalog literal metadata.
                    column.UseRawDefaultExpression = true;
                }

                if (_convertService.ValidatePreviewColumnEdit(target, original, column) is { } error)
                    return SetInvalidPreview($"{identity}：{error}");

                changed = true;
            }

            PreviewSql = changed ? _convertService.RenderPreviewSql(target, plan) : _originalPreviewSql;
            PreviewMessage = PreviewTables.Count == 0
                ? "本次未选择表，请查看「目标 SQL」。预览不会写入目标库。"
                : changed ? "目标 SQL 已按当前编辑更新；预览不会写入目标库。"
                    : "可编辑目标列定义；目标 SQL 随修改更新，列名不可修改。";
            AddPreflightSummary();
            schemaInfo = plan;
            return true;
        }
        catch (Exception ex)
        {
            return SetInvalidPreview($"无法生成目标 SQL：{ex.Message}");
        }
    }

    private void AddPreflightSummary()
    {
        if (_previewPreflightSummary.Length > 0)
            PreviewMessage = $"{_previewPreflightSummary} {PreviewMessage}";
    }

    private bool SetInvalidPreview(string message)
    {
        PreviewSql = string.Empty;
        PreviewMessage = message;
        return false;
    }

    private static bool TryReadPreviewInteger(string? text, out long? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)) return false;
        parsed = number;
        return true;
    }

    /// <summary>填充预览表集合（从翻译后的 SchemaInfo）。</summary>
    private void PopulatePreviewTables(SchemaInfo? schemaInfo)
    {
        PreviewTables.Clear();

        if (schemaInfo is null)
            return;

        foreach (var table in schemaInfo.Tables)
        {
            var previewTable = new SchemaPreviewTable
            {
                Schema = table.Schema ?? string.Empty,
                Name = table.Name,
            };

            var columns = schemaInfo.TableColumns
                .Where(c => c.TableName == table.Name && c.Schema == table.Schema)
                .OrderBy(c => c.Order)
                .ToList();

            foreach (var column in columns)
            {
                var previewColumn = new SchemaPreviewColumn
                {
                    Name = column.Name,
                    DataType = column.DataType ?? string.Empty,
                    MaxLengthText = column.MaxLength?.ToString(CultureInfo.InvariantCulture) ?? "",
                    PrecisionText = column.Precision?.ToString(CultureInfo.InvariantCulture) ?? "",
                    ScaleText = column.Scale?.ToString(CultureInfo.InvariantCulture) ?? "",
                    DefaultValue = column.DefaultValue ?? string.Empty,
                    SourceColumn = column,
                };
                previewColumn.PropertyChanged += OnPreviewColumnChanged;
                previewTable.Columns.Add(previewColumn);
            }

            PreviewTables.Add(previewTable);
        }
    }

    /// <summary>请求取消正在执行的转换（经任务中心令牌）。</summary>
    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void CancelExecute()
    {
        CancelConnectionRefresh();
        LoadSourceObjectsCommand.Cancel();
        LoadSchemaMappingsCommand.Cancel();
        PreviewCommand.Cancel();
        if (_currentRun is not { State: TaskRunState.Running } run)
        {
            return;
        }

        StatusMessage = "正在取消转换...";
        _taskCenter.Cancel(run.Id);
    }

    protected override void OnBusyChanged()
    {
        CancelExecuteCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanPreviewSchema));
    }

    /// <summary>执行转换（若勾选预览，则先执行预览 → 编辑 → 确认后再转换）。</summary>
    [RelayCommand]
    private async Task ExecuteAsync()
    {
        if (SelectedMode is null)
        {
            StatusMessage = "请选择转换模式。";
            return;
        }

        if (IsBusy || !TryGetEndpoints(out var source, out var target) || !ValidateSchemaMappings() || !ValidateObjectScope())
            return;

        InvalidatePreviewIfMappingsChanged();
        if (NeedPreview && SelectedMode.Value != ConvertMode.Data && !_previewCompleted)
        {
            await PreviewCommand.ExecuteAsync(null);
            return;
        }

        if (!TryBuildEditedTargetSchema(target, out var editedSchema))
            return;

        IsBusy = true;
        StatusMessage = string.Empty;
        Logs.Clear();

        var mode = SelectedMode.Value;
        var sourceDescription = DescribeScope(source, CurrentSourceSchema);
        var targetDescription = DescribeScope(target, CurrentTargetSchema);
        var modeName = SelectedMode.DisplayName;

        var options = BuildOptions();
        options.NeedPreview = false;

        // 经任务中心登记：窗口中途关闭后任务仍可观测/取消。
        IsConverting = true;
        _currentRun = _taskCenter.Run($"转换 {sourceDescription} → {targetDescription}（{modeName}）", "转换", async (run, ct) =>
        {
            try
            {
                // 转换过程反馈在后台线程触发：Progress 封送回 UI 线程实时刷入 Logs，
                // 同时经 run.Report 封送进任务中心的任务日志。
                IProgress<string> logProgress = new Progress<string>(AppendLog);
                void CollectFeedback(string message)
                {
                    logProgress.Report(message);
                    run.Report(message);
                }

                AppendLog($"源：{sourceDescription}");
                AppendLog($"目标：{targetDescription}");
                AppendLog($"模式：{modeName}");
                if (editedSchema is not null)
                {
                    AppendLog("基于 Schema 预览编辑后的目标结构执行转换。");
                }
                AppendLog("开始转换...");

                var result = await _convertService.ConvertAsync(
                    source,
                    target,
                    mode,
                    options,
                    CollectFeedback,
                    editedSchema,
                    ct);

                if (result.IsCanceled)
                {
                    StatusMessage = result.Message;
                    run.ResultSummary = result.Message;
                    AppendLog(StatusMessage);
                    throw new OperationCanceledException(ct);
                }

                if (result.ResultType == ConvertResultType.Error)
                {
                    if (result.RequiresNewPreview)
                    {
                        InvalidatePreview();
                        NeedPreview = true;
                        PreviewMessage = "旧预览已失效。请重新生成并核对预览；本次未写入目标。";
                    }
                    throw new InvalidOperationException(result.Message);
                }

                StatusMessage = result.ResultType == ConvertResultType.Warning ? $"有警告：{result.Message}" : result.Message;
                AppendLog(StatusMessage);
                run.ResultSummary = StatusMessage;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                StatusMessage = NeedPreview && !HasPreview && editedSchema is not null
                    ? PreviewMessage : "转换失败，目标库写入状态和错误原因见日志。";
                AppendLog($"错误：{ex.Message}");
                throw;
            }
            finally
            {
                _currentRun = null;
                IsBusy = false;
                IsConverting = false;
            }
        });
    }

    private ConvertOptions BuildOptions()
    {
        return new ConvertOptions
        {
            ExecuteScriptOnTargetServer = true,
            UseTransaction = UseTransaction,
            BulkCopy = CanUseBulkCopy && BulkCopy,
            ContinueWhenErrorOccurs = CanContinueOnObjectError && ContinueWhenErrorOccurs,
            CreateSchemaIfNotExists = CanCreateTargetSchema && CreateSchemaIfNotExists,
            VerifyMode = CanVerifyAfterConvert && VerifyAfterConvert ? ConvertVerifyMode.Checksum : ConvertVerifyMode.None,
            NeedPreview = NeedPreview,
            ObjectSelection = CaptureObjectSelection(),
            SourceSchema = CurrentSourceSchema,
            TargetSchema = CurrentTargetSchema,
            SchemaMappings = UseAdvancedSchemaMappings ? GetSchemaMappings() : new(),
        };
    }

    private List<SchemaMappingInfo> GetSchemaMappings()
        => SchemaMappings
            .Where(m => !string.IsNullOrWhiteSpace(m.TargetSchema))
            .Select(m => new SchemaMappingInfo
            {
                SourceSchema = m.SourceSchema?.Trim() ?? string.Empty,
                TargetSchema = m.TargetSchema.Trim(),
            })
            .ToList();

    private bool ValidateSchemaMappings()
    {
        if (!UseAdvancedSchemaMappings) return true;
        if (SchemaMappings.Any(m => !string.IsNullOrWhiteSpace(m.SourceSchema) && string.IsNullOrWhiteSpace(m.TargetSchema)))
        {
            StatusMessage = "请为每个已填写的源 Schema 指定目标 Schema。";
            return false;
        }

        if (GetSchemaMappings().GroupBy(m => m.SourceSchema).Any(group => group.Count() > 1))
        {
            StatusMessage = "同一个源 Schema 只能配置一条映射。";
            return false;
        }

        return true;
    }
}

/// <summary>转换模式下拉选项。</summary>
public sealed record ConvertModeOption(string Value, string DisplayName);

/// <summary>可编辑的 Schema 映射项。</summary>
public class SchemaMappingItem : ObservableObject
{
    private string _sourceSchema = string.Empty;
    private string _targetSchema = string.Empty;

    /// <summary>源 Schema。</summary>
    public string SourceSchema
    {
        get => _sourceSchema;
        set => SetProperty(ref _sourceSchema, value);
    }

    /// <summary>目标 Schema。</summary>
    public string TargetSchema
    {
        get => _targetSchema;
        set => SetProperty(ref _targetSchema, value);
    }
}
