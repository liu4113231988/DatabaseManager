using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;

internal static class TaskOutcomeChecks
{
    public static async Task RunAsync()
    {
        var connection = new ConnectionItem
        {
            Id = "sqlite", Name = "SQLite", DatabaseType = "Sqlite", Database = "test.db"
        };
        var backup = new StubBackupService { Result = new BackupResultItem(false, "disk full", "") };
        var tasks = new DefaultTaskCenterService();
        var vm = new BackupViewModel(new QueryExecutionChecks.Connections(connection), backup, tasks);
        vm.SelectedConnection = connection;
        vm.SaveFolder = Path.GetTempPath();

        TaskRun? finished = null;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tasks.TaskFinished += run =>
        {
            finished = run;
            completion.TrySetResult();
        };

        await vm.BackupCommand.ExecuteAsync(null);
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Check(finished?.State == TaskRunState.Failed,
            $"A failed backup result must mark the task Failed, actual {finished?.State}, summary={finished?.ResultSummary}.");
        Check(finished!.ResultSummary.Contains("disk full", StringComparison.Ordinal),
            "The failure reason must remain visible in the task summary.");

        var success = await RunTaskAsync(tasks, (_, _) => Task.CompletedTask);
        Check(success.State == TaskRunState.Completed, "Successful work should complete the task.");

        var exception = await RunTaskAsync(tasks, (_, _) => throw new InvalidOperationException("boom"));
        Check(exception.State == TaskRunState.Failed && exception.ResultSummary.Contains("boom"),
            "Unhandled service exceptions should fail the task and retain the reason.");

        var cancelled = await RunTaskAsync(tasks, (_, ct) => throw new OperationCanceledException(ct));
        Check(cancelled.State == TaskRunState.Cancelled, "Cancellation should be reported as cancelled.");

        Console.WriteLine("Task outcome checks passed: success, failure, exception and cancellation states.");
    }

    private static async Task<TaskRun> RunTaskAsync(ITaskCenterService tasks, Func<TaskRun, CancellationToken, Task> work)
    {
        var run = tasks.Run("test", "regression", work);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (run.State == TaskRunState.Running)
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Task did not finish.");
            await Task.Delay(10);
        }
        return run;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class StubBackupService : IBackupService
    {
        public BackupResultItem Result { get; set; } = new(true, "ok", "backup.zip");

        public Task<BackupResultItem> BackupAsync(ConnectionItem connection, string saveFolder,
            string? clientToolFilePath, bool zipFile, Action<string>? onFeedback = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(Result);

        public Task<BackupResultItem> RestoreAsync(ConnectionItem connection, string backupFilePath,
            string? clientToolFilePath, Action<string>? onFeedback = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(Result);
    }
}
