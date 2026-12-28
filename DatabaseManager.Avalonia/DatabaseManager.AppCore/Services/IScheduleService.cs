using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Templating;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DatabaseManager.AppCore.Services;

/// <summary>定时任务的执行类型。</summary>
public static class ScheduleTaskTypes
{
    public const string SqlScript = "SqlScript";
    public const string Backup = "Backup";
    public const string Export = "Export";
    public const string Import = "Import";
    public const string Migration = "Migration";
    public const string SchemaSync = "SchemaSync";
    public const string DataSync = "DataSync";
    public const string Documentation = "Documentation";

    public static bool RequiresTarget(string type) => type is Migration or SchemaSync or DataSync;

    public static readonly string[] All = { SqlScript, Backup, Export, Import, Migration, SchemaSync, DataSync, Documentation };
}

/// <summary>定时任务计划定义（持久化于 Profiles\schedules.json）。</summary>
public class ScheduleDefinition
{
    public DictionaryOptions Dictionary { get; set; } = new();
    public string? TargetConnectionName { get; set; }
    public string? TargetConnectionId { get; set; }
    public string? TargetConnectionRoute { get; set; }
    public string? TargetDatabaseName { get; set; }
    public string MigrationMode { get; set; } = ConvertMode.SchemaAndData;
    public List<ScheduleDefinition> Steps { get; set; } = new();
    public bool ContinueOnFailure { get; set; }
    public string? NotificationRecipient { get; set; }
    public string? SmtpHost { get; set; }
    public int SmtpPort { get; set; } = 587;
    public string? SmtpFrom { get; set; }
    public string? SmtpUser { get; set; }
    public string? SmtpPasswordEnvironmentVariable { get; set; }
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = string.Empty;

    /// <summary>任务类型（ScheduleTaskTypes）。</summary>
    public string TaskType { get; set; } = ScheduleTaskTypes.SqlScript;

    public string ConnectionName { get; set; } = string.Empty;
    public string? ConnectionId { get; set; }
    public string? ConnectionRoute { get; set; }

    public void BindSource(ConnectionItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Id))
            throw new InvalidOperationException("请从已保存的连接中选择源连接。");
        ConnectionName = item.Name;
        ConnectionId = item.Id;
        ConnectionRoute = ScheduleConnectionBinding.Capture(item);
    }

    public void BindTarget(ConnectionItem? item)
    {
        if (item is not null && string.IsNullOrWhiteSpace(item.Id))
            throw new InvalidOperationException("请从已保存的连接中选择目标连接。");
        TargetConnectionName = item?.Name;
        TargetConnectionId = item?.Id;
        TargetConnectionRoute = item is null ? null : ScheduleConnectionBinding.Capture(item);
    }

    [JsonIgnore]
    public bool HasConnectionBindings => Steps.Count == 0
        ? !string.IsNullOrWhiteSpace(ConnectionId) && !string.IsNullOrWhiteSpace(ConnectionRoute)
            && (!ScheduleTaskTypes.RequiresTarget(TaskType)
                || (!string.IsNullOrWhiteSpace(TargetConnectionId) && !string.IsNullOrWhiteSpace(TargetConnectionRoute)))
        : Steps.All(step => step.Steps.Count == 0 && step.HasConnectionBindings);

    internal Task<ConnectionItem> ResolveSourceAsync(IDbConnectionService service, CancellationToken ct)
        => ScheduleConnectionBinding.ResolveAsync(service, ConnectionId, ConnectionRoute, ConnectionName, DatabaseName, ct);

    internal Task<ConnectionItem> ResolveTargetAsync(IDbConnectionService service, CancellationToken ct)
        => ScheduleConnectionBinding.ResolveAsync(service, TargetConnectionId, TargetConnectionRoute, TargetConnectionName, TargetDatabaseName, ct);


    /// <summary>数据库覆盖（空 = 连接默认库）。</summary>
    public string? DatabaseName { get; set; }

    // --- SqlScript ---
    public string? SqlText { get; set; }

    // --- Backup ---
    public string? SaveFolder { get; set; }

    public bool ZipBackup { get; set; } = true;

    public string? ClientToolPath { get; set; }

    // --- Export ---
    public string? ExportTable { get; set; }

    public string? ExportSchema { get; set; }

    public string ExportFormat { get; set; } = "Csv";

    public string? ExportFilePath { get; set; }

    // --- 计划 ---
    /// <summary>计划类型：EveryDay（每天 HH:mm）/ EveryNMinutes（每 N 分钟）/ Cron（五段表达式）。</summary>
    public string ScheduleKind { get; set; } = "EveryDay";

    public string DailyTime { get; set; } = "02:00";

    public int IntervalMinutes { get; set; } = 60;

    /// <summary>Cron 表达式（分 时 日 月 周），仅应用运行期间参与调度。</summary>
    public string CronExpression { get; set; } = "0 2 * * *";

    public bool Enabled { get; set; } = true;

    public DateTime CreatedAt { get; set; } = DateTime.Now;

    public DateTime? LastRunAt { get; set; }

    /// <summary>已处理的计划时间游标（固定间隔始终为实际到期时点；Cron 停机后将游标推进至当前分钟）。</summary>
    public DateTime? LastScheduledAt { get; set; }

    public string? LastResult { get; set; }

    public ScheduleDefinition Clone() => JsonSerializer.Deserialize(
        JsonSerializer.SerializeToUtf8Bytes(this, ScheduleJsonContext.Default.ScheduleDefinition),
        ScheduleJsonContext.Default.ScheduleDefinition)!;
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true,
    AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip,
    NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(List<ScheduleDefinition>))]
