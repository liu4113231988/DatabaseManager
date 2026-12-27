using System.Data;
using System.Text;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseInterpreter.Utility;
using DatabaseManager.AppCore.Models;
using DatabaseManager.Core;
using DatabaseManager.Core.Model;

namespace DatabaseManager.AppCore.Services;

/// <summary>
/// 差异到变更发布服务实现。
/// 结构差异经 <c>DbSynchro</c> 生成变更/回滚脚本；数据差异复用 <c>DataCompare.GenerateScripts</c>（同步）
/// 并按对称逻辑生成回滚脚本；执行统一经 <c>ScriptRunner</c>（结构脚本单事务）。
/// </summary>
public class DefaultSyncScriptService : ISyncScriptService
{
    private const int DataPageSize = 100;

    public Task<IReadOnlyList<ScriptItem>> GenerateStructuralScriptsAsync(
        SchemaCompareContext context,
        IReadOnlyList<SchemaCompareItem> roots,
        IProgress<string>? onFeedback = null,
        CancellationToken cancellationToken = default)
        // 解释器与脚本生成含同步阻塞调用，放到线程池避免占用 UI 线程。
    {
        cancellationToken.ThrowIfCancellationRequested();
        var selected = CollectSelectedDifferences(roots);
        return Task.Run(() => GenerateStructuralScriptsCoreAsync(context, selected, onFeedback, cancellationToken), cancellationToken);
    }

    private async Task<IReadOnlyList<ScriptItem>> GenerateStructuralScriptsCoreAsync(
        SchemaCompareContext context,
        IReadOnlyList<SchemaCompareItem> selected,
        IProgress<string>? onFeedback,
        CancellationToken cancellationToken)
    {
        var items = new List<ScriptItem>();
        if (selected.Count == 0)
        {
            return items;
        }

        var sourceInterpreter = CreateInterpreter(context.Source);
        var targetInterpreter = CreateInterpreter(context.Target);
        var synchro = new DbSynchro(sourceInterpreter, targetInterpreter) { AllowSqliteTableRebuild = false };
        synchro.Subscribe(new FeedbackObserver(onFeedback));
        var targetDbSchema = GetTargetDbSchema(targetInterpreter);

        foreach (var item in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var diff = item.Difference;
            var objectName = diff.TargetName ?? diff.SourceName ?? diff.Type;

            onFeedback?.Report($"正在生成 [{item.DifferenceTypeText}] {objectName} 的变更脚本...");

            RequireIndependentPartialChange(diff);
            List<Script> scripts = diff.DatabaseObjectType switch
            {
                DatabaseObjectType.Table => await synchro.GenerateTableChangedScripts(context.SourceSchemaInfo, diff, targetDbSchema),
                DatabaseObjectType.View or DatabaseObjectType.Function or DatabaseObjectType.Procedure or DatabaseObjectType.Trigger
                    => synchro.GenereateScriptDbObjectChangedScripts(diff, targetDbSchema),
                DatabaseObjectType.Type => synchro.GenereateUserDefinedTypeChangedScripts(diff, targetDbSchema),
                _ => await synchro.GenerateTableChildChangedScripts(diff),
            };

            if (item.Difference.Parent != null && (scripts is not { Count: > 0 } || scripts.Any(x => string.IsNullOrWhiteSpace(x.Content))))
                throw new NotSupportedException($"不能独立生成「{objectName}」的有效脚本；不会改为整表操作。");
            if (scripts is { Count: > 0 })
            {
                items.Add(new ScriptItem(
                    $"[{item.DifferenceTypeText}] {objectName}",
                    string.Join(Environment.NewLine, scripts.Select(s => s.Content)),
                    ScriptKind.Structural,
                    $"对象类型：{item.ObjectType}"));
            }
        }

        return items;
    }

    public Task<IReadOnlyList<ScriptItem>> GenerateStructuralRollbackScriptsAsync(
        SchemaCompareContext context,
        IReadOnlyList<SchemaCompareItem> roots,
        IProgress<string>? onFeedback = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var selected = CollectSelectedDifferences(roots);
        return Task.Run(() => GenerateStructuralRollbackScriptsCoreAsync(context, selected, onFeedback, cancellationToken), cancellationToken);
    }

