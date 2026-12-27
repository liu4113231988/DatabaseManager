using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Templating;
using DatabaseInterpreter.Model;
using System.Net;
using System.Net.Mail;

namespace DatabaseManager.AppCore.Services;

public sealed class ScheduledOperations(IDbConnectionService connections, IExportImportService files,
    IConvertService? convert, ICompareService? compare, ISyncScriptService? sync, ITemplateStore? templates = null)
{
    public async Task<string> RunAsync(ScheduleDefinition step, TaskRun run, CancellationToken ct)
    {
        // 对比/同步服务已改用 IProgress 回调，这里把 TaskRun 的日志回报适配为进度对象。
        IProgress<string> progress = new Progress<string>(run.Report);
        var source = await step.ResolveSourceAsync(connections, ct);
        if (step.TaskType == ScheduleTaskTypes.Documentation)
        {
            run.Report("读取文档元数据…");
            var document = await DataDictionaryService.ReadAsync(source, step.Dictionary, ct);
            await DataDictionaryService.SaveAsync(document, step.ExportFilePath!, ct, templates);
            return "数据字典已生成：" + step.ExportFilePath;
        }
        if (step.TaskType == ScheduleTaskTypes.Import)
        {
            var imported = await files.ImportDataAsync(source, step.ExportTable!, step.ExportSchema, step.ExportFilePath!, onFeedback: run.Report, cancellationToken: ct);
            ct.ThrowIfCancellationRequested();
            if (imported.IsCancelled) throw new OperationCanceledException(imported.Message, ct);
            if (!imported.IsSuccess) throw new InvalidOperationException(imported.Message);
            return imported.Message;
        }
        var target = await step.ResolveTargetAsync(connections, ct);
        if (source.DatabaseType == target.DatabaseType && source.Server == target.Server && source.Port == target.Port && source.Database == target.Database)
            throw new InvalidOperationException("源库与目标库不能相同。");
        if (step.TaskType == ScheduleTaskTypes.Migration)
        {
            if (convert is null) throw new InvalidOperationException("迁移服务不可用。");
            if (step.MigrationMode is not (ConvertMode.Schema or ConvertMode.Data or ConvertMode.SchemaAndData)) throw new InvalidOperationException("迁移模式无效。");
            var result = await convert.ConvertAsync(source, target, step.MigrationMode, new ConvertOptions { UseTransaction = true, ContinueWhenErrorOccurs = false }, onFeedback: run.Report, cancellationToken: ct);
            if (result.IsCanceled) throw new OperationCanceledException(ct);
            if (result.ResultType != ConvertResultType.Information) throw new InvalidOperationException(result.Message);
            return result.Message;
        }
        if (compare is null || sync is null) throw new InvalidOperationException("同步服务不可用。");
        if (!source.DatabaseType.Equals(target.DatabaseType, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("同步作业要求源与目标数据库类型相同。");
        IReadOnlyList<ScriptItem> scripts;
        if (step.TaskType == ScheduleTaskTypes.SchemaSync)
        {
            var context = await compare.CompareSchemaAsync(source, target, DatabaseObjectType.Table, progress, ct);
            ct.ThrowIfCancellationRequested();
            if (context.ErrorMessage is not null) throw new InvalidOperationException(context.ErrorMessage);
            scripts = await sync.GenerateStructuralScriptsAsync(context, context.Roots, progress, ct);
        }
        else if (step.TaskType == ScheduleTaskTypes.DataSync)
        {
            var requestedTables = step.ExportTable!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var selections = requestedTables.Select(name => new TableSelection(name, null)).ToArray();
            var results = await compare.CompareDataAsync(source, target, selections, onFeedback: progress, cancellationToken: ct);
            ct.ThrowIfCancellationRequested();
            if (results.Count == 0) throw new InvalidOperationException("数据对比未返回指定表的结果，请检查表名、权限和日志。");
            if (requestedTables.Any(name => results.Count(r => r.TableName.Equals(name, StringComparison.OrdinalIgnoreCase)) != 1))
                throw new InvalidOperationException("有指定表被跳过或存在同名表歧义，已停止同步；请检查表名和主键。");
            var failedTables = results.Where(r => !r.IsComparable)
                .Select(r => $"{r.TableName}: {r.ComparisonError}").ToArray();
            if (failedTables.Length > 0)
                throw new InvalidOperationException($"数据对比不完整，已停止同步：{string.Join("；", failedTables)}");
            scripts = await sync.GenerateDataSyncScriptsAsync(source, target, results, progress, ct);
        }
        else throw new InvalidOperationException("未知任务类型。");
        // 数据同步脚本包含行级 INSERT/UPDATE 明文值，禁止落盘；仅结构同步脚本保留用于排查，并设置保留期。
        if (step.TaskType == ScheduleTaskTypes.SchemaSync)
        {
            var folder = Path.Combine(AppContext.BaseDirectory, "Profiles", "schedule-scripts");
            try
            {
                Directory.CreateDirectory(folder);
                var cutoff = DateTime.UtcNow.AddDays(-7);
                foreach (var old in Directory.EnumerateFiles(folder, "*.sql"))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(old) < cutoff) File.Delete(old);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                var path = Path.Combine(folder, $"{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}.sql");
                await File.WriteAllTextAsync(path, string.Join(Environment.NewLine, scripts.Select(s => s.SqlText)), ct);
                run.Report($"本次结构同步脚本：{path}（保留 7 天后自动清理）");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                run.Report($"结构同步脚本未能保存到本地：{ex.Message}");
            }
        }
        else
        {
            run.Report($"数据同步脚本共 {scripts.Count} 条，含行级数据，未写入本地文件。");
        }
        var executed = await sync.ExecuteScriptsAsync(target, scripts, progress, ct);
        if (!executed.IsSuccess) throw new InvalidOperationException(executed.Message);
        return executed.Message;
    }
    public static async Task NotifyAsync(ScheduleDefinition definition, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(definition.NotificationRecipient)) return;
        using var message = new MailMessage(definition.SmtpFrom!, definition.NotificationRecipient)
        {
            Subject = $"数据库作业：{definition.Name}", Body = $"完成时间：{definition.LastRunAt}\n{definition.LastResult}",
        };
        using var smtp = new SmtpClient(definition.SmtpHost, definition.SmtpPort) { EnableSsl = true, Timeout = 15000 };
        if (!string.IsNullOrWhiteSpace(definition.SmtpUser))
            smtp.Credentials = new NetworkCredential(definition.SmtpUser, Environment.GetEnvironmentVariable(definition.SmtpPasswordEnvironmentVariable ?? "") ?? "");
        await smtp.SendMailAsync(message, ct);
    }
}