internal partial class ScheduleJsonContext : JsonSerializerContext;

/// <summary>
/// 任务定时调度服务：计划定义持久化 + 到期检查；
/// 到期任务经 ITaskCenterService 提交为后台任务（复用任务中心的取消/日志/历史/通知）。
/// 主窗口需定期调用 <see cref="CheckAndRunDue"/>（UI 线程，如 30 秒一次）。
/// </summary>
public interface IScheduleService
{
    /// <summary>读取全部计划。</summary>
    IReadOnlyList<ScheduleDefinition> GetAll();

    /// <summary>读取计划失败时的提示；原文件保留，需修复后重启。</summary>
    string? StorageLoadError { get; }

    /// <summary>计算下一次运行时间（自 from 起）。</summary>
    DateTime? ComputeNextRun(ScheduleDefinition definition, DateTime from);

    /// <summary>新增或更新计划。</summary>
    void Save(ScheduleDefinition definition);

    /// <summary>删除计划。</summary>
    void Delete(string id);

    /// <summary>检查并提交到期的计划任务（幂等，可在 UI 线程频繁调用）。</summary>
    void CheckAndRunDue(DateTime now);

    /// <summary>立即运行已保存的计划；正在运行时返回 false。</summary>
    bool RunNow(string id);

    /// <summary>计划状态变化（保存/删除/运行结束）时触发（UI 线程）。</summary>
    event Action? SchedulesChanged;
}

/// <summary>定时调度服务默认实现。</summary>
public class DefaultScheduleService : IScheduleService
{
    private static readonly object FileLock = new();
    private readonly object _stateLock = new();
    private readonly string _filePath;
    private byte[]? _savedContents;
    private List<ScheduleDefinition> _items;
    private readonly HashSet<string> _runningIds = new();

    private readonly ITaskCenterService _taskCenter;
    private readonly IDbConnectionService _connectionService;
    private readonly IQueryService _queryService;
    private readonly IBackupService _backupService;
    private readonly IExportImportService _exportImportService;
    private readonly ScheduledOperations _operations;

    public event Action? SchedulesChanged;
    public string? StorageLoadError { get; private set; }

