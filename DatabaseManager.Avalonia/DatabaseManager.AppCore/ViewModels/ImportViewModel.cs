using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DatabaseManager.AppCore.Common;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.Core.Model;

namespace DatabaseManager.AppCore.ViewModels;

/// <summary>
/// 数据导入 ViewModel（阶段 6 / M6）。对应原 WinForms <c>frmImportData</c>。
/// 从 CSV / Excel / JSON / XML 文件导入数据到指定表，支持列映射、文件预览、
/// 文本编码选择、跳行续导与跳过错误行。
/// </summary>
public partial class ImportViewModel : ToolViewModelBase
{
    private readonly IDbConnectionService _connectionService;
    private readonly IExportImportService _exportImportService;
    private readonly ITaskCenterService _taskCenter;
    private TaskRun? _currentRun;

    /// <summary>快速切换连接时，淘汰过期的异步加载结果（竞态防护）。</summary>
    private int _loadTableVersion;
    private int _previewVersion;
    private (string Path, long Length, DateTime Modified)? _previewFile;
    private bool _closed;
    public void Close() { _closed = true; _previewVersion++; CancelConnectionRefresh(); }
    private static (string Path, long Length, DateTime Modified)? ReadFileStamp(string path)
    {
        try { var f = new FileInfo(path); return f.Exists ? (f.FullName, f.Length, f.LastWriteTimeUtc) : null; }
        catch (Exception) { return null; }
    }
    private sealed record ImportTarget(string Id, string Route, string Database, string? Schema, string? Table);
    private ImportTarget? _requested;

    /// <summary>Bind a contextual wizard to the saved profile and the database/table chosen in its parent.</summary>
    public void SetTarget(ConnectionItem profile, string database, string? schema, string? table)
    {
        if (string.IsNullOrWhiteSpace(profile.Id) || string.IsNullOrWhiteSpace(database))
            throw new InvalidOperationException("无法验证导入目标，请重新选择连接和数据库。");
        _requested = new(profile.Id, ScheduleConnectionBinding.Capture(profile), database, schema, table);
    }

    /// <summary>全部已保存连接。</summary>
    public ObservableCollection<ConnectionItem> Connections { get; } = new();

    /// <summary>表列表。</summary>
    public ObservableCollection<ExportTableItem> Tables { get; } = new();

    /// <summary>列映射（SourceColumn = 文件列，TargetColumn = 表列）。</summary>
    public ObservableCollection<ColumnMappingItem> ColumnMappings { get; } = new();

    /// <summary>表列名列表（用于列映射下拉/自动匹配）。</summary>
    public ObservableCollection<string> TableColumns { get; } = new();

    /// <summary>文件预览列名（窗口据此重建预览 DataGrid 列）。</summary>
    public RangeObservableCollection<string> PreviewColumns { get; } = new();

    /// <summary>文件预览样例行（最多 5 行）。</summary>
    public RangeObservableCollection<DataRowItem> PreviewRows { get; } = new();

    /// <summary>导入错误行报告（校验失败或跳过错误行时有值）。</summary>
    public RangeObservableCollection<ImportErrorRowItem> ErrorRows { get; } = new();

    /// <summary>文本编码选项。</summary>
    public IReadOnlyList<string> EncodingOptions { get; } = DatabaseManager.FileUtility.TextEncoding.CommonNames;

    [ObservableProperty]
    private ConnectionItem? _selectedConnection;

    [ObservableProperty]
    private ExportTableItem? _selectedTable;

    [ObservableProperty]
    private string _filePath = string.Empty;

    [ObservableProperty]
    private bool _firstRowIsColumnName = true;

    [ObservableProperty]
    private bool _useColumnMapping;

    [ObservableProperty]
    private string _selectedEncoding = DatabaseManager.FileUtility.TextEncoding.CommonNames[0];

    [ObservableProperty]
    private int _skipRows;

    [ObservableProperty]
    private bool _continueOnInvalidRows;

    [ObservableProperty]
    private bool _hasPreview;

    [ObservableProperty]
    private bool _hasErrors;

    [ObservableProperty]
    private bool _isTablesLoading;

    [ObservableProperty]
    private bool _isPreviewLoading;