    private async Task<IReadOnlyList<ScriptItem>> GenerateStructuralRollbackScriptsCoreAsync(
        SchemaCompareContext context,
        IReadOnlyList<SchemaCompareItem> selected,
        IProgress<string>? onFeedback,
        CancellationToken cancellationToken)
    {
        var items = new List<ScriptItem>();
        if (selected.Count == 0)
        {
            return items;
        }

        // 回滚方向：以对比时捕获的目标库结构为"期望状态"，在目标库上反向应用差异。
        var targetInterpreter = CreateInterpreter(context.Target);
        var synchro = new DbSynchro(targetInterpreter, targetInterpreter) { AllowSqliteTableRebuild = false };
        synchro.Subscribe(new FeedbackObserver(onFeedback));
        var targetDbSchema = GetTargetDbSchema(targetInterpreter);

        foreach (var item in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var reversed = ReverseDifference(item.Difference);
            var objectName = reversed.TargetName ?? reversed.SourceName ?? reversed.Type;

            onFeedback?.Report($"正在生成 [{reversed.DifferenceType}] {objectName} 的回滚脚本...");

            RequireIndependentPartialChange(reversed);
            List<Script> scripts = reversed.DatabaseObjectType switch
            {
                DatabaseObjectType.Table => await synchro.GenerateTableChangedScripts(context.TargetSchemaInfo, reversed, targetDbSchema),
                DatabaseObjectType.View or DatabaseObjectType.Function or DatabaseObjectType.Procedure or DatabaseObjectType.Trigger
                    => synchro.GenereateScriptDbObjectChangedScripts(reversed, targetDbSchema),
                DatabaseObjectType.Type => synchro.GenereateUserDefinedTypeChangedScripts(reversed, targetDbSchema),
                _ => await synchro.GenerateTableChildChangedScripts(reversed),
            };

            if (item.Difference.Parent != null && (scripts is not { Count: > 0 } || scripts.Any(x => string.IsNullOrWhiteSpace(x.Content))))
                throw new NotSupportedException($"不能独立生成「{objectName}」的有效脚本；不会改为整表操作。");
            if (scripts is { Count: > 0 })
            {
                items.Add(new ScriptItem(
                    $"[回滚·{item.DifferenceTypeText}] {objectName}",
                    string.Join(Environment.NewLine, scripts.Select(s => s.Content)),
                    ScriptKind.Structural,
                    $"对象类型：{item.ObjectType}（恢复目标库为对比前状态）"));
            }
        }

        return items;
    }

