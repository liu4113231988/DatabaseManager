using System.Data;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseInterpreter.Utility;
using DatabaseManager.AppCore.Models;
using DatabaseManager.Core;
using DatabaseManager.Core.Model;

namespace DatabaseManager.AppCore.Services;

/// <summary>
/// 对比服务实现（阶段 4）。接入 <c>SchemaCompare</c> 完成结构对比。
/// </summary>
public class DefaultCompareService : ICompareService
{
    public Task<SchemaCompareContext> CompareSchemaAsync(
        ConnectionItem source,
        ConnectionItem target,
        DatabaseObjectType databaseObjectType,
        IProgress<string>? onFeedback = null,
        CancellationToken cancellationToken = default)
        // 解释器读取 Schema 含大量同步阻塞调用，整体放到线程池避免卡住 UI 线程。
        => Task.Run(() => CompareSchemaCoreAsync(source, target, databaseObjectType, onFeedback, cancellationToken), cancellationToken);

    private async Task<SchemaCompareContext> CompareSchemaCoreAsync(
        ConnectionItem source,
        ConnectionItem target,
        DatabaseObjectType databaseObjectType,
        IProgress<string>? onFeedback,
        CancellationToken cancellationToken)
    {


        onFeedback?.Report("正在校验源/目标连接...");

        if (string.IsNullOrEmpty(source.Database) || string.IsNullOrEmpty(target.Database))
            throw new InvalidOperationException("结构对比失败：源/目标数据库不能为空。");

        var sourceDbType = ParseDatabaseType(source.DatabaseType);
        var targetDbType = ParseDatabaseType(target.DatabaseType);

        if (sourceDbType == DatabaseType.Unknown || targetDbType == DatabaseType.Unknown)
            throw new InvalidOperationException("结构对比失败：源/目标数据库类型无效。");

        if (sourceDbType != targetDbType)
            throw new InvalidOperationException($"结构对比要求源与目标数据库类型相同（当前：源={source.DatabaseType}，目标={target.DatabaseType}）。");

        if (IsSameDatabase(source, target))
            throw new InvalidOperationException("结构对比失败：源数据库与目标数据库不能相同。");

        try
        {
            var sourceInterpreter = CreateInterpreter(source, sourceDbType, databaseObjectType);
            var targetInterpreter = CreateInterpreter(target, targetDbType, databaseObjectType);

            cancellationToken.ThrowIfCancellationRequested();
            onFeedback?.Report("正在读取源库对象信息...");
            var sourceFilter = new SchemaInfoFilter { DatabaseObjectType = databaseObjectType, UseStableRoutineIdentity = sourceDbType == DatabaseType.Postgres };
            var sourceSchemaInfo = await sourceInterpreter.GetSchemaInfoAsync(sourceFilter);

            cancellationToken.ThrowIfCancellationRequested();
            onFeedback?.Report("正在读取目标库对象信息...");
            var targetFilter = new SchemaInfoFilter { DatabaseObjectType = databaseObjectType, UseStableRoutineIdentity = sourceDbType == DatabaseType.Postgres };
            var targetSchemaInfo = await targetInterpreter.GetSchemaInfoAsync(targetFilter);

            cancellationToken.ThrowIfCancellationRequested();
            onFeedback?.Report("开始对比结构差异...");

            var schemaCompare = new SchemaCompare(
                targetInterpreter.DatabaseType,
                sourceInterpreter,
                targetInterpreter,
                sourceSchemaInfo,
                targetSchemaInfo);

            var differences = await schemaCompare.Compare();

            cancellationToken.ThrowIfCancellationRequested();
            onFeedback?.Report("对比完成，正在整理结果...");

            var roots = BuildTree(differences);
            cancellationToken.ThrowIfCancellationRequested();
            onFeedback?.Report($"对比完成，共发现 {CountDifferences(roots)} 处差异。");

            return new SchemaCompareContext
            {
                Source = source,
                Target = target,
                SourceSchemaInfo = sourceSchemaInfo,
                TargetSchemaInfo = targetSchemaInfo,
                Differences = differences,
                Roots = roots,
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            onFeedback?.Report($"对比过程出现异常：{ex.Message}");
            throw new InvalidOperationException($"结构对比失败：{ex.Message}", ex);
        }
    }

    /// <summary>
    /// 将扁平差异列表整理成可展示的树结构：
    /// 顶层按对象类型（Type/View/Function/Procedure/Table 根）分组，Table 节点展开列/索引/键/约束/触发器子文件夹。
    /// </summary>
    private static IReadOnlyList<SchemaCompareItem> BuildTree(List<SchemaCompareDifference> differences)
    {
        var roots = new List<SchemaCompareItem>();

        // 顶层分组：按 DatabaseObjectType 分组，仅保留有实际差异的对象类型。
        foreach (var group in differences.Where(d => d.DifferenceType != SchemaCompareDifferenceType.None).GroupBy(d => d.DatabaseObjectType))
        {
            var typeFolder = new SchemaCompareItem(new SchemaCompareDifference
            {
                Type = GetTypeDisplayName(group.Key),
                DatabaseObjectType = group.Key,
            });
            typeFolder.Text = GetTypeDisplayName(group.Key);
            DifferenceTypeMarker(typeFolder, group.Key, group.ToList());

            foreach (var diff in group.OrderBy(d => d.Target?.Name ?? d.Source?.Name))
            {
                var item = new SchemaCompareItem(diff)
                {
                    Text = FormatObject(diff.Target ?? diff.Source!),
                    Description = BuildDescription(diff),
                };

                // Table 对象：附加子差异（列/索引/主键/外键/约束/触发器）。
                if (diff.DatabaseObjectType == DatabaseObjectType.Table)
                {
                    AppendTableChildren(item, diff);
                }

                typeFolder.AddChild(item);
            }

            if (typeFolder.Children.Count > 0)
            {
                roots.Add(typeFolder);
            }
        }

        return roots;
    }

    /// <summary>为 Table 差异节点附加子文件夹（Columns / Indexes / Primary Keys / Foreign Keys / Constraints / Triggers）。</summary>
    private static void AppendTableChildren(SchemaCompareItem tableItem, SchemaCompareDifference tableDiff)
    {
        var subDiffs = tableDiff.SubDifferences
            .Where(d => d.DifferenceType != SchemaCompareDifferenceType.None)
            .ToList();

        if (subDiffs.Count == 0)
            return;

        // 按对象类型分组子差异为文件夹。
        foreach (var subGroup in subDiffs.GroupBy(d => d.DatabaseObjectType))
        {
            var folder = new SchemaCompareItem(new SchemaCompareDifference
            {
                Type = GetTypeDisplayName(subGroup.Key),
                DatabaseObjectType = subGroup.Key,
                Parent = tableDiff,
            })
            {
                Text = GetTypeDisplayName(subGroup.Key),
            };
            DifferenceTypeMarker(folder, subGroup.Key, subGroup.ToList());

            foreach (var child in subGroup.OrderBy(d => d.Target?.Name ?? d.Source?.Name))
            {
                folder.AddChild(new SchemaCompareItem(child)
                {
                    Text = child.Target?.Name ?? child.Source?.Name ?? string.Empty,
                    Description = BuildDescription(child),
                });
            }

            tableItem.AddChild(folder);
        }
    }

    private static void DifferenceTypeMarker(SchemaCompareItem item, DatabaseObjectType type, List<SchemaCompareDifference> diffs)
    {
        if (diffs.Any(d => d.DifferenceType == SchemaCompareDifferenceType.Added))
            item.Text += " (＋)";
        else if (diffs.Any(d => d.DifferenceType == SchemaCompareDifferenceType.Deleted))
            item.Text += " (－)";
        else if (diffs.Any(d => d.DifferenceType == SchemaCompareDifferenceType.Modified))
            item.Text += " (△)";
    }

    private static string FormatObject(DatabaseObject obj)
    {
        var name = string.IsNullOrEmpty(obj.Schema) ? obj.Name : $"{obj.Schema}.{obj.Name}";
        return obj is Function or Procedure && ((ScriptDbObject)obj).IdentitySignature is { } signature
            ? $"{name}({signature})" : name;
    }

    private static string BuildDescription(SchemaCompareDifference diff)
    {
        var parts = new List<string>();
        if (diff.DifferenceType == SchemaCompareDifferenceType.Added)
            parts.Add("仅在源库存在");
        else if (diff.DifferenceType == SchemaCompareDifferenceType.Deleted)
            parts.Add("仅在目标库存在");
        else if (diff.DifferenceType == SchemaCompareDifferenceType.Modified)
            parts.Add("定义有差异");

        var source = diff.Source?.Name;
        var target = diff.Target?.Name;
        if (source != null && target != null && !string.Equals(source, target))
        {
            parts.Add($"源:{source} → 目标:{target}");
        }

        return string.Join("，", parts);
    }

    private static int CountDifferences(IReadOnlyList<SchemaCompareItem> roots)
    {
        int count = 0;
        foreach (var root in roots)
        {
            foreach (var child in root.Children)
            {
                if (child.DifferenceType != SchemaCompareDifferenceType.None)
                    count++;
                foreach (var sub in child.Children)
                {
                    if (sub.DifferenceType != SchemaCompareDifferenceType.None)
                        count++;
                }
            }
        }
        return count;
    }

    private static string GetTypeDisplayName(DatabaseObjectType type) => type switch
    {
        DatabaseObjectType.Table => "表",
        DatabaseObjectType.View => "视图",
        DatabaseObjectType.Type => "类型",
        DatabaseObjectType.Function => "函数",
        DatabaseObjectType.Procedure => "存储过程",
        DatabaseObjectType.Column => "列",
        DatabaseObjectType.Trigger => "触发器",
        DatabaseObjectType.PrimaryKey => "主键",
        DatabaseObjectType.ForeignKey => "外键",
        DatabaseObjectType.Index => "索引",
        DatabaseObjectType.Constraint => "约束",
        DatabaseObjectType.Sequence => "序列",
        _ => type.ToString(),
    };

    private static bool IsSameDatabase(ConnectionItem a, ConnectionItem b)
        => string.Equals(a.DatabaseType, b.DatabaseType, StringComparison.OrdinalIgnoreCase)
           && string.Equals(a.Server, b.Server, StringComparison.OrdinalIgnoreCase)
           && string.Equals(a.Port, b.Port, StringComparison.OrdinalIgnoreCase)
           && string.Equals(a.Database, b.Database, StringComparison.OrdinalIgnoreCase)
           && string.Equals(a.UserId ?? string.Empty, b.UserId ?? string.Empty, StringComparison.OrdinalIgnoreCase)
           && string.Equals(a.IntegratedSecurity ? "1" : "0", b.IntegratedSecurity ? "1" : "0", StringComparison.OrdinalIgnoreCase);

    private static DatabaseType ParseDatabaseType(string databaseType)
        => Enum.TryParse<DatabaseType>(databaseType, true, out var type) ? type : DatabaseType.Unknown;

    // ---------- 数据对比（Data Compare） ----------

    public Task<IReadOnlyList<TableItem>> GetTablesAsync(
        ConnectionItem connection,
        CancellationToken cancellationToken = default)
        => Task.Run(() => GetTablesCoreAsync(connection, cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<TableItem>> GetTablesCoreAsync(
        ConnectionItem connection,
        CancellationToken cancellationToken)
    {
        var dbType = ParseDatabaseType(connection.DatabaseType);
        if (dbType == DatabaseType.Unknown || string.IsNullOrEmpty(connection.Database))
        {
            throw new InvalidOperationException("连接或数据库无效。");
        }

        var interpreter = CreateDataInterpreter(connection, dbType);

        var schemaInfo = await interpreter.GetSchemaInfoAsync(new SchemaInfoFilter
        {
            DatabaseObjectType = DatabaseObjectType.Table,
        });

        return schemaInfo.Tables
            .OrderBy(t => t.Schema)
            .ThenBy(t => t.Name)
            .Select(t => new TableItem(t.Name, t.Schema, FormatTableName(t)))
            .ToList();
    }

    public Task<IReadOnlyList<DataCompareResultItem>> CompareDataAsync(
        ConnectionItem source,
        ConnectionItem target,
        IReadOnlyList<TableSelection> tables,
        DataCompareDisplayMode displayMode = DataCompareDisplayMode.None,
        IProgress<string>? onFeedback = null,
        CancellationToken cancellationToken = default)
        => Task.Run(() => CompareDataCoreAsync(source, target, tables, displayMode, onFeedback, cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<DataCompareResultItem>> CompareDataCoreAsync(
        ConnectionItem source,
        ConnectionItem target,
        IReadOnlyList<TableSelection> tables,
        DataCompareDisplayMode displayMode,
        IProgress<string>? onFeedback,
        CancellationToken cancellationToken)
    {
        onFeedback?.Report("正在校验源/目标连接...");

        if (string.IsNullOrEmpty(source.Database) || string.IsNullOrEmpty(target.Database))
            throw new InvalidOperationException("数据对比失败：源/目标数据库不能为空。");

        var sourceDbType = ParseDatabaseType(source.DatabaseType);
        var targetDbType = ParseDatabaseType(target.DatabaseType);

        if (sourceDbType == DatabaseType.Unknown || targetDbType == DatabaseType.Unknown)
            throw new InvalidOperationException("数据对比失败：源/目标数据库类型无效。");

        if (sourceDbType != targetDbType)
            throw new InvalidOperationException($"数据对比要求源与目标数据库类型相同（当前：源={source.DatabaseType}，目标={target.DatabaseType}）。");

        if (IsSameDatabase(source, target))
            throw new InvalidOperationException("数据对比失败：源数据库与目标数据库不能相同。");

        if (tables is null || tables.Count == 0)
            throw new InvalidOperationException("数据对比失败：请至少选择一张表进行对比。");

        tables = tables.GroupBy(item => $"{item.Schema}\u001F{item.Name}", StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First()).ToArray();
        var tableNames = tables.Select(item => item.Name).ToArray();

        try
        {
            var sourceInterpreter = CreateDataInterpreter(source, sourceDbType);
            var targetInterpreter = CreateDataInterpreter(target, targetDbType);

            // 构造含所选表的 SchemaInfo（同时加载列/主键信息）。
            var schemaInfo = new SchemaInfo();
            var sourceFilter = new SchemaInfoFilter
            {
                DatabaseObjectType = DatabaseObjectType.Table | DatabaseObjectType.Column | DatabaseObjectType.PrimaryKey,
                TableNames = tableNames.ToArray(),
            };
            var sourceSchemaInfo = await sourceInterpreter.GetSchemaInfoAsync(sourceFilter);

            // 按用户选择的 Schema+表名解析；失败选择也返回结果，避免被误认为“无差异”。
            var sourceTables = new List<Table>();
            var sourceTableOrders = new List<int>();
            var failedResults = new List<DataCompareResultItem>();
            for (int selectionIndex = 0; selectionIndex < tables.Count; selectionIndex++)
            {
                var selection = tables[selectionIndex];
                var candidates = sourceSchemaInfo.Tables.Where(table =>
                    string.Equals(table.Name, selection.Name, StringComparison.OrdinalIgnoreCase)).ToList();
                Table? table;
                if (!string.IsNullOrEmpty(selection.Schema))
                {
                    table = candidates.FirstOrDefault(item => string.Equals(item.Schema, selection.Schema, StringComparison.OrdinalIgnoreCase));
                }
                else
                {
                    table = candidates.Count == 1 ? candidates[0] : null;
                }

                if (table == null)
                {
                    string error = candidates.Count > 1 && string.IsNullOrEmpty(selection.Schema)
                        ? $"表 {selection.Name} 存在多个 Schema（{string.Join("、", candidates.Select(item => item.Schema))}），请明确选择 Schema。"
                        : $"未找到所选表 {FormatSelection(selection)}。";
                    onFeedback?.Report($"错误：{error}");
                    failedResults.Add(new DataCompareResultItem(new DataCompareResultDetail
                    {
                        Order = selectionIndex + 1,
                        RequestedTableName = FormatSelection(selection),
                        ComparisonError = error,
                    }));
                    continue;
                }

                sourceTables.Add(table);
                sourceTableOrders.Add(selectionIndex + 1);
            }

            if (sourceTables.Count == 0)
            {
                onFeedback?.Report("所选表均无法比较。");
                return failedResults;
            }

            schemaInfo.Tables.AddRange(sourceTables);
            schemaInfo.TableColumns.AddRange(sourceSchemaInfo.TableColumns.Where(c =>
                sourceTables.Any(t =>
                    string.Equals(t.Name, c.TableName, StringComparison.OrdinalIgnoreCase)
                    && (string.IsNullOrEmpty(t.Schema) || string.Equals(t.Schema, c.Schema, StringComparison.OrdinalIgnoreCase)))));
            schemaInfo.TablePrimaryKeys.AddRange(sourceSchemaInfo.TablePrimaryKeys.Where(pk =>
                sourceTables.Any(t =>
                    string.Equals(t.Name, pk.TableName, StringComparison.OrdinalIgnoreCase)
                    && (string.IsNullOrEmpty(t.Schema) || string.Equals(t.Schema, pk.Schema, StringComparison.OrdinalIgnoreCase)))));

            onFeedback?.Report($"开始对比 {sourceTables.Count} 张源表的数据差异...");

            var dataCompare = new DataCompare(sourceInterpreter, targetInterpreter, schemaInfo, new DataCompareOption
            {
                DisplayMode = displayMode == DataCompareDisplayMode.None
                    ? DataCompareDisplayMode.Different | DataCompareDisplayMode.OnlyInSource | DataCompareDisplayMode.OnlyInTarget
                    : displayMode,
            });

            dataCompare.Subscribe(new FeedbackObserver(onFeedback));

            var result = await dataCompare.Compare(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            for (int i = 0; i < result.Details.Count && i < sourceTableOrders.Count; i++)
                result.Details[i].Order = sourceTableOrders[i];

            onFeedback?.Report("对比完成。");

            return result.Details
                .Select(d => new DataCompareResultItem(d))
                .Concat(failedResults)
                .OrderBy(d => d.Order)
                .ToList();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            onFeedback?.Report($"数据对比失败：{ex.Message}");
            throw new InvalidOperationException($"数据对比失败：{ex.Message}", ex);
        }
    }

    public async Task<(DataTable Data, Dictionary<int, List<DataCompareValueInfo>> ValueInfos)> GetTableDataAsync(
        ConnectionItem source,
        ConnectionItem target,
        DataCompareResultDetail detail,
        string category,
        int pageSize,
        long pageNumber,
        CancellationToken cancellationToken = default)
    {
        var sourceDbType = ParseDatabaseType(source.DatabaseType);
        var targetDbType = ParseDatabaseType(target.DatabaseType);
        var sourceInterpreter = CreateDataInterpreter(source, sourceDbType);
        var targetInterpreter = CreateDataInterpreter(target, targetDbType);

        // Different：展示源/目标两侧不同列值的对比表格。
        if (string.Equals(category, "Different", StringComparison.OrdinalIgnoreCase))
        {
            return await DataCompare.GetDifferentData(sourceInterpreter, targetInterpreter, detail, pageSize, pageNumber, cancellationToken);
        }

        // 其余分类：从源/目标库分页读取关键行对应的完整数据。
        var rows = category switch
        {
            "OnlyInSource" => detail.OnlyInSourceKeyRows,
            "OnlyInTarget" => detail.OnlyInTargetKeyRows,
            "Identical" => detail.IdenticalKeyRows,
            _ => detail.IdenticalKeyRows,
        };

        bool useSource = category switch
        {
            "OnlyInSource" or "Identical" => true,
            _ => false,
        };

        var interpreter = useSource ? sourceInterpreter : targetInterpreter;
        var table = useSource ? detail.SourceTable : detail.TargetTable;
        var columns = useSource ? detail.SourceTableColumns : detail.TargetTableColumns;
        var pagedKeyRows = DataCompare.GetPagedKeyRows(rows, pageSize, pageNumber);
        var whereCondition = DataCompare.GetKeyColumnWhereCondition(interpreter, pagedKeyRows, detail.KeyColumns);

        await using var connection = interpreter.CreateConnection();
        var dataTable = await interpreter.GetPagedDataTableAsync(
            connection,
            table,
            columns,
            null,
            pageSize,
            1,
            cancellationToken,
            whereCondition);

        return (dataTable, new Dictionary<int, List<DataCompareValueInfo>>());
    }

    public Task<string> GenerateSyncScriptsAsync(
        ConnectionItem source,
        ConnectionItem target,
        IReadOnlyList<DataCompareResultDetail> details,
        IProgress<string>? onFeedback = null,
        CancellationToken cancellationToken = default)
        => Task.Run(() => GenerateSyncScriptsCoreAsync(source, target, details, onFeedback, cancellationToken), cancellationToken);

    private async Task<string> GenerateSyncScriptsCoreAsync(
        ConnectionItem source,
        ConnectionItem target,
        IReadOnlyList<DataCompareResultDetail> details,
        IProgress<string>? onFeedback,
        CancellationToken cancellationToken)
    {
        if (details is null || details.Count == 0)
        {
            return string.Empty;
        }

        var sourceDbType = ParseDatabaseType(source.DatabaseType);
        var targetDbType = ParseDatabaseType(target.DatabaseType);
        var sourceInterpreter = CreateDataInterpreter(source, sourceDbType);
        var targetInterpreter = CreateDataInterpreter(target, targetDbType);

        var dataCompare = new DataCompare(sourceInterpreter, targetInterpreter, new SchemaInfo());
        dataCompare.Subscribe(new FeedbackObserver(onFeedback));

        onFeedback?.Report("开始生成数据同步脚本...");
        var scripts = await dataCompare.GenerateScripts(details.ToList(), cancellationToken);
        onFeedback?.Report("脚本生成完成。");

        return scripts;
    }

    private static string FormatTableName(Table t)
        => string.IsNullOrEmpty(t.Schema) ? t.Name : $"{t.Schema}.{t.Name}";

    private static string FormatSelection(TableSelection t)
        => string.IsNullOrEmpty(t.Schema) ? t.Name : $"{t.Schema}.{t.Name}";

    private static DbInterpreter CreateDataInterpreter(ConnectionItem connection, DatabaseType dbType)
    {
        var connectionInfo = ConnectionHelper.ToConnectionInfo(connection);

        var option = new DbInterpreterOption
        {
            ObjectFetchMode = DatabaseObjectFetchMode.Details,
            ScriptOutputMode = GenerateScriptOutputMode.WriteToString,
            SortObjectsByReference = true,
            GetTableAllObjects = true,
            ThrowExceptionWhenErrorOccurs = true, AllowSqlServerDefaultDatabaseFallback = false,
            QuoteAndQualifyExportIdentifiers = true,
            TreatBytesAsHexStringForFile = true,
        };

        return DbInterpreterHelper.GetDbInterpreter(dbType, connectionInfo, option);
    }

    /// <summary>
    /// 对比反馈观察者：将 <see cref="FeedbackInfo"/> 消息转发到回调。
    /// </summary>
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

    private static DbInterpreter CreateInterpreter(ConnectionItem connection, DatabaseType dbType, DatabaseObjectType objectType)
    {
        var connectionInfo = ConnectionHelper.ToConnectionInfo(connection);

        var option = new DbInterpreterOption
        {
            ObjectFetchMode = DatabaseObjectFetchMode.Details,
            ScriptOutputMode = GenerateScriptOutputMode.WriteToString,
            SortObjectsByReference = true,
            GetTableAllObjects = objectType.HasFlag(DatabaseObjectType.Table),
            ThrowExceptionWhenErrorOccurs = true, AllowSqlServerDefaultDatabaseFallback = false,
        };

        return DbInterpreterHelper.GetDbInterpreter(dbType, connectionInfo, option);
    }
}
