using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;

namespace DatabaseManager.AppCore.ViewModels;

public sealed record ConvertSchemaChoice(string Name, string Label);

public sealed partial class ConvertEndpointChoice(IConvertService convertService) : ObservableObject
{
    private ConnectionItem? _profile;
    private CancellationTokenSource? _databasesRead;
    private CancellationTokenSource? _schemasRead;

    [ObservableProperty]
    private IReadOnlyList<string> _databases = Array.Empty<string>();

    [ObservableProperty]
    private string? _selectedDatabase;

    [ObservableProperty]
    private IReadOnlyList<ConvertSchemaChoice> _schemas = Array.Empty<ConvertSchemaChoice>();

    [ObservableProperty]
    private ConvertSchemaChoice? _selectedSchema;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSelectDatabase))]
    private bool _isLoadingDatabases;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSelectSchema))]
    private bool _isLoadingSchemas;

    [ObservableProperty]
    private string _metadataStatus = string.Empty;

    private DatabaseType Engine => Enum.TryParse<DatabaseType>(_profile?.DatabaseType, true, out var type)
        ? type : DatabaseType.Unknown;

    public bool HasMultipleDatabases => Engine is DatabaseType.Postgres or DatabaseType.SqlServer
        or DatabaseType.MySql or DatabaseType.KingbaseES;
    public bool CanSelectDatabase => HasMultipleDatabases && !IsLoadingDatabases;
    public bool CanSelectSchema => !IsLoadingSchemas && Schemas.Count > 1;
    public int Version { get; private set; }
    public event Action? ScopeChanged;

    private void NotifyScopeChanged()
    {
        Version++;
        ScopeChanged?.Invoke();
    }

    internal void SetProfile(ConnectionItem? profile)
    {
        if (ReferenceEquals(_profile, profile)) return;
        Cancel();
        _profile = profile;
        SelectedDatabase = null;
        ClearSchemas();
        var name = profile?.Database;
        Databases = name is { Length: > 0 } && (!HasMultipleDatabases || IsSelectableDatabase(name))
            ? new[] { name } : Array.Empty<string>();
        IsLoadingDatabases = false;
        MetadataStatus = string.Empty;
        OnPropertyChanged(nameof(CanSelectDatabase));
        OnPropertyChanged(nameof(HasMultipleDatabases));
        NotifyScopeChanged();
        if (HasMultipleDatabases)
            _ = ReloadDatabasesAsync();
        else if (Databases.Count == 1)
            SelectedDatabase = Databases[0];
    }

    private static bool IsSelectableDatabase(string name) => name.Length != 0 && name == name.Trim();

    internal ConnectionItem? Snapshot()
    {
        if (_profile is null || SelectedDatabase is not { Length: > 0 } name
            || IsLoadingDatabases || !Databases.Contains(name, StringComparer.Ordinal))
            return null;
        var item = _profile.Clone();
        item.Database = name;
        return item;
    }

    internal bool HasSchema => !IsLoadingSchemas && SelectedSchema is { } selected && Schemas.Contains(selected);

    internal void Cancel()
    {
        _databasesRead?.Cancel();
        _schemasRead?.Cancel();
    }

    [RelayCommand]
    public async Task ReloadDatabasesAsync()
    {
        if (!HasMultipleDatabases || _profile is not { } profile || IsLoadingDatabases)
            return;

        using var read = new CancellationTokenSource();
        _databasesRead = read;
        SelectedDatabase = null;
        IsLoadingDatabases = true;
        MetadataStatus = "正在读取数据库...";
        try
        {
            var names = await convertService.LoadDatabasesAsync(profile.Clone(), read.Token);
            read.Token.ThrowIfCancellationRequested();
            Databases = names.Where(IsSelectableDatabase)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            MetadataStatus = Databases.Count == 0 ? "没有可选数据库。" : string.Empty;
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (Exception ex) when (!read.IsCancellationRequested)
        {
            MetadataStatus = $"读取数据库失败：{ex.Message}";
        }
        catch (Exception) when (read.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_databasesRead, read))
            {
                _databasesRead = null;
                IsLoadingDatabases = false;
            }
        }
    }

    private void ClearSchemas()
    {
        _schemasRead?.Cancel();
        _schemasRead = null;
        SelectedSchema = null;
        Schemas = Array.Empty<ConvertSchemaChoice>();
        IsLoadingSchemas = false;
        OnPropertyChanged(nameof(CanSelectSchema));
    }

    partial void OnSelectedDatabaseChanged(string? value)
    {
        ClearSchemas();
        NotifyScopeChanged();
        if (Snapshot() is not null)
            _ = ReloadSchemasAsync();
    }

    partial void OnSelectedSchemaChanged(ConvertSchemaChoice? value) => NotifyScopeChanged();

    [RelayCommand]
    public async Task ReloadSchemasAsync()
    {
        if (Snapshot() is not { } endpoint || IsLoadingSchemas) return;
        ClearSchemas();
        var engine = Engine;
        if (engine is DatabaseType.Sqlite or DatabaseType.MySql)
        {
            var schema = engine == DatabaseType.Sqlite ? string.Empty : endpoint.Database;
            Schemas = new[] { new ConvertSchemaChoice(schema, engine == DatabaseType.Sqlite ? "不适用（SQLite）" : schema) };
            SelectedSchema = Schemas[0];
            MetadataStatus = string.Empty;
            OnPropertyChanged(nameof(CanSelectSchema));
            return;
        }

        using var read = new CancellationTokenSource();
        _schemasRead = read;
        IsLoadingSchemas = true;
        MetadataStatus = "正在读取 Schema...";
        try
        {
            var names = await convertService.LoadDatabaseSchemasAsync(endpoint, read.Token);
            read.Token.ThrowIfCancellationRequested();
            Schemas = names.Select(n => new ConvertSchemaChoice(n, n)).ToArray();
            SelectedSchema = Schemas.Count == 1 ? Schemas[0] : null;
            MetadataStatus = Schemas.Count == 0 ? "当前数据库没有可选 Schema。" : string.Empty;
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (Exception ex) when (!read.IsCancellationRequested)
        {
            MetadataStatus = $"读取 Schema 失败：{ex.Message}";
        }
        catch (Exception) when (read.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_schemasRead, read))
            {
                _schemasRead = null;
                IsLoadingSchemas = false;
                OnPropertyChanged(nameof(CanSelectSchema));
            }
        }
    }
}