    public ImportViewModel(IDbConnectionService connectionService, IExportImportService exportImportService, ITaskCenterService taskCenter)
    {
        _connectionService = connectionService;
        _exportImportService = exportImportService;
        _taskCenter = taskCenter;
    }

    /// <summary>加载已保存连接并刷新选择。</summary>
    public Task<bool> RefreshConnectionsAsync(CancellationToken cancellationToken = default)
    {
        var previousId = SelectedConnection?.Id;
        if (_requested is { } current && SelectedTable is { IsView: false } chosen && SelectedConnection?.Database == current.Database)
            _requested = current with { Table = chosen.Name, Schema = chosen.Schema };

        return RefreshConnectionListAsync(_connectionService, Connections, () =>
        {
            if (_requested is { } target)
            {
                var matches = Connections.Where(c => ScheduleConnectionBinding.Matches(c, target.Id, target.Route)).Take(2).ToArray();
                Connections.Clear();
                if (matches.Length != 1)
                {
                    SelectedConnection = null;
                    StatusMessage = "原连接配置已变更或无法唯一定位，不会改用其他连接。请关闭并重新选择目标。";
                    return;
                }
                var exact = matches[0].Clone();
                exact.Database = target.Database;
                Connections.Add(exact);
                SelectedConnection = exact;
            }
            else
            {
                SelectedConnection = previousId is null ? Connections.FirstOrDefault() : Connections.FirstOrDefault(c => c.Id == previousId);
                if (previousId is not null && SelectedConnection is null) StatusMessage = "原目标连接已删除，请重新选择。";
            }
        }, cancellationToken);
    }

    partial void OnSelectedConnectionChanged(ConnectionItem? value)
    {
        SelectedTable = null; Tables.Clear();
        _ = LoadTablesAsync(value);
    }

    partial void OnSelectedTableChanged(ExportTableItem? value)
    {
        ColumnMappings.Clear();
        _ = LoadTableColumnsAsync(value);
    }

    partial void OnUseColumnMappingChanged(bool value)
    {
        if (value) RefreshColumnMappings();
        else ColumnMappings.Clear();
    }

    partial void OnFilePathChanged(string value) => _ = LoadPreviewAsync();

    partial void OnSelectedEncodingChanged(string value) => _ = LoadPreviewAsync();

    partial void OnFirstRowIsColumnNameChanged(bool value)
    {
        _ = LoadPreviewAsync();
    }

    private async Task LoadTableColumnsAsync(ExportTableItem? table)
    {
        TableColumns.Clear();

        if (SelectedConnection is not { } connection || table is null)
            return;

        try
        {
            var columns = await Task.Run(() => _exportImportService.GetTableColumnsAsync(connection, table.Name, table.Schema));
            if (SelectedConnection != connection || SelectedTable != table)
                return;

            TableColumns.Clear();
            foreach (var column in columns)
            {
                TableColumns.Add(column);
            }
            if (UseColumnMapping && (ColumnMappings.Count == 0
                || ColumnMappings.All(mapping => string.IsNullOrWhiteSpace(mapping.TargetColumn))))
                RefreshColumnMappings();
        }
        catch (Exception ex)
        {
            if (SelectedConnection != connection || SelectedTable != table)
                return;

            // 列加载失败不再静默吞掉：提示用户以便排查连接 / 权限问题。
            StatusMessage = $"加载表列失败：{ex.Message}";
            AppendLog(StatusMessage);
        }
    }

    private async Task LoadTablesAsync(ConnectionItem? connection)
    {
        var currentVersion = ++_loadTableVersion;

        if (connection is null)
        {
            Tables.Clear();
            IsTablesLoading = false;
            return;
        }

        IsTablesLoading = true;
        try
        {
            var tables = await Task.Run(() => _exportImportService.GetTablesAsync(connection));

            if (currentVersion != _loadTableVersion)
                return;

            Tables.Clear();
            foreach (var table in tables)
            {
                Tables.Add(table);
            }
            StatusMessage = $"已加载 {Tables.Count} 个对象。";
            if (_requested is { Table: not null } requested)
            {
                var matches = Tables.Where(t => !t.IsView && t.Name == requested.Table
                    && (t.Schema ?? "") == (requested.Schema ?? "")).Take(2).ToArray();
                SelectedTable = matches.Length == 1 ? matches[0] : null;
                if (SelectedTable is null) StatusMessage = "未找到原来选择的目标表，请核对目标。";
            }
        }
        catch (Exception ex)
        {
            if (currentVersion != _loadTableVersion)
                return;

            Tables.Clear();
            StatusMessage = $"加载表列表失败：{ex.Message}";
        }
        finally
        {
            if (currentVersion == _loadTableVersion)
            {
                IsTablesLoading = false;
            }
        }
    }

