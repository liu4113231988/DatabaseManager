using CommunityToolkit.Mvvm.ComponentModel;
using DatabaseManager.AppCore.Models;

namespace DatabaseManager.AppCore.ViewModels;

public partial class ConvertViewModel
{
    public ConvertEndpointChoice SourceEndpoint { get; }
    public ConvertEndpointChoice TargetEndpoint { get; }

    [ObservableProperty]
    private bool _useAdvancedSchemaMappings;

    private string? CurrentSourceSchema => UseAdvancedSchemaMappings ? null : SourceEndpoint.SelectedSchema?.Name;
    private string? CurrentTargetSchema => UseAdvancedSchemaMappings ? null : TargetEndpoint.SelectedSchema?.Name;

    partial void OnUseAdvancedSchemaMappingsChanged(bool value)
    {
        OnSourceScopeChanged();
        NotifyOptionCapabilities();
    }

    private void OnSourceScopeChanged()
    {
        ResetObjectCatalog();
        ResetSchemaMappings();
    }

    public void CancelEndpointMetadata()
    {
        SourceEndpoint.Cancel();
        TargetEndpoint.Cancel();
    }

    private bool TryGetSource(out ConnectionItem source)
    {
        source = SourceEndpoint.Snapshot()!;
        if (source is null)
        {
            StatusMessage = "请先选择源连接和数据库。";
            return false;
        }
        if (!UseAdvancedSchemaMappings && !SourceEndpoint.HasSchema)
        {
            StatusMessage = "请先选择源 Schema。";
            return false;
        }
        return true;
    }

    private bool TryGetEndpoints(out ConnectionItem source, out ConnectionItem target)
    {
        target = null!;
        if (!TryGetSource(out source)) return false;
        target = TargetEndpoint.Snapshot()!;
        if (target is null)
        {
            StatusMessage = "请先选择目标连接和数据库。";
            return false;
        }
        if (!UseAdvancedSchemaMappings && !TargetEndpoint.HasSchema)
        {
            StatusMessage = "请先选择目标 Schema。";
            return false;
        }
        return true;
    }

    public bool CanOpenAdvancedSchemaMapping()
        => !IsBusy && UseAdvancedSchemaMappings && TryGetEndpoints(out _, out _);

    private static string DescribeScope(ConnectionItem item, string? schema)
        => schema is { Length: > 0 } ? $"{item.Description} / Schema: {schema}" : item.Description;
}
