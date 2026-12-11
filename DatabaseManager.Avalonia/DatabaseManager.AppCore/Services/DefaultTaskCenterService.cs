using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using DatabaseManager.AppCore.Models;

namespace DatabaseManager.AppCore.Services;

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true,
    AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip)]
[JsonSerializable(typeof(List<TaskHistoryEntry>))]
internal partial class TaskHistoryJsonContext : JsonSerializerContext;

/// <summary>
/// 任务中心服务实现：内存保留最近 100 条任务；结束的任务追加持久化到
/// Profiles\task-history.json（保留最近 200 条，仿 query-history 的锁 + 静默容错模式）。
/// 必须在 UI 线程调用：TaskRun 的属性/集合更新依赖调用线程即 UI 线程。
/// </summary>
public class DefaultTaskCenterService : ITaskCenterService
{
    private const int MaxRuns = 100;
    private const int MaxHistoryEntries = 200;
    private static readonly object HistoryFileLock = new();

    private readonly string _historyFilePath;
    private readonly List<TaskRun> _runs = new();

    public event Action<TaskRun>? TaskFinished;

    public event Action? RunsChanged;

    public DefaultTaskCenterService()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "Profiles");
        Directory.CreateDirectory(dir);
        _historyFilePath = Path.Combine(dir, "task-history.json");
    }

    public IReadOnlyList<TaskRun> Runs => _runs;

    public int RunningCount => _runs.Count(r => r.State == TaskRunState.Running);

    public bool HasRunning => RunningCount > 0;

    public TaskRun Run(string title, string category, Func<TaskRun, CancellationToken, Task> work)
    {
        var run = Register(title, category);
        _ = ExecuteAsync(run, work);
        return run;
    }

    public TaskRun Register(string title, string category)
    {
        var reporter = new Progress<string>();
        var run = new TaskRun(title, category, reporter);

        _runs.Insert(0, run);
        while (_runs.Count > MaxRuns)
        {
            int completedIndex = _runs.FindLastIndex(r => r.State != TaskRunState.Running);
            if (completedIndex < 0) break;
            _runs.RemoveAt(completedIndex);
        }

        run.AppendLog("任务已登记。");
        RunsChanged?.Invoke();

        return run;
    }

    private async Task ExecuteAsync(TaskRun run, Func<TaskRun, CancellationToken, Task> work)
    {
        try
        {
            await work(run, run.Cts.Token);

            if (run.Cts.IsCancellationRequested && !run.HasCommittedResult)
            {
                Finalize(run, TaskRunState.Cancelled, string.IsNullOrEmpty(run.ResultSummary) ? "任务已取消。" : run.ResultSummary);
            }
            else
            {
                Finalize(run, TaskRunState.Completed,
                    string.IsNullOrEmpty(run.ResultSummary) ? "任务完成。" : run.ResultSummary);
            }
        }
        catch (OperationCanceledException)
        {
            Finalize(run, TaskRunState.Cancelled, string.IsNullOrEmpty(run.ResultSummary) ? "任务已取消。" : run.ResultSummary);
        }
        catch (Exception ex)
        {
            Finalize(run, TaskRunState.Failed, $"任务失败：{ex.Message}");
        }
    }

    private void Finalize(TaskRun run, TaskRunState state, string summary)
    {
        run.FinishedAt = DateTime.Now;
        run.State = state;
        run.ResultSummary = summary;
        run.AppendLog(summary);

        PersistHistory(run);

        // 任务结束后不再需要取消令牌，及时释放其内部等待句柄。
        try { run.Cts.Dispose(); } catch { /* 忽略 */ }

        TaskFinished?.Invoke(run);
        RunsChanged?.Invoke();
    }

    public void Cancel(string taskId)
    {
        var run = _runs.FirstOrDefault(r => r.Id == taskId);
        if (run is { State: TaskRunState.Running })
        {
            run.AppendLog("已请求取消...");
            run.Cts.Cancel();
        }
    }

    public IReadOnlyList<TaskHistoryEntry> GetHistory()
    {
        lock (HistoryFileLock)
        {
            return LoadHistory();
        }
    }

    private void PersistHistory(TaskRun run)
    {
        try
        {
            lock (HistoryFileLock)
            {
                var entries = LoadHistory();
                entries.Insert(0, new TaskHistoryEntry
                {
                    Title = run.Title,
                    Category = run.Category,
                    State = run.State.ToString(),
                    StartedAt = run.StartedAt,
                    FinishedAt = run.FinishedAt,
                    ResultSummary = run.ResultSummary,
                    Logs = run.GetLogSnapshot().ToList(),
                });

                if (entries.Count > MaxHistoryEntries)
                {
                    entries.RemoveRange(MaxHistoryEntries, entries.Count - MaxHistoryEntries);
                }

                File.WriteAllText(_historyFilePath, JsonSerializer.Serialize(entries, TaskHistoryJsonContext.Default.ListTaskHistoryEntry));
            }
        }
        catch
        {
            // 历史写入失败（磁盘只读等）静默忽略，任务状态仍在内存中可见。
        }
    }

    private List<TaskHistoryEntry> LoadHistory()
    {
        try
        {
            if (!File.Exists(_historyFilePath))
            {
                return new List<TaskHistoryEntry>();
            }

            return JsonSerializer.Deserialize(File.ReadAllText(_historyFilePath), TaskHistoryJsonContext.Default.ListTaskHistoryEntry)
                   ?? new List<TaskHistoryEntry>();
        }
        catch
        {
            return new List<TaskHistoryEntry>();
        }
    }
}
