using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DatabaseManager.AppCore.Common;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;

namespace DatabaseManager.AppCore.ViewModels;

/// <summary>
/// 任务中心 ViewModel：查看本会话全部后台任务（运行中/已完成/失败/取消），
/// 取消运行中的任务、查看任务日志与跨会话历史。
/// </summary>
public partial class TaskCenterViewModel : ViewModelBase
{
    private readonly ITaskCenterService _taskCenter;

    /// <summary>本会话任务列表（最新在前）。</summary>
    public ObservableCollection<TaskRun> Runs { get; } = new();

    /// <summary>跨会话历史。</summary>
    public ObservableCollection<TaskHistoryEntry> History { get; } = new();

    [ObservableProperty]
    private TaskRun? _selectedRun;
    [ObservableProperty]
    private TaskHistoryEntry? _selectedHistory;

    [ObservableProperty]
    private bool _hasHistory;

    private bool _watching;

    public TaskCenterViewModel(ITaskCenterService taskCenter)
    {
        _taskCenter = taskCenter;
    }

    public void Open()
    {
        if (!_watching)
        {
            _watching = true;
            _taskCenter.RunsChanged += SyncRuns;
        }
        Refresh();
    }

    public void Close()
    {
        _taskCenter.RunsChanged -= SyncRuns;
        _watching = false;
    }

    private void SyncRuns()
    {
        var current = _taskCenter.Runs;
        var retained = current.ToHashSet();
        for (int i = Runs.Count - 1; i >= 0; i--)
            if (!retained.Contains(Runs[i])) Runs.RemoveAt(i);
        for (int i = 0; i < current.Count; i++)
            if (i >= Runs.Count || !ReferenceEquals(Runs[i], current[i])) Runs.Insert(i, current[i]);
        if (SelectedRun is not null && !retained.Contains(SelectedRun)) SelectedRun = null;
    }

    /// <summary>手动刷新和打开窗口时读取历史；日志批次不触发磁盘读取。</summary>
    [RelayCommand]
    private void Refresh()
    {
        SyncRuns();
        History.Clear();
        foreach (var entry in _taskCenter.GetHistory())
        {
            History.Add(entry);
        }

        HasHistory = History.Count > 0;
    }

    [RelayCommand]
    private void Cancel(TaskRun? run)
    {
        if (run is { State: TaskRunState.Running })
        {
            _taskCenter.Cancel(run.Id);
        }
    }

    [RelayCommand]
    private void CancelSelected()
    {
        Cancel(SelectedRun);
    }
}
