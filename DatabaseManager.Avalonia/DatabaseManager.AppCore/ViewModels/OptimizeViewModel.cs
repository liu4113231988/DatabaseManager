using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DatabaseManager.AppCore.Common;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;

namespace DatabaseManager.AppCore.ViewModels;

/// <summary>
/// 数据库优化 ViewModel（阶段 4）。
/// 选择连接并执行数据库优化，查看优化前后的数据长度。
/// </summary>
public partial class OptimizeViewModel : ToolViewModelBase
{
    private readonly IDbConnectionService _connectionService;
    private readonly IOptimizeService _optimizeService;
    private bool _closed;
    public Func<string, Task<bool>>? ConfirmOptimize { get; set; }
    partial void OnSelectedConnectionChanged(ConnectionItem? value) => Results.Clear();
    public void Close() { _closed = true; ConfirmOptimize = null; CancelConnectionRefresh(); CancelBusy(); }

    /// <summary>全部已保存连接。</summary>
    public ObservableCollection<ConnectionItem> Connections { get; } = new();

    /// <summary>优化结果。</summary>
    public ObservableCollection<OptimizeResultItem> Results { get; } = new();

    [ObservableProperty]
    private ConnectionItem? _selectedConnection;

    public OptimizeViewModel(IDbConnectionService connectionService, IOptimizeService optimizeService)
    {
        _connectionService = connectionService;
        _optimizeService = optimizeService;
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

    [RelayCommand]
    private async Task ExecuteAsync()
    {
        if (IsBusy || _closed || SelectedConnection is null)
        {
            StatusMessage = "请选择连接。";
            return;
        }

        var target = SelectedConnection.Clone();
        var token = BeginBusy();
        StatusMessage = string.Empty;
        Results.Clear();
        Logs.Clear();

        try
        {
            if (ConfirmOptimize is null || !await ConfirmOptimize($"目标：{target.Description}\n数据库级优化可能锁定对象、占用磁盘空间并修改存储结构。已提交的操作不能整体回滚。是否继续？"))
            { StatusMessage = "已取消优化，未执行。"; return; }
            token.ThrowIfCancellationRequested();
            var saved = string.IsNullOrWhiteSpace(target.Id) ? null : await _connectionService.GetConnectionByIdAsync(target.Id, token);
            if (_closed || saved is null || !target.HasSameExecutionTarget(saved) || SelectedConnection is not { } current || !target.HasSameExecutionTarget(current))
            { StatusMessage = "连接已变化，未执行优化。"; return; }
            var progress = new Progress<string>(m => { if (BusyToken == token && !_closed) AppendLog(m); });

            AppendLog($"连接：{target.Description}");
            AppendLog("开始优化...");

            var results = await _optimizeService.OptimizeAsync(saved.Clone(), progress, token);

            if (_closed || SelectedConnection is not { } after || !target.HasSameExecutionTarget(after)) return;
            foreach (var result in results)
            {
                Results.Add(result);
            }

            var okCount = results.Count(r => r.IsOK);
            var failCount = results.Count - okCount;
            if (results.Count == 0)
            {
                StatusMessage = "未处理任何对象，请查看日志（无需维护或未找到符合条件的对象）。";
                AppendLog(StatusMessage);
            }
            else if (okCount == 0)
            {
                StatusMessage = $"优化失败，共 {results.Count} 个对象全部失败。";
                AppendLog(StatusMessage);
            }
            else if (failCount > 0)
            {
                StatusMessage = $"优化完成，共处理 {results.Count} 个对象（成功 {okCount}，失败 {failCount}）。";
                AppendLog(StatusMessage);
            }
            else
            {
                StatusMessage = $"优化完成，共处理 {results.Count} 个对象。";
                AppendLog(StatusMessage);
            }
        }
        catch (OperationCanceledException ex)
        {
            StatusMessage = $"优化已取消，已提交操作不会自动回滚。{ex.Message}";
            AppendLog(StatusMessage);
        }
        catch (Exception ex)
        {
            StatusMessage = $"优化失败：{ex.Message}";
            AppendLog(StatusMessage);
        }
        finally
        {
            EndBusy();
        }
    }

}