    /// <summary>设置导入文件路径（由 UI 文件对话框调用），并加载文件预览与表列用于列映射。</summary>
    public void SetFilePath(string? path)
    {
        string next = path ?? string.Empty;
        if (FilePath == next) _ = LoadPreviewAsync();
        else FilePath = next;
    }

    /// <summary>读取导入文件的列与样例行（用于列映射预览），并按文件列自动匹配映射。</summary>
    public async Task LoadPreviewAsync()
    {
        int version = ++_previewVersion;
        PreviewColumns.Clear();
        PreviewRows.Clear();
        ColumnMappings.Clear();
        HasPreview = false; _previewFile = null;

        string path = FilePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            IsPreviewLoading = false;
            return;
        }

        var stamp = ReadFileStamp(path);
        bool hasHeader = FirstRowIsColumnName;
        string encoding = SelectedEncoding;
        IsPreviewLoading = true;
        try
        {
            var preview = await Task.Run(() => _exportImportService.PreviewFileAsync(path, hasHeader, encoding));
            if (version != _previewVersion || _closed) return;
            if (stamp is null || stamp != ReadFileStamp(path)) { StatusMessage = "文件已变化，请重新预览。"; return; }

            if (!preview.IsSuccess)
            {
                StatusMessage = preview.Message;
                return;
            }

            PreviewColumns.ReplaceRange(preview.Columns);
            PreviewRows.ReplaceRange(preview.SampleRows.Select(row => new DataRowItem(row)).ToList());

            HasPreview = PreviewColumns.Count > 0;
            if (HasPreview) _previewFile = stamp;

            // 按文件真实表头自动匹配映射。
            if (UseColumnMapping && HasPreview)
            {
                RefreshColumnMappings();
            }

            StatusMessage = preview.TotalRows > 0
                ? $"文件预览：{preview.Columns.Count} 列，共 {preview.TotalRows} 行。"
                : $"文件预览：{preview.Columns.Count} 列。{preview.Message}";
        }
        catch (Exception ex)
        {
            if (version == _previewVersion) StatusMessage = $"读取文件预览失败：{ex.Message}";
        }
        finally
        {
            if (version == _previewVersion) IsPreviewLoading = false;
        }
    }

    /// <summary>使用预览中的实际文件列建议映射，未知或歧义的目标留空。</summary>
    public void RefreshColumnMappings()
    {
        ColumnMappings.Clear();
        if (SelectedTable is null) return;

        for (int i = 0; i < PreviewColumns.Count; i++)
        {
            string source = PreviewColumns[i];
            string? target = null;
            if (!FirstRowIsColumnName)
                target = i < TableColumns.Count ? TableColumns[i] : null;
            else if (!string.IsNullOrWhiteSpace(source))
            {
                target = TableColumns.FirstOrDefault(name => string.Equals(name, source, StringComparison.Ordinal));
                if (target is null)
                {
                    var matches = TableColumns.Where(name => string.Equals(name, source, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                    if (matches.Length == 1) target = matches[0];
                }
            }

            ColumnMappings.Add(new ColumnMappingItem { SourceColumn = source, TargetColumn = target ?? string.Empty });
        }

        if (ColumnMappings.Count == 0) ColumnMappings.Add(new ColumnMappingItem());
    }

    /// <summary>新增一条列映射。</summary>
    [RelayCommand]
    private void AddColumnMapping()
    {
        ColumnMappings.Add(new ColumnMappingItem());
    }

    /// <summary>移除指定列映射。</summary>
    [RelayCommand]
    private void RemoveColumnMapping(ColumnMappingItem? item)
    {
        if (item is not null)
        {
            ColumnMappings.Remove(item);
        }
    }

    /// <summary>取消正在进行的导入（经任务中心）。</summary>
    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void CancelImport()
    {
        CancelConnectionRefresh();
        if (_currentRun is not null)
        {
            StatusMessage = "正在取消导入...";
            _taskCenter.Cancel(_currentRun.Id);
        }
    }

    protected override void OnBusyChanged() => CancelImportCommand.NotifyCanExecuteChanged();

    [RelayCommand]
    private async Task ImportAsync()
    {
        if (IsBusy || _closed) return;
        if (IsTablesLoading)
        {
            StatusMessage = "正在加载表列表，请稍候。";
            return;
        }

        if (SelectedConnection is null)
        {
            StatusMessage = "请选择连接。";
            return;
        }

        if (SelectedTable is null || !Tables.Contains(SelectedTable))
        {
            StatusMessage = "请选择目标表。";
            return;
        }

        if (string.IsNullOrWhiteSpace(FilePath) || !File.Exists(FilePath))
        {
            StatusMessage = "请选择有效的导入文件。";
            return;
        }

        if (UseColumnMapping && IsPreviewLoading)
        {
            StatusMessage = "正在读取文件列，请稍候。";
            return;
        }

        var fileStamp = ReadFileStamp(FilePath);
        if (fileStamp is null || (UseColumnMapping && (!HasPreview || _previewFile != fileStamp)))
        { StatusMessage = "导入文件已变化或未完成预览，请重新预览并确认列映射。"; return; }

        // Freeze explicit mappings before the worker starts, and never fall back to auto-mapping.
        IReadOnlyList<ColumnMappingItem>? mappings = null;
        if (UseColumnMapping)
        {
            if (ColumnMappings.Any(m => string.IsNullOrWhiteSpace(m.SourceColumn) && !string.IsNullOrWhiteSpace(m.TargetColumn)))
            {
                StatusMessage = "列映射缺少文件列名，请补全或清空该目标列。";
                return;
            }
            mappings = ColumnMappings.Where(m => !string.IsNullOrWhiteSpace(m.TargetColumn))
                .Select(m => new ColumnMappingItem { SourceColumn = m.SourceColumn, TargetColumn = m.TargetColumn })
                .ToArray();
            if (mappings.Count == 0)
            {
                StatusMessage = "请至少填写一组有效的列映射，或取消「使用列映射」。";
                return;
            }
        }

        var selected = SelectedConnection;
        var connection = selected.Clone();
        var table = SelectedTable;
        var filePath = FilePath;
        var firstRowIsColumnName = FirstRowIsColumnName;
        var encoding = SelectedEncoding;
        var skipRows = SkipRows;
        var continueOnInvalidRows = ContinueOnInvalidRows;
        IsBusy = true;
        if (_requested is { } target)
        {
            ConnectionItem? saved;
            try { saved = await _connectionService.GetConnectionByIdAsync(target.Id); }
            catch (Exception) { IsBusy = false; StatusMessage = "无法核对已保存的连接，不会导入。"; return; }
            if (saved is null || !ScheduleConnectionBinding.Matches(saved, target.Id, target.Route) ||
                !ReferenceEquals(selected, SelectedConnection) || !ReferenceEquals(table, SelectedTable) ||
                connection.Database != target.Database || !Tables.Contains(table))
            { IsBusy = false; StatusMessage = "目标表或连接配置已变更，不会导入。请重新打开目标。"; return; }
            connection = saved.Clone(); connection.Database = target.Database;
        }
        else
        {
            ConnectionItem? saved;
            try { saved = string.IsNullOrWhiteSpace(connection.Id) ? null : await _connectionService.GetConnectionByIdAsync(connection.Id); }
            catch (Exception) { IsBusy = false; StatusMessage = "无法核对已保存的连接，不会导入。"; return; }
            if (saved is null || !connection.HasSameExecutionTarget(saved))
            { IsBusy = false; StatusMessage = "连接配置已变更，请重新选择目标。"; return; }
            connection = saved.Clone();
        }
        if (_closed || !ReferenceEquals(selected, SelectedConnection) || !ReferenceEquals(table, SelectedTable) ||
            !Tables.Contains(table) || ReadFileStamp(filePath) != fileStamp || !string.Equals(FilePath, filePath, StringComparison.Ordinal))
        { IsBusy = false; StatusMessage = "目标或导入文件已变更，未执行。"; return; }
        StatusMessage = string.Empty;
        Logs.Clear(); ErrorRows.Clear(); HasErrors = false;

        AppendLog($"连接：{connection.Description}");
        AppendLog($"目标表：{table.DisplayName}");
        AppendLog($"文件：{filePath}");
        AppendLog($"首行为列名：{firstRowIsColumnName}");
        if (skipRows > 0) AppendLog($"跳过前 {skipRows} 行（续导）");
        if (continueOnInvalidRows) AppendLog("跳过错误行：开");
        if (UseColumnMapping) AppendLog($"列映射：{mappings?.Count ?? 0} 条");
        AppendLog("开始导入...");

        // 经任务中心登记：窗口中途关闭后导入仍可观测/取消。
        var submittedRun = _taskCenter.Run($"导入 {Path.GetFileName(filePath)} → {table.DisplayName}", "导入", async (run, ct) =>
        {
            try
            {
                var feedback = new List<string>();
                void Collect(string line) { feedback.Add(line); run.Report(line); }
                // File readers/writers and some database providers can run synchronously.
                // Keep the desktop responsive so the user can request cancellation during I/O.
                var result = await Task.Run(() => _exportImportService.ImportDataAsync(
                    connection,
                    table.Name,
                    table.Schema,
                    filePath,
                    firstRowIsColumnName,
                    mappings,
                    encoding,
                    skipRows,
                    continueOnInvalidRows,
                    Collect,
                    ct));

                PopulateErrorRows(result);

                foreach (var line in feedback.Where(line => line != result.Message)) AppendLog(line);
                StatusMessage = result.Message;
                AppendLog(StatusMessage);
                run.ResultSummary = StatusMessage;
                if (result.IsCancelled) throw new OperationCanceledException(StatusMessage, ct);
                if (!result.IsSuccess) throw new InvalidOperationException(StatusMessage);
                run.HasCommittedResult = true;
            }
            finally
            {
                _currentRun = null;
                IsBusy = false;
            }
        });
        if (IsBusy) _currentRun = submittedRun;
    }

    /// <summary>把校验结果中的错误行整理到错误报告集合。</summary>
    private void PopulateErrorRows(ImportResult result)
    {
        ErrorRows.Clear();

        var detail = result.ValidateResultDetail;
        if (detail?.Rows is null)
        {
            HasErrors = false;
            return;
        }

        var errorRows = new List<ImportErrorRowItem>();
        foreach (var row in detail.Rows.Where(r => !r.IsValid))
        {
            var messages = new List<string>();

            foreach (var cell in row.Cells ?? new List<DataValidateResultCell>())
            {
                if (!cell.IsValid && !string.IsNullOrEmpty(cell.InvalidMessage))
                {
                    var columnName = detail.Columns is { Count: > 0 } && cell.ColumnIndex < detail.Columns.Count
                        ? detail.Columns[cell.ColumnIndex].Name
                        : null;
                    messages.Add($"{(string.IsNullOrEmpty(columnName) ? $"第 {cell.ColumnIndex + 1} 列" : columnName)}：{cell.InvalidMessage}");
                }
            }

            foreach (var invalid in row.InvalidMessages ?? new List<DataValidateResultRowInvalidMessage>())
            {
                messages.Add(invalid.Message);
            }

            errorRows.Add(new ImportErrorRowItem
            {
                RowNumber = row.RowIndex + 1,
                Message = messages.Count > 0 ? string.Join("；", messages) : "校验失败。",
            });
        }

        ErrorRows.ReplaceRange(errorRows);
        HasErrors = ErrorRows.Count > 0;
    }
}

/// <summary>导入错误行报告条目。</summary>
public class ImportErrorRowItem
{
    /// <summary>数据行号（从 1 开始，不含表头）。</summary>
    public int RowNumber { get; set; }

    /// <summary>错误描述。</summary>
    public string Message { get; set; } = string.Empty;
}
