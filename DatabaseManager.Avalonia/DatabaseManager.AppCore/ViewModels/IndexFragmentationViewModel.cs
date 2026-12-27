using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;

namespace DatabaseManager.AppCore.ViewModels;

public partial class IndexFragmentationViewModel : ToolViewModelBase
{
    private readonly IDbConnectionService _connectionService;
    private readonly IIndexFragmentationService _service;
    private ConnectionItem? _analyzed;
    private bool _closed;
    public Func<string, Task<bool>>? ConfirmRebuild { get; set; }
    public Func<string, Task<bool>>? ConfirmAnalyze { get; set; }
    public ObservableCollection<ConnectionItem> Connections { get; } = new();
    public ObservableCollection<IndexFragmentationItem> Results { get; } = new();
    [ObservableProperty] private ConnectionItem? _selectedConnection;
    [ObservableProperty] private IndexFragmentationItem? _selectedResult;
    public IndexFragmentationViewModel(IDbConnectionService connectionService, IIndexFragmentationService indexFragmentationService)
        => (_connectionService, _service) = (connectionService, indexFragmentationService);

    public Task<bool> RefreshConnectionsAsync(CancellationToken cancellationToken = default)
    {
        var id = SelectedConnection?.Id;
        return RefreshConnectionListAsync(_connectionService, Connections, () =>
            SelectedConnection = Connections.FirstOrDefault(c => c.Id == id) ?? Connections.FirstOrDefault(), cancellationToken);
    }

    partial void OnSelectedConnectionChanged(ConnectionItem? value) => Invalidate();
    private void Invalidate()
    {
        _analyzed = null; SelectedResult = null; Results.Clear();
    }
    public void Close() { _closed = true; ConfirmRebuild = null; ConfirmAnalyze = null; CancelConnectionRefresh(); CancelBusy(); }

    [RelayCommand]
    private async Task AnalyzeAsync()
    {
        if (IsBusy || _closed || SelectedConnection is not { } selected) { StatusMessage = "请选择连接。"; return; }
        var connection = selected.Clone();
        var token = BeginBusy(); Invalidate(); Logs.Clear();
        try
        {
            if (ConnectionHelper.ParseDatabaseType(connection.DatabaseType) is DatabaseInterpreter.Model.DatabaseType.Oracle or DatabaseInterpreter.Model.DatabaseType.DM)
            {
                if (ConfirmAnalyze is null || !await ConfirmAnalyze($"目标：{connection.Description}\n原生 VALIDATE STRUCTURE 分析逐个索引并可能阻塞业务写入。请选择合适的维护时段。是否继续？"))
                { StatusMessage = "已取消分析，未执行。"; return; }
                token.ThrowIfCancellationRequested();
                var saved = string.IsNullOrWhiteSpace(connection.Id) ? null : await _connectionService.GetConnectionByIdAsync(connection.Id, token);
                if (_closed || saved is null || !connection.HasSameExecutionTarget(saved) || SelectedConnection is not { } target || !connection.HasSameExecutionTarget(target))
                { StatusMessage = "连接已变化，未执行分析。"; return; }
            }
            AppendLog($"连接：{connection.Description}");
            var progress = new Progress<string>(m => { if (BusyToken == token && !token.IsCancellationRequested && !_closed) AppendLog(m); });
            var results = await _service.GetIndexFragmentationsAsync(connection, progress, token);
            token.ThrowIfCancellationRequested();
            if (_closed || SelectedConnection is not { } current || !connection.HasSameExecutionTarget(current)) return;
            foreach (var r in results) { r.IsSelected = false; Results.Add(r); }
            _analyzed = connection;
            StatusMessage = $"分析完成，共 {results.Count} 项（SQLite 为全库空闲页，MySQL 为表级空闲空间指标）。";
        }
        catch (OperationCanceledException) { StatusMessage = "分析已取消。"; }
        catch (Exception ex) { StatusMessage = $"分析失败：{ex.Message}"; }
        finally { AppendLog(StatusMessage); EndBusy(); }
    }

    private IndexFragmentationItem[] SelectedItems() =>
        Results.Where(r => r.IsSelected).ToArray() is { Length: > 0 } checkedRows ? checkedRows :
        SelectedResult is { } row && Results.Contains(row) ? [row] : [];

    [RelayCommand]
    private async Task RebuildAsync()
    {
        if (IsBusy || _closed) return;
        if (_analyzed is not { } connection || SelectedConnection is not { } chosen || !connection.HasSameExecutionTarget(chosen))
        { StatusMessage = "连接或分析结果已变化，请重新分析。"; Invalidate(); return; }
        var rows = SelectedItems();
        if (rows.Length == 0) { StatusMessage = "请选择或勾选要整理的索引。"; return; }
        var token = BeginBusy();
        var writeStarted = false;
        try
        {
            var type = ConnectionHelper.ParseDatabaseType(connection.DatabaseType);
            var scope = type switch
            {
                DatabaseInterpreter.Model.DatabaseType.Sqlite => "SQLite：VACUUM 将整理整个数据库文件，不是单个索引。",
                DatabaseInterpreter.Model.DatabaseType.MySql => "MySQL：OPTIMIZE TABLE 将整理所选索引所在的整张表（同表只执行一次）。",
                _ => "只重建所选索引。"
            };
            var objects = string.Join("\n", rows.Take(12).Select(r => $"{r.DisplayTableName} / {r.IndexName}"));
            if (ConfirmRebuild is null ||
                !await ConfirmRebuild($"目标：{connection.Description}\n{scope}\n共选中 {rows.Length} 项：\n{objects}{(rows.Length > 12 ? "\n…" : "")}\n\n可能占用锁及磁盘空间；已提交的操作无法批量回滚。是否继续？"))
            { StatusMessage = "已取消重建。"; return; }
            token.ThrowIfCancellationRequested();
            var saved = string.IsNullOrWhiteSpace(connection.Id) ? null : await _connectionService.GetConnectionByIdAsync(connection.Id, token);
            if (_closed || saved is null || !connection.HasSameExecutionTarget(saved) ||
                SelectedConnection is not { } after || !connection.HasSameExecutionTarget(after) || !rows.SequenceEqual(SelectedItems()))
            { StatusMessage = "目标连接或选择已变化，未执行；请重新分析。"; Invalidate(); return; }
            writeStarted = true;
            var results = await _service.RebuildIndexesAsync(saved.Clone(), rows, token);
            int ok = results.Count(r => r.IsOK);
            foreach (var r in results) AppendLog($"{(r.IsOK ? "[OK]" : "[FAIL]")} {r.Schema}.{r.TableName}/{r.IndexName}：{r.Message}");
            StatusMessage = $"重建结束（成功 {ok}，失败 {results.Count - ok}）。请重新分析以获取当前状态。";
        }
        catch (OperationCanceledException ex) { StatusMessage = writeStarted ? $"已取消剩余操作，已提交部分不会自动回滚。{ex.Message}" : "已取消，未执行重建。"; }
        catch (Exception ex) { StatusMessage = $"重建失败：{ex.Message}"; }
        finally { if (writeStarted) Invalidate(); AppendLog(StatusMessage); EndBusy(); }
    }
}
