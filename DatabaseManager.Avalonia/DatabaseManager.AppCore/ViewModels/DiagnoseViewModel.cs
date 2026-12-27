using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DatabaseManager.AppCore.Common;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.Core.Model;

namespace DatabaseManager.AppCore.ViewModels;

/// <summary>
/// 诊断 ViewModel（阶段 4）。
/// 对单个数据库执行表 / 脚本诊断：选择连接与诊断类型，执行并查看检出结果与日志。
/// </summary>
public partial class DiagnoseViewModel : ToolViewModelBase
{
    private readonly IDbConnectionService _connectionService;
    private readonly IDiagnoseService _diagnoseService;

    /// <summary>全部已保存连接。</summary>
    public ObservableCollection<ConnectionItem> Connections { get; } = new();

    /// <summary>诊断类型选项（含类别：表 / 脚本）。</summary>
    public ObservableCollection<DiagnoseTypeOption> DiagnoseTypes { get; } = new();

    /// <summary>表诊断结果。</summary>
    public RangeObservableCollection<TableDiagnoseResultItem> TableResults { get; } = new();

    /// <summary>脚本诊断结果。</summary>
    public RangeObservableCollection<ScriptDiagnoseResultItem> ScriptResults { get; } = new();

    [ObservableProperty]
    private ConnectionItem? _selectedConnection;

    [ObservableProperty]
    private DiagnoseTypeOption? _selectedDiagnoseType;

    public DiagnoseViewModel(IDbConnectionService connectionService, IDiagnoseService diagnoseService)
    {
        _connectionService = connectionService;
        _diagnoseService = diagnoseService;

        // 第三参数 Value 为枚举原名（稳定键），解析时用它而不是显示文本。
        DiagnoseTypes.Add(new DiagnoseTypeOption("非空字段存在空值", "Table", "NotNullWithEmpty"));
        DiagnoseTypes.Add(new DiagnoseTypeOption("字符字段含首尾空白", "Table", "WithLeadingOrTrailingWhitespace"));
        DiagnoseTypes.Add(new DiagnoseTypeOption("自引用同值外键", "Table", "SelfReferenceSame"));
        DiagnoseTypes.Add(new DiagnoseTypeOption("空值而非 NULL", "Table", "EmptyValueRatherThanNull"));
        DiagnoseTypes.Add(new DiagnoseTypeOption("主键列可空", "Table", "PrimaryKeyColumnIsNullable"));
        DiagnoseTypes.Add(new DiagnoseTypeOption("视图列别名缺少引号", "Script", "ViewColumnAliasWithoutQuotationChar"));
        DiagnoseTypes.Add(new DiagnoseTypeOption("脚本对象名不匹配", "Script", "NameNotMatch"));

        SelectedDiagnoseType = DiagnoseTypes.FirstOrDefault();
    }

    /// <summary>加载已保存连接并刷新选择。</summary>
    public Task<bool> RefreshConnectionsAsync(CancellationToken cancellationToken = default)
    {
        var previousId = SelectedConnection?.Id;

        return RefreshConnectionListAsync(_connectionService, Connections, () =>
        {
            SelectedConnection = Connections.FirstOrDefault(c => c.Id == previousId) ?? Connections.FirstOrDefault();
        }, cancellationToken);
    }

    private bool _closed;
    private int _generation;
    public void Close() { _closed = true; CancelConnectionRefresh(); CancelBusy(); }
    partial void OnSelectedConnectionChanged(ConnectionItem? value) { _generation++; ClearResults(); CancelBusy(); }

    partial void OnSelectedDiagnoseTypeChanged(DiagnoseTypeOption? value)
    {
        _generation++; ClearResults(); CancelBusy();
    }

    [RelayCommand]
    private async Task ExecuteAsync()
    {
        if (IsBusy || _closed || SelectedConnection is null)
        {
            StatusMessage = "请选择连接。";
            return;
        }

        var diagnoseType = SelectedDiagnoseType;
        if (diagnoseType is null)
        {
            StatusMessage = "请选择诊断类型。";
            return;
        }

        var connection = SelectedConnection.Clone(); var generation = _generation;
        var token = BeginBusy();
        StatusMessage = string.Empty;
        ClearResults(); Logs.Clear();

        try
        {
            var progress = new Progress<string>(m => { if (!_closed && BusyToken == token && generation == _generation && !token.IsCancellationRequested) AppendLog(m); });

            AppendLog($"连接：{connection.Description}");
            AppendLog($"诊断类型：{diagnoseType.DisplayName}");
            AppendLog("开始诊断...");

            bool isTable = string.Equals(diagnoseType.Category, "Table", StringComparison.OrdinalIgnoreCase);

            if (isTable)
            {
                var tableType = ParseTableDiagnoseType(diagnoseType.Value);
                var results = await _diagnoseService.DiagnoseTableAsync(
                    connection, tableType, null, progress, token);

                token.ThrowIfCancellationRequested(); if (_closed || generation != _generation) return;
                TableResults.ReplaceRange(results);

                StatusMessage = $"表诊断完成，共检出 {results.Count} 处问题。";
            }
            else
            {
                var scriptType = ParseScriptDiagnoseType(diagnoseType.Value);
                var results = await _diagnoseService.DiagnoseScriptAsync(
                    connection, scriptType, null, progress, token);

                token.ThrowIfCancellationRequested(); if (_closed || generation != _generation) return;
                ScriptResults.ReplaceRange(results);

                StatusMessage = $"脚本诊断完成，共检出 {results.Count} 处对象异常。";
            }

            AppendLog(StatusMessage);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "诊断已取消。";
            AppendLog(StatusMessage);
        }
        catch (Exception ex)
        {
            StatusMessage = $"诊断失败：{ex.Message}";
            AppendLog(StatusMessage);
        }
        finally
        {
            EndBusy();
        }
    }

    private void ClearResults()
    {
        TableResults.Clear();
        ScriptResults.Clear();
    }

    private static TableDiagnoseType ParseTableDiagnoseType(string value)
    {
        if (Enum.TryParse<TableDiagnoseType>(value, true, out var t))
            return t;
        return TableDiagnoseType.NotNullWithEmpty;
    }

    private static ScriptDiagnoseType ParseScriptDiagnoseType(string value)
    {
        if (Enum.TryParse<ScriptDiagnoseType>(value, true, out var t))
            return t;
        return ScriptDiagnoseType.NameNotMatch;
    }

}
