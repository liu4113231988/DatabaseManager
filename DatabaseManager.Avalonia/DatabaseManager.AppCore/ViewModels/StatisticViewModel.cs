using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DatabaseManager.AppCore.Common;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;

namespace DatabaseManager.AppCore.ViewModels;

/// <summary>
/// 数据库统计 ViewModel（阶段 5）。
/// 选择连接与统计类型（表记录数 / 列内容最大长度），执行并查看结果。
/// 执行经任务中心登记（可脱离本窗口观测/取消）。
/// </summary>
public partial class StatisticViewModel : ToolViewModelBase
{
    private readonly IDbConnectionService _connectionService;
    private readonly IStatisticService _statisticService;
    private readonly ITaskCenterService _taskCenter;

    /// <summary>全部已保存连接。</summary>
    public ObservableCollection<ConnectionItem> Connections { get; } = new();

    /// <summary>统计类型选项。</summary>
    public ObservableCollection<StatisticTypeOption> StatisticTypes { get; } = new()
    {
        StatisticTypeOption.RecordCount,
        StatisticTypeOption.ColumnLength,
    };

    /// <summary>记录数统计结果。</summary>
    public ObservableCollection<RecordCountItem> RecordCounts { get; } = new();

    /// <summary>列长度统计结果。</summary>
    public ObservableCollection<ColumnLengthItem> ColumnLengths { get; } = new();

    [ObservableProperty]
    private ConnectionItem? _selectedConnection;

    [ObservableProperty]
    private StatisticTypeOption? _selectedStatisticType;

    public StatisticViewModel(IDbConnectionService connectionService, IStatisticService statisticService, ITaskCenterService taskCenter)
    {
        _connectionService = connectionService;
        _statisticService = statisticService;
        _taskCenter = taskCenter;
        SelectedStatisticType = StatisticTypes.FirstOrDefault();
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

    private int _generation;
    private bool _closed;
    public void Close() { _closed = true; CancelConnectionRefresh(); }
    partial void OnSelectedConnectionChanged(ConnectionItem? value) { _generation++; ClearResults(); }
    partial void OnSelectedStatisticTypeChanged(StatisticTypeOption? value) { _generation++; ClearResults(); }

    /// <summary>请求取消正在执行的统计。</summary>
    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void CancelExecute()
    {
        CancelConnectionRefresh();
        if (_currentRun is not { State: TaskRunState.Running } run)
        {
            return;
        }

        StatusMessage = "正在取消统计...";
        _taskCenter.Cancel(run.Id);
    }

    protected override void OnBusyChanged() => CancelExecuteCommand.NotifyCanExecuteChanged();

    [RelayCommand]
    private Task ExecuteAsync()
    {
        if (IsBusy || _closed || SelectedConnection is null)
        {
            StatusMessage = "请选择连接。";
            return Task.CompletedTask;
        }

        var statType = SelectedStatisticType;
        if (statType is null)
        {
            StatusMessage = "请选择统计类型。";
            return Task.CompletedTask;
        }

        IsBusy = true;
        StatusMessage = string.Empty;
        ClearResults(); Logs.Clear();

        var connection = SelectedConnection.Clone(); var generation = _generation;
        var typeName = statType.DisplayName;

        AppendLog($"连接：{connection.Description}");
        AppendLog($"统计类型：{typeName}");
        AppendLog("开始统计...");

        var started = _taskCenter.Run($"统计 {connection.Description}（{typeName}）", "统计", async (run, ct) =>
        {
            bool show() => !_closed && generation == _generation;
            try
            {
                string summary;
                if (statType.Value == StatisticTypeOption.RecordCount.Value)
                {
                    var results = await _statisticService.CountTableRecordsAsync(connection, run.Report, ct);
                    ct.ThrowIfCancellationRequested();
                    if (show()) foreach (var item in results) RecordCounts.Add(item);
                    summary = $"统计完成，共 {results.Count} 张表。";
                }
                else
                {
                    var results = await _statisticService.GetTableColumnLengthsAsync(connection, run.Report, ct);
                    ct.ThrowIfCancellationRequested();
                    if (show()) foreach (var item in results) ColumnLengths.Add(item);
                    summary = $"统计完成，共 {results.Count} 个字符列。";
                }
                run.ResultSummary = summary;
                if (show()) { StatusMessage = summary; AppendLog(summary); }
            }
            catch (OperationCanceledException)
            {
                run.ResultSummary = "统计已取消，未展示不完整结果。";
                if (show()) { StatusMessage = run.ResultSummary; AppendLog(StatusMessage); }
                throw;
            }
            catch (Exception ex)
            {
                if (show()) { StatusMessage = $"统计失败：{ex.Message}"; AppendLog(StatusMessage); }
                throw;
            }
            finally
            {
                if (show())
                    foreach (var message in run.GetLogSnapshot().TakeLast(100)) AppendLog(message);
                _currentRun = null;
                IsBusy = false;
            }
        });
        _currentRun = started.State == TaskRunState.Running ? started : null;
        return Task.CompletedTask;
    }

    private TaskRun? _currentRun;

    private void ClearResults()
    {
        RecordCounts.Clear();
        ColumnLengths.Clear();
    }
}
