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
            File.WriteAllBytes(connection.Database, []);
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
            Check(saved.LastScheduledAt == now,
                "The consumed slot must be the current due time, not the next future time.");
            schedules.CheckAndRunDue(now);
            Check(tasks.RunCount == 1, "Repeated checks for the same slot must not submit again.");

            tasks.CompleteAll();
            // A stale edit form must not restore the old consumed cursor.
            schedules.Save(definition);
            Check(schedules.GetAll().Single().LastScheduledAt == now, "A stale edit reset the due cursor.");
            schedules.CheckAndRunDue(now.AddMinutes(4));
            Check(tasks.RunCount == 1, "A new slot is not yet due.");
            schedules.CheckAndRunDue(now.AddMinutes(5));
            Check(tasks.RunCount == 2, "The immediately following interval was skipped.");
            tasks.CompleteAll();
            var longDowntime = now.AddDays(10).AddMinutes(2);
            schedules.CheckAndRunDue(longDowntime);
            Check(tasks.RunCount == 3 && schedules.GetAll().Single().LastScheduledAt == now.AddDays(10),
                "Long downtime must consume all missed slots in one run without shifting interval alignment.");
            tasks.CompleteAll();
            schedules.CheckAndRunDue(longDowntime);
            Check(tasks.RunCount == 3, "Long downtime caused more than one catch-up submission.");
            schedules.CheckAndRunDue(now.AddDays(10).AddMinutes(5));
            Check(tasks.RunCount == 4, "The next fixed slot after downtime was skipped.");
            tasks.CompleteAll();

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
            tasks.CompleteAll();

            // 计划校验：无效 Cron / 未知计划类型 / 非法每日时间必须在保存时就拒绝，不能等到运行时退化成每天执行。
            ScheduleDefinition MakePlan(string kind, string? cron = null, string dailyTime = "02:00")
            {
                var plan = new ScheduleDefinition
                {
                    Name = "validate-" + kind,
                    TaskType = ScheduleTaskTypes.SqlScript,
                    SqlText = "SELECT 1;",
                    ScheduleKind = kind,
                    DailyTime = dailyTime,
                    CronExpression = cron ?? "0 2 * * *",
                };
                plan.BindSource(connection);
                return plan;
            }

            CheckRejects(() => schedules.Save(MakePlan("Cron", "61 * * * *")), "Cron 表达式无效");
            CheckRejects(() => schedules.Save(MakePlan("Cron", "0 2 * *")), "Cron 表达式无效");
            CheckRejects(() => schedules.Save(MakePlan("EveryWeek")), "未知的计划类型");
            CheckRejects(() => schedules.Save(MakePlan("EveryDay", dailyTime: "25:00")), "HH:mm");
            CheckRejects(() => schedules.Save(MakePlan("EveryDay", dailyTime: "abc")), "HH:mm");

            var cronAnchor = new DateTime(2026, 12, 27, 10, 0, 0);
            Check(schedules.ComputeNextRun(MakePlan("Cron", "30 9 * * 1"), cronAnchor)
                    == new DateTime(2026, 12, 28, 9, 30, 0),
                "Cron 每周一 09:30 的下一次应落在下一个周一。");

            // Calendar-based schedules must skip missed slots rather than submitting a storm
            // of catch-up runs; no future slot is marked consumed.
            var daily = MakePlan("EveryDay", dailyTime: "02:00");
            daily.CreatedAt = now.AddYears(-5);
            schedules.Save(daily);
            var cron = MakePlan("Cron", "* * * * *");
            cron.CreatedAt = now.AddDays(-30);
            schedules.Save(cron);
            var calendarNow = new DateTime(now.Year, now.Month, now.Day, 12, 34, 56);
            schedules.CheckAndRunDue(calendarNow);
            tasks.CompleteAll();
            // There may be an unrelated interval task due; validate the new cursors individually.
            var calendar = schedules.GetAll();
            Check(calendar.Single(x=>x.Id==daily.Id).LastScheduledAt==calendarNow.Date.AddHours(2),
                "Daily cadence recorded a future slot or did not skip missed days.");
            var cronCursor=calendarNow.AddSeconds(-calendarNow.Second);
            Check(calendar.Single(x=>x.Id==cron.Id).LastScheduledAt==cronCursor,
                "Cron overdue cursor is not the current consumed minute.");
            before=tasks.RunCount;
            schedules.CheckAndRunDue(calendarNow);
            Check(tasks.RunCount==before,"Calendar schedules resubmitted the same missed slots.");

            // The on-disk plan may have been disabled/edited by another instance. Do
            // not submit the stale plan when the durable claim fails.
            File.AppendAllText(Path.Combine(folder,"schedules.json"), " ");
            before=tasks.RunCount;
            schedules.CheckAndRunDue(calendarNow.AddDays(1));
            Check(tasks.RunCount==before&&schedules.StorageLoadError?.Contains("未提交任务")==true,
                "A stale or unpersisted schedule must not submit work.");
            Console.WriteLine("Schedule reliability checks passed: consecutive fixed slots, long downtime, calendar cadence, stale edit and storage conflict.");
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

    private static void CheckRejects(Action action, string expected)
    {
        try
        {
            action();
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains(expected, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        throw new InvalidOperationException($"Expected rejection containing '{expected}'.");
    }

    private sealed class CaptureTasks : ITaskCenterService
    {
        public int RunCount { get; private set; }
        public bool FailSubmit { get; set; }
        private readonly Queue<(TaskRun Run, Func<TaskRun, CancellationToken, Task> Work)> _pending = new();
        public void CompleteAll()
        {
            while (_pending.TryDequeue(out var pending))
            {
                pending.Work(pending.Run, CancellationToken.None).GetAwaiter().GetResult();
                pending.Run.Cts.Dispose();
            }
        }
        public TaskRun Run(string title, string category, Func<TaskRun, CancellationToken, Task> work)
        {
            if (FailSubmit) throw new InvalidOperationException("task center unavailable");
            RunCount++;
            var run = new TaskRun(title, category);
            _pending.Enqueue((run,work));
            return run;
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