    public DefaultScheduleService(
        ITaskCenterService taskCenter,
        IDbConnectionService connectionService,
        IQueryService queryService,
        IBackupService backupService,
        IExportImportService exportImportService,
        IConvertService? convertService = null, ICompareService? compareService = null, ISyncScriptService? syncService = null,
        string? storageDirectory = null, ITemplateStore? templateStore = null)
    {
        _taskCenter = taskCenter;
        _connectionService = connectionService;
        _queryService = queryService;
        _backupService = backupService;
        _exportImportService = exportImportService;
        _operations = new ScheduledOperations(connectionService, exportImportService, convertService, compareService, syncService, templateStore);

        var dir = storageDirectory ?? Path.Combine(AppContext.BaseDirectory, "Profiles");
        _filePath = Path.Combine(dir, "schedules.json");
        try
        {
            Directory.CreateDirectory(dir);
            _savedContents = ReadScheduleFile();
            _items = _savedContents is null
                ? new()
                : (JsonSerializer.Deserialize(DecodeScheduleFile(_savedContents), ScheduleJsonContext.Default.ListScheduleDefinition)
                    ?? throw new JsonException("计划文件不能为 null。"));
            if (_items.Any(d => d is null || string.IsNullOrWhiteSpace(d.Id) || d.Steps is null
                    || d.Steps.Any(step => step is null || step.Steps is null))
                || _items.Select(d => d.Id).Distinct(StringComparer.Ordinal).Count() != _items.Count)
                throw new JsonException("计划或步骤格式无效，或计划 ID 重复。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _items = new();
            StorageLoadError = $"无法读取定时计划，自动调度已暂停；原文件不会被覆盖。请修复计划文件后重启：{ex.Message}";
        }

        // 任务结束时同步计划状态（完成/失败/取消都记录 LastRunAt，避免失败后立即重试风暴）。
        _taskCenter.TaskFinished += OnTaskFinished;
    }

    public IReadOnlyList<ScheduleDefinition> GetAll()
    {
        lock (_stateLock)
            return _items.Select(d => d.Clone()).ToArray();
    }

    public DateTime? ComputeNextRun(ScheduleDefinition definition, DateTime from)
    {
        return TryNextRun(definition, from, out var next, out _) ? next : null;
    }

    private static bool TryNextRun(ScheduleDefinition definition, DateTime from, out DateTime next, out string? error)
    {
        next = default; error = null;
        if (definition.ScheduleKind == "Cron")
            return CronSchedule.TryGetNextOccurrence(definition.CronExpression, from, out next, out error);
        if (definition.ScheduleKind == "EveryNMinutes" && definition.IntervalMinutes > 0)
        {
            long ticks = (long)definition.IntervalMinutes * TimeSpan.TicksPerMinute;
            if (ticks <= DateTime.MaxValue.Ticks - from.Ticks) { next = from.AddTicks(ticks); return true; }
        }
        if (definition.ScheduleKind == "EveryDay" && TimeOnly.TryParseExact(definition.DailyTime,
            new[] { "H:mm", "HH:mm", "H:mm:ss", "HH:mm:ss" }, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var clock))
        {
            var today = from.Date + clock.ToTimeSpan();
            if (today > from) { next = today; return true; }
            if (today.Date < DateTime.MaxValue.Date) { next = today.AddDays(1); return true; }
        }
        error = "无有效的下次运行时间，请检查调度类型、每日时刻或正整数分钟间隔。";
        return false;
    }

    public void Save(ScheduleDefinition definition)
    {
        var saved = definition.Clone();
        Validate(saved);
        lock (_stateLock)
        {
            var next = new List<ScheduleDefinition>(_items);
            int index = next.FindIndex(d => d.Id == saved.Id);
            if (index >= 0)
            {
                // An edit form opened before a run finished must not reset its newer history.
                saved.LastRunAt = next[index].LastRunAt;
                saved.LastScheduledAt = next[index].LastScheduledAt;
                saved.LastResult = next[index].LastResult;
                next[index] = saved;
            }
            else next.Add(saved);

            Persist(next);
            _items = next;
        }
        SchedulesChanged?.Invoke();
    }

    public void Delete(string id)
    {
        lock (_stateLock)
        {
            EnsureStorageLoaded();
            var next = _items.Where(d => d.Id != id).ToList();
            if (next.Count == _items.Count)
                return;

            Persist(next);
            _items = next;
        }
        SchedulesChanged?.Invoke();
    }

    public bool RunNow(string id)
    {
        ScheduleDefinition definition;
        lock (_stateLock)
        {
            EnsureStorageLoaded();
            definition = _items.FirstOrDefault(d => d.Id == id)
                ?? throw new InvalidOperationException("计划不存在或尚未保存。");
            if (!definition.HasConnectionBindings)
                throw new InvalidOperationException("计划尚未绑定连接，请编辑计划并重新选择每个步骤的连接。");

            if (!TryNextRun(definition, DateTime.Now, out _, out var error)) throw new InvalidOperationException(error);
            if (!_runningIds.Add(id))
                return false;
        }

        try { SubmitScheduled(definition); }
        catch
        {
            lock (_stateLock) _runningIds.Remove(id);
            throw;
        }
        return true;
    }

    public void CheckAndRunDue(DateTime now)
    {
        List<ScheduleDefinition> due;
        bool storageBlocked = false;

        lock (_stateLock)
        {
            if (StorageLoadError is not null) return;
            due = new List<ScheduleDefinition>();
            var updated = new List<ScheduleDefinition>(_items);
            bool changed = false;

            for (int i = 0; i < updated.Count; i++)
            {
                var definition = updated[i];
                if (!definition.Enabled || !definition.HasConnectionBindings || _runningIds.Contains(definition.Id))
                    continue;

                // 手工编辑计划文件造成的无效 Cron 不能退化成「每天一次」静默执行。
                if (definition.ScheduleKind == "Cron"
                    && !CronSchedule.TryGetNextOccurrence(definition.CronExpression, now, out _, out _))
                    continue;

                // 固定频率按计划到期时间推进，而非实际完成时间，避免执行耗时造成累积漂移。
                var anchor = definition.LastScheduledAt ?? definition.LastRunAt
                    ?? (definition.CreatedAt == default ? now : definition.CreatedAt);
                var planned = ComputeNextRun(definition, anchor);
                if (planned is null || planned > now)
                    continue;

                // Consume the latest due slot, not the first future slot. Calendar-based
                // schedules can advance to the current minute without changing their cadence.
                var scheduled = definition.Clone();
                DateTime consumed = planned.Value;
                if (definition.ScheduleKind == "EveryNMinutes")
                {
                    long intervalTicks = (long)definition.IntervalMinutes * TimeSpan.TicksPerMinute;
                    consumed = consumed.AddTicks((now.Ticks - consumed.Ticks) / intervalTicks * intervalTicks);
                }
                else if (definition.ScheduleKind == "EveryDay")
                {
                    var latest = now.Date + consumed.TimeOfDay;
                    consumed = latest > now ? latest.AddDays(-1) : latest;
                }
                else if (definition.ScheduleKind == "Cron")
                {
                    consumed = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMinute));
                }

                scheduled.LastScheduledAt = consumed;
                updated[i] = scheduled;
                changed = true;
                due.Add(definition);
            }

            if (changed)
            {
                try { Persist(updated); _items = updated; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Do not execute potentially destructive work if its due slot cannot be
                    // durably claimed, particularly if another instance edited the plan.
                    StorageLoadError = $"无法保存计划到期状态，自动调度已暂停；未提交任务。请重启后核对：{ex.Message}";
                    due.Clear();
                    storageBlocked = true;
                }
            }

            foreach (var definition in due)
                _runningIds.Add(definition.Id);
        }

