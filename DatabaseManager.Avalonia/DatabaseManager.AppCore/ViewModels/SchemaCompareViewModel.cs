using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Common;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;

namespace DatabaseManager.AppCore.ViewModels;

/// <summary>
/// 结构对比 ViewModel（阶段 4）。
/// 对比两个同类型数据库的结构差异：选择源/目标连接、对象类型，执行对比并展示差异树。
/// </summary>
public partial class SchemaCompareViewModel : ToolViewModelBase
{
    private readonly IDbConnectionService _connectionService;
    private readonly ICompareService _compareService;
    private readonly ISyncScriptService _syncScriptService;
    private readonly ITaskCenterService? _taskCenter;

    /// <summary>最近一次结构对比的完整上下文（供生成变更/回滚脚本）。</summary>
    private SchemaCompareContext? _context;
    private long _generation;
    private bool _closed;

    partial void OnSourceConnectionChanged(ConnectionItem? value) => Invalidate();
    partial void OnTargetConnectionChanged(ConnectionItem? value) => Invalidate();
    partial void OnSelectedObjectTypeChanged(ObjectTypeOption? value) => Invalidate();

    private void Invalidate()
    {
        _generation++;
        CancelBusy();
        _context = null;
        if (DifferenceRoots.Count > 0) DifferenceRoots.Clear();
        SelectedDifference = null;
        StatusMessage = "请按当前源、目标和对象类型重新对比。";
        NotifyActions();
    }

    public void Close()
    {
        _closed = true;
        CancelConnectionRefresh();
        Invalidate();
    }

    private bool CanCompare() => !_closed && !IsBusy && SourceConnection != null && TargetConnection != null && SelectedObjectType != null;
    private bool CanGenerate() => CanCompare() && _context?.Roots.Count > 0;
    protected override void OnBusyChanged() => NotifyActions();
    private void NotifyActions()
    {
        ExecuteCommand.NotifyCanExecuteChanged();
        GenerateScriptsCommand.NotifyCanExecuteChanged();
        GenerateRollbackCommand.NotifyCanExecuteChanged();
    }

    private bool SameScope(ConnectionItem source, ConnectionItem target)
        => SourceConnection?.HasSameExecutionTarget(source) == true && TargetConnection?.HasSameExecutionTarget(target) == true;


    /// <summary>全部已保存连接（源/目标下拉共用）。</summary>
    public ObservableCollection<ConnectionItem> Connections { get; } = new();

    /// <summary>可对比的数据库对象类型。</summary>
    public IReadOnlyList<ObjectTypeOption> ObjectTypes { get; }

    /// <summary>结构差异根节点（树）。</summary>
    public RangeObservableCollection<SchemaCompareItem> DifferenceRoots { get; } = new();

    [ObservableProperty]
    private ConnectionItem? _sourceConnection;

    [ObservableProperty]
    private ConnectionItem? _targetConnection;

    [ObservableProperty]
    private ObjectTypeOption? _selectedObjectType;

    [ObservableProperty]
    private SchemaCompareItem? _selectedDifference;

    /// <summary>当前选中差异的详情描述。</summary>
    [ObservableProperty]
    private string _detailText = string.Empty;

    /// <summary>由窗口注入的脚本预览窗口打开回调。</summary>
    public Action<ScriptPreviewViewModel>? RequestScriptPreview { get; set; }

    public SchemaCompareViewModel(IDbConnectionService connectionService, ICompareService compareService, ISyncScriptService syncScriptService,
        ITaskCenterService? taskCenter = null)
    {
        _connectionService = connectionService;
        _compareService = compareService;
        _syncScriptService = syncScriptService;
        _taskCenter = taskCenter;

        ObjectTypes = new[]
        {
            new ObjectTypeOption(DatabaseObjectType.Table, "表 (Table)"),
            new ObjectTypeOption(DatabaseObjectType.View, "视图 (View)"),
            new ObjectTypeOption(DatabaseObjectType.Function, "函数 (Function)"),
            new ObjectTypeOption(DatabaseObjectType.Procedure, "存储过程 (Procedure)"),
            new ObjectTypeOption(DatabaseObjectType.Table | DatabaseObjectType.View | DatabaseObjectType.Function | DatabaseObjectType.Procedure, "全部"),
        };

        SelectedObjectType = ObjectTypes.Last();
    }

    /// <summary>加载已保存的连接并刷新源/目标选择。</summary>
    public Task<bool> RefreshConnectionsAsync(CancellationToken cancellationToken = default)
    {
        var previousSourceId = SourceConnection?.Id;
        var previousTargetId = TargetConnection?.Id;

        return RefreshConnectionListAsync(_connectionService, Connections, () =>
        {
            SourceConnection = FindConnection(previousSourceId) ?? Connections.FirstOrDefault();
            TargetConnection = FindConnection(previousTargetId) ?? Connections.Skip(1).FirstOrDefault();
        }, cancellationToken);
    }

    private ConnectionItem? FindConnection(string? id)
        => string.IsNullOrEmpty(id) ? null : Connections.FirstOrDefault(c => c.Id == id);

    partial void OnSelectedDifferenceChanged(SchemaCompareItem? value)
    {
        if (value is null)
        {
            DetailText = string.Empty;
            return;
        }

        var parts = new List<string>
        {
            $"类型：{value.ObjectType}",
            $"变更：{value.DifferenceTypeText}",
        };

        if (!string.IsNullOrEmpty(value.SourceName))
            parts.Add($"源对象：{value.SourceName}");
        if (!string.IsNullOrEmpty(value.TargetName))
            parts.Add($"目标对象：{value.TargetName}");
        if (!string.IsNullOrEmpty(value.Description))
            parts.Add(value.Description);

        DetailText = string.Join(Environment.NewLine, parts);
    }

