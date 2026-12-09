using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;

namespace DatabaseManager.AppCore.ViewModels;

public partial class ConvertViewModel
{
    public bool RequiresTargetDatabase => Enum.TryParse<DatabaseType>(TargetConnection?.DatabaseType, true, out var type)
        && type is DatabaseType.Postgres or DatabaseType.SqlServer or DatabaseType.MySql or DatabaseType.KingbaseES;

    [ObservableProperty]
    private IReadOnlyList<string> _targetDatabaseChoices = Array.Empty<string>();

    [ObservableProperty]
    private string? _selectedTargetDatabase;

    partial void OnSelectedTargetDatabaseChanged(string? value) => ResetSchemaMappings();

    // These engines' connection builders trim names. Do not offer a catalog name
    // that could resolve to a different database after trimming.
    private static bool IsSelectableCatalogName(string name) => name.Length != 0 && name == name.Trim();

    [RelayCommand]
    private async Task LoadTargetDatabasesAsync(CancellationToken cancellationToken)
    {
        if (IsBusy || !RequiresTargetDatabase || TargetConnection is not { } profile)
            return;

        IsBusy = true;
        StatusMessage = "正在读取目标服务器上的数据库...";
        try
        {
            var names = await _connectionService.TestConnectionAsync(profile.Clone(), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!ReferenceEquals(profile, TargetConnection))
                return;

            // Include the configured database even when the server browser hides built-ins.
            var choices = names.Append(profile.Database).Where(IsSelectableCatalogName)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var previous = SelectedTargetDatabase;
            TargetDatabaseChoices = choices;
            SelectedTargetDatabase = previous is not null && choices.Contains(previous, StringComparer.Ordinal) ? previous : null;
            StatusMessage = choices.Length > 0 ? "请选择实际写入的目标库。" : "未找到可选目标库。";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            StatusMessage = "已取消读取目标数据库。";
        }
        catch (Exception ex)
        {
            StatusMessage = $"读取目标数据库失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool TryGetEndpoints(out ConnectionItem source, out ConnectionItem target)
    {
        source = null!;
        target = null!;
        if (SourceConnection is not { } sourceProfile || TargetConnection is not { } targetProfile)
        {
            StatusMessage = "请选择源连接和目标连接。";
            return false;
        }

        source = sourceProfile.Clone();
        target = targetProfile.Clone();
        if (RequiresTargetDatabase)
        {
            if (SelectedTargetDatabase is not { } name || !TargetDatabaseChoices.Contains(name, StringComparer.Ordinal))
            {
                StatusMessage = "请明确选择实际写入的目标库。可点击「加载数据库」查看服务器上的其他库。";
                return false;
            }
            target.Database = name;
        }
        return true;
    }
}