        if (storageBlocked)
        {
            SchedulesChanged?.Invoke();
            return;
        }
        foreach (var definition in due)
        {
            try { SubmitScheduled(definition); }
            catch
            {
                // 任务中心提交失败时释放运行标记，否则该计划在本进程内会永久停摆。
                lock (_stateLock) _runningIds.Remove(definition.Id);
            }
        }
    }

    private void SubmitScheduled(ScheduleDefinition definition)
    {
        // Freeze the definition so editing a running plan cannot change its remaining steps.
        definition = definition.Clone();
        _taskCenter.Run($"[定时] {definition.Name}", $"定时/{definition.TaskType}", async (run, ct) =>
        {
            int finishedSteps = 0;
            run.Report($"计划到期，开始执行（类型：{definition.TaskType}）。");

            try
            {
                Validate(definition);
                var steps = definition.Steps.Count > 0 ? definition.Steps : new List<ScheduleDefinition> { definition };
                // Validate all route bindings before the first step can make changes.
                foreach (var step in steps)
                {
                    await step.ResolveSourceAsync(_connectionService, ct);
                    if (ScheduleTaskTypes.RequiresTarget(step.TaskType))
                        await step.ResolveTargetAsync(_connectionService, ct);
                }
                var failures = new List<string>();
                var summaries = new List<string>();
                for (int i = 0; i < steps.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var step = steps[i];
                    run.Report($"步骤 {i + 1}/{steps.Count}：{step.Name}（{step.TaskType}）");
                    try
                    {
                        string stepSummary = step.TaskType switch
                        {
                            ScheduleTaskTypes.Backup => await RunBackupAsync(step, run, ct),
                            ScheduleTaskTypes.Export => await RunExportAsync(step, run, ct),
                            ScheduleTaskTypes.SqlScript => await RunSqlScriptAsync(step, run, ct),
                            _ => await _operations.RunAsync(step, run, ct),
                        };
                        finishedSteps++;
                        summaries.Add(stepSummary);
                        run.Report($"步骤 {i + 1} 完成：{stepSummary}");
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        failures.Add($"步骤 {i + 1}：{ex.Message}");
                        run.Report(failures[^1]);
                        if (!definition.ContinueOnFailure) throw;
                    }
                }
                if (failures.Count > 0) throw new InvalidOperationException(string.Join("；", failures));
                string summary = string.Join("；", summaries);

                definition.LastResult = $"成功：{summary}";
                run.ResultSummary = summary;
                run.HasCommittedResult = true;
            }
            catch (OperationCanceledException)
            {
                definition.LastResult = finishedSteps == 0 ? "已取消" : $"已取消；已有 {finishedSteps} 个步骤完成，其结果未自动回滚，请核对后再重试。";
                run.ResultSummary = definition.LastResult;
                throw;
            }
            catch (Exception ex)
            {
                var prior = finishedSteps > 0 ? $"已有 {finishedSteps} 个步骤完成，其结果未自动回滚。" : "";
                definition.LastResult = $"失败：{prior}{ex.Message}";
                if (finishedSteps > 0) throw new InvalidOperationException(prior + ex.Message, ex);
                throw;
            }
            finally
            {
                definition.LastRunAt = DateTime.Now;
                try
                {
                    RecordRunResult(definition, run);
                    using var notifyTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    try { await ScheduledOperations.NotifyAsync(definition, notifyTimeout.Token); }
                    catch (Exception ex) { run.Report($"邮件通知失败：{ex.Message}"); }
                }
                finally
                {
                    lock (_stateLock) _runningIds.Remove(definition.Id);
                }
            }
        });
    }

    private void OnTaskFinished(TaskRun run)
    {
        // 定时任务结束时刷新界面状态（LastResult 已在工作内写入并持久化）。
        if (run.Title.StartsWith("[定时]", StringComparison.Ordinal))
        {
            SchedulesChanged?.Invoke();
        }
    }

    private async Task<string> RunSqlScriptAsync(ScheduleDefinition definition, TaskRun run, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(definition.SqlText))
        {
            throw new InvalidOperationException("未配置 SQL 脚本。");
        }

        run.Report("执行 SQL 脚本...");
        var connection = await definition.ResolveSourceAsync(_connectionService, ct);
        var result = await _queryService.ExecuteStandaloneAsync(connection, definition.SqlText, ct, 600);
        if (result.IsCancelled) throw new OperationCanceledException(result.ErrorMessage, ct);

        if (!result.IsSuccess)
        {
            throw new InvalidOperationException(result.ErrorMessage ?? "SQL 执行失败。");
        }

        return result.IsNonQuery
            ? $"影响 {result.RowCount} 行"
            : $"返回 {result.RowCount} 行";
    }

    private async Task<string> RunBackupAsync(ScheduleDefinition definition, TaskRun run, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(definition.SaveFolder))
        {
            throw new InvalidOperationException("未配置备份保存文件夹。");
        }

        var connection = await definition.ResolveSourceAsync(_connectionService, ct);
        run.Report($"开始备份 {connection.Name}/{connection.Database} ...");

        var result = await _backupService.BackupAsync(
            connection, definition.SaveFolder, definition.ClientToolPath, definition.ZipBackup,
            msg => run.Report(msg), ct);

        if (!result.IsOK)
        {
            throw new InvalidOperationException(result.Message ?? "备份失败。");
        }

        return result.Message ?? "备份完成";
    }

    private async Task<string> RunExportAsync(ScheduleDefinition definition, TaskRun run, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(definition.ExportTable) || string.IsNullOrWhiteSpace(definition.ExportFilePath))
        {
            throw new InvalidOperationException("未配置导出表或导出文件路径。");
        }

        var connection = await definition.ResolveSourceAsync(_connectionService, ct);
        run.Report($"导出 {definition.ExportTable} → {definition.ExportFilePath} ...");

        var result = await _exportImportService.ExportDataAsync(
            connection, definition.ExportTable, definition.ExportSchema, false,
            definition.ExportFormat ?? "Csv", definition.ExportFilePath,
            onFeedback: msg => run.Report(msg), cancellationToken: ct);

        if (result.IsCancelled) throw new OperationCanceledException(result.Message, ct);
        if (!result.IsSuccess)
        {
            throw new InvalidOperationException(result.Message ?? "导出失败。");
        }

        return result.Message ?? "导出完成";
    }

    private void RecordRunResult(ScheduleDefinition finished, TaskRun run)
    {
        string? warning = null;
        lock (_stateLock)
        {
            int index = _items.FindIndex(d => d.Id == finished.Id);
            if (index < 0) return;
            var current = _items[index].Clone();
            current.LastRunAt = finished.LastRunAt;
            current.LastResult = finished.LastResult;
            var next = new List<ScheduleDefinition>(_items) { [index] = current };
            try { Persist(next); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // This was an actual attempt, not an unsaved edit. Keep its cadence in this
                // process even if disk writes fail, without masking the database outcome.
                warning = $"任务执行结果未写入计划文件；重启后可能再次到期，请先核对任务结果：{ex.Message}";
            }
            _items = next;
        }
        if (warning is not null) run.Report(warning);
    }

    private void EnsureStorageLoaded()
    {
        if (StorageLoadError is not null)
            throw new IOException(StorageLoadError);
    }

    private byte[]? ReadScheduleFile()
    {
        try { return File.ReadAllBytes(_filePath); }
        catch (FileNotFoundException) { return null; }
    }

    private static string DecodeScheduleFile(byte[] file)
    {
        using var reader = new StreamReader(new MemoryStream(file));
        return reader.ReadToEnd();
    }

    // Caller holds _stateLock: only a successful replacement may publish a definition.
    private void Persist(List<ScheduleDefinition> items)
    {
        EnsureStorageLoaded();
        var contents = JsonSerializer.SerializeToUtf8Bytes(items, ScheduleJsonContext.Default.ListScheduleDefinition);
        lock (FileLock)
        {
            var onDisk = ReadScheduleFile();
            if (_savedContents is null ? onDisk is not null : onDisk is null || !_savedContents.AsSpan().SequenceEqual(onDisk))
                throw new IOException("计划文件已在应用外部变更，未覆盖。请重启后核对最新的计划。");

            var temp = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(contents);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temp, _filePath, overwrite: true);
                _savedContents = contents;
            }
            finally
            {
                try { File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    public static void Validate(ScheduleDefinition definition)
    {
        if (definition.ScheduleKind is not ("EveryDay" or "EveryNMinutes" or "Cron"))
            throw new InvalidOperationException("未知的计划类型。");
        if (definition.ScheduleKind == "Cron"
            && !CronSchedule.TryGetNextOccurrence(definition.CronExpression, DateTime.Now, out _, out var cronError))
            throw new InvalidOperationException($"Cron 表达式无效：{cronError}");
        if (definition.ScheduleKind == "EveryDay"
            && (!TimeSpan.TryParse(definition.DailyTime, out var dailyTime)
                || dailyTime < TimeSpan.Zero || dailyTime >= TimeSpan.FromDays(1)))
            throw new InvalidOperationException("每天定时需要 HH:mm 格式的时间。");
        if (!TryNextRun(definition, DateTime.Now, out _, out var cadenceError))
            throw new InvalidOperationException(cadenceError);
        if (!string.IsNullOrWhiteSpace(definition.NotificationRecipient))
        {
            if (string.IsNullOrWhiteSpace(definition.SmtpHost) || string.IsNullOrWhiteSpace(definition.SmtpFrom) || definition.SmtpPort is < 1 or > 65535)
                throw new InvalidOperationException("邮件通知需要 SMTP 主机、有效端口和发件邮箱。");
            try { _ = new System.Net.Mail.MailAddress(definition.SmtpFrom); _ = new System.Net.Mail.MailAddress(definition.NotificationRecipient); }
            catch (FormatException) { throw new InvalidOperationException("发件或收件邮箱格式无效。"); }
        }
        if (definition.Steps.Count > 50) throw new InvalidOperationException("每个计划最多 50 个步骤。");
        foreach (var step in definition.Steps.Count > 0 ? definition.Steps : new List<ScheduleDefinition> { definition })
        {
            if (step != definition && step.Steps.Count > 0) throw new InvalidOperationException("不支持嵌套批处理。");
            if (!ScheduleTaskTypes.All.Contains(step.TaskType)) throw new InvalidOperationException("未知任务类型。");
            if (string.IsNullOrWhiteSpace(step.ConnectionName)) throw new InvalidOperationException("步骤缺少连接。");
            if (step.TaskType == ScheduleTaskTypes.SqlScript && string.IsNullOrWhiteSpace(step.SqlText)) throw new InvalidOperationException("SQL 脚本不能为空。");
            if (step.TaskType is ScheduleTaskTypes.Import or ScheduleTaskTypes.Export && (string.IsNullOrWhiteSpace(step.ExportTable) || string.IsNullOrWhiteSpace(step.ExportFilePath))) throw new InvalidOperationException("导入导出需要表和文件路径。");
            if (step.TaskType is ScheduleTaskTypes.Migration or ScheduleTaskTypes.SchemaSync or ScheduleTaskTypes.DataSync && string.IsNullOrWhiteSpace(step.TargetConnectionName)) throw new InvalidOperationException("迁移或同步需要目标连接。");
            if (step.TaskType == ScheduleTaskTypes.DataSync && string.IsNullOrWhiteSpace(step.ExportTable)) throw new InvalidOperationException("数据同步需要指定表。");
            if (step.TaskType == ScheduleTaskTypes.Documentation && (string.IsNullOrWhiteSpace(step.ExportFilePath) || !new[] { ".pdf", ".html" }.Contains(Path.GetExtension(step.ExportFilePath).ToLowerInvariant()))) throw new InvalidOperationException("文档任务需要 PDF 或 HTML 输出路径。");
        }
    }
}