    public Task<IReadOnlyList<ScriptItem>> GenerateDataSyncScriptsAsync(
        ConnectionItem source,
        ConnectionItem target,
        IReadOnlyList<DataCompareResultItem> results,
        IProgress<string>? onFeedback = null,
        CancellationToken cancellationToken = default)
        => Task.Run(() => GenerateDataSyncScriptsCoreAsync(source, target, results, onFeedback, cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<ScriptItem>> GenerateDataSyncScriptsCoreAsync(
        ConnectionItem source,
        ConnectionItem target,
        IReadOnlyList<DataCompareResultItem> results,
        IProgress<string>? onFeedback,
        CancellationToken cancellationToken)
    {
        EnsureComparableResults(results);
        var items = new List<ScriptItem>();

        var sourceInterpreter = CreateInterpreter(source);
        var targetInterpreter = CreateInterpreter(target);
        var dataCompare = new DataCompare(sourceInterpreter, targetInterpreter, new SchemaInfo());
        dataCompare.Subscribe(new FeedbackObserver(onFeedback));

        foreach (var result in results.Where(r => r.IsSelected && !r.IsIdentical))
        {
            cancellationToken.ThrowIfCancellationRequested();

            onFeedback?.Report($"正在生成表 {result.TableName} 的同步脚本...");
            var text = await dataCompare.GenerateScripts(new List<DataCompareResultDetail> { result.Detail }, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            if (!string.IsNullOrWhiteSpace(text))
            {
                items.Add(new ScriptItem(
                    $"数据同步：表 {result.TableName}",
                    text,
                    ScriptKind.Data,
                    $"差异 {result.DifferentCount}，仅源 {result.OnlyInSourceCount}，仅目标 {result.OnlyInTargetCount}"));
            }
        }

        return items;
    }

    private static void EnsureComparableResults(IReadOnlyList<DataCompareResultItem> results)
    {
        var failedTables = results.Where(result => !result.IsComparable)
            .Select(result => $"{result.TableName}（{result.ComparisonError}）").ToArray();
        if (failedTables.Length > 0)
            throw new InvalidOperationException($"以下表未完成数据比较，已停止生成同步脚本：{string.Join("；", failedTables)}");
    }

    public Task<IReadOnlyList<ScriptItem>> GenerateDataRollbackScriptsAsync(
        ConnectionItem source,
        ConnectionItem target,
        IReadOnlyList<DataCompareResultItem> results,
        IProgress<string>? onFeedback = null,
        CancellationToken cancellationToken = default)
        => Task.Run(() => GenerateDataRollbackScriptsCoreAsync(source, target, results, onFeedback, cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<ScriptItem>> GenerateDataRollbackScriptsCoreAsync(
        ConnectionItem source,
        ConnectionItem target,
        IReadOnlyList<DataCompareResultItem> results,
        IProgress<string>? onFeedback,
        CancellationToken cancellationToken)
    {
        EnsureComparableResults(results);
        var items = new List<ScriptItem>();

        var targetInterpreter = CreateInterpreter(target);
        var targetScriptGenerator = DbScriptGeneratorHelper.GetDbScriptGenerator(targetInterpreter);

        foreach (var result in results.Where(r => r.IsSelected && !r.IsIdentical))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var detail = result.Detail;
            var tableName = detail.TargetTable.Name;
            onFeedback?.Report($"正在生成表 {tableName} 的回滚脚本...");

            var sb = new StringBuilder();

            // 优先使用生成同步脚本时保存的前像；同步执行后再读目标库已经无法恢复被删/被改的值。
            if (detail.OnlyInTargetBeforeSync is { Rows.Count: > 0 })
            {
                AppendInsertFromBeforeImage(sb, targetInterpreter, targetScriptGenerator,
                    detail.TargetTable, detail.TargetTableColumns, detail.OnlyInTargetBeforeSync);
            }
            else if (detail.OnlyInTargetCount > 0)
            {
                await AppendInsertRestoreScriptsAsync(sb, targetInterpreter, targetScriptGenerator,
                    detail.TargetTable, detail.TargetTableColumns, detail.OnlyInTargetKeyRows,
                    detail.KeyColumns, detail.TargetTableColumns, cancellationToken,
                    msg => onFeedback?.Report($"[{tableName}] {msg}"));
            }

            if (detail.DifferentTargetBeforeSync is { Rows.Count: > 0 })
            {
                AppendUpdateFromBeforeImage(sb, targetInterpreter, targetScriptGenerator,
                    detail.TargetTable, detail.TargetTableColumns, detail.SameTableColumns,
                    detail.KeyColumns, detail.DifferentTargetBeforeSync);
            }
            else if (detail.DifferentCount > 0)
            {
                await AppendUpdateRestoreScriptsAsync(sb, targetInterpreter, targetScriptGenerator,
                    detail.TargetTable, detail.TargetTableColumns, detail.SameTableColumns,
                    detail.KeyColumns, detail.DifferentKeyRows, detail.TargetTableColumns, cancellationToken,
                    msg => onFeedback?.Report($"[{tableName}] {msg}"));
            }

            // 回滚 DELETE：同步会插入"仅源库有"的行，回滚时按主键删除目标库中的这些行。
            if (detail.OnlyInSourceCount > 0)
            {
                AppendDeleteScripts(sb, targetInterpreter, detail.TargetTable,
                    detail.OnlyInSourceKeyRows, detail.KeyColumns, detail.TargetTableColumns);
            }

            var text = sb.ToString().Trim();
            if (text.Length > 0)
            {
                items.Add(new ScriptItem(
                    $"数据回滚：表 {tableName}",
                    text,
                    ScriptKind.Data,
                    "将目标库数据恢复为对比前状态"));
            }
        }

        return items;
    }

    public async Task<ScriptExecutionResult> ExecuteScriptsAsync(
        ConnectionItem target,
        IReadOnlyList<ScriptItem> scripts,
        IProgress<string>? onFeedback = null,
        CancellationToken cancellationToken = default)
    {
        var result = new ScriptExecutionResult();
        var selected = scripts.Where(s => s.IsSelected && !string.IsNullOrWhiteSpace(s.SqlText)).ToList();

        if (selected.Count == 0)
        {
            result.Message = "没有要执行的脚本。";
            return result;
        }

        var completed = new List<ScriptItem>();
        var structuralScripts = selected.Where(s => s.Kind == ScriptKind.Structural).ToList();
        var dataScripts = selected.Where(s => s.Kind == ScriptKind.Data).ToList();

        static string Titles(IEnumerable<ScriptItem> items)
        {
            var titles = string.Join("、", items.Select(item => item.Title));
            return string.IsNullOrEmpty(titles) ? "无" : titles;
        }

        ScriptExecutionResult Failed(string error, IEnumerable<ScriptItem> failed, IEnumerable<ScriptItem> remaining)
        {
            result.ExecutedCount = completed.Count;
            result.Message = $"{error}\n已确认完成：{Titles(completed)}\n失败：{Titles(failed)}\n未执行：{Titles(remaining)}";
            onFeedback?.Report(result.Message);
            return result;
        }

        // 结构脚本作为一个批次执行，DDL 是否可回滚取决于数据库。
        if (structuralScripts.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            onFeedback?.Report($"开始在目标库执行 {structuralScripts.Count} 项结构脚本...");
            try
            {
                var runner = new ScriptRunner();
                runner.Subscribe(new FeedbackObserver(onFeedback));
                await runner.Run(CreateInterpreter(target), structuralScripts.Select(s => new Script(s.SqlText)), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Failed($"结构脚本批次失败，请检查目标库中已生效的变更。{ex.Message}", structuralScripts, dataScripts);
            }
            completed.AddRange(structuralScripts);
            onFeedback?.Report("结构脚本执行完成。");
        }

        // 数据脚本：按条目（表）逐个执行，每条内部按语句切分并包裹事务。
        for (int index = 0; index < dataScripts.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dataScript = dataScripts[index];
            onFeedback?.Report($"开始执行数据脚本 [{dataScript.Title}]...");
            var runner = new ScriptRunner();
            runner.Subscribe(new FeedbackObserver(onFeedback));
            var execution = await runner.Run(ParseDatabaseType(target.DatabaseType), ToConnectionInfo(target), dataScript.SqlText, cancellationToken);
            if (execution.HasError)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Failed($"数据脚本执行失败：{execution.Result}", [dataScript], dataScripts.Skip(index + 1));
            }

            completed.Add(dataScript);
            onFeedback?.Report($"数据脚本 [{dataScript.Title}] 执行完成。");
        }

        result.IsSuccess = true;
        result.ExecutedCount = completed.Count;
        result.Message = $"已执行 {completed.Count} 项脚本。";
        onFeedback?.Report(result.Message);

        return result;
    }

    #region 数据回滚脚本生成

    private static async Task AppendInsertRestoreScriptsAsync(
        StringBuilder sb,
        DbInterpreter interpreter,
        DbScriptGenerator scriptGenerator,
        Table table,
        List<TableColumn> columns,
        List<DataRow> keyRows,
        List<TableColumn> keyColumns,
        List<TableColumn> valueColumns,
        CancellationToken cancellationToken,
        Action<string>? onFeedback)
    {
        int total = keyRows.Count;
        long pageCount = PaginationHelper.GetPageCount(total, DataPageSize);

        interpreter.Option.ScriptOutputMode = GenerateScriptOutputMode.WriteToString;

        using var connection = interpreter.CreateConnection();

        for (int i = 1; i <= pageCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            onFeedback?.Invoke($"正在读取待恢复行（{Math.Min(i * DataPageSize, total)}/{total}）...");
            var pagedKeyRows = DataCompare.GetPagedKeyRows(keyRows, DataPageSize, i);
            var whereCondition = DataCompare.GetKeyColumnWhereCondition(interpreter, pagedKeyRows, keyColumns, valueColumns);

            var dataTable = await interpreter.GetPagedDataTableAsync(
                connection, table, columns, null, DataPageSize, 1, cancellationToken, whereCondition);

            var rows = interpreter.ConvertDataTableToDictionaryList(dataTable, columns);
            scriptGenerator.AppendDataScripts(sb, table, columns,
                new Dictionary<long, List<Dictionary<string, object>>> { { 1, rows } });
            sb.AppendLine();
        }
    }

    private static void AppendInsertFromBeforeImage(
        StringBuilder sb,
        DbInterpreter interpreter,
        DbScriptGenerator scriptGenerator,
        Table table,
        List<TableColumn> columns,
        DataTable beforeImage)
    {
        var rows = interpreter.ConvertDataTableToDictionaryList(beforeImage, columns);
        scriptGenerator.AppendDataScripts(sb, table, columns,
            new Dictionary<long, List<Dictionary<string, object>>> { { 1, rows } });
        sb.AppendLine();
    }

    private static void AppendUpdateFromBeforeImage(
        StringBuilder sb,
        DbInterpreter interpreter,
        DbScriptGenerator scriptGenerator,
        Table table,
        List<TableColumn> tableColumns,
        List<TableColumn> sameColumns,
        List<TableColumn> keyColumns,
        DataTable beforeImage)
    {
        foreach (DataRow row in beforeImage.Rows)
        {
            var updateItems = new List<string>();
            foreach (var column in sameColumns.Where(c => !keyColumns.Any(k => string.Equals(k.Name, c.Name, StringComparison.OrdinalIgnoreCase))))
            {
                if (!beforeImage.Columns.Contains(column.Name))
                    continue;

                object value = row[column.Name];
                object parsed = value == null || value == DBNull.Value
                    ? DBNull.Value
                    : scriptGenerator.ParseValue(tableColumns.FirstOrDefault(c => c.Name == column.Name) ?? column, value, true);
                string sqlValue = parsed == null || parsed == DBNull.Value
                    ? "NULL"
                    : parsed is byte[] bytes
                        ? FormatBinaryLiteral(interpreter, bytes)
                        : Convert.ToString(parsed, System.Globalization.CultureInfo.InvariantCulture) ?? "NULL";
                updateItems.Add($"{interpreter.GetQuotedString(column.Name)}={sqlValue}");
            }

            if (updateItems.Count == 0)
                continue;

            var keyCondition = DataCompare.GetKeyColumnWhereCondition(interpreter, new List<DataRow> { row }, keyColumns, tableColumns);
            sb.AppendLine($"UPDATE {interpreter.GetQuotedDbObjectNameWithSchema(table)} SET {string.Join(",", updateItems)} {keyCondition};");
        }
    }

    private static string FormatBinaryLiteral(DbInterpreter interpreter, byte[] bytes)
    {
        string hex = string.Concat(bytes.Select(b => b.ToString("X2")));
        return interpreter.DatabaseType switch
        {
            DatabaseType.SqlServer => $"0x{hex}",
            DatabaseType.MySql => $"X'{hex}'",
            DatabaseType.Postgres or DatabaseType.KingbaseES => $"decode('{hex}', 'hex')",
            DatabaseType.Oracle or DatabaseType.DM => $"HEXTORAW('{hex}')",
            DatabaseType.DuckDB => $"FROM_HEX('{hex}')",
            _ => $"X'{hex}'",
        };
    }

    private static async Task AppendUpdateRestoreScriptsAsync(
        StringBuilder sb,
        DbInterpreter interpreter,
        DbScriptGenerator scriptGenerator,
        Table table,
        List<TableColumn> tableColumns,
        List<TableColumn> sameColumns,
        List<TableColumn> keyColumns,
        List<DataRow> keyRows,
        List<TableColumn> valueColumns,
        CancellationToken cancellationToken,
        Action<string>? onFeedback)
    {
        int total = keyRows.Count;
        long pageCount = PaginationHelper.GetPageCount(total, DataPageSize);

        using var connection = interpreter.CreateConnection();

        for (int pageNumber = 1; pageNumber <= pageCount; pageNumber++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var pagedKeyRows = DataCompare.GetPagedKeyRows(keyRows, DataPageSize, pageNumber);
            var whereCondition = DataCompare.GetKeyColumnWhereCondition(interpreter, pagedKeyRows, keyColumns, valueColumns);
            var orderColumns = interpreter.GetQuotedColumnNames(keyColumns);

            var targetDataTable = await interpreter.GetPagedDataTableAsync(
                connection, table, sameColumns, orderColumns, DataPageSize, 1, cancellationToken, whereCondition);

            foreach (DataRow row in targetDataTable.Rows)
            {
                var statement = BuildUpdateRestoreStatement(
                    interpreter, scriptGenerator, table, tableColumns, sameColumns, keyColumns, row);
                if (!string.IsNullOrEmpty(statement))
                    sb.AppendLine(statement);
            }
        }
    }

    internal static string BuildUpdateRestoreStatement(
        DbInterpreter interpreter,
        DbScriptGenerator scriptGenerator,
        Table table,
        List<TableColumn> tableColumns,
        List<TableColumn> sameColumns,
        List<TableColumn> keyColumns,
        DataRow row)
    {
        var updateItems = new List<string>();

        foreach (var column in sameColumns.Where(c => !keyColumns.Any(k => string.Equals(k.Name, c.Name, StringComparison.OrdinalIgnoreCase))))
        {
            if (!row.Table.Columns.Contains(column.Name))
                continue;

            var value = row[column.Name];
            string strValue;
            if (value == null || value == DBNull.Value)
            {
                strValue = "NULL";
            }
            else
            {
                var tableColumn = tableColumns.FirstOrDefault(item => string.Equals(item.Name, column.Name, StringComparison.OrdinalIgnoreCase)) ?? column;
                object parsed = scriptGenerator.ParseValue(tableColumn, value, true);
                strValue = parsed is null || parsed == DBNull.Value || (parsed is string text && text == "NULL")
                    ? "NULL"
                    : parsed is byte[] bytes
                        ? FormatBinaryLiteral(interpreter, bytes)
                        : Convert.ToString(parsed, System.Globalization.CultureInfo.InvariantCulture) ?? "NULL";
            }

            updateItems.Add($"{interpreter.GetQuotedString(column.Name)}={strValue}");
        }

        if (updateItems.Count == 0)
            return string.Empty;

        // 以目标查询返回的行自身构造主键条件，避免并发删除/新增导致行数与 keyRows 不一致时错配或越界。
        var keyCondition = DataCompare.GetKeyColumnWhereCondition(
            interpreter, new List<DataRow> { row }, keyColumns, tableColumns);

        return $"UPDATE {interpreter.GetQuotedDbObjectNameWithSchema(table)} SET {string.Join(",", updateItems)} {keyCondition};";
    }

    private static void AppendDeleteScripts(
        StringBuilder sb,
        DbInterpreter interpreter,
        Table table,
        List<DataRow> keyRows,
        List<TableColumn> keyColumns,
        List<TableColumn> valueColumns)
    {
        int total = keyRows.Count;
        long pageCount = PaginationHelper.GetPageCount(total, DataPageSize);

        for (int i = 1; i <= pageCount; i++)
        {
            var pagedKeyRows = DataCompare.GetPagedKeyRows(keyRows, DataPageSize, i);
            var condition = DataCompare.GetKeyColumnWhereCondition(interpreter, pagedKeyRows, keyColumns, valueColumns);
            sb.AppendLine($"DELETE FROM {interpreter.GetQuotedDbObjectNameWithSchema(table)} {condition};");
        }
    }

    #endregion

    #region 辅助

    /// <summary>遍历差异树，收集勾选的差异节点（表节点未勾选时允许其部分子节点参与）。</summary>
    private static List<SchemaCompareItem> CollectSelectedDifferences(IEnumerable<SchemaCompareItem> items)
    {
        var result = new List<SchemaCompareItem>();

        foreach (var item in items)
        {
            if (item.DifferenceType == SchemaCompareDifferenceType.None)
            {
                result.AddRange(CollectSelectedDifferences(item.Children));
                continue;
            }

            if (item.Children.Count > 0)
            {
                if (item.SelectionState == false) continue;
                if (item.SelectionState is null && item.DifferenceType is SchemaCompareDifferenceType.Added or SchemaCompareDifferenceType.Deleted)
                    throw new NotSupportedException($"整表创建或删除不能只选择部分子项：「{item.Text}」。");
                if (item.IsSelected)
                {
                    result.Add(item);
                }
                else
                {
                    result.AddRange(CollectSelectedDifferences(item.Children));
                }
            }
            else if (item.IsSelected)
            {
                result.Add(item);
            }
        }

        return result;
    }

    // A column drop/alter or primary-key replacement can implicitly remove constraints/indexes
    // outside the selection. Do not let the generic table synchronizer expand partial consent.
    private static void RequireIndependentPartialChange(SchemaCompareDifference diff)
    {
        if (diff.Parent != null && diff.DifferenceType != SchemaCompareDifferenceType.Added &&
            diff.DatabaseObjectType is DatabaseObjectType.Column or DatabaseObjectType.PrimaryKey)
            throw new NotSupportedException("部分勾选时不能安全删除或修改列或主键，可能影响未选约束或索引；未生成脚本。");
    }

    /// <summary>反转差异方向（Added↔Deleted、Modified 交换源/目标），用于生成回滚脚本。</summary>
    private static SchemaCompareDifference ReverseDifference(SchemaCompareDifference difference, SchemaCompareDifference? reversedParent = null)
    {
        var reversed = new SchemaCompareDifference
        {
            Type = difference.Type,
            Parent = reversedParent ?? (difference.Parent is { } parent
                ? new SchemaCompareDifference { Type = parent.Type, DatabaseObjectType = parent.DatabaseObjectType,
                    Source = parent.Target, Target = parent.Source, DifferenceType = parent.DifferenceType } : null),
            ParentType = difference.ParentType,
            ParentName = difference.ParentName,
            DatabaseObjectType = difference.DatabaseObjectType,
            Source = difference.Target,
            Target = difference.Source,
            DifferenceType = difference.DifferenceType switch
            {
                SchemaCompareDifferenceType.Added => SchemaCompareDifferenceType.Deleted,
                SchemaCompareDifferenceType.Deleted => SchemaCompareDifferenceType.Added,
                _ => SchemaCompareDifferenceType.Modified,
            },
        };

        foreach (var sub in difference.SubDifferences)
        {
            reversed.SubDifferences.Add(ReverseDifference(sub, reversed));
        }

        return reversed;
    }

    /// <summary>与旧版 UI 一致的目标库 Schema 推导（Oracle/DM 取用户 Schema，MySQL 取库名，SqlServer/Postgres 取默认 Schema）。</summary>
    private static string? GetTargetDbSchema(DbInterpreter targetInterpreter)
        => targetInterpreter.DatabaseType switch
        {
            DatabaseType.Oracle => ((OracleInterpreter)targetInterpreter).GetDbSchema(),
            DatabaseType.DM => ((OracleInterpreter)targetInterpreter).GetDbSchema(),
            DatabaseType.MySql => targetInterpreter.ConnectionInfo.Database,
            DatabaseType.SqlServer or DatabaseType.Postgres or DatabaseType.KingbaseES or DatabaseType.DuckDB => targetInterpreter.DefaultSchema,
            _ => null,
        };

    private static DbInterpreter CreateInterpreter(ConnectionItem connection)
    {
        var connectionInfo = ToConnectionInfo(connection);
        var dbType = ParseDatabaseType(connection.DatabaseType);

        var option = new DbInterpreterOption
        {
            ObjectFetchMode = DatabaseObjectFetchMode.Details,
            ScriptOutputMode = GenerateScriptOutputMode.WriteToString,
            SortObjectsByReference = true,
            GetTableAllObjects = true,
            ThrowExceptionWhenErrorOccurs = true, AllowSqlServerDefaultDatabaseFallback = false,
            QuoteAndQualifyExportIdentifiers = true,
            RestrictSchemaSyncDrops = true,
            TreatBytesAsHexStringForFile = true,
        };

        return DbInterpreterHelper.GetDbInterpreter(dbType, connectionInfo, option);
    }

    private static ConnectionInfo ToConnectionInfo(ConnectionItem connection) => ConnectionHelper.ToConnectionInfo(connection);

    private static DatabaseType ParseDatabaseType(string databaseType)
        => Enum.TryParse<DatabaseType>(databaseType, true, out var type) ? type : DatabaseType.Unknown;

    /// <summary>反馈观察者：将核心库 <see cref="FeedbackInfo"/> 转发到回调日志。</summary>
    private sealed class FeedbackObserver : IObserver<FeedbackInfo>
    {
        private readonly IProgress<string>? _onFeedback;

        public FeedbackObserver(IProgress<string>? onFeedback)
        {
            _onFeedback = onFeedback;
        }

        public void OnCompleted() { }

        public void OnError(Exception error)
            => _onFeedback?.Report($"错误：{error.Message}");

        public void OnNext(FeedbackInfo value)
        {
            if (!string.IsNullOrWhiteSpace(value.Message))
            {
                _onFeedback?.Report(value.Message);
            }
        }
    }

    #endregion
}
