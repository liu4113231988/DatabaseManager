using System.Collections.ObjectModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DatabaseManager.AppCore.Common;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;

namespace DatabaseManager.AppCore.ViewModels;

/// <summary>
/// 查询标签页 ViewModel（对齐 DBeaver 多标签设计）。
/// 每个标签页拥有独立的 SQL 编辑器、执行状态和结果集。
/// 结果集为单表简单 SELECT 时支持内联编辑（增删改，经 IDataEditService 保存）。
/// </summary>
public partial class QueryTabViewModel : ViewModelBase
{
    private readonly IQueryService _queryService;
    private readonly IDataEditService? _editService;
    private readonly IQueryHistoryService? _historyService;
    private static int _tabCounter = 0;

    [ObservableProperty]
    private string _title = "查询";

    private string _sqlText = string.Empty;

    /// <summary>SQL 文本（带修改跟踪）。</summary>
    public string SqlText
    {
        get => _sqlText;
        set
        {
            if (SetProperty(ref _sqlText, value))
            {
                // 当用户修改 SQL 时标记为已修改
                IsModified = true;
                // 更新标题显示修改状态
                UpdateTitleWithModifiedMark();
            }
        }
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelExecutionCommand))]
    private bool _isExecuting;

    /// <summary>当前查询的命令超时秒数。默认一分钟，避免误执行后长时间无反馈。</summary>
    [ObservableProperty]
    private int _commandTimeoutSeconds = 60;

    /// <summary>是否对可能写入或变更结构的 SQL 显示确认。每个查询标签可独立配置。</summary>
    [ObservableProperty]
    private bool _dangerousSqlConfirmationEnabled = true;

    /// <summary>最近一次 SQL 错误所在行；无法从驱动消息解析时为空。</summary>
    [ObservableProperty]
    private int? _lastErrorLine;

    private bool _closed;
    private CancellationTokenSource? _executionCts;

    // A confirmation dialog or an uncooperative driver may finish after the tab is gone.
    public void MarkClosed()
    {
        _closed = true;
        _resultVersion++;
        _snapshotApplyVersion++;
        CancelExecutionForClose();
    }
    private bool _isConfirmingExecution;
    internal bool RequiresTargetReselection { get; private set; }

    /// <summary>由 UI 注入的危险 SQL 执行确认回调。</summary>
    public Func<string, string, string, Task<bool>>? RequestDangerousExecution { get; set; }
    public Func<string, string, Task<bool>>? RequestIndependentSave { get; set; }
    internal Func<string, bool>? IsProductionConnection { get; set; }

    [ObservableProperty]
    private string _statusMessage = "就绪";

    [ObservableProperty]
    private bool _hasResult;

    [ObservableProperty]
    private bool _showNoResult = true;

    [ObservableProperty]
    private string _connectionName = string.Empty;

    partial void OnConnectionNameChanged(string value)
    {
        if (_resultContext is not null || IsExecuting)
        {
            InvalidateResultContext();
            ResetEditingState();
            if (IsExecuting)
                _executionCts?.Cancel();
        }
    }

    public ObservableCollection<string> AvailableDatabases { get; } = new();

    /// <summary>标签独立的执行上下文；已有结果不会随切库成为新库的可编辑数据。</summary>
    private string _databaseName = string.Empty;

    public string DatabaseName
    {
        get => _databaseName;
        set
        {
            if (value is null || value == _databaseName) return;
            if (IsExecuting || IsSavingChanges || HasPendingChanges
                || (_queryService.IsTransactionActive(ConnectionName) && (!string.IsNullOrEmpty(_databaseName) || HasResult)))
            {
                StatusMessage = "请先完成执行、保存或还原修改，并提交或回滚事务后再切换数据库。";
                OnPropertyChanged();
                return;
            }
            if (SetProperty(ref _databaseName, value))
            {
                InvalidateResultContext();
                ResetEditingState();
                EditReadOnlyReason = "数据库已切换，请重新执行查询后编辑结果。";
            }
        }
    }

    [ObservableProperty]
    private bool _isModified;

    /// <summary>多个标签共用同一连接且该连接处于手动事务中（提交/回滚会影响所有关联标签）。</summary>
    [ObservableProperty]
    private bool _isSharedTransaction;

    /// <summary>原始标题（不含修改标记）。</summary>
    private string _baseTitle = "查询";

    private readonly List<QueryResultRow> _allRows = new();
    // 与 _allRows 同步维护的成员集合，用于单元格编辑时 O(1) 判定行是否属于当前结果集。
    private readonly HashSet<QueryResultRow> _allRowSet = new();
    private int _pendingAddedCount;
    private int _pendingModifiedCount;

    // 视图层：筛选/排序后的可见行（未启用时与 _allRows 同序）。
    private readonly List<QueryResultRow> _viewRows = new();

    /// <summary>全部可见结果行（筛选/排序后；不受分页限制，供"复制全部"使用）。</summary>
    public IReadOnlyList<QueryResultRow> AllRows => _viewRows;
    private readonly List<GridFilterCondition> _activeFilters = new();
    private int _sortColumnIndex = -1;
    private bool _sortDescending;
    private CancellationTokenSource? _viewRefreshCts;
    private int _viewRefreshVersion;
    /// <summary>超过该行数时，筛选/排序视图在后台线程计算，避免大结果集阻塞 UI。</summary>
    private const int AsyncViewThreshold = 2000;
    private int _serverSortColumnIndex = -1;
    private bool _serverSortDescending;

    /// <summary>查询结果列名（批量替换，避免逐列触发 DataGrid 列重建）。</summary>
    public RangeObservableCollection<string> Columns { get; } = new();

    /// <summary>一次性替换列名；列未变化时保持引用与集合不变，避免无意义的 UI 重建。</summary>
    private void ReplaceColumns(IReadOnlyList<string> columns)
    {
        if (ColumnsMatch(columns)) return;
        Columns.ReplaceRange(columns);
    }
    public DataTableInfo? EditableTable => _editableTableInfo;
    public string SourceColumnName(string displayName) => _columnAliasByDisplay.TryGetValue(displayName, out var source) ? source : displayName;
    public void ApplyCellValue(QueryResultRow row, int column, string value)
    {
        if (IsSavingChanges || IsExecuting || !IsColumnEditable(column)
            || row.State == DataRowState.Deleted || !_allRowSet.Contains(row)
            || string.Equals(row[column], value, StringComparison.Ordinal))
            return;

        var previousState = row.State;
        row.SetValue(column, value);
        AdjustPendingRowState(previousState, row.State);
        UpdatePendingChangeState();
        if (_sortColumnIndex == column || _activeFilters.Any(f => f.ColumnIndex == column))
            RefreshView();
    }

    public void ApplyFormValues(QueryResultRow row, IReadOnlyList<string?> values, IReadOnlyCollection<int>? editedIndexes = null)
    {
        if (!IsResultEditable || IsSavingChanges || IsExecuting || !_allRowSet.Contains(row)) return;
        var previousState = row.State;
        for (int i = 0; i < Columns.Count && i < values.Count; i++)
        {
            if (editedIndexes is not null && !editedIndexes.Contains(i)) continue;
            if (IsColumnEditable(i)) row.SetValue(i, values[i]);
        }
        AdjustPendingRowState(previousState, row.State);
        UpdatePendingChangeState();
        RefreshPage();
    }
    public int ReplaceValues(int columnIndex, string find, string replacement, bool apply)
    {
        if (!IsResultEditable || IsSavingChanges || IsExecuting || !IsColumnEditable(columnIndex) || string.IsNullOrEmpty(find)) return 0;
        int count = 0;
        foreach (var row in _viewRows.ToArray())
        {
            string? value = row[columnIndex];
            if (value?.Contains(find, StringComparison.Ordinal) != true) continue;
            count++;
            if (apply) row.SetValue(columnIndex, value.Replace(find, replacement, StringComparison.Ordinal));
        }
        if (apply) { RecalculatePendingChanges(); RefreshPage(); StatusMessage = $"已替换 {count} 行；点击保存才会写入数据库。"; }
        return count;
    }

    public ObservableCollection<ResultSnapshot> ResultSnapshots { get; } = new();
    [ObservableProperty]
    private ResultSnapshot? _selectedResultSnapshot;
    private bool _loadingResults;

    partial void OnSelectedResultSnapshotChanged(ResultSnapshot? value)
    {
        if (_loadingResults || value is null) return;
        if (HasPendingChanges || IsSavingChanges || IsExecuting)
        {
            StatusMessage = "请先保存或还原编辑后再切换结果。";
            _loadingResults = true;
            SelectedResultSnapshot = _displayedSnapshot;
            _loadingResults = false;
            return;
        }
        _displayedSnapshot = value;
        InvalidateResultContext();
        ResetEditingState();
        ApplyResult(value.Result);
        EditReadOnlyReason = "结果快照只读。";
    }

    private ResultSnapshot? _displayedSnapshot;
    private int _snapshotApplyVersion;

    [RelayCommand]
    private async Task PinResultAsync()
    {
        if (!HasResult || HasPendingChanges || IsSavingChanges || IsExecuting) return;
        if (ResultSnapshots.Count(s => s.IsPinned) >= 3)
        {
            StatusMessage = "最多固定 3 个结果快照，请先移除一个。";
            return;
        }
        string[] columns = Columns.ToArray();
        int version = _snapshotApplyVersion;
        var rows = CaptureResultValues();
        // 小结果集同步完成（保持命令即时性），大结果集深拷贝到线程池。
        var snapshotRows = rows.Length > AsyncViewThreshold
            ? await Task.Run(() => BuildPinnedRows(rows, columns.Length))
            : BuildPinnedRows(rows, columns.Length);
        if (version != _snapshotApplyVersion) return;
        var result = new QueryResult
        {
            Columns = columns,
            Rows = snapshotRows.Values,
            NullCellsByRow = snapshotRows.Nulls,
            RowCount = rows.Length,
        };
        ResultSnapshots.Add(new ResultSnapshot($"固定 {DateTime.Now:HH:mm:ss}", result, true));
        StatusMessage = "已固定独立快照，可切换结果或浮动窗口进行对照。";
    }

    private ReadOnlyMemory<object?>[] CaptureResultValues()
        => _allRows.Select(row => row.CaptureValues()).ToArray();

    private static (IReadOnlyList<string>[] Values, System.Collections.BitArray?[] Nulls)
        BuildPinnedRows(ReadOnlyMemory<object?>[] rows, int columnCount)
    {
        var result = new IReadOnlyList<string>[rows.Length];
        var nulls = new System.Collections.BitArray?[rows.Length];
        for (int r = 0; r < rows.Length; r++)
        {
            var row = rows[r].Span;
            var values = new string[columnCount];
            for (int c = 0; c < columnCount; c++)
            {
                if (row[c] is null) (nulls[r] ??= new System.Collections.BitArray(columnCount))[c] = true;
                values[c] = row[c]?.ToString() ?? string.Empty;
            }
            result[r] = values;
        }
        return (result, nulls);
    }

    [RelayCommand]
    private void RemovePinnedResults()
    {
        if (HasPendingChanges || IsSavingChanges || IsExecuting) return;
        foreach (var item in ResultSnapshots.Where(s => s.IsPinned).ToArray()) ResultSnapshots.Remove(item);
        SelectedResultSnapshot = ResultSnapshots.FirstOrDefault();
    }

    private async Task LoadResultSetsAsync(QueryResult result)
    {
        _loadingResults = true;
        foreach (var item in ResultSnapshots.Where(s => !s.IsPinned).ToArray()) ResultSnapshots.Remove(item);
        var sets = result.ResultSets.Count > 0 ? result.ResultSets : result.IsSuccess && !result.IsNonQuery ? new[] { result } : Array.Empty<QueryResult>();
        int index = 0;
        foreach (var set in sets) ResultSnapshots.Add(new ResultSnapshot($"结果 {++index}（{set.RowCount} 行）", set, false));
        SelectedResultSnapshot = ResultSnapshots.FirstOrDefault(s => !s.IsPinned);
        _displayedSnapshot = SelectedResultSnapshot;
        _loadingResults = false;
        await ApplyResultAsync(result);
        if (result.WarningMessage is not null) StatusMessage += " " + result.WarningMessage;
        if (!HasResult && ResultSnapshots.FirstOrDefault(s => s.IsPinned) is { } pinned)
        {
            string executionStatus = StatusMessage;
            _loadingResults = true;
            SelectedResultSnapshot = pinned;
            _displayedSnapshot = pinned;
            _loadingResults = false;
            await ApplyResultAsync(pinned.Result);
            StatusMessage = executionStatus + " 当前显示此前固定的快照。";
        }
    }

    /// <summary>当前页的行数据（绑定到结果表格；全量数据在 _allRows 中分页切片）。</summary>
    public RangeObservableCollection<QueryResultRow> Rows { get; } = new();

    [ObservableProperty]
    private int _pageSize = 50;

    [ObservableProperty]
    private int _currentPage = 1;

    /// <summary>结果区是否已浮动到独立窗口（主窗口停靠的结果区随之隐藏）。</summary>
    [ObservableProperty]
    private bool _isResultFloating;

    #region 内联编辑状态

    /// <summary>结果集是否可内联编辑（单表简单 SELECT + 有主键 + 结果含全部主键列）。</summary>
    [ObservableProperty]
    private bool _isResultEditable;

    /// <summary>不可编辑的原因（可编辑时为空）。</summary>
    [ObservableProperty]
    private string _editReadOnlyReason = string.Empty;

    /// <summary>是否存在未保存的内联编辑改动。</summary>
    [ObservableProperty]
    private bool _hasPendingChanges;

    /// <summary>是否有未保存改动或正在保存（供保存按钮禁用态）。</summary>
    [ObservableProperty]
    private bool _isSavingChanges;

    /// <summary>保存成功后是否自动重新执行查询并定位记录（默认开启）。</summary>
    [ObservableProperty]
    private bool _autoRefreshAfterSave = true;

    /// <summary>可编辑目标表的元数据（可编辑时有值）。</summary>
    private DataTableInfo? _editableTableInfo;

    /// <summary>输出列名 → 源表列名（列别名映射；无别名时为空）。</summary>
    private IReadOnlyDictionary<string, string> _columnAliasByDisplay =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>源表列名 → 输出列名（反向映射，用于按表列名取行值）。</summary>
    private IReadOnlyDictionary<string, string> _displayBySource =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>待删除的行（从结果集中移除，保存时统一 DELETE；还原时按原位置放回）。</summary>
    private readonly List<(QueryResultRow Row, int OriginalIndex)> _pendingDeletes = new();

    /// <summary>目标表名 / Schema（可编辑时有值）。</summary>
    private string? _editableTableName;
    private string? _editableSchema;

    private QueryExecutionContext? _resultContext;
    private int _resultVersion;

    private sealed record QueryExecutionContext(string ConnectionName, string DatabaseName, string Sql, string SortSourceSql);

    /// <summary>由 UI 注入：保存刷新后在网格中定位指定行（滚动 + 选中）。</summary>
    public Action<QueryResultRow>? RequestLocateRow { get; set; }

    #endregion

    /// <summary>每页大小可选项（供下拉选择）。</summary>
    public int[] PageSizeOptions { get; } = { 50, 100, 200, 500, 1000 };

    /// <summary>总行数。</summary>
    public int TotalRows => _allRows.Count;

    /// <summary>当前筛选/排序后可见的行数。</summary>
    public int VisibleRowCount => _viewRows.Count;

    /// <summary>全量行快照（供图表等消费方读取，不暴露内部集合引用）。</summary>
    public IReadOnlyList<QueryResultRow> GetAllRowsSnapshot() => _allRows.ToList();

    /// <summary>总行数（含待删除行）。</summary>
    public int TotalRowsIncludingDeleted => _allRows.Count + _pendingDeletes.Count;

    /// <summary>总页数（按可见行数计算）。</summary>
    public int TotalPages => PageSize > 0 ? (int)Math.Ceiling(_viewRows.Count / (double)PageSize) : 0;

    /// <summary>分页信息文案（启用筛选时显示「显示 X / 共 Y 行」）。</summary>
    public string PageInfo =>
        _viewRows.Count == 0
            ? $"共 0 行{(_activeFilters.Count > 0 ? $"（筛选自 {_allRows.Count} 行）" : string.Empty)}"
            : HasActiveViewFilters
                ? $"第 {CurrentPage} / {Math.Max(1, TotalPages)} 页 · 显示 {_viewRows.Count} / 共 {_allRows.Count} 行"
                : $"第 {CurrentPage} / {Math.Max(1, TotalPages)} 页 · 共 {TotalRows} 行";

    /// <summary>筛选/排序摘要文案（如「筛选 1 项 · 排序 id ↓」）。</summary>
    public string FilterSummary
    {
        get
        {
            var parts = new List<string>();
            if (_activeFilters.Count > 0)
            {
                parts.Add($"筛选 {_activeFilters.Count} 项：{string.Join(" 且 ", _activeFilters)}");
            }

            if (_sortColumnIndex >= 0 && _sortColumnIndex < Columns.Count)
            {
                parts.Add($"排序 {Columns[_sortColumnIndex]} {(_sortDescending ? "↓" : "↑")}");
            }

            return string.Join(" · ", parts);
        }
    }

    /// <summary>是否可以翻到上一页。</summary>
    public bool CanGoPrevPage => CurrentPage > 1;

    /// <summary>是否可以翻到下一页。</summary>
    public bool CanGoNextPage => CurrentPage < TotalPages;

    /// <summary>此标签页的唯一 ID。</summary>
    public int TabId { get; }

    public QueryTabViewModel(IQueryService queryService, IDataEditService? editService = null, string? title = null, IQueryHistoryService? historyService = null)
    {
        _queryService = queryService;
        _editService = editService;
        _historyService = historyService;
        TabId = ++_tabCounter;
        _baseTitle = title ?? $"查询 {TabId}";
        Title = _baseTitle;
    }

    /// <summary>根据修改状态更新标题（添加 * 标记）。</summary>
    private void UpdateTitleWithModifiedMark()
    {
        Title = IsModified ? $"{_baseTitle} *" : _baseTitle;
    }

    /// <summary>标记为已保存（清除修改标记）。</summary>
    public void MarkAsSaved()
    {
        IsModified = false;
        UpdateTitleWithModifiedMark();
    }

    /// <summary>执行当前 SQL（若传入 sqlOverride 且非空则执行选中片段）。</summary>
    [RelayCommand]
    public async Task ExecuteAsync() => await ExecuteWithSqlAsync(null);

    public Task ExecuteWithSqlAsync(string? sqlOverride) => ExecuteWithSqlAsync(sqlOverride, refreshingAfterSave: false);

    private async Task ExecuteWithSqlAsync(string? sqlOverride, bool refreshingAfterSave, string? sortSourceSql = null)
    {
        if (_closed || IsExecuting || (IsSavingChanges && !refreshingAfterSave) || _isConfirmingExecution)
            return;

        if (RequiresTargetReselection)
        {
            StatusMessage = "原连接配置已变更，请重新选择连接后再执行。";
            return;
        }

        if (string.IsNullOrWhiteSpace(ConnectionName))
        {
            StatusMessage = "请先在对象浏览器中选择一个连接。";
            return;
        }

        var sqlToExecute = string.IsNullOrWhiteSpace(sqlOverride) ? SqlText : sqlOverride!;

        if (string.IsNullOrWhiteSpace(sqlToExecute))
        {
            StatusMessage = "请输入要执行的 SQL 语句。";
            return;
        }

        // 参数化执行：按参数面板的值替换 @name / :name 占位符。
        string? parameterizedSql = null;
        if (ParametersEnabled)
        {
            parameterizedSql = ApplyParameters(sqlToExecute);
        }

        var effectiveSql = parameterizedSql ?? sqlToExecute;
        var connectionName = ConnectionName;
        var databaseName = DatabaseName;
        var executionContext = new QueryExecutionContext(connectionName, databaseName, effectiveSql, sortSourceSql ?? effectiveSql);

        bool production = IsProductionConnection?.Invoke(connectionName) == true;
        bool requiresConfirmation = ((DangerousSqlConfirmationEnabled || production) && IsPotentiallyDestructiveSql(effectiveSql))
            || (production && SqlSafety.ValidateProfilerStatement(effectiveSql) is not null);
        if (requiresConfirmation && RequestDangerousExecution is { } confirm)
        {
            _isConfirmingExecution = true;
            try
            {
                if (!await confirm(connectionName, databaseName, effectiveSql))
                {
                    StatusMessage = "已取消执行危险 SQL。";
                    return;
                }
                if (_closed) return;
                if (RequiresTargetReselection || ConnectionName != connectionName || DatabaseName != databaseName)
                {
                    StatusMessage = "执行目标已变更，请重新执行并确认。";
                    return;
                }
            }
            finally
            {
                _isConfirmingExecution = false;
            }
        }

        bool isSelection = !refreshingAfterSave && !string.IsNullOrWhiteSpace(sqlOverride);
        IsExecuting = true;
        StatusMessage = isSelection ? "正在执行选中 SQL..." : "正在执行...";
        _executionCts = new CancellationTokenSource();
        int resultVersion = ++_resultVersion;
        _snapshotApplyVersion++;
        _resultContext = null;
        ResetEditingState();

        QueryResult? historyResult = null;
        string? historyError = null;

        try
        {
            var timeout = Math.Clamp(CommandTimeoutSeconds, 0, 3600);
            var result = await _queryService.ExecuteAsync(connectionName, effectiveSql, _executionCts.Token, timeout, databaseName);
            historyResult = result;
            if (resultVersion != _resultVersion)
                return;
            _resultContext = executionContext;
            await LoadResultSetsAsync(result);

            // 执行成功且返回结果集时，尝试启用内联编辑。
            if (HasResult && result.IsSuccess && !result.IsNonQuery && SelectedResultSnapshot?.IsPinned != true && result.ResultSets.Count <= 1 && !isSelection && !result.IsTruncated)
            {
                await TryEnableEditingAsync(executionContext, resultVersion);
            }
            else
            {
                ResetEditingState();
            }
        }
        catch (OperationCanceledException)
        {
            if (resultVersion != _resultVersion)
                return;
            StatusMessage = "查询已取消。";
            HasResult = false;
            ShowNoResult = true;
            RefreshPage();
        }
        catch (Exception ex)
        {
            historyError = ex.Message;
            if (resultVersion != _resultVersion)
                return;
            StatusMessage = $"执行失败：{ex.Message}";
            HasResult = false;
        }
        finally
        {
            var historyConnectionName = executionContext.ConnectionName;
            var historyDatabaseName = executionContext.DatabaseName;
            // 历史写入涉及 SQLite 磁盘 I/O，放到线程池，避免阻塞 UI。
            await Task.Run(() => RecordHistory(effectiveSql, historyResult, historyError, historyConnectionName, historyDatabaseName));
            _executionCts?.Dispose();
            _executionCts = null;
            IsExecuting = false;
        }
    }

    /// <summary>把本次执行写入查询历史（服务缺失时忽略）。</summary>
    private void RecordHistory(string sql, QueryResult? result, string? error, string connectionName, string databaseName)
    {
        if (_historyService is null)
        {
            return;
        }

        try
        {
            _historyService.Add(new QueryHistoryEntry
            {
                ConnectionName = connectionName,
                Database = databaseName,
                SqlText = sql,
                IsSuccess = result is { IsSuccess: true },
                RowCount = result?.IsNonQuery == true ? result.RowCount : (result?.Rows.Count ?? 0),
                ElapsedMilliseconds = result?.ElapsedMilliseconds ?? 0,
                ErrorMessage = result?.IsSuccess == false ? result.ErrorMessage : error,
            });
        }
        catch
        {
            // 历史记录失败不影响查询流程。
        }
    }

    [RelayCommand(CanExecute = nameof(IsExecuting))]
    private void CancelExecution()
    {
        if (_executionCts is null || _executionCts.IsCancellationRequested)
            return;

        StatusMessage = "正在取消查询...";
        _executionCts.Cancel();
    }

    /// <summary>关闭页签或退出应用时取消正在进行的查询，避免后台结果回写到已关闭的页签。</summary>
    public void CancelExecutionForClose()
    {
        if (_executionCts is null || _executionCts.IsCancellationRequested)
            return;

        StatusMessage = "正在取消查询...";
        _executionCts.Cancel();
    }

    /// <summary>识别会写入或改变数据库结构的 SQL，以便在 UI 中请求二次确认。</summary>
    private static bool IsPotentiallyDestructiveSql(string sql)
    {
        var withoutComments = Regex.Replace(sql, @"/\*.*?\*/|--[^\r\n]*", string.Empty, RegexOptions.Singleline);
        return Regex.IsMatch(
            withoutComments,
            @"\b(INSERT|UPDATE|DELETE|MERGE|DROP|ALTER|CREATE|TRUNCATE|GRANT|REVOKE|EXEC(?:UTE)?)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    #region 参数化执行

    /// <summary>是否启用参数化执行（启用后执行前按参数面板替换占位符）。</summary>
    [ObservableProperty]
    private bool _parametersEnabled;

    /// <summary>参数列表（名称 + 值；启用参数化执行时显示在编辑器下方）。</summary>
    public ObservableCollection<QueryParameterItem> Parameters { get; } = new();

    /// <summary>提取 SQL 中的参数名（@name / :name，跳过注释与字符串字面量内部）。</summary>
    internal static List<string> ExtractParameterNames(string sql)
    {
        var cleaned = StripCommentsAndLiterals(sql);
        var names = new List<string>();
        foreach (Match m in Regex.Matches(cleaned, @"[@:]([A-Za-z_][A-Za-z0-9_]*)"))
        {
            var name = m.Groups[1].Value;
            if (!names.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                names.Add(name);
            }
        }
        return names;
    }

    /// <summary>把 SQL 中的占位符替换为参数值（IsNull 输出 NULL；否则数值原样，其余按字符串转义，空值输出空字符串）。替换式参数化，非驱动绑定。</summary>
    internal string ApplyParameters(string sql)
    {
        var names = ExtractParameterNames(sql);

        // 把 SQL 中出现但面板里没有的参数补进面板（默认勾选 IsNull → NULL）。
        foreach (var name in names)
        {
            if (!Parameters.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                Parameters.Add(new QueryParameterItem { Name = name });
            }
        }

        if (names.Count == 0)
        {
            return sql;
        }

        // 逐字符扫描，仅在非字面量区替换占位符，避免误替字符串内的 @/: 文本。
        var sb = new System.Text.StringBuilder(sql.Length * 2);
        bool inSingle = false;
        bool inDouble = false;
        bool inBracket = false;
        bool inBacktick = false;
        for (int i = 0; i < sql.Length; )
        {
            char c = sql[i];
            // 处理字符串字面量边界（含 '' 转义）
            if (!inDouble && !inBracket && !inBacktick && c == '\'')
            {
                if (inSingle)
                {
                    if (i + 1 < sql.Length && sql[i + 1] == '\'')
                    {
                        sb.Append("''");
                        i += 2;
                        continue;
                    }
                    inSingle = false;
                }
                else
                {
                    inSingle = true;
                }
                sb.Append(c);
                i++;
                continue;
            }
            if (!inSingle && !inBracket && !inBacktick && c == '"')
            {
                inDouble = !inDouble;
                sb.Append(c);
                i++;
                continue;
            }
            if (!inSingle && !inDouble && !inBacktick && c == '[')
            {
                inBracket = true;
                sb.Append(c);
                i++;
                continue;
            }
            if (inBracket && c == ']')
            {
                inBracket = false;
                sb.Append(c);
                i++;
                continue;
            }
            if (!inSingle && !inDouble && !inBracket && c == '`')
            {
                inBacktick = !inBacktick;
                sb.Append(c);
                i++;
                continue;
            }
            // 注释区：-- 行注释与 /* 块注释 */ 内的占位符不替换
            if (!inSingle && !inDouble && !inBracket && !inBacktick)
            {
                if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
                {
                    int start = i;
                    i += 2;
                    while (i < sql.Length && sql[i] != '\r' && sql[i] != '\n') i++;
                    sb.Append(sql, start, i - start);
                    continue;
                }
                if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
                {
                    int start = i;
                    i += 2;
                    while (i + 1 < sql.Length && !(sql[i] == '*' && sql[i + 1] == '/')) i++;
                    if (i + 1 < sql.Length) i += 2;
                    sb.Append(sql, start, i - start);
                    continue;
                }
                if ((c == '@' || c == ':') && i + 1 < sql.Length && IsParamStart(sql[i + 1]))
                {
                    int nameStart = i + 1;
                    int nameEnd = nameStart;
                    while (nameEnd < sql.Length && IsParamPart(sql[nameEnd])) nameEnd++;
                    var name = sql.Substring(nameStart, nameEnd - nameStart);
                    var param = Parameters.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
                    sb.Append(FormatParameterValue(param));
                    i = nameEnd;
                    continue;
                }
            }
            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }

    private static bool IsParamStart(char c) => char.IsLetter(c) || c == '_';
    private static bool IsParamPart(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static string StripCommentsAndLiterals(string sql)
    {
        // 将注释与字面量内容替换为空格，保留长度以便正则不受影响
        var sb = new System.Text.StringBuilder(sql.Length);
        bool inSingle = false;
        bool inDouble = false;
        bool inBracket = false;
        bool inBacktick = false;
        bool inLineComment = false;
        bool inBlockComment = false;
        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];
            char next = i + 1 < sql.Length ? sql[i + 1] : '\0';

            if (inLineComment)
            {
                if (c == '\n' || c == '\r') { inLineComment = false; sb.Append(c); }
                else sb.Append(' ');
                continue;
            }
            if (inBlockComment)
            {
                if (c == '*' && next == '/') { inBlockComment = false; sb.Append("  "); i++; }
                else if (c == '\n' || c == '\r') sb.Append(c);
                else sb.Append(' ');
                continue;
            }
            if (!inSingle && !inDouble && !inBracket && !inBacktick)
            {
                if (c == '-' && next == '-') { inLineComment = true; sb.Append("  "); i++; continue; }
                if (c == '/' && next == '*') { inBlockComment = true; sb.Append("  "); i++; continue; }
            }
            if (!inDouble && !inBracket && !inBacktick && c == '\'')
            {
                if (inSingle)
                {
                    if (next == '\'') { sb.Append("  "); i++; continue; }
                    inSingle = false;
                }
                else inSingle = true;
                sb.Append(' ');
                continue;
            }
            if (!inSingle && !inBracket && !inBacktick && c == '"') { inDouble = !inDouble; sb.Append(' '); continue; }
            if (!inSingle && !inDouble && !inBacktick && c == '[') { inBracket = true; sb.Append(' '); continue; }
            if (inBracket && c == ']') { inBracket = false; sb.Append(' '); continue; }
            if (!inSingle && !inDouble && !inBracket && c == '`') { inBacktick = !inBacktick; sb.Append(' '); continue; }

            if (inSingle || inDouble || inBracket || inBacktick) sb.Append(' ');
            else sb.Append(c);
        }
        return sb.ToString();
    }

    private static string FormatParameterValue(QueryParameterItem? parameter)
    {
        if (parameter is null || parameter.IsNull)
        {
            return "NULL";
        }

        var value = parameter.Value ?? string.Empty;
        // 数值/科学计数法直接使用；其余按字符串字面量转义（单引号加倍），空值输出空字符串。
        if (Regex.IsMatch(value, @"^-?\d+(\.\d+)?([eE][+-]?\d+)?$"))
        {
            return value;
        }

        return "'" + value.Replace("'", "''") + "'";
    }

    #endregion

    #region 结果导出

    /// <summary>
    /// 把当前结果集导出为文件（CSV / JSON；路径由主窗口的文件对话框提供）。
    /// </summary>
    public async Task ExportResultsAsync(string filePath, string format)
    {
        if (_allRows.Count == 0 || Columns.Count == 0)
        {
            StatusMessage = "没有可导出的结果集。";
            return;
        }

        string? tempPath = null;
        try
        {
            // 流式写出到同目录临时文件，成功后原子替换目标，避免失败时残留半成品文件。
            var columns = Columns.ToArray();
            var rows = CaptureResultValues();
            string fullPath = Path.GetFullPath(filePath);
            string directory = Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory();
            tempPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
            string finalTempPath = tempPath;
            await Task.Run(() =>
            {
                using (var writer = new StreamWriter(finalTempPath, false, new System.Text.UTF8Encoding(false), 64 * 1024))
                {
                    WriteResultExport(writer, columns, rows, format);
                }
                File.Move(finalTempPath, fullPath, overwrite: true);
            });
            tempPath = null;
            StatusMessage = $"结果已导出：{filePath}（{rows.Length} 行）";
        }
        catch (Exception ex)
        {
            if (tempPath is not null)
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch
                {
                    // 清理临时文件失败不覆盖原始导出错误。
                }
            }
            StatusMessage = $"导出失败：{ex.Message}";
        }
    }

    internal string BuildResultExportText(string format)
    {
        var sb = new System.Text.StringBuilder();
        using (var writer = new StringWriter(sb))
        {
            WriteResultExport(writer, Columns.ToArray(), CaptureResultValues(), format);
        }
        return sb.ToString();
    }

    /// <summary>把结果集按 CSV / JSON 流式写入目标 TextWriter，逐行格式化且无每行临时列表。</summary>
    private static void WriteResultExport(TextWriter writer, IReadOnlyList<string> columns,
        IReadOnlyList<ReadOnlyMemory<object?>> rows, string format)
    {
        var isJson = string.Equals(format, "JSON", StringComparison.OrdinalIgnoreCase);
        var escapedColumnNames = isJson
            ? columns.Select(QuoteJsonText).ToArray()
            : columns.Select(EscapeCsvValue).ToArray();

        if (isJson)
        {
            writer.Write('[');
        }
        else
        {
            writer.WriteLine(string.Join(",", escapedColumnNames));
        }

        for (int rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            var row = rows[rowIndex].Span;
            if (isJson)
            {
                if (rowIndex > 0) writer.Write(',');
                writer.Write('{');
                for (int i = 0; i < columns.Count; i++)
                {
                    if (i > 0) writer.Write(',');
                    writer.Write(escapedColumnNames[i]);
                    writer.Write(':');
                    writer.Write(row[i] is null ? "null" : QuoteJsonText(row[i]!.ToString() ?? string.Empty));
                }
                writer.Write('}');
            }
            else
            {
                for (int i = 0; i < columns.Count; i++)
                {
                    if (i > 0) writer.Write(',');
                    writer.Write(EscapeCsvValue(row[i]));
                }
                writer.WriteLine();
            }
        }

        if (isJson)
        {
            writer.Write(']');
        }
    }

    private static string EscapeCsvValue(object? value)
    {
        var text = value?.ToString() ?? string.Empty;
        if (text.Contains(',') || text.Contains('"') || text.Contains('\n') || text.Contains('\r'))
        {
            return $"\"{text.Replace("\"", "\"\"")}\"";
        }
        return text;
    }

    // QueryResult stores display text, not the provider's scalar types. Do not infer
    // numbers or booleans from identifiers such as "001"; SQL NULL is known separately.
    private static string QuoteJsonText(string text)
        => System.Text.Json.JsonSerializer.Serialize(text, ResultCopyJsonContext.Default.String);

    #endregion

    private void ApplyResult(QueryResult result)
    {
        int version = ++_snapshotApplyVersion;
        bool reuseExistingRows = CanReuseExistingRows(result);
        if (reuseExistingRows || result.Rows.Count <= AsyncViewThreshold)
        {
            ApplyResultCore(result, reuseExistingRows ? new List<QueryResultRow>() : BuildResultRows(result), reuseExistingRows);
            return;
        }
        // Selection now names a different result. Do not allow pin/export of the old
        // rows under that selection while the replacement rows are being built.
        _allRows.Clear();
        _allRowSet.Clear();
        ResetView();
        Columns.Clear();
        Rows.Clear();
        HasResult = false;
        ShowNoResult = true;
        SetCurrentPageSilently(1);
        NotifyPageState();
        _ = ApplySnapshotAsync(result, version);
    }

    private async Task ApplySnapshotAsync(QueryResult result, int version)
    {
        var rows = await Task.Run(() => BuildResultRows(result));
        if (version != _snapshotApplyVersion) return;
        ApplyResultCore(result, rows, reuseExistingRows: false);
    }

    /// <summary>大结果集的行对象构建放到线程池，避免阻塞 UI。</summary>
    private async Task ApplyResultAsync(QueryResult result)
    {
        int version = ++_snapshotApplyVersion;
        if (CanReuseExistingRows(result))
        {
            ApplyResultCore(result, new List<QueryResultRow>(), reuseExistingRows: true);
            return;
        }
        var rows = await Task.Run(() => BuildResultRows(result));
        if (version != _snapshotApplyVersion) return;
        ApplyResultCore(result, rows, reuseExistingRows: false);
    }

    /// <summary>判断新结果是否与当前展示结果逐格一致（含列名及 NULL 与空串区分），可复用行对象。</summary>
    private bool CanReuseExistingRows(QueryResult result)
    {
        if (!result.IsSuccess || result.IsNonQuery || result.IsCancelled || result.Rows.Count == 0
            || _activeFilters.Count > 0 || _sortColumnIndex != -1
            || _allRows.Count != result.Rows.Count || !ColumnsMatch(result.Columns))
            return false;

        for (int r = 0; r < result.Rows.Count; r++)
        {
            var existing = _allRows[r];
            var incoming = result.Rows[r];
            if (existing.State != DataRowState.Unchanged || existing.Values.Count != incoming.Count)
                return false;
            var nulls = result.NullCellsByRow?[r];
            for (int c = 0; c < incoming.Count; c++)
            {
                object? expected = nulls is not null && c < nulls.Count && nulls[c] ? null : incoming[c];
                if (!Equals(existing.ValueAt(c), expected))
                    return false;
            }
        }
        return true;
    }

    /// <summary>列名与当前结果完全一致（区分顺序与大小写）时返回 true。</summary>
    private bool ColumnsMatch(IReadOnlyList<string> columns)
    {
        if (Columns.Count != columns.Count) return false;
        for (int i = 0; i < columns.Count; i++)
        {
            if (!string.Equals(Columns[i], columns[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static List<QueryResultRow> BuildResultRows(QueryResult result)
    {
        if (!result.IsSuccess || result.IsNonQuery || result.Rows.Count == 0)
            return new List<QueryResultRow>();

        var rows = new List<QueryResultRow>(result.Rows.Count);
        for (int row = 0; row < result.Rows.Count; row++)
            rows.Add(new QueryResultRow(result.Columns, result.Rows[row], result.NullCellsByRow?[row]));
        return rows;
    }

    private void ApplyResultCore(QueryResult result, List<QueryResultRow> rows, bool reuseExistingRows)
    {
        // 重复执行得到完全相同的结果时复用现有行对象，避免重建 10 万行与 DataGrid 行容器。
        if (reuseExistingRows)
        {
            ReplaceColumns(result.Columns);
            LastErrorLine = null;
            StatusMessage = $"查询完成，返回 {result.RowCount} 行，耗时 {result.ElapsedMilliseconds} ms。" + (result.IsTruncated ? " 结果已达到容量限制，仅显示部分数据。" : "");
            HasResult = true;
            ShowNoResult = false;
            SetCurrentPageSilently(1);
            RefreshPage();
            return;
        }

        ReplaceColumns(result.Columns);
        _allRows.Clear();
        _allRowSet.Clear();
        _pendingAddedCount = 0;
        _pendingModifiedCount = 0;

        // 新结果集重置视图层（筛选/排序针对的是上一次的结果集）。
        ResetView();

        if (result.IsCancelled)
        {
            LastErrorLine = null;
            StatusMessage = "查询已取消。";
            HasResult = false;
            ShowNoResult = true;
            RefreshPage();
            return;
        }

        if (!result.IsSuccess)
        {
            LastErrorLine = result.ErrorLine;
            var lineHint = result.ErrorLine is > 0 ? $"（第 {result.ErrorLine} 行）" : string.Empty;
            StatusMessage = $"执行失败{lineHint}：{result.ErrorMessage}";
            HasResult = false;
            ShowNoResult = true;
            RefreshPage();
            return;
        }

        LastErrorLine = null;

        if (result.IsNonQuery)
        {
            StatusMessage = $"命令已执行，影响 {result.RowCount} 行。";
            HasResult = false;
            ShowNoResult = true;
            RefreshPage();
            return;
        }

        _allRows.AddRange(rows);
        _allRowSet.UnionWith(rows);

        StatusMessage = $"查询完成，返回 {result.RowCount} 行，耗时 {result.ElapsedMilliseconds} ms。" + (result.IsTruncated ? " 结果已达到容量限制，仅显示部分数据。" : "");
        HasResult = true;
        ShowNoResult = false;

        // 新结果集回到第一页并切片显示（静默设置页码，避免触发额外的整页刷新）
        SetCurrentPageSilently(1);
        RefreshPage();
    }

    #region 内联编辑

    /// <summary>执行成功后判定结果集能否内联编辑：解析本次执行的 SQL 并校验主键覆盖。</summary>
    private async Task TryEnableEditingAsync(QueryExecutionContext context, int resultVersion)
    {
        ResetEditingState();

        if (_editService is null || string.IsNullOrWhiteSpace(context.DatabaseName))
        {
            EditReadOnlyReason = "缺少数据库上下文，结果只读。";
            return;
        }

        var parse = SimpleSelectParser.Parse(context.Sql);
        if (!parse.IsSimpleSelect)
        {
            EditReadOnlyReason = $"结果只读：{parse.NotEditableReason}";
            return;
        }

        // 列别名映射（SELECT a.col AS X）：输出列名 ↔ 表列名。
        _columnAliasByDisplay = parse.ColumnAliases;
        _displayBySource = parse.ColumnAliases
            .GroupBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Key, StringComparer.OrdinalIgnoreCase);

        var metadata = await _editService.GetTableMetadataAsync(
            context.ConnectionName, context.DatabaseName, parse.TableName!, parse.Schema);

        if (resultVersion != _resultVersion || _resultContext != context)
            return;

        if (!metadata.IsSuccess)
        {
            EditReadOnlyReason = $"结果只读：无法读取表结构（{metadata.ErrorMessage}）。";
            return;
        }

        if (!metadata.HasPrimaryKey)
        {
            EditReadOnlyReason = "结果只读：目标表没有主键，无法安全定位行。";
            return;
        }

        if (Columns.Select(ResolveTableColumnName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Columns.Count
            || metadata.TableInfo.Columns.Select(column => column.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()
                != metadata.TableInfo.Columns.Count)
        {
            EditReadOnlyReason = "结果只读：列名存在重复或仅大小写不同，无法安全定位编辑列。";
            return;
        }

        // 校验：结果列（经别名解析后）必须包含目标表全部主键列。
        var missingPk = metadata.TableInfo.PrimaryKeyColumns
            .FirstOrDefault(pk => FindDisplayColumnIndex(pk) < 0);

        if (missingPk is not null)
        {
            EditReadOnlyReason = $"结果只读：SELECT 未包含主键列 {missingPk}。";
            return;
        }

        _editableTableInfo = metadata.TableInfo;
        _editableTableName = parse.TableName;
        _editableSchema = parse.Schema;
        IsResultEditable = true;
        string tableLabel = string.IsNullOrEmpty(_editableSchema) ? _editableTableName! : $"{_editableSchema}.{_editableTableName}";
        StatusMessage = $"查询完成，返回 {_allRows.Count} 行（可编辑：{tableLabel}）。";
    }

    private void InvalidateResultContext()
    {
        _resultVersion++;
        _snapshotApplyVersion++;
        _resultContext = null;
    }

    private void ResetEditingState()
    {
        IsResultEditable = false;
        HasPendingChanges = false;
        IsSavingChanges = false;
        EditReadOnlyReason = string.Empty;
        _pendingDeletes.Clear();
        _pendingAddedCount = 0;
        _pendingModifiedCount = 0;
        OnPropertyChanged(nameof(PendingChangeSummary));
        _editableTableInfo = null;
        _editableTableName = null;
        _editableSchema = null;
        _columnAliasByDisplay = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        _displayBySource = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>把输出列名解析为源表列名（列别名场景）。</summary>
    private string? ResolveTableColumnName(string displayColumn)
        => _columnAliasByDisplay is { Count: > 0 } && _columnAliasByDisplay.TryGetValue(displayColumn, out var source)
            ? source
            : displayColumn;

    /// <summary>把源表列名解析回结果集中的输出列名（无别名时按同名）。</summary>
    private string DisplayNameFor(string tableColumn)
        => _displayBySource is { Count: > 0 } && _displayBySource.TryGetValue(tableColumn, out var display)
            ? display
            : tableColumn;

    /// <summary>查找源表列名在结果集中的输出列索引。</summary>
    private int FindDisplayColumnIndex(string tableColumn)
    {
        var display = DisplayNameFor(tableColumn);
        for (int i = 0; i < Columns.Count; i++)
        {
            if (string.Equals(Columns[i], display, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    /// <summary>判断结果集中第 index 列（0 基）是否允许编辑。</summary>
    public bool IsColumnEditable(int columnIndex)
    {
        if (!IsResultEditable || _editableTableInfo is null)
            return false;
        if (columnIndex < 0 || columnIndex >= Columns.Count)
            return false;

        var resolved = ResolveTableColumnName(Columns[columnIndex]);
        var col = resolved is null ? null : FindTableColumn(resolved);
        return col is not null && !col.IsReadOnly;
    }

    /// <summary>判断结果集中第 index 列（0 基）是否为主键列（供列头标识）。</summary>
    public bool IsPrimaryKeyColumn(int columnIndex)
    {
        if (!IsResultEditable || _editableTableInfo is null)
            return false;
        if (columnIndex < 0 || columnIndex >= Columns.Count)
            return false;

        var resolved = ResolveTableColumnName(Columns[columnIndex]);
        return resolved is not null
            && _editableTableInfo.PrimaryKeyColumns.Any(pk => string.Equals(pk, resolved, StringComparison.OrdinalIgnoreCase));
    }

    private DataColumnInfo? FindTableColumn(string name)
    {
        foreach (var c in _editableTableInfo!.Columns)
        {
            if (string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
                return c;
        }
        return null;
    }

    /// <summary>新增一行（插入当前页末尾并通知视图滚动定位）。</summary>
    public void AddRowForEdit(out QueryResultRow? newRow)
    {
        newRow = null;
        if (!IsResultEditable)
            return;

        var row = new QueryResultRow(Columns.ToList());
        row.MarkAsAdded();

        // 插入到当前页末尾对应的全量位置（保证刷新后仍在本页可见）。
        int insertIndex = Math.Min((CurrentPage - 1) * PageSize + Rows.Count, _allRows.Count);
        insertIndex = Math.Clamp(insertIndex, 0, _allRows.Count);
        _allRows.Insert(insertIndex, row);
        _allRowSet.Add(row);
        _pendingAddedCount++;
        UpdatePendingChangeState();
        RefreshPage();

        // 筛选/排序生效时新增行可能落在其它页：按视图位置跳页，保证可见可编辑。
        int viewIndex = _viewRows.IndexOf(row);
        if (viewIndex >= 0 && PageSize > 0)
        {
            int targetPage = viewIndex / PageSize + 1;
            if (targetPage != CurrentPage)
            {
                GoToPage(targetPage);
            }
        }

        newRow = row;
    }

    /// <summary>删除指定行（新增行直接丢弃；已有行移入待删除列表）。</summary>
    public void RemoveRowForEdit(QueryResultRow? row)
    {
        if (!IsResultEditable || row is null)
            return;

        if (row.State != DataRowState.Added && _editableTableInfo?.Columns
                .Any(column => !column.IsComputed && FindDisplayColumnIndex(column.Name) < 0) == true)
        {
            StatusMessage = "删除需要完整的原始行。请查询全部列后再删除。";
            return;
        }

        if (row.State == DataRowState.Added)
        {
            _allRows.Remove(row);
            _allRowSet.Remove(row);
        }
        else
        {
            int idx = _allRows.IndexOf(row);
            if (idx >= 0)
            {
                _pendingDeletes.Add((row, idx));
                _allRows.Remove(row);
                _allRowSet.Remove(row);
            }
        }

        RecalculatePendingChanges();
        RefreshPage();
    }

    /// <summary>还原全部内联编辑改动（恢复原始值/放回删除行/丢弃新增行）。</summary>
    public void RevertEdits()
    {
        // 1. 移除所有新增的行（完全还原）
        var addedRows = _allRows.Where(r => r.State == DataRowState.Added).ToList();
        foreach (var row in addedRows)
        {
            _allRows.Remove(row);
            _allRowSet.Remove(row);
        }

        // 2. 放回已删除的行
        foreach (var (row, originalIndex) in _pendingDeletes.AsEnumerable().Reverse())
        {
            var restoreIndex = Math.Clamp(originalIndex, 0, _allRows.Count);
            _allRows.Insert(restoreIndex, row);
            _allRowSet.Add(row);
        }
        _pendingDeletes.Clear();

        // 3. 还原所有剩余行的原始值
        foreach (var row in _allRows)
        {
            row.RevertToOriginal();
        }

        RecalculatePendingChanges();
        RefreshPage();
        StatusMessage = "已还原全部改动。";
    }

    /// <summary>保存内联编辑改动（复用 IDataEditService.SaveChangesAsync，事务内提交）。</summary>
    [RelayCommand]
    public async Task SaveEditsAsync()
    {
        if (_editService is null || !IsResultEditable || !HasPendingChanges || IsSavingChanges || IsExecuting || _isConfirmingExecution)
            return;

        if (RequiresTargetReselection || _resultContext is null)
        {
            StatusMessage = "查询结果的执行上下文已失效，请重新执行查询后再保存。";
            return;
        }

        var resultContext = _resultContext;
        int resultVersion = _resultVersion;
        var connectionName = resultContext.ConnectionName;
        var databaseName = resultContext.DatabaseName;
        IsSavingChanges = true;
        try
        {
            if (RequestIndependentSave is { } confirm && (!_queryService.IsAutoCommit(connectionName)
                || _queryService.IsTransactionActive(connectionName) || IsProductionConnection?.Invoke(connectionName) == true))
            {
                if (!await confirm(connectionName, databaseName))
                {
                    StatusMessage = "已取消保存，数据修改仍待保存。";
                    return;
                }
                if (resultVersion != _resultVersion || _resultContext != resultContext
                    || ConnectionName != connectionName || DatabaseName != databaseName)
                {
                    StatusMessage = "查询结果或保存目标已变更，本次保存已取消。";
                    return;
                }
            }

            var inserts = new List<DataEditRow>();
            var updates = new List<DataEditRow>();
            var deletes = new List<DataEditRow>();

            var tableColumns = _editableTableInfo!.Columns;

            // 新增行只写入实际编辑过的列；未触碰的列由数据库默认值/生成规则处理。
            var insertColumns = tableColumns.Select(column => (Column: column, Index: FindDisplayColumnIndex(column.Name)))
                .Where(entry => entry.Index >= 0 && !entry.Column.IsReadOnly).ToArray();
            foreach (var r in _allRows.Where(r => r.State == DataRowState.Added))
            {
                var dataRow = new DataEditRow(tableColumns);
                dataRow.MarkAsAdded();
                foreach (var entry in insertColumns)
                {
                    if (!r.DirtyIndexes.Contains(entry.Index))
                        continue;
                    dataRow[entry.Column.Name] = r.ValueAt(entry.Index);
                }
                inserts.Add(dataRow);
            }

            // A projected query may omit columns. Compare only values actually read,
            // rather than treating omitted columns as NULL.
            var loadedColumns = tableColumns.Select(column => (Column: column, Index: FindDisplayColumnIndex(column.Name)))
                .Where(entry => entry.Index >= 0).ToArray();
            var loadedMetadata = loadedColumns.Select(entry => entry.Column).ToArray();

            DataEditRow Snapshot(QueryResultRow row)
            {
                var change = new DataEditRow(loadedMetadata);
                for (int i = 0; i < loadedColumns.Length; i++)
                    change.SetCellValueDirect(i, row.OriginalAt(loadedColumns[i].Index));
                change.MarkAsSaved();
                return change;
            }

            foreach (var row in _allRows.Where(row => row.State == DataRowState.Modified))
            {
                var change = Snapshot(row);
                for (int i = 0; i < loadedColumns.Length; i++)
                    if (row.DirtyIndexes.Contains(loadedColumns[i].Index))
                        change[i] = row.ValueAt(loadedColumns[i].Index);
                updates.Add(change);
            }

            foreach (var (row, _) in _pendingDeletes)
            {
                var change = Snapshot(row);
                change.MarkAsDeleted();
                deletes.Add(change);
            }

            if (inserts.Count == 0 && updates.Count == 0 && deletes.Count == 0)
            {
                StatusMessage = "没有需要保存的改动。";
                return;
            }

            StatusMessage = "正在保存改动...";
            if (resultVersion != _resultVersion || _resultContext != resultContext
                || RequiresTargetReselection || ConnectionName != connectionName || DatabaseName != databaseName)
            {
                StatusMessage = "连接配置或查询结果已变更，旧查询结果不能写入新目标。请重新连接并查询。";
                return;
            }

            bool targetCurrent = await _queryService.IsSavedTargetCurrentAsync(connectionName);
            if (!targetCurrent || resultVersion != _resultVersion || _resultContext != resultContext
                || ConnectionName != connectionName || DatabaseName != databaseName)
            {
                StatusMessage = "连接配置或查询结果已变更，旧查询结果不能写入新目标。请重新连接并查询。";
                return;
            }

            var result = await _editService.SaveChangesAsync(
                connectionName,
                databaseName,
                _editableTableName!,
                _editableSchema,
                inserts,
                updates,
                deletes);

            if (!result.IsSuccess)
            {
                StatusMessage = $"保存失败：{result.ErrorMessage}";
                return;
            }

            // 必须在 MarkAsSaved 前收集主键；否则新增/修改状态被清除后无法定位。
            var savedKeys = AutoRefreshAfterSave
                ? CollectSavedPrimaryKeyValues()
                : new List<Dictionary<string, object?>>();

            // 保存成功：提交所有行状态，清空待删除列表。
            foreach (var (row, _) in _pendingDeletes)
            {
                row.MarkAsSaved();
            }
            _pendingDeletes.Clear();
            foreach (var row in _allRows)
            {
                row.MarkAsSaved();
            }

            RecalculatePendingChanges();
            RefreshPage();

            // 保存后自动重新执行查询并定位保存过的记录（自增列/默认值等数据库生成值会刷新）。
            if (savedKeys.Count > 0)
            {
                await RefreshAndLocateAsync(savedKeys);
            }
            else
            {
                StatusMessage = $"保存成功，影响 {result.RowCount} 行。建议重新执行查询以获取最新数据（自增列等）。";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"保存失败：{ex.Message}";
        }
        finally
        {
            IsSavingChanges = false;
        }
    }

    /// <summary>收集保存过（新增/修改）的行在保存后的主键值（自增主键保存前无值，无法定位则跳过）。</summary>
    private List<Dictionary<string, object?>> CollectSavedPrimaryKeyValues()
    {
        var keys = new List<Dictionary<string, object?>>();

        if (_editableTableInfo is null || _editableTableInfo.PrimaryKeyColumns.Count == 0)
        {
            return keys;
        }

        foreach (var row in _allRows.Where(r => r.State == DataRowState.Added || r.State == DataRowState.Modified))
        {
            var key = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            bool complete = true;

            foreach (var pk in _editableTableInfo.PrimaryKeyColumns)
            {
                int index = FindDisplayColumnIndex(pk);
                var value = index < 0 ? null : row[index];

                if (value is null || (value is string s && s.Length == 0))
                {
                    complete = false;
                    break;
                }

                key[pk] = value;
            }

            if (complete && key.Count > 0)
            {
                keys.Add(key);
            }
        }

        return keys;
    }

    /// <summary>重新执行当前查询，并按保存行的主键值在结果中定位（跨页跳转 + 通知 UI 滚动选中）。</summary>
    private async Task RefreshAndLocateAsync(List<Dictionary<string, object?>> keys)
    {
        if (_resultContext is null)
            return;
        string resultSql = _resultContext.Sql;
        string sortSourceSql = _resultContext.SortSourceSql;
        await ExecuteWithSqlAsync(resultSql, refreshingAfterSave: true, sortSourceSql: sortSourceSql);

        if (!HasResult)
        {
            StatusMessage = $"保存成功，但刷新结果集失败：{StatusMessage}";
            return;
        }

        QueryResultRow? target = null;

        foreach (var key in keys)
        {
            target = _allRows.FirstOrDefault(row => key.All(kv =>
            {
                int index = FindDisplayColumnIndex(kv.Key);
                return index >= 0 && string.Equals(row[index]?.ToString(), kv.Value?.ToString(), StringComparison.Ordinal);
            }));

            if (target is not null)
            {
                break;
            }
        }

        if (target is not null)
        {
            // 定位按可见行（视图）计算；目标被筛选隐藏时只刷新不跳页。
            int rowIndex = _viewRows.IndexOf(target);
            if (rowIndex >= 0)
            {
                int page = PageSize > 0 ? rowIndex / PageSize + 1 : 1;
                GoToPage(page);
                RequestLocateRow?.Invoke(target);
                StatusMessage = $"保存成功，已刷新并定位到目标记录。";
            }
            else
            {
                StatusMessage = "保存成功，已刷新结果集（目标记录被当前筛选隐藏）。";
            }
        }
        else
        {
            StatusMessage = $"保存成功，已自动刷新结果集（新增的自增主键行已按新数据展示）。";
        }
    }

    private void RecalculatePendingChanges()
    {
        int added = 0;
        int modified = 0;
        foreach (var row in _allRows)
        {
            if (row.State == DataRowState.Added) added++;
            else if (row.State == DataRowState.Modified) modified++;
        }
        _pendingAddedCount = added;
        _pendingModifiedCount = modified;
        UpdatePendingChangeState();
    }

    /// <summary>单行状态变化时增量维护待保存计数，避免每次单元格编辑全表扫描。</summary>
    private void AdjustPendingRowState(DataRowState before, DataRowState after)
    {
        if (before == after) return;
        if (before == DataRowState.Added) _pendingAddedCount--;
        else if (before == DataRowState.Modified) _pendingModifiedCount--;

        if (after == DataRowState.Added) _pendingAddedCount++;
        else if (after == DataRowState.Modified) _pendingModifiedCount++;
    }

    private void UpdatePendingChangeState()
    {
        HasPendingChanges = _pendingAddedCount > 0 || _pendingModifiedCount > 0 || _pendingDeletes.Count > 0;
        OnPropertyChanged(nameof(PendingChangeSummary));
    }

    /// <summary>未保存改动摘要（如「新增 1 · 修改 2 · 删除 1」）。</summary>
    public string PendingChangeSummary
    {
        get
        {
            int added = _pendingAddedCount;
            int modified = _pendingModifiedCount;
            int deleted = _pendingDeletes.Count;

            var parts = new List<string>();
            if (added > 0) parts.Add($"新增 {added}");
            if (modified > 0) parts.Add($"修改 {modified}");
            if (deleted > 0) parts.Add($"删除 {deleted}");
            return string.Join(" · ", parts);
        }
    }

    #endregion

    #region 结果视图（筛选与排序）

    /// <summary>筛选/排序可用的运算符。</summary>
    public static readonly string[] FilterOperators =
    {
        "包含", "等于", "不等于", "开头为", "结尾为", ">", ">=", "<", "<=", "为空", "非空",
    };

    /// <summary>是否存在生效的视图筛选。</summary>
    public bool HasActiveViewFilters => _activeFilters.Count > 0;

    /// <summary>应用一条筛选条件（作用于当前结果集的内存行）。</summary>
    public void ApplyViewFilter(int columnIndex, string op, string value)
    {
        if (columnIndex < 0 || columnIndex >= Columns.Count || string.IsNullOrWhiteSpace(op))
            return;

        // 同列重复应用时替换旧条件（一次一条，避免组合复杂度）。
        _activeFilters.RemoveAll(f => f.ColumnIndex == columnIndex);
        _activeFilters.Add(new GridFilterCondition(columnIndex, Columns[columnIndex], op, value));
        OnPropertyChanged(nameof(HasActiveViewFilters));
        OnPropertyChanged(nameof(FilterSummary));

        SetCurrentPageSilently(1);
        RefreshView();
    }

    /// <summary>清除全部筛选（保留排序）。</summary>
    public void ClearViewFilters()
    {
        if (_activeFilters.Count == 0)
            return;

        _activeFilters.Clear();
        OnPropertyChanged(nameof(HasActiveViewFilters));
        OnPropertyChanged(nameof(FilterSummary));
        SetCurrentPageSilently(1);
        RefreshView();
    }

    /// <summary>设置排序（descending：true=降序 false=升序 null=清除排序）。</summary>
    public void SetViewSort(int columnIndex, bool? descending)
    {
        if (descending is null)
        {
            if (_sortColumnIndex == -1)
                return;
            _sortColumnIndex = -1;
        }
        else
        {
            if (columnIndex < 0 || columnIndex >= Columns.Count)
                return;
            _sortColumnIndex = columnIndex;
            _sortDescending = descending.Value;
        }

        OnPropertyChanged(nameof(FilterSummary));
        RefreshView();
    }

    /// <summary>按结果列序号重新执行当前 SELECT，实现跨方言的服务端排序。</summary>
    public async Task SortByServerAsync(int columnIndex)
    {
        if (columnIndex < 0 || columnIndex >= Columns.Count || IsExecuting)
            return;

        if (HasPendingChanges)
        {
            StatusMessage = "请先保存或还原内联编辑，再执行服务端排序。";
            return;
        }

        if (_resultContext is null)
        {
            StatusMessage = "查询结果已失效，请重新执行查询后再排序。";
            return;
        }

        string sortedSql;
        try
        {
            _serverSortDescending = _serverSortColumnIndex == columnIndex && !_serverSortDescending;
            _serverSortColumnIndex = columnIndex;
            sortedSql = SqlQueryTransform.AppendOrdinalOrderBy(_resultContext.SortSourceSql, columnIndex + 1, _serverSortDescending);
        }
        catch (ArgumentException ex)
        {
            StatusMessage = ex.Message;
            return;
        }

        // ORDER BY 列序号是 MySQL/PostgreSQL/SQL Server/Oracle/SQLite 共同支持的语法，避免将显示列名直接拼入 SQL。
        await ExecuteWithSqlAsync(sortedSql, refreshingAfterSave: false, sortSourceSql: _resultContext.SortSourceSql);
    }

    /// <summary>重置视图层（新结果集时调用）。</summary>
    private void ResetView()
    {
        CancelPendingViewRefresh();
        _activeFilters.Clear();
        _sortColumnIndex = -1;
        _sortDescending = false;
        _viewRows.Clear();
        OnPropertyChanged(nameof(HasActiveViewFilters));
        OnPropertyChanged(nameof(FilterSummary));
    }

    private readonly record struct CompiledFilter(int ColumnIndex, string Operator, string Value,
        double NumericValue, bool HasNumericValue);

    private readonly record struct SortEntry(int Index, QueryResultRow Row, bool IsNumeric, double Number, string Text);

    /// <summary>视图刷新入口：小结果集同步完成，大结果集在后台计算并支持取消。</summary>
    private void RefreshView()
    {
        CancelPendingViewRefresh();
        if (_allRows.Count <= AsyncViewThreshold)
        {
            RefreshPage();
            return;
        }
        _ = RefreshViewAsync();
    }

    private void CancelPendingViewRefresh()
    {
        _viewRefreshVersion++;
        _viewRefreshCts?.Cancel();
        _viewRefreshCts?.Dispose();
        _viewRefreshCts = null;
    }

    private async Task RefreshViewAsync()
    {
        int version = _viewRefreshVersion;
        var cts = new CancellationTokenSource();
        _viewRefreshCts = cts;
        var token = cts.Token;

        try
        {
            var source = _allRows.ToArray();
            var columns = Columns.ToArray();
            var filters = CompileFilters(_activeFilters);
            int sortColumn = _sortColumnIndex;
            bool descending = _sortDescending;

            var rebuilt = await Task.Run(
                () => BuildViewRows(source, columns, filters, sortColumn, descending, null, token), token);
            if (version != _viewRefreshVersion || token.IsCancellationRequested)
                return;
            _viewRows.Clear();
            _viewRows.AddRange(rebuilt);
            RefreshPage(rebuildViewRows: false);
        }
        catch (OperationCanceledException)
        {
            // 被更新的筛选/排序请求取代。
        }
        catch (Exception ex)
        {
            // 后台视图计算异常必须在此观察并反馈，避免未观察任务异常。
            if (version == _viewRefreshVersion)
                StatusMessage = $"筛选/排序失败：{ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_viewRefreshCts, cts))
            {
                cts.Dispose();
                _viewRefreshCts = null;
            }
        }
    }

    private static CompiledFilter[] CompileFilters(IReadOnlyList<GridFilterCondition> filters)
    {
        if (filters.Count == 0) return Array.Empty<CompiledFilter>();
        var compiled = new CompiledFilter[filters.Count];
        for (int i = 0; i < filters.Count; i++)
        {
            var filter = filters[i];
            bool numericOp = filter.Operator is ">" or ">=" or "<" or "<=";
            double numericValue = 0;
            bool hasNumeric = numericOp && double.TryParse(filter.Value ?? string.Empty, out numericValue);
            compiled[i] = new CompiledFilter(filter.ColumnIndex, filter.Operator, filter.Value ?? string.Empty,
                hasNumeric ? numericValue : 0d, hasNumeric);
        }
        return compiled;
    }

    /// <summary>重建视图行：过滤（新增行始终可见）+ 排序；排序键每行只解析一次。</summary>
    private void RebuildViewRows()
        => BuildViewRows(_allRows, Columns, CompileFilters(_activeFilters), _sortColumnIndex, _sortDescending, _viewRows);

    private static List<QueryResultRow> BuildViewRows(
        IReadOnlyList<QueryResultRow> source,
        IReadOnlyList<string> columns,
        CompiledFilter[] filters,
        int sortColumnIndex,
        bool sortDescending,
        List<QueryResultRow>? target,
        CancellationToken cancellationToken = default)
    {
        var result = target ?? new List<QueryResultRow>(source.Count);
        result.Clear();

        if (filters.Length == 0)
        {
            for (int i = 0; i < source.Count; i++)
            {
                if ((i & 0x3FF) == 0) cancellationToken.ThrowIfCancellationRequested();
                result.Add(source[i]);
            }
        }
        else
        {
            for (int i = 0; i < source.Count; i++)
            {
                if ((i & 0x3FF) == 0) cancellationToken.ThrowIfCancellationRequested();
                var row = source[i];
                // 新增行（尚未保存）始终显示，避免填写中被筛选吞掉。
                if (row.State == DataRowState.Added || MatchesAllFilters(row, filters))
                    result.Add(row);
            }
        }

        if (sortColumnIndex >= 0 && sortColumnIndex < columns.Count && result.Count > 1)
        {
            var entries = new SortEntry[result.Count];
            for (int i = 0; i < result.Count; i++)
            {
                if ((i & 0x3FF) == 0) cancellationToken.ThrowIfCancellationRequested();
                var row = result[i];
                string text = sortColumnIndex < row.Values.Count ? (row[sortColumnIndex] ?? string.Empty) : string.Empty;
                bool isNumeric = double.TryParse(text, out double number);
                entries[i] = new SortEntry(i, row, isNumeric, number, text);
            }
            cancellationToken.ThrowIfCancellationRequested();
            Array.Sort(entries, (a, b) => CompareSortEntries(a, b, sortDescending));
            cancellationToken.ThrowIfCancellationRequested();
            for (int i = 0; i < entries.Length; i++)
                result[i] = entries[i].Row;
        }

        return result;
    }

    private static bool MatchesAllFilters(QueryResultRow row, CompiledFilter[] filters)
    {
        for (int i = 0; i < filters.Length; i++)
        {
            if (!MatchesFilter(row, filters[i])) return false;
        }
        return true;
    }

    private static bool MatchesFilter(QueryResultRow row, CompiledFilter f)
    {
        if (f.ColumnIndex < 0 || row.Values.Count <= f.ColumnIndex)
            return true;

        var cell = row[f.ColumnIndex] ?? string.Empty;
        switch (f.Operator)
        {
            case "包含": return cell.Contains(f.Value, StringComparison.OrdinalIgnoreCase);
            case "等于": return string.Equals(cell, f.Value, StringComparison.OrdinalIgnoreCase);
            case "不等于": return !string.Equals(cell, f.Value, StringComparison.OrdinalIgnoreCase);
            case "开头为": return cell.StartsWith(f.Value, StringComparison.OrdinalIgnoreCase);
            case "结尾为": return cell.EndsWith(f.Value, StringComparison.OrdinalIgnoreCase);
            case "为空": return string.IsNullOrEmpty(cell);
            case "非空": return !string.IsNullOrEmpty(cell);
            case ">":
            case ">=":
            case "<":
            case "<=":
                if (f.HasNumericValue && double.TryParse(cell, out double a))
                {
                    return f.Operator switch
                    {
                        ">" => a > f.NumericValue,
                        ">=" => a >= f.NumericValue,
                        "<" => a < f.NumericValue,
                        _ => a <= f.NumericValue,
                    };
                }

                int ordinal = string.CompareOrdinal(cell, f.Value);
                return f.Operator switch
                {
                    ">" => ordinal > 0,
                    ">=" => ordinal >= 0,
                    "<" => ordinal < 0,
                    _ => ordinal <= 0,
                };
            default:
                return true;
        }
    }

    /// <summary>排序比较：数值优先（两侧都可解析为数值按数值比较），否则按字符串序；相同键保持原顺序。</summary>
    private static int CompareSortEntries(SortEntry x, SortEntry y, bool descending)
    {
        int cmp;
        if (x.IsNumeric && y.IsNumeric)
            cmp = x.Number.CompareTo(y.Number);
        else if (x.IsNumeric)
            cmp = -1; // 数值排在字符串前
        else if (y.IsNumeric)
            cmp = 1;
        else
            cmp = string.CompareOrdinal(x.Text, y.Text);

        if (cmp == 0) return x.Index.CompareTo(y.Index);
        return descending ? -cmp : cmp;
    }

    #endregion

    private bool _suppressPageRefresh;

    /// <summary>静默设置页码，不触发 OnCurrentPageChanged 的额外刷新。</summary>
    private void SetCurrentPageSilently(int page)
    {
        if (CurrentPage == page) return;
        _suppressPageRefresh = true;
        try { CurrentPage = page; }
        finally { _suppressPageRefresh = false; }
    }

    /// <summary>
    /// 按当前页码刷新 Rows（可见行切片）与分页状态。
    /// 翻页/改每页行数时无需重建筛选排序视图，仅重新切片；行内容未变时也不重置集合。
    /// </summary>
    private void RefreshPage(bool rebuildViewRows = true)
    {
        if (rebuildViewRows)
        {
            CancelPendingViewRefresh();
            RebuildViewRows();
        }

        var maxPage = Math.Max(1, TotalPages);
        var page = Math.Clamp(CurrentPage, 1, maxPage);
        if (page != CurrentPage)
            SetCurrentPageSilently(page);

        int start = PageSize > 0 ? (page - 1) * PageSize : 0;
        int count = PageSize > 0 ? Math.Min(PageSize, Math.Max(0, _viewRows.Count - start)) : 0;

        if (count == Rows.Count)
        {
            bool unchanged = true;
            for (int i = 0; i < count; i++)
            {
                if (!ReferenceEquals(Rows[i], _viewRows[start + i]))
                {
                    unchanged = false;
                    break;
                }
            }
            if (unchanged)
            {
                NotifyPageState();
                return;
            }
        }

        var pageRows = new List<QueryResultRow>(count);
        for (int i = 0; i < count; i++)
            pageRows.Add(_viewRows[start + i]);
        Rows.ReplaceRange(pageRows);
        NotifyPageState();
    }

    private void NotifyPageState()
    {
        OnPropertyChanged(nameof(TotalRows));
        OnPropertyChanged(nameof(VisibleRowCount));
        OnPropertyChanged(nameof(TotalPages));
        OnPropertyChanged(nameof(PageInfo));
        OnPropertyChanged(nameof(CanGoPrevPage));
        OnPropertyChanged(nameof(CanGoNextPage));
        PrevPageCommand.NotifyCanExecuteChanged();
        NextPageCommand.NotifyCanExecuteChanged();
        FirstPageCommand.NotifyCanExecuteChanged();
        LastPageCommand.NotifyCanExecuteChanged();
    }

    partial void OnPageSizeChanged(int value) => RefreshPage(rebuildViewRows: false);

    partial void OnCurrentPageChanged(int value)
    {
        if (_suppressPageRefresh) return;
        RefreshPage(rebuildViewRows: false);
    }

    [RelayCommand(CanExecute = nameof(CanGoPrevPage))]
    private void FirstPage() => GoToPage(1);

    [RelayCommand(CanExecute = nameof(CanGoPrevPage))]
    private void PrevPage() => GoToPage(CurrentPage - 1);

    [RelayCommand(CanExecute = nameof(CanGoNextPage))]
    private void NextPage() => GoToPage(CurrentPage + 1);

    [RelayCommand(CanExecute = nameof(CanGoNextPage))]
    private void LastPage() => GoToPage(TotalPages);

    /// <summary>跳转到指定页（自动夹取到有效范围）。</summary>
    public void GoToPage(int page)
    {
        var target = Math.Clamp(page, 1, Math.Max(1, TotalPages));
        SetCurrentPageSilently(target);
        RefreshPage(rebuildViewRows: false);
    }

    internal void MarkChangedConnection()
    {
        RequiresTargetReselection = true;
        StatusMessage = "原连接配置已变更。请先处理原事务和数据修改，再断开并重新连接。";
    }

    internal void DetachChangedConnection()
    {
        RequiresTargetReselection = false;
        ClearResults();
        ConnectionName = string.Empty;
        DatabaseName = string.Empty;
        AvailableDatabases.Clear();
        StatusMessage = "原连接配置已变更。SQL 已保留，请重新选择连接后执行。";
    }

    /// <summary>清除结果集。</summary>
    public void ClearResults()
    {
        _loadingResults = true;
        ResultSnapshots.Clear();
        SelectedResultSnapshot = null;
        _displayedSnapshot = null;
        _loadingResults = false;
        Columns.Clear();
        _allRows.Clear();
        _allRowSet.Clear();
        ResetView();
        Rows.Clear();
        InvalidateResultContext();
        ResetEditingState();
        SetCurrentPageSilently(1);
        RefreshPage();
        HasResult = false;
        ShowNoResult = true;
    }
}

/// <summary>参数化执行的参数项（名称 + 值 + 显式 NULL 标记）。</summary>
public partial class QueryParameterItem : ViewModelBase
{
    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _value = string.Empty;

    /// <summary>勾选时无论值内容如何都生成 SQL NULL；取消勾选时空字符串输出 ''。</summary>
    [ObservableProperty]
    private bool _isNull = true;

    partial void OnValueChanged(string value)
    {
        if (!string.IsNullOrEmpty(value))
            IsNull = false;
    }
}

/// <summary>结果网格视图筛选条件（列 + 运算符 + 值，作用于当前结果集的内存行）。</summary>
public sealed class GridFilterCondition
{
    public int ColumnIndex { get; }

    public string ColumnName { get; }

    public string Operator { get; }

    public string Value { get; }

    public GridFilterCondition(int columnIndex, string columnName, string op, string value)
    {
        ColumnIndex = columnIndex;
        ColumnName = columnName;
        Operator = op;
        Value = value;
    }

    public override string ToString()
        => Operator is "为空" or "非空" ? $"{ColumnName} {Operator}" : $"{ColumnName} {Operator} \"{Value}\"";
}
