using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Common;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;

namespace DatabaseManager.AppCore.ViewModels;

/// <summary>
/// 数据库备份 ViewModel（阶段 5）。
/// 选择连接，配置保存文件夹 / 客户端工具路径 / 是否压缩，执行数据库备份/恢复。
/// 执行经任务中心登记（可脱离本窗口观测/取消）。
/// </summary>
public partial class BackupViewModel : ToolViewModelBase
{
    private readonly IDbConnectionService _connectionService;
    private readonly IBackupService _backupService;
    private readonly ITaskCenterService _taskCenter;
    private TaskRun? _currentRun;
    private bool _closed;
    public Func<string, string, bool, Task<bool>>? ConfirmRestore { get; set; }
    public void Close()
    {
        _closed = true;
        CancelConnectionRefresh();
        ConfirmRestore = null;
    }
    private ConnectionItem? _targetConnection;

    /// <summary>全部已保存连接。</summary>
    public ObservableCollection<ConnectionItem> Connections { get; } = new();

    [ObservableProperty]
    private ConnectionItem? _selectedConnection;

    [ObservableProperty]
    private string _saveFolder = "Backup";

    [ObservableProperty]
    private string? _clientToolFilePath;

    [ObservableProperty]
    private string? _restoreFilePath;

    [ObservableProperty]
    private bool _zipFile = true;

