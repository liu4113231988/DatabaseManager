using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;

internal static class ScheduleReliabilityChecks
{
    public static void Run()
    {
        string folder = Path.Combine(Path.GetTempPath(), "dbm-sched-rel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var connection = new ConnectionItem
            {
                Id = "c1", Name = "sched", DatabaseType = "Sqlite", Database = Path.Combine(folder, "test.db")
            };
            var connections = new QueryExecutionChecks.Connections(connection);
            var query = new DefaultQueryService(connections);
            var tasks = new CaptureTasks();
            var schedules = new DefaultScheduleService(tasks, connections, query,
                new DefaultBackupService(), new DefaultExportImportService(connections), storageDirectory: folder);

            var now = DateTime.Now;
            var anchor = now.AddMinutes(-5);
            var definition = new ScheduleDefinition
            {
                Name = "cadence",
                TaskType = ScheduleTaskTypes.SqlScript,
                SqlText = "SELECT 1;",
                ScheduleKind = "EveryNMinutes",
                IntervalMinutes = 5,
                CreatedAt = anchor,
                LastScheduledAt = anchor,
                LastRunAt = anchor.AddMinutes(3), // 上次执行耗时 3 分钟，不应影响固定频率的下次到期时间。
            };
            definition.BindSource(connection);
            schedules.Save(definition);

            schedules.CheckAndRunDue(now);
            Check(tasks.RunCount == 1, "A due fixed-interval plan must submit exactly once.");
            var saved = schedules.GetAll().Single();
            Check(saved.LastScheduledAt > now,
                "Next planned time must advance from the planned slot, not the delayed completion time.");
            schedules.CheckAndRunDue(now);
            Check(tasks.RunCount == 1, "Repeated checks for the same slot must not submit again.");

            var failing = new ScheduleDefinition
            {
                Name = "submit-failure",
                TaskType = ScheduleTaskTypes.SqlScript,
                SqlText = "SELECT 1;",
                ScheduleKind = "EveryNMinutes",
                IntervalMinutes = 5,
                CreatedAt = anchor,
                LastScheduledAt = anchor,
                LastRunAt = anchor.AddMinutes(3),
            };
            failing.BindSource(connection);
            schedules.Save(failing);

            tasks.FailSubmit = true;
            int before = tasks.RunCount;
            schedules.CheckAndRunDue(now.AddMinutes(1));
            Check(tasks.RunCount == before, "A failed submit must not start a task run.");
            tasks.FailSubmit = false;
            Check(schedules.RunNow(failing.Id),
                "A failed submit must release its running guard so the plan can still be triggered.");

            Console.WriteLine("Schedule reliability checks passed: drift-free cadence and running-guard cleanup.");
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class CaptureTasks : ITaskCenterService
    {
        public int RunCount { get; private set; }
        public bool FailSubmit { get; set; }
        public TaskRun Run(string title, string category, Func<TaskRun, CancellationToken, Task> work)
        {
            if (FailSubmit) throw new InvalidOperationException("task center unavailable");
            RunCount++;
            return new TaskRun(title, category);
        }
        public TaskRun Register(string title, string category) => new(title, category);
        public void Cancel(string id) { }
        public IReadOnlyList<TaskRun> Runs => Array.Empty<TaskRun>();
        public int RunningCount => 0;
        public bool HasRunning => false;
        public IReadOnlyList<TaskHistoryEntry> GetHistory() => Array.Empty<TaskHistoryEntry>();
        public event Action<TaskRun>? TaskFinished { add { } remove { } }
        public event Action? RunsChanged { add { } remove { } }
    }
}