    [RelayCommand(CanExecute = nameof(CanCompare))]
    private async Task ExecuteAsync()
    {
        if (IsBusy || _closed) return;
        if (SelectedObjectType is null)
        {
            StatusMessage = "请选择要对比的对象类型。";
            return;
        }

        if (SourceConnection is null || TargetConnection is null)
        {
            StatusMessage = "请选择源连接和目标连接。";
            return;
        }

        long generation = ++_generation;
        var source = SourceConnection.Clone();
        var target = TargetConnection.Clone();
        var objectType = SelectedObjectType.Value;
        var token = BeginBusy();
        StatusMessage = string.Empty;
        Logs.Clear();
        _context = null;
        DifferenceRoots.Clear();
        SelectedDifference = null;

        try
        {
            var progress = new Progress<string>(message => { if (generation == _generation && !token.IsCancellationRequested && IsBusy) AppendLog(message); });

            AppendLog($"源：{SourceConnection.Description}");
            AppendLog($"目标：{TargetConnection.Description}");
            AppendLog($"对象类型：{SelectedObjectType.DisplayName}");
            AppendLog("开始对比...");

            var context = await _compareService.CompareSchemaAsync(
                source, target, objectType, progress, token);
            if (generation != _generation) return;
            token.ThrowIfCancellationRequested();
            if (!SameScope(source, target)) { Invalidate(); return; }

            if (!string.IsNullOrWhiteSpace(context.ErrorMessage))
                throw new InvalidOperationException(context.ErrorMessage);

            _context = context;

            DifferenceRoots.ReplaceRange(context.Roots);

            StatusMessage = context.Roots.Count == 0
                ? "对比完成，未发现差异。"
                : $"对比完成，共 {context.Roots.Count} 类对象存在差异。";
            AppendLog(StatusMessage);
        }
        catch (Exception) when (generation != _generation) { }
        catch (OperationCanceledException)
        {
            StatusMessage = "对比已取消。";
            AppendLog(StatusMessage);
        }
        catch (Exception ex)
        {
            _context = null;
            DifferenceRoots.Clear();
            StatusMessage = $"对比失败：{ex.Message}";
            AppendLog(StatusMessage);
        }
        finally
        {
            EndBusy();
        }
    }

    /// <summary>生成选中差异的变更脚本（应用到目标库）并打开脚本预览窗口。</summary>
    [RelayCommand(CanExecute = nameof(CanGenerate))]
    private async Task GenerateScriptsAsync()
    {
        await GenerateAndPreviewAsync(isRollback: false);
    }

    /// <summary>生成选中差异的回滚脚本（恢复目标库为对比前状态）并打开脚本预览窗口。</summary>
    [RelayCommand(CanExecute = nameof(CanGenerate))]
    private async Task GenerateRollbackAsync()
    {
        await GenerateAndPreviewAsync(isRollback: true);
    }

    private async Task GenerateAndPreviewAsync(bool isRollback)
    {
        if (_context is null || _context.Roots.Count == 0)
        {
            StatusMessage = "请先执行结构对比。";
            return;
        }

        if (IsBusy)
        {
            return;
        }

        var context = _context;
        var selectionRevisions = context.Roots.Select(item => item.SelectionRevision).ToArray();
        bool IsCurrent() => !_closed && ReferenceEquals(_context, context) && SameScope(context.Source, context.Target) &&
            context.Roots.Select(item => item.SelectionRevision).SequenceEqual(selectionRevisions);
        if (_closed || !SameScope(context.Source, context.Target)) { Invalidate(); return; }
        long generation = ++_generation;
        var token = BeginBusy();
        try
        {
            var progress = new Progress<string>(message => { if (generation == _generation && !token.IsCancellationRequested && IsBusy) AppendLog(message); });

            var scripts = isRollback
                ? await _syncScriptService.GenerateStructuralRollbackScriptsAsync(context, context.Roots, progress, token)
                : await _syncScriptService.GenerateStructuralScriptsAsync(context, context.Roots, progress, token);

            if (generation != _generation) return;
            token.ThrowIfCancellationRequested();
            if (!IsCurrent()) { StatusMessage = "对比范围或勾选已变化，请重新生成脚本。"; return; }
            if (scripts.Count == 0)
            {
                StatusMessage = isRollback
                    ? "选中的差异没有可生成的回滚脚本。"
                    : "选中的差异没有可生成的变更脚本。";
                AppendLog(StatusMessage);
                return;
            }

            var previewVm = new ScriptPreviewViewModel(_syncScriptService, _taskCenter)
            {
                TargetConnection = context.Target.Clone(),
                IsOriginCurrent = IsCurrent,
                SourceDescription = isRollback
                    ? $"结构对比回滚（{context.Source.Database} → 恢复 {context.Target.Database}）"
                    : $"结构对比（{context.Source.Database} → 应用到 {context.Target.Database}）",
            };
            foreach (var script in scripts)
            {
                previewVm.Scripts.Add(script);
            }

            StatusMessage = $"已生成 {scripts.Count} 项脚本，请审阅后选择执行。";
            AppendLog(StatusMessage);
            RequestScriptPreview?.Invoke(previewVm);
        }
        catch (Exception) when (generation != _generation) { }
        catch (OperationCanceledException)
        {
            StatusMessage = "脚本生成已取消。";
            AppendLog(StatusMessage);
        }
        catch (Exception ex)
        {
            StatusMessage = $"生成脚本失败：{ex.Message}";
            AppendLog(StatusMessage);
        }
        finally
        {
            EndBusy();
        }
    }

}

/// <summary>对象类型下拉选项。</summary>
public sealed record ObjectTypeOption(DatabaseObjectType Value, string DisplayName);
