using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DatabaseManager.AppCore.Common;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.Core;
using DatabaseManager.Core.Model;

namespace DatabaseManager.AppCore.ViewModels;

/// <summary>
/// 数据对比 ViewModel（阶段 4）。
/// 对比两个同类型数据库的表数据差异：选择源/目标连接、表与展示模式，执行对比并查看明细/生成同步脚本。
/// </summary>
public partial class DataCompareViewModel : ToolViewModelBase
{
    private readonly IDbConnectionService _connectionService;
    private readonly ICompareService _compareService;
    private readonly ISyncScriptService _syncScriptService;
    private readonly ITaskCenterService? _taskCenter;

    private ConnectionItem? _effectiveSource;
    private ConnectionItem? _effectiveTarget;
    private int _loadTableVersion;
    private int _revision;
    private int _detailRequestId;
    private bool _comparisonRunning;
    private bool _generatingScripts;
    private readonly HashSet<TableItem> _subscribedTables = new();
    private CompareExecutionContext? _lastComparison;

    private sealed record CompareExecutionContext(
        ConnectionItem Source,
        ConnectionItem Target,
        IReadOnlyList<DataCompareResultItem> Results,
        bool IsComplete);

    /// <summary>全部已保存连接（源/目标下拉共用）。</summary>
    public ObservableCollection<ConnectionItem> Connections { get; } = new();

    /// <summary>源库表列表（可选择要对比的表）。</summary>
    public ObservableCollection<TableItem> Tables { get; } = new();

    /// <summary>数据对比结果（按表概览）。</summary>
    public RangeObservableCollection<DataCompareResultItem> Results { get; } = new();

    /// <summary>展示模式选项。</summary>
    public IReadOnlyList<DataCompareModeOption> Modes { get; }

    /// <summary>同步脚本。</summary>
    public RangeObservableCollection<string> Scripts { get; } = new();

    /// <summary>当前选中表的数据明细行（动态列）。</summary>
    public RangeObservableCollection<DataRowItem> DetailRows { get; } = new();

    [ObservableProperty]
    private ConnectionItem? _sourceConnection;

    [ObservableProperty]
    private ConnectionItem? _targetConnection;

    [ObservableProperty]
    private DataCompareModeOption? _selectedMode;

    [ObservableProperty]
    private DataCompareResultItem? _selectedResult;

    [ObservableProperty]
    private bool _isTablesLoading;

    /// <summary>当前明细的列标题（Dynamic 数据行用）。</summary>
    [ObservableProperty]
    private IReadOnlyList<string> _detailColumns = System.Array.Empty<string>();

    /// <summary>由窗口注入的脚本预览窗口打开回调。</summary>
    public Action<ScriptPreviewViewModel>? RequestScriptPreview { get; set; }

    public DataCompareViewModel(IDbConnectionService connectionService, ICompareService compareService, ISyncScriptService syncScriptService,
        ITaskCenterService? taskCenter = null)
    {
        _connectionService = connectionService;
        _compareService = compareService;
        _syncScriptService = syncScriptService;
        _taskCenter = taskCenter;

        Modes = new[]
        {
            new DataCompareModeOption(DataCompareDisplayMode.Different, "差异记录"),
            new DataCompareModeOption(DataCompareDisplayMode.OnlyInSource, "仅在源库"),
            new DataCompareModeOption(DataCompareDisplayMode.OnlyInTarget, "仅在目标库"),
            new DataCompareModeOption(DataCompareDisplayMode.Indentical, "完全一致"),
            new DataCompareModeOption(DataCompareDisplayMode.Different | DataCompareDisplayMode.OnlyInSource | DataCompareDisplayMode.OnlyInTarget, "全部"),
        };

        Tables.CollectionChanged += OnTablesCollectionChanged;
        SelectedMode = Modes.Last();
    }

