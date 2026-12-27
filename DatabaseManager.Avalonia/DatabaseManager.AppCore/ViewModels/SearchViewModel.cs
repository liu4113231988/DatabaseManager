using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DatabaseManager.AppCore.Common;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;

namespace DatabaseManager.AppCore.ViewModels;

/// <summary>
/// 元数据搜索 ViewModel（P0：对应 DBeaver 的 DB Metadata Search / Open Database Object）。
/// 按关键字模糊搜索表/视图/列/存储过程/函数/序列，结果可请求「在对象树中定位」或「生成 SELECT」。
/// </summary>
public partial class SearchViewModel : ViewModelBase
{
    private readonly IDbSchemaService _schemaService;

    public SearchViewModel(IDbSchemaService schemaService)
    {
        _schemaService = schemaService;
        Results.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasResults));
            OnPropertyChanged(nameof(ShowEmptyState));
        };
    }

    public bool HasResults => Results.Count > 0;

    public bool ShowEmptyState => !IsSearching && Results.Count == 0;

    /// <summary>可选连接列表（全部已保存连接、活动连接排前，由主窗口注入；搜索按连接名按需连接）。</summary>
    public ObservableCollection<string> Connections { get; } = new();

    [ObservableProperty]
    private string? _selectedConnectionName;

    /// <summary>打开搜索窗口时的数据库范围；为空表示当前连接下所有数据库。</summary>
    [ObservableProperty]
    private string? _databaseName;

    /// <summary>打开搜索窗口时的 Schema 范围；为空表示当前数据库下所有 Schema。</summary>
    [ObservableProperty]
    private string? _schema;

    private CancellationTokenSource? _activeSearch;

    [ObservableProperty]
    private string _keyword = string.Empty;

    /// <summary>结果集合。</summary>
    public RangeObservableCollection<SearchResultItem> Results { get; } = new();

    [ObservableProperty]
    private SearchResultItem? _selectedResult;

    [ObservableProperty]
    private bool _isSearching;

    [ObservableProperty]
    private string _statusMessage = "输入关键字后回车或点击「搜索」。";

    /// <summary>搜索是否可用（有活动连接且不在搜索中）。</summary>
    public bool CanSearch => !IsSearching && !string.IsNullOrWhiteSpace(SelectedConnectionName) && !string.IsNullOrWhiteSpace(Keyword);

    /// <summary>是否有选中的结果（「在树中定位」按钮可用性）。</summary>
    public bool HasSelected => SelectedResult is not null && !IsSearching && Results.Contains(SelectedResult);

    /// <summary>选中结果是否为表/视图（「生成 SELECT」按钮可用性）。</summary>
    public bool HasSelectedTableOrView =>
        HasSelected && SelectedResult is { Kind: SearchObjectKind.Table or SearchObjectKind.View };

    partial void OnSelectedResultChanged(SearchResultItem? value)
    {
        OnPropertyChanged(nameof(HasSelected));
        OnPropertyChanged(nameof(HasSelectedTableOrView));
    }

    partial void OnIsSearchingChanged(bool value)
    {
        NotifySearchAvailability();
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(HasSelected));
        OnPropertyChanged(nameof(HasSelectedTableOrView));
    }

    /// <summary>打开窗口时由主窗口注入可选连接列表与默认连接。</summary>
    public void SetConnections(
        IEnumerable<string> activeConnectionNames,
        string defaultConnectionName,
        string? databaseName = null,
        string? schema = null)
    {
        InvalidateSearch();
        Connections.Clear();

        foreach (var name in activeConnectionNames)
        {
            Connections.Add(name);
        }

        SelectedConnectionName = !string.IsNullOrEmpty(defaultConnectionName) && Connections.Contains(defaultConnectionName)
            ? defaultConnectionName
            : Connections.FirstOrDefault();
        bool sameConnection = SelectedConnectionName == defaultConnectionName;
        DatabaseName = sameConnection ? databaseName : null;
        Schema = sameConnection ? schema : null;

        // 刷新「搜索可用性」等依赖连接集合的布尔值，避免窗口打开后停留在禁用态。
        OnPropertyChanged(nameof(CanSearch));
    }

    partial void OnSelectedConnectionNameChanged(string? value)
    {
        DatabaseName = null;
        Schema = null;
        InvalidateSearch();
    }

    partial void OnKeywordChanged(string value) => InvalidateSearch();
    partial void OnDatabaseNameChanged(string? value) => InvalidateSearch();
    partial void OnSchemaChanged(string? value) => InvalidateSearch();

    private void NotifySearchAvailability()
    {
        OnPropertyChanged(nameof(CanSearch));
        SearchCommand.NotifyCanExecuteChanged();
    }

    private void InvalidateSearch()
    {
        CancelSearch();
        SelectedResult = null;
        if (Results.Count != 0) Results.Clear();
        if (_activeSearch is null) StatusMessage = "输入关键字后回车或点击「搜索」。";
        NotifySearchAvailability();
    }

    [RelayCommand]
    public void CancelSearch()
    {
        if (_activeSearch is not { IsCancellationRequested: false } search) return;
        search.Cancel();
        StatusMessage = "已请求取消，正在结束当前查询。";
    }

    /// <summary>执行元数据搜索。</summary>
    [RelayCommand(CanExecute = nameof(CanSearch))]
    public async Task SearchAsync()
    {
        if (_activeSearch is not null) return;
        if (Results.Count != 0) Results.Clear();
        SelectedResult = null;

        var keyword = Keyword?.Trim() ?? string.Empty;
        if (keyword.Length == 0)
        {
            StatusMessage = "请输入搜索关键字。";
            return;
        }

        if (string.IsNullOrWhiteSpace(SelectedConnectionName))
        {
            StatusMessage = "请先在对象浏览器中连接一个连接。";
            return;
        }

        using var search = new CancellationTokenSource();
        _activeSearch = search;
        IsSearching = true;
        StatusMessage = $"正在搜索「{keyword}」...";

        try
        {
            var warnings = new List<string>();
            var items = await _schemaService.SearchMetadataAsync(
                SelectedConnectionName,
                keyword,
                databaseName: DatabaseName,
                schema: Schema,
                onWarning: warning => warnings.Add(warning),
                cancellationToken: search.Token);
            search.Token.ThrowIfCancellationRequested();

            Results.ReplaceRange(items);

            StatusMessage = items is MetadataSearchResultList { IsIncomplete: true }
                ? $"部分元数据未能读取，当前找到 {Results.Count} 条；请检查连接或目录读取权限。"
                : Results.Count == 0
                ? $"未找到与「{keyword}」匹配的对象。"
                : $"搜索完成，共 {Results.Count} 条。双击结果可在对象树中定位；表/视图可直接生成 SELECT。";
            if (warnings.Count > 0)
                StatusMessage += $" 注意：{warnings.Count} 项元数据读取失败，结果可能不完整（{warnings[0]}）。";
        }
        catch (Exception) when (search.IsCancellationRequested)
        {
            StatusMessage = "搜索已取消。";
        }
        catch (Exception ex)
        {
            StatusMessage = $"搜索失败：{ex.Message}";
        }
        finally
        {
            _activeSearch = null;
            IsSearching = false;
        }
    }
}
