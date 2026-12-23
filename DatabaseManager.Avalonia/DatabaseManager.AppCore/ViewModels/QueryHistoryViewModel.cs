using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DatabaseManager.AppCore.Common;
using DatabaseManager.AppCore.Services;

namespace DatabaseManager.AppCore.ViewModels;

public partial class QueryHistoryViewModel(IQueryHistoryService historyService) : ViewModelBase
{
    internal const int PageSize = 100;
    private readonly SemaphoreSlim _reads = new(1);
    private CancellationTokenSource? _request;
    private bool _closed;
    public RangeObservableCollection<QueryHistoryEntry> Entries { get; } = new();

    [ObservableProperty] private QueryHistoryEntry? _selectedEntry;
    [ObservableProperty] private string _filterText = string.Empty;
    [ObservableProperty] private bool _showFavoritesOnly;
    [ObservableProperty] private bool _hasMore;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isChanging;
    [ObservableProperty] private string _statusMessage = "查询历史";
    public Action<string>? InsertToEditorRequested { get; set; }
    public Func<bool, Task<bool>>? ConfirmClear { get; set; }
    public string SelectedSqlText => SelectedEntry?.SqlText ?? string.Empty;

    partial void OnSelectedEntryChanged(QueryHistoryEntry? value)
    {
        OnPropertyChanged(nameof(SelectedSqlText));
        NotifyActions();
    }
    partial void OnHasMoreChanged(bool value) => LoadMoreCommand.NotifyCanExecuteChanged();
    partial void OnIsLoadingChanged(bool value) => NotifyActions();
    partial void OnIsChangingChanged(bool value) => NotifyActions();
    private void NotifyActions()
    {
        ToggleFavoriteCommand.NotifyCanExecuteChanged();
        InsertToEditorCommand.NotifyCanExecuteChanged();
        LoadMoreCommand.NotifyCanExecuteChanged();
        ClearCommand.NotifyCanExecuteChanged();
        ClearAllCommand.NotifyCanExecuteChanged();
    }

    partial void OnFilterTextChanged(string value)
    {
        Invalidate();
        StatusMessage = "按回车或点击搜索。";
    }

    partial void OnShowFavoritesOnlyChanged(bool value)
    {
        Invalidate();
        _ = RefreshAsync();
    }

    private void Invalidate()
    {
        _request?.Cancel();
        IsLoading = false;
        HasMore = false;
        SelectedEntry = null;
        if (Entries.Count != 0) Entries.Clear();
    }

    public void Close()
    {
        _closed = true;
        _request?.Cancel();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    public Task RefreshAsync() => LoadAsync(false);

    private bool CanLoadMore() => !_closed && !IsChanging && !IsLoading && HasMore;
    [RelayCommand(CanExecute = nameof(CanLoadMore))]
    private Task LoadMoreAsync() => CanLoadMore() ? LoadAsync(true) : Task.CompletedTask;

    private async Task LoadAsync(bool append)
    {
        if (_closed || IsChanging) return;
        _request?.Cancel();
        using var request = new CancellationTokenSource();
        _request = request;
        var token = request.Token;
        var filter = FilterText.Trim();
        bool favorites = ShowFavoritesOnly;
        long? before = append ? Entries.LastOrDefault()?.Id : null;
        long? selected = SelectedEntry?.Id;
        IsLoading = true;
        StatusMessage = "正在读取历史…";
        try
        {
            await _reads.WaitAsync(token);
            IReadOnlyList<QueryHistoryEntry> rows;
            try { rows = await Task.Run(() => historyService.ReadPage(filter, favorites, before, PageSize + 1, token), token); }
            finally { _reads.Release(); }
            if (token.IsCancellationRequested) return;
            if (append) Entries.AddRange(rows.Take(PageSize));
            else Entries.ReplaceRange(rows.Take(PageSize));
            SelectedEntry = Entries.FirstOrDefault(x => x.Id == selected);
            HasMore = rows.Count > PageSize;
            StatusMessage = $"已显示 {Entries.Count} 条查询历史" + (HasMore ? "，可加载更多。" : "。");
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception ex) { StatusMessage = $"读取历史失败：{ex.Message}"; }
        finally
        {
            if (ReferenceEquals(_request, request))
            {
                _request = null;
                IsLoading = false;
            }
        }
    }

    private bool CanUseSelection() => !_closed && !IsChanging && !IsLoading && SelectedEntry is not null && Entries.Contains(SelectedEntry);

    [RelayCommand(CanExecute = nameof(CanUseSelection))]
    private async Task ToggleFavoriteAsync()
    {
        if (!CanUseSelection() || SelectedEntry is not { } item) return;
        IsChanging = true;
        try
        {
            await Task.Run(() => historyService.Update(new() { Id = item.Id, IsFavorite = !item.IsFavorite }));
        }
        catch (Exception ex) { StatusMessage = $"修改收藏失败：{ex.Message}"; return; }
        finally { IsChanging = false; }
        await RefreshAsync();
    }

    private bool CanClear() => !_closed && !IsChanging;
    [RelayCommand(CanExecute = nameof(CanClear))]
    private Task ClearAsync() => ClearHistoryAsync(false);
    [RelayCommand(CanExecute = nameof(CanClear))]
    private Task ClearAllAsync() => ClearHistoryAsync(true);

    private async Task ClearHistoryAsync(bool all)
    {
        if (!CanClear() || ConfirmClear is null) return;
        IsChanging = true;
        try
        {
            if (!await ConfirmClear(all) || _closed) return;
            Invalidate();
            await Task.Run(() => historyService.Clear(all));
        }
        catch (Exception ex) { StatusMessage = $"清理历史失败：{ex.Message}"; return; }
        finally { IsChanging = false; }
        await RefreshAsync();
    }

    [RelayCommand(CanExecute = nameof(CanUseSelection))]
    private void InsertToEditor()
    {
        if (CanUseSelection()) InsertToEditorRequested?.Invoke(SelectedEntry!.SqlText);
    }
}