    private void OnTablesCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (TableItem table in e.OldItems)
            {
                table.PropertyChanged -= OnTablePropertyChanged;
                _subscribedTables.Remove(table);
            }
        }

        if (e.NewItems is not null)
        {
            foreach (TableItem table in e.NewItems)
            {
                if (_subscribedTables.Add(table))
                    table.PropertyChanged += OnTablePropertyChanged;
            }
        }

        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
        {
            foreach (var table in _subscribedTables)
                table.PropertyChanged -= OnTablePropertyChanged;
            _subscribedTables.Clear();
            foreach (var table in Tables)
            {
                if (_subscribedTables.Add(table))
                    table.PropertyChanged += OnTablePropertyChanged;
            }
        }
    }

    private void OnTablePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TableItem.IsSelected))
            InvalidateResults("对比表选择已更改，请重新执行对比。");
    }

    /// <summary>加载已保存连接并刷新源/目标选择。</summary>
    public Task<bool> RefreshConnectionsAsync(CancellationToken cancellationToken = default)
    {
        var previousSourceId = SourceConnection?.Id;
        var previousTargetId = TargetConnection?.Id;

        return RefreshConnectionListAsync(_connectionService, Connections, () =>
        {
            SourceConnection = FindConnection(previousSourceId) ?? Connections.FirstOrDefault();
            TargetConnection = FindConnection(previousTargetId) ?? Connections.Skip(1).FirstOrDefault();

            _effectiveSource = SourceConnection;
            _effectiveTarget = TargetConnection;
        }, cancellationToken);
    }

    private ConnectionItem? FindConnection(string? id)
        => Connections.FirstOrDefault(c => c.Id == id);

    partial void OnSourceConnectionChanged(ConnectionItem? value)
    {
        _effectiveSource = value;
        InvalidateResults("源连接已更改，旧对比结果已失效，请重新执行对比。");
        // 源连接变化时重新加载表列表。
        _ = LoadTablesAsync(value);
    }

    partial void OnTargetConnectionChanged(ConnectionItem? value)
    {
        _effectiveTarget = value;
        InvalidateResults("目标连接已更改，旧对比结果已失效，请重新执行对比。");
    }

    partial void OnSelectedModeChanged(DataCompareModeOption? value)
    {
        InvalidateResults("展示模式已更改，请重新执行对比。");
    }

    private void InvalidateResults(string message)
    {
        bool hadContext = _lastComparison is not null || Results.Count > 0 || _comparisonRunning || _generatingScripts;
        _revision++;
        _detailRequestId++;
        _lastComparison = null;
        Results.Clear();
        Scripts.Clear();
        DetailRows.Clear();
        DetailColumns = System.Array.Empty<string>();
        SelectedResult = null;

        if (_comparisonRunning || _generatingScripts)
        {
            _comparisonRunning = false;
            _generatingScripts = false;
            BusyCts?.Cancel();
            EndBusy();
        }

        if (hadContext && !string.IsNullOrWhiteSpace(message))
            StatusMessage = message;
    }

    private async Task LoadTablesAsync(ConnectionItem? connection)
    {
        int version = ++_loadTableVersion;
        if (connection is null)
        {
            Tables.Clear();
            IsTablesLoading = false;
            return;
        }

        IsTablesLoading = true;
        try
        {
            var tables = await _compareService.GetTablesAsync(connection);
            if (version != _loadTableVersion)
                return;

            Tables.Clear();
            foreach (var table in tables)
            {
                Tables.Add(table);
            }
            StatusMessage = $"已加载 {Tables.Count} 张表。";
        }
        catch (Exception ex)
        {
            if (version != _loadTableVersion)
                return;

            Tables.Clear();
            StatusMessage = $"加载表列表失败：{ex.Message}";
        }
        finally
        {
            if (version == _loadTableVersion)
                IsTablesLoading = false;
        }
    }

    /// <summary>当前选中结果的明细分类是否为空。</summary>
    public bool CanShowDetail => SelectedResult is not null;

    [RelayCommand]
    private async Task ExecuteAsync()
    {
        if (IsTablesLoading)
        {
            StatusMessage = "正在加载表列表，请稍候。";
            return;
        }

        if (SourceConnection is null || TargetConnection is null)
        {
            StatusMessage = "请选择源连接和目标连接。";
            return;
        }

        var selectedTables = Tables.Where(t => t.IsSelected).Select(t => t.Selection).ToList();
        if (selectedTables.Count == 0)
        {
            StatusMessage = "请至少选择一张要对比的表。";
            return;
        }

        var modeOption = SelectedMode;
        var mode = modeOption?.Value ?? DataCompareDisplayMode.None;
        var source = SourceConnection.Clone();
        var target = TargetConnection.Clone();
        var tableNames = selectedTables.ToArray();
        var tableDisplayNames = selectedTables.Select(t => string.IsNullOrEmpty(t.Schema) ? t.Name : $"{t.Schema}.{t.Name}").ToArray();
        int revision = ++_revision;
        _detailRequestId++;
        _lastComparison = null;
        _comparisonRunning = true;

        BeginBusy();
        StatusMessage = string.Empty;
        Logs.Clear();
        Results.Clear();
        DetailRows.Clear();
        Scripts.Clear();
        SelectedResult = null;

        try
        {
            var progress = new Progress<string>(AppendLog);

            AppendLog($"源：{source.Description}");
            AppendLog($"目标：{target.Description}");
            AppendLog($"对比表数：{tableNames.Length}（{string.Join(", ", tableDisplayNames)}）");
            AppendLog($"展示模式：{modeOption?.DisplayName}");
            AppendLog("开始对比...");

            var results = await _compareService.CompareDataAsync(
                source,
                target,
                tableNames,
                mode,
                progress,
                BusyToken);

            if (revision != _revision)
                return;

            int expectedCount = tableNames.DistinctBy(t => $"{t.Schema}\u001F{t.Name}", StringComparer.OrdinalIgnoreCase).Count();
            int failedCount = results.Count(r => !r.IsComparable);
            bool isComplete = results.Count == expectedCount && failedCount == 0;
            _lastComparison = new CompareExecutionContext(source, target, results, isComplete);

            Results.ReplaceRange(results);
            foreach (var result in results)
            {
                if (!result.IsComparable)
                    AppendLog($"表 {result.TableName} 未完成比较：{result.ComparisonError}");
            }

            if (!isComplete)
            {
                StatusMessage = $"对比不完整：{failedCount} 张表不可比较，实际返回 {results.Count}/{expectedCount} 个结果。请处理失败项后重新对比；本次结果不能生成同步或回滚脚本。";
                AppendLog(StatusMessage);
                return;
            }

            var diffCount = results.Sum(r => r.DifferentCount);
            var onlySource = results.Sum(r => r.OnlyInSourceCount);
            var onlyTarget = results.Sum(r => r.OnlyInTargetCount);

            StatusMessage = $"对比完成：{results.Count} 张表，差异 {diffCount} 条，仅源 {onlySource} 条，仅目标 {onlyTarget} 条。";
            AppendLog(StatusMessage);
        }
        catch (OperationCanceledException)
        {
            if (revision == _revision)
            {
                StatusMessage = "对比已取消。";
                AppendLog(StatusMessage);
            }
        }
        catch (Exception ex)
        {
            if (revision != _revision)
                return;
            StatusMessage = $"对比失败：{ex.Message}";
            AppendLog(StatusMessage);
        }
        finally
        {
            if (revision == _revision)
            {
                _comparisonRunning = false;
                EndBusy();
            }
        }
    }

    partial void OnSelectedResultChanged(DataCompareResultItem? value)
    {
        _detailRequestId++;
        if (value is null)
        {
            DetailRows.Clear();
            DetailColumns = System.Array.Empty<string>();
            return;
        }

        // 选中某张表时，默认展示该表的差异明细。
        _ = ShowDetailAsync(value, "Different", 1);
    }

    /// <summary>展示指定分类的明细数据（分页）。</summary>
    public async Task ShowDetailAsync(DataCompareResultItem item, string category, long pageNumber)
    {
        var context = _lastComparison;
        if (context is null || !context.Results.Contains(item))
            return;

        if (!item.IsComparable)
        {
            StatusMessage = $"表 {item.TableName} 未完成比较：{item.ComparisonError}";
            return;
        }

        int revision = _revision;
        int requestId = ++_detailRequestId;
        try
        {
            var pageSize = 100;

            var (data, valueInfos) = await _compareService.GetTableDataAsync(
                context.Source,
                context.Target,
                item.Detail,
                category,
                pageSize,
                pageNumber);

            if (revision != _revision || requestId != _detailRequestId || !ReferenceEquals(SelectedResult, item))
                return;

            PopulateDetailRows(data, valueInfos);
            StatusMessage = $"表 {item.TableName} · {GetCategoryName(category)}：第 {pageNumber} 页。";
        }
        catch (Exception ex)
        {
            if (revision != _revision || requestId != _detailRequestId)
                return;
            StatusMessage = $"加载明细失败：{ex.Message}";
            DetailRows.Clear();
        }
    }

    private void PopulateDetailRows(DataTable data, Dictionary<int, List<DataCompareValueInfo>> valueInfos)
    {
        DetailColumns = data.Columns.Cast<DataColumn>()
            .Select(c => DataCompare.GetDifferentDataColumnDisplayText(c.ColumnName))
            .ToList();

        var detailRows = new List<DataRowItem>(data.Rows.Count);
        foreach (DataRow row in data.Rows)
        {
            var values = new List<string>(data.Columns.Count);
            for (int i = 0; i < data.Columns.Count; i++)
            {
                values.Add(FormatCellValue(row[i]));
            }
            detailRows.Add(new DataRowItem(values));
        }
        DetailRows.ReplaceRange(detailRows);
    }

    /// <summary>格式化单元格值：区分 DBNull / 空串 / 二进制字节数组 / 普通值。</summary>
    private static string FormatCellValue(object? value)
    {
        if (value is null || value is DBNull)
            return "[NULL]";

        if (value is byte[] bytes)
        {
            if (bytes.Length == 0)
                return "[BINARY 0B]";
            string suffix = bytes.Length > 128 ? $"…({bytes.Length}B)" : string.Empty;
            try
            {
                int take = Math.Min(bytes.Length, 128);
                return Convert.ToBase64String(bytes, 0, take) + suffix;
            }
            catch
            {
                return $"[BINARY {bytes.Length}B]";
            }
        }

        var str = Convert.ToString(value);
        if (str is null)
            return "[NULL]";
        if (str.Length == 0)
            return "[EMPTY]";
        return str;
    }

    /// <summary>生成同步脚本（按勾选的表逐表生成）并打开脚本预览窗口，支持审阅后执行。</summary>
    [RelayCommand]
    private async Task GenerateScriptsAsync()
    {
        await GenerateAndPreviewAsync(isRollback: false);
    }

    /// <summary>生成回滚脚本（把目标库数据恢复为对比前状态）并打开脚本预览窗口。</summary>
    [RelayCommand]
    private async Task GenerateDataRollbackAsync()
    {
        await GenerateAndPreviewAsync(isRollback: true);
    }

    private async Task GenerateAndPreviewAsync(bool isRollback)
    {
        var context = _lastComparison;
        if (context is null || context.Results.Count == 0)
        {
            StatusMessage = "请先执行数据对比。";
            return;
        }

        if (!context.IsComplete)
        {
            StatusMessage = "本次对比不完整，不能生成同步或回滚脚本。请处理标记为不可比较的表并重新执行完整对比。";
            return;
        }

        // 仅对勾选且存在差异的表生成脚本。
        var selectedItems = context.Results
            .Where(r => r.IsSelected && (r.DifferentCount > 0 || r.OnlyInSourceCount > 0 || r.OnlyInTargetCount > 0))
            .ToList();

        if (selectedItems.Count == 0)
        {
            StatusMessage = isRollback ? "勾选的表没有需要回滚的数据差异。" : "勾选的表没有需要同步的数据。";
            return;
        }

        int revision = _revision;
        _generatingScripts = true;
        BeginBusy();
        Scripts.Clear();
        try
        {
            var progress = new Progress<string>(AppendLog);

            var scripts = isRollback
                ? await _syncScriptService.GenerateDataRollbackScriptsAsync(context.Source, context.Target, context.Results, progress, BusyToken)
                : await _syncScriptService.GenerateDataSyncScriptsAsync(context.Source, context.Target, context.Results, progress, BusyToken);

            if (revision != _revision)
                return;

            // 同步脚本页仍保留合并文本，便于快速查看；一次性批量替换，避免逐行触发列表刷新。
            var lines = new List<string>();
            foreach (var script in scripts)
            {
                lines.Add($"-- ===== {script.Title} =====");
                foreach (var line in script.SqlText.Split('\n'))
                {
                    lines.Add(line.TrimEnd('\r'));
                }
                lines.Add(string.Empty);
            }
            Scripts.ReplaceRange(lines);

            if (scripts.Count == 0)
            {
                StatusMessage = isRollback ? "没有可生成的回滚脚本。" : "没有可生成的同步脚本。";
                return;
            }

            var previewVm = new ScriptPreviewViewModel(_syncScriptService, _taskCenter)
            {
                TargetConnection = context.Target,
                SourceDescription = isRollback
                    ? $"数据对比回滚（恢复 {context.Target.Database} 为对比前状态）"
                    : $"数据对比（{context.Source.Database} → 同步到 {context.Target.Database}）",
            };
            foreach (var script in scripts)
            {
                previewVm.Scripts.Add(script);
            }

            StatusMessage = $"已生成 {scripts.Count} 项脚本，请审阅后选择执行。";
            AppendLog(StatusMessage);
            RequestScriptPreview?.Invoke(previewVm);
        }
        catch (OperationCanceledException)
        {
            if (revision == _revision)
            {
                StatusMessage = "脚本生成已取消。";
                AppendLog(StatusMessage);
            }
        }
        catch (Exception ex)
        {
            if (revision != _revision)
                return;
            StatusMessage = $"生成脚本失败：{ex.Message}";
            AppendLog(StatusMessage);
        }
        finally
        {
            if (revision == _revision)
            {
                _generatingScripts = false;
                EndBusy();
            }
        }
    }

    private static string GetCategoryName(string category) => category switch
    {
        "Different" => "差异记录",
        "OnlyInSource" => "仅在源库",
        "OnlyInTarget" => "仅在目标库",
        "Identical" => "完全一致",
        _ => category,
    };

}

/// <summary>动态列数据行（UI 绑定，支持按索引访问值）。</summary>
public sealed class DataRowItem
{
    private readonly IReadOnlyList<string> _values;

    public DataRowItem(IReadOnlyList<string> values)
    {
        _values = values;
    }

    /// <summary>按列索引取值（用于 DataGrid 的 [i] 绑定）。</summary>
    public string this[int index] => index >= 0 && index < _values.Count ? _values[index] : string.Empty;
}