    public BackupViewModel(IDbConnectionService connectionService, IBackupService backupService, ITaskCenterService taskCenter)
    {
        _connectionService = connectionService;
        _backupService = backupService;
        _taskCenter = taskCenter;
        Logs.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasLogs));
    }

    public bool HasLogs => Logs.Count > 0;

    protected override void OnBusyChanged()
    {
        BackupCommand.NotifyCanExecuteChanged();
        RestoreCommand.NotifyCanExecuteChanged();
        CancelBackupCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanBackup));
        OnPropertyChanged(nameof(CanRestore));
    }

    partial void OnSelectedConnectionChanged(ConnectionItem? value)
    {
        OnBusyChanged();
        OnPropertyChanged(nameof(NeedsClientTool));
        OnPropertyChanged(nameof(RestoreSourceLabel));
        OnPropertyChanged(nameof(RestoreSourcePlaceholder));
    }

    public bool CanBackup => !IsBusy && SelectedConnection is { } c && DefaultBackupService.SupportsBackup(c);
    public bool CanRestore => !IsBusy && SelectedConnection is { } c && DefaultBackupService.SupportsRestore(c);

    /// <summary>是否需要外部客户端工具：SQLite/DuckDB 为文件操作，SQL Server 走内置备份。</summary>
    public bool NeedsClientTool => SelectedConnection is { } c
        && ConnectionHelper.ParseDatabaseType(c.DatabaseType)
            is DatabaseType.MySql or DatabaseType.Postgres or DatabaseType.KingbaseES
            or DatabaseType.Oracle or DatabaseType.DM;

    public bool RestoreFromDirectory => SelectedConnection is { } c
        && ConnectionHelper.ParseDatabaseType(c.DatabaseType) == DatabaseType.DuckDB;

    public string RestoreSourceLabel => RestoreFromDirectory ? "恢复目录" : "恢复文件";

    public string RestoreSourcePlaceholder => RestoreFromDirectory
        ? "选择 DuckDB 导出的备份目录"
        : "选择要恢复的备份文件";

    public void SetTargetConnection(ConnectionItem connection)
    {
        CancelConnectionRefresh();
        _targetConnection = connection.Clone();
        ApplyTargetConnection(_targetConnection);
    }

    /// <summary>加载已保存连接并刷新选择。</summary>
    public Task<bool> RefreshConnectionsAsync(CancellationToken cancellationToken = default)
    {
        if (_targetConnection is { } target)
        {
            if (IsBusy || cancellationToken.IsCancellationRequested)
                return Task.FromResult(false);

            ApplyTargetConnection(target);
            return Task.FromResult(true);
        }

        var previousId = SelectedConnection?.Id;

        return RefreshConnectionListAsync(_connectionService, Connections, () =>
        {
            SelectedConnection = Connections.FirstOrDefault(c => c.Id == previousId) ?? Connections.FirstOrDefault();
        }, cancellationToken);
    }

    private void ApplyTargetConnection(ConnectionItem connection)
    {
        var target = connection.Clone();
        Connections.Clear();
        Connections.Add(target);
        SelectedConnection = target;
    }

    [RelayCommand(CanExecute = nameof(CanBackup))]
    private async Task BackupAsync()
    {
        if (SelectedConnection is null)
        {
            StatusMessage = "请选择连接。";
            return;
        }

        if (string.IsNullOrWhiteSpace(SaveFolder))
        {
            StatusMessage = "请设置备份保存文件夹。";
            return;
        }

        IsBusy = true;
        StatusMessage = string.Empty;
        Logs.Clear();

        var connection = SelectedConnection.Clone();
        var saveFolder = SaveFolder;
        var clientTool = NeedsClientTool ? ClientToolFilePath : null;
        var zip = ZipFile;

        AppendLog($"连接：{connection.Description}");
        AppendLog($"保存文件夹：{saveFolder}");
        AppendLog("开始备份...");

        // 经任务中心登记：窗口中途关闭后备份仍可观测/取消。
        var task = _taskCenter.Run($"备份 {connection.Description}", "备份", async (run, ct) =>
        {
            var feedbackBuffer = new List<string>();
            void CollectFeedback(string message)
            {
                lock (feedbackBuffer) feedbackBuffer.Add(message);
                run.Report(message);
            }

            try
            {
                var result = await _backupService.BackupAsync(connection, saveFolder, clientTool, zip, CollectFeedback, ct);

                foreach (var line in feedbackBuffer)
                    AppendLog(line);

                StatusMessage = result.IsOK
                    ? $"备份成功，文件：{result.FilePath}"
                    : $"备份失败：{result.Message}";
                AppendLog(StatusMessage);
                run.ResultSummary = StatusMessage;
                if (!result.IsOK)
                    throw new InvalidOperationException(result.Message);
                run.HasCommittedResult = true;
            }
            catch (OperationCanceledException)
            {
                StatusMessage = "备份已取消。";
                AppendLog(StatusMessage);
                throw;
            }
            catch (Exception ex)
            {
                StatusMessage = $"备份失败：{ex.Message}";
                AppendLog(StatusMessage);
                throw;
            }
            finally
            {
                _currentRun = null;
                IsBusy = false;
            }
        });
        _currentRun = task.State == TaskRunState.Running ? task : null;
    }

    [RelayCommand(CanExecute = nameof(CanRestore))]
    private async Task RestoreAsync()
    {
        if (!CanRestore || _closed || SelectedConnection == null) return;
        var connection = SelectedConnection.Clone();
        var pathText = RestoreFilePath;
        var clientTool = NeedsClientTool ? ClientToolFilePath : null;
        var directory = RestoreFromDirectory;
        string restoreFile;
        static (long, DateTime) FileStamp(string path)
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc) : (-1, default);
        }
        var sourceStamp = (string path) => directory
            ? (Directory.GetLastWriteTimeUtc(path), FileStamp(Path.Combine(path, "schema.sql")), FileStamp(Path.Combine(path, "load.sql")))
            : (default(DateTime), FileStamp(path), default((long, DateTime)));
        try
        {
            if (string.IsNullOrWhiteSpace(pathText) || !(directory ? Directory.Exists(pathText) : File.Exists(pathText)))
            {
                StatusMessage = directory ? "请选择有效的备份目录。" : "请选择有效的备份文件。";
                return;
            }
            restoreFile = Path.GetFullPath(pathText);
            var stamp = sourceStamp(restoreFile);
            IsBusy = true;
            if (ConfirmRestore == null || !await ConfirmRestore(connection.Description, restoreFile, directory))
            {
                StatusMessage = "已取消恢复，目标库未修改。";
                IsBusy = false;
                return;
            }
            if (_closed || SelectedConnection?.HasSameExecutionTarget(connection) != true || RestoreFilePath != pathText
                || clientTool != (NeedsClientTool ? ClientToolFilePath : null)
                || !(directory ? Directory.Exists(restoreFile) : File.Exists(restoreFile)) || stamp != sourceStamp(restoreFile))
            {
                StatusMessage = "恢复目标或备份来源已变化，未执行；请重新确认。";
                IsBusy = false;
                return;
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"无法确认备份来源，未执行：{ex.Message}";
            IsBusy = false;
            return;
        }
        StatusMessage = string.Empty;
        Logs.Clear();
        AppendLog($"连接：{connection.Description}");
        AppendLog($"恢复文件：{restoreFile}");
        AppendLog("开始恢复...");

        var task = _taskCenter.Run($"恢复 {connection.Description}", "恢复", async (run, ct) =>
        {
            var feedbackBuffer = new List<string>();
            void CollectFeedback(string message)
            {
                lock (feedbackBuffer) feedbackBuffer.Add(message);
                run.Report(message);
            }

            try
            {
                var result = await _backupService.RestoreAsync(connection, restoreFile, clientTool, CollectFeedback, ct);

                foreach (var line in feedbackBuffer)
                    AppendLog(line);
                if (!result.IsOK)
                    throw new InvalidOperationException(result.Message);

                run.HasCommittedResult = true;
                StatusMessage = "恢复成功。请重新连接并验证数据库对象。";
                AppendLog(StatusMessage);
                run.ResultSummary = StatusMessage;
            }
            catch (OperationCanceledException)
            {
                StatusMessage = "恢复已取消。";
                AppendLog(StatusMessage);
                throw;
            }
            catch (Exception ex)
            {
                StatusMessage = $"恢复失败：{ex.Message}";
                AppendLog(StatusMessage);
                throw;
            }
            finally
            {
                _currentRun = null;
                IsBusy = false;
            }
        });
        _currentRun = task.State == TaskRunState.Running ? task : null;
    }

    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void CancelBackup()
    {
        if (_currentRun is null)
        {
            return;
        }

        try
        {
            AppendLog("请求取消备份...");
            _taskCenter.Cancel(_currentRun.Id);
        }
        catch (Exception ex)
        {
            StatusMessage = $"取消失败：{ex.Message}";
            AppendLog(StatusMessage);
        }
    }
}
