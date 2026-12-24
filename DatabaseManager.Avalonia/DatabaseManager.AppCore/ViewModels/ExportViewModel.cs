using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DatabaseManager.AppCore.Common;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;

namespace DatabaseManager.AppCore.ViewModels;

/// <summary>
/// 数据导出 ViewModel（阶段 6 / M6）。对应原 WinForms <c>frmExportData</c>。
/// 选择连接/表/视图与导出格式，导出数据到 CSV / Excel / SQL / JSON / XML 文件。
/// 支持文本编码选择与起始页续传。
/// </summary>
public partial class ExportViewModel : ToolViewModelBase
{
    private readonly IDbConnectionService _connectionService;
    private readonly IExportImportService _exportImportService;
    private readonly ITaskCenterService _taskCenter;
    private TaskRun? _currentRun;
    private bool _closed;
    public Func<string, Task<bool>>? ConfirmOverwrite { get; set; }
    public void Close() { _closed = true; ConfirmOverwrite = null; _loadTableVersion++; CancelConnectionRefresh(); }

    /// <summary>快速切换连接时，淘汰过期的异步加载结果（竞态防护）。</summary>
    private int _loadTableVersion;

    /// <summary>全部已保存连接。</summary>
    public ObservableCollection<ConnectionItem> Connections { get; } = new();

    /// <summary>表/视图列表（可勾选，预选勾选状态会在刷新时按名称恢复）。</summary>
    public ObservableCollection<ExportTableItem> Tables { get; } = new();

    /// <summary>导出格式。</summary>
    public IReadOnlyList<string> Formats { get; }

    /// <summary>文本编码选项。</summary>
    public IReadOnlyList<string> EncodingOptions { get; } = DatabaseManager.FileUtility.TextEncoding.CommonNames;

    [ObservableProperty]
    private ConnectionItem? _selectedConnection;

    [ObservableProperty]
    private ExportTableItem? _selectedTable;

    [ObservableProperty]
    private string _selectedFormat = "Excel";

    [ObservableProperty]
    private string _selectedEncoding = DatabaseManager.FileUtility.TextEncoding.CommonNames[0];

    [ObservableProperty]
    private long _startPageNumber = 1;

    [ObservableProperty]
    private string _filePath = string.Empty;

    [ObservableProperty]
    private bool _showColumnNames = true;

    [ObservableProperty]
    private bool _isTablesLoading;

    public ExportViewModel(IDbConnectionService connectionService, IExportImportService exportImportService, ITaskCenterService taskCenter)
    {
        _connectionService = connectionService;
        _exportImportService = exportImportService;
        _taskCenter = taskCenter;

        Formats = _exportImportService.GetExportFormats();
        if (Formats.Count > 0)
        {
            SelectedFormat = Formats[0];
        }
    }

    /// <summary>加载已保存连接并刷新选择。</summary>
    public Task<bool> RefreshConnectionsAsync(CancellationToken cancellationToken = default)
    {
        var previousId = SelectedConnection?.Id;

        return RefreshConnectionListAsync(_connectionService, Connections, () =>
        {
            SelectedConnection = Connections.FirstOrDefault(c => c.Id == previousId) ?? Connections.FirstOrDefault();
        }, cancellationToken);
    }

    partial void OnSelectedConnectionChanged(ConnectionItem? value)
    {
        _ = LoadTablesAsync(value);
    }

    private async Task LoadTablesAsync(ConnectionItem? connection)
    {
        // 捕获当前版本号；如果后续发起了新的加载，当前结果抵达时应被丢弃。
        var currentVersion = ++_loadTableVersion;

        SelectedTable = null;
        if (connection is null)
        {
            Tables.Clear();
            IsTablesLoading = false;
            return;
        }

        // 预选表同步：加载前先记住当前勾选的 (Schema,Name) 集合，刷新后还原。
        var preSelected = new HashSet<(string? Schema, string Name)>(
            Tables.Where(t => t.IsSelected).Select(t => (t.Schema, t.Name)));

        IsTablesLoading = true;
        try
        {
            var tables = await Task.Run(() => _exportImportService.GetTablesAsync(connection));

            // 竞态检查：如果版本号不再匹配，说明用户已经切换过连接或重入加载。
            if (currentVersion != _loadTableVersion)
                return;

            Tables.Clear();
            foreach (var table in tables)
            {
                table.IsSelected = preSelected.Contains((table.Schema, table.Name));
                Tables.Add(table);
            }

            StatusMessage = $"已加载 {Tables.Count} 个对象。";
        }
        catch (Exception ex)
        {
            if (currentVersion != _loadTableVersion)
                return;

            Tables.Clear();
            StatusMessage = $"加载表列表失败：{ex.Message}";
        }
        finally
        {
            if (currentVersion == _loadTableVersion)
            {
                IsTablesLoading = false;
            }
        }
    }

