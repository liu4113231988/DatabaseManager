using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace DatabaseManager.AppCore.Models;

/// <summary>后台任务状态。</summary>
public enum TaskRunState
{
    Running = 0,
    Completed = 1,
    Failed = 2,
    Cancelled = 3,
}

/// <summary>
/// 任务中心的一条后台任务（转换/导入导出/备份/统计/脚本执行等）。
/// 属性只在 UI 线程更新（由 <see cref="Services.ITaskCenterService"/> 保证），
/// 后台工作通过 <see cref="Report"/>/<see cref="Log"/> 回报进度与日志。
/// </summary>
public partial class TaskRun : ObservableObject
{
    public string Id { get; } = Guid.NewGuid().ToString("N");

    public string Title { get; }

    public string Category { get; }

    // The operation crossed its final commit/rename boundary. Cancellation can no longer undo it.
    internal bool HasCommittedResult { get; set; }

    public DateTime StartedAt { get; } = DateTime.Now;

    public DateTime? FinishedAt { get; internal set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText), nameof(DurationText), nameof(ProgressOrResult))]
    private TaskRunState _state = TaskRunState.Running;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DurationText), nameof(ProgressOrResult))]
    private string _progressText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressOrResult))]
    private string _resultSummary = string.Empty;

    public string ProgressOrResult => State == TaskRunState.Running ? ProgressText : ResultSummary;

    // Only the selected row's text binding reads this; one invalidation per drained burst.
    public string DisplayLogText => string.Join(Environment.NewLine, GetLogSnapshot());

    /// <summary>取消令牌源（任务执行期间可取消）。</summary>
    public CancellationTokenSource Cts { get; } = new();

    /// <summary>任务日志（有 UI 时在创建线程追加，上限 500 行）。</summary>
    public ObservableCollection<string> Logs { get; } = new();

    /// <summary>状态显示文本。</summary>
    public string StateText => State switch
    {
        TaskRunState.Running => "运行中",
        TaskRunState.Completed => "已完成",
        TaskRunState.Failed => "失败",
        TaskRunState.Cancelled => "已取消",
        _ => State.ToString(),
    };

    /// <summary>开始时间显示文本。</summary>
    public string StartedAtText => StartedAt.ToString("HH:mm:ss");

    /// <summary>耗时显示文本（运行中按当前时间估算）。</summary>
    public string DurationText
    {
        get
        {
            var end = FinishedAt ?? DateTime.Now;
            var elapsed = end - StartedAt;
            return elapsed.TotalMinutes >= 1
                ? $"{(int)elapsed.TotalMinutes}m{elapsed.Seconds:00}s"
                : $"{elapsed.TotalSeconds:0.0}s";
        }
    }

    private const int MaxLogLines = 500;
    private readonly object _logGate = new();
    private readonly Queue<string> _recordedLogs = new();
    private readonly Queue<string> _pendingLogs = new();
    private readonly SynchronizationContext? _context;
    private readonly int _ownerThreadId;
    private string? _pendingProgress;
    private bool _dispatchScheduled;
    private bool _draining;

    public TaskRun(string title, string category)
    {
        Title = title;
        Category = category;
        _context = SynchronizationContext.Current;
        _ownerThreadId = Environment.CurrentManagedThreadId;
    }

    public IReadOnlyList<string> GetLogSnapshot()
    {
        lock (_logGate) return _recordedLogs.ToArray();
    }

    /// <summary>回报进度文本并追加日志（可从后台线程调用）。</summary>
    public void Report(string message) => Publish(message, updateProgress: true);

    public void Log(string message) => Report(message);

    internal void AppendLog(string message) => Publish(message, updateProgress: false);

    private void Publish(string? message, bool updateProgress)
    {
        bool post;
        lock (_logGate)
        {
            if (updateProgress)
                _pendingProgress = message ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(message))
            {
                string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
                EnqueueCapped(_recordedLogs, line);
                EnqueueCapped(_pendingLogs, line);
            }
            else if (!updateProgress)
            {
                return;
            }

            // Progress<T> uses the thread pool without a context. Drain synchronously
            // under the same lock in that case so collection mutations cannot overlap.
            if (_context is null || Environment.CurrentManagedThreadId == _ownerThreadId)
            {
                DrainLocked();
                return;
            }

            post = !_dispatchScheduled;
            _dispatchScheduled = true;
        }

        // At most one callback is queued, even during bursty imports.
        if (post)
        {
            _context.Post(_ =>
            {
                lock (_logGate)
                {
                    _dispatchScheduled = false;
                    DrainLocked();
                }
            }, null);
        }
    }

    private static void EnqueueCapped(Queue<string> queue, string value)
    {
        if (queue.Count == MaxLogLines) queue.Dequeue();
        queue.Enqueue(value);
    }

    private void DrainLocked()
    {
        if (_draining) return;
        _draining = true;
        bool hadLines = _pendingLogs.Count > 0;
        try
        {
            while (_pendingProgress is not null || _pendingLogs.Count > 0)
            {
                if (_pendingProgress is { } progress)
                {
                    _pendingProgress = null;
                    ProgressText = progress;
                }

                if (_pendingLogs.TryDequeue(out var line))
                {
                    if (Logs.Count == MaxLogLines) Logs.RemoveAt(0);
                    Logs.Add(line);
                }
            }
        }
        finally
        {
            _draining = false;
            if (hadLines) OnPropertyChanged(nameof(DisplayLogText));
        }
    }
}