    /// <summary>设置导出文件路径（由 UI 文件对话框调用）。</summary>
    public void SetFilePath(string? path)
    {
        FilePath = path ?? string.Empty;
    }

    /// <summary>取消正在进行的导出（经任务中心）。</summary>
    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void CancelExport()
    {
        CancelConnectionRefresh();
        if (_currentRun is not null)
        {
            StatusMessage = "正在取消导出...";
            _taskCenter.Cancel(_currentRun.Id);
        }
    }

    protected override void OnBusyChanged() => CancelExportCommand.NotifyCanExecuteChanged();

    [RelayCommand]
    private async Task ExportAsync()
    {
        if (IsBusy || _closed) return;
        if (IsTablesLoading)
        {
            StatusMessage = "正在加载表列表，请稍候。";
            return;
        }

        if (SelectedConnection is null)
        {
            StatusMessage = "请选择连接。";
            return;
        }

        if (SelectedTable is null || !Tables.Contains(SelectedTable))
        {
            StatusMessage = "请选择要导出的表/视图。";
            return;
        }

        if (string.IsNullOrWhiteSpace(FilePath))
        {
            StatusMessage = "请选择导出文件路径。";
            return;
        }

        IsBusy = true;
        StatusMessage = string.Empty;
        Logs.Clear();

        var selected = SelectedConnection;
        var connection = selected.Clone();
        var table = SelectedTable;
        var format = SelectedFormat;
        var filePath = FilePath;
        var showColumnNames = ShowColumnNames;
        var encoding = SelectedEncoding;
        var startPage = StartPageNumber;

        try
        {
            var info = new FileInfo(filePath);
            if (info.Exists)
            {
                if (startPage > 1) { IsBusy = false; StatusMessage = "从指定页导出的只是剩余数据，请另存新文件，不能覆盖已有输出。"; return; }
                var stamp = (info.Length, info.LastWriteTimeUtc);
                if (ConfirmOverwrite is null || !await ConfirmOverwrite($"替换已有导出文件？\n{info.FullName}"))
                { IsBusy = false; StatusMessage = "已取消覆盖。"; return; }
                info.Refresh();
                if (!info.Exists || stamp != (info.Length, info.LastWriteTimeUtc))
                { IsBusy = false; StatusMessage = "目标文件已变化，请重新确认。"; return; }
            }
            var saved = string.IsNullOrWhiteSpace(connection.Id) ? null : await _connectionService.GetConnectionByIdAsync(connection.Id);
            if (_closed || saved is null || !connection.HasSameExecutionTarget(saved) ||
                !ReferenceEquals(selected, SelectedConnection) || !ReferenceEquals(table, SelectedTable) || !Tables.Contains(table) || FilePath != filePath)
            { IsBusy = false; StatusMessage = "导出连接、对象或文件路径已变更，未执行。"; return; }
            connection = saved.Clone();
        }
        catch (Exception ex) { IsBusy = false; StatusMessage = $"无法核对导出目标：{ex.Message}"; return; }

        AppendLog($"连接：{connection.Description}");
        AppendLog($"对象：{table.DisplayName}{(table.IsView ? "（视图）" : "（表）")}");
        AppendLog($"格式：{format}");
        AppendLog($"文件：{filePath}");
        if (startPage > 1)
        {
            AppendLog($"起始页：{startPage}（另存剩余数据，不追加原文件）");
        }
        AppendLog("开始导出...");

        // 经任务中心登记：窗口中途关闭后导出仍可观测/取消。
        var submittedRun = _taskCenter.Run($"导出 {table.DisplayName} → {format}", "导出", async (run, ct) =>
        {
            try
            {
                var feedback = new List<string>();
                void Collect(string line) { feedback.Add(line); run.Report(line); }
                // File readers/writers and some database providers can run synchronously.
                // Keep the desktop responsive so the user can request cancellation during I/O.
                var result = await Task.Run(() => _exportImportService.ExportDataAsync(
                    connection,
                    table.Name,
                    table.Schema,
                    isView: table.IsView,
                    format,
                    filePath,
                    showColumnNames,
                    encoding,
                    startPage,
                    Collect,
                    ct));

                foreach (var line in feedback.Where(line => line != result.Message)) AppendLog(line);
                StatusMessage = result.Message;
                AppendLog(StatusMessage);
                run.ResultSummary = StatusMessage;
                if (result.IsCancelled) throw new OperationCanceledException(StatusMessage, ct);
                if (!result.IsSuccess) throw new InvalidOperationException(StatusMessage);
                run.HasCommittedResult = true;
            }
            finally
            {
                _currentRun = null;
                IsBusy = false;
            }
        });
        if (IsBusy) _currentRun = submittedRun;
    }
}
