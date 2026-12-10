using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;

namespace DatabaseManager.AppCore.ViewModels;

public partial class ConvertViewModel
{
    public IReadOnlyList<ConvertObjectChoice> ObjectKinds { get; } = new[]
    {
        new ConvertObjectChoice(DatabaseObjectType.Table, "表"),
        new ConvertObjectChoice(DatabaseObjectType.View, "视图"),
        new ConvertObjectChoice(DatabaseObjectType.Procedure, "存储过程"),
        new ConvertObjectChoice(DatabaseObjectType.Function, "函数"),
        new ConvertObjectChoice(DatabaseObjectType.Trigger, "触发器"),
        new ConvertObjectChoice(DatabaseObjectType.Sequence, "序列"),
        new ConvertObjectChoice(DatabaseObjectType.Type, "自定义类型"),
    };

    private IReadOnlyList<ConvertObjectChoice> _catalog = Array.Empty<ConvertObjectChoice>();
    private bool _catalogLoaded;
    private bool _batchSelectionChange;

    [ObservableProperty]
    private IReadOnlyList<ConvertObjectChoice> _visibleObjectKinds = Array.Empty<ConvertObjectChoice>();

    [ObservableProperty]
    private IReadOnlyList<ConvertObjectChoice> _visibleSourceObjects = Array.Empty<ConvertObjectChoice>();

    [ObservableProperty]
    private string _objectSearch = "";

    [ObservableProperty]
    private string _objectScopeSummary = "";

    public bool CanPreviewSchema => !IsBusy && !IsDataOnly;
    private bool IsDataOnly => SelectedMode?.Value == ConvertMode.Data;

    partial void OnSelectedModeChanged(ConvertModeOption? value)
    {
        InvalidatePreview();
        OnPropertyChanged(nameof(CanPreviewSchema));
        NotifyOptionCapabilities();
        VisibleObjectKinds = ObjectKinds.Where(k => !IsDataOnly || k.Kind == DatabaseObjectType.Table).ToArray();
        UpdateVisibleObjects();
        UpdateScopeSummary();
    }

    partial void OnObjectSearchChanged(string value)
    {
        UpdateVisibleObjects();
        UpdateScopeSummary();
    }

    private void ResetObjectCatalog()
    {
        SetObjectCatalog(Array.Empty<ConvertObjectChoice>());
        _catalogLoaded = false;
        ObjectSearch = "";
        UpdateVisibleObjects();
        UpdateScopeSummary();
    }

    private void SetObjectCatalog(IReadOnlyList<ConvertObjectChoice> rows)
    {
        foreach (var row in _catalog)
            row.PropertyChanged -= ObjectSelectionChanged;
        _catalog = rows;
        foreach (var row in _catalog)
            row.PropertyChanged += ObjectSelectionChanged;
    }

    [RelayCommand]
    private async Task LoadSourceObjectsAsync(CancellationToken cancellationToken)
    {
        if (IsBusy || !TryGetSource(out var source))
            return;
        var scopeVersion = SourceEndpoint.Version;
        var schema = CurrentSourceSchema;
        IsBusy = true;
        StatusMessage = "正在加载源库对象...";
        try
        {
            var objects = await _convertService.LoadSourceObjectsAsync(source, cancellationToken, schema);
            if (scopeVersion != SourceEndpoint.Version || schema != CurrentSourceSchema) return;
            var previous = _catalog.Where(o => o.IsSelected).Select(o => o.Key!).ToHashSet();
            var labels = ObjectKinds.ToDictionary(row => row.Kind, row => row.Label);
            SetObjectCatalog(objects.Select(key => new ConvertObjectChoice(key.Kind, labels[key.Kind], key)
            {
                // On refresh don't silently migrate newly added objects.
                IsSelected = !_catalogLoaded || previous.Contains(key)
            }).ToArray());
            _catalogLoaded = true;
            InvalidatePreview();
            UpdateVisibleObjects();
            UpdateScopeSummary();
            StatusMessage = $"已加载 {objects.Count} 个源对象。";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "已取消加载源库对象。";
        }
        catch (Exception ex)
        {
            StatusMessage = $"加载源库对象失败：{ex.Message}";
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void SelectVisibleObjects() => SetVisibleSelection(true);

    [RelayCommand]
    private void ClearVisibleObjects() => SetVisibleSelection(false);

    [RelayCommand]
    private void ClearAllObjects()
    {
        if (IsBusy || !_catalogLoaded) return;
        _batchSelectionChange = true;
        try
        {
            foreach (var row in _catalog) row.IsSelected = false;
        }
        finally { _batchSelectionChange = false; }
        InvalidatePreview();
        UpdateScopeSummary();
    }

    private void SetVisibleSelection(bool value)
    {
        if (IsBusy || !_catalogLoaded) return;
        _batchSelectionChange = true;
        try
        {
            foreach (var row in VisibleSourceObjects) row.IsSelected = value;
        }
        finally { _batchSelectionChange = false; }
        InvalidatePreview();
        UpdateScopeSummary();
    }

    private void ObjectSelectionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_batchSelectionChange || e.PropertyName != nameof(ConvertObjectChoice.IsSelected)) return;
        InvalidatePreview();
        if (sender is ConvertObjectChoice { Key: null }) UpdateVisibleObjects();
        UpdateScopeSummary();
    }

    private void UpdateVisibleObjects()
    {
        var enabled = EffectiveKinds();
        string query = ObjectSearch?.Trim() ?? "";
        VisibleSourceObjects = _catalog.Where(row => enabled.HasFlag(row.Kind) &&
            (query.Length == 0 || row.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             row.Label.Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
    }

    private DatabaseObjectType EffectiveKinds() => ObjectKinds.Where(row => row.IsSelected &&
        (!IsDataOnly || row.Kind == DatabaseObjectType.Table))
        .Aggregate(DatabaseObjectType.None, (mask, row) => mask | row.Kind);

    private ConvertObjectSelection CaptureObjectSelection()
    {
        var kinds = EffectiveKinds();
        return new ConvertObjectSelection(kinds, _catalogLoaded
            ? _catalog.Where(row => row.IsSelected && kinds.HasFlag(row.Kind)).Select(row => row.Key!).ToHashSet()
            : null);
    }

    private void UpdateScopeSummary()
    {
        var selection = CaptureObjectSelection();
        int hiddenSelected = selection.Objects is { } chosen
            ? chosen.Count - VisibleSourceObjects.Count(row => row.IsSelected)
            : 0;
        ObjectScopeSummary = selection.Objects is { } objects ? $"已勾选 {objects.Count} / {_catalog.Count} 个源对象" +
            (hiddenSelected > 0 ? $"（搜索隐藏 {hiddenSelected} 个已勾选对象，仍会转换）" : "")
            : selection.Types == DatabaseObjectType.None ? "尚未选择对象类型"
            : CurrentSourceSchema is { Length: > 0 } schema
                ? $"未加载清单：转换所选类型中属于 {schema} 的全部对象。"
                : "未加载清单：转换当前范围内所选类型的全部对象。";
    }

    private bool ValidateObjectScope()
    {
        var selection = CaptureObjectSelection();
        if (selection.Types != DatabaseObjectType.None && selection.Objects?.Count != 0) return true;
        StatusMessage = IsDataOnly ? "仅数据模式请至少勾选一张表。" : "请至少勾选一个对象或对象类型。";
        return false;
    }
}

public partial class ConvertObjectChoice : ObservableObject
{
    public ConvertObjectChoice(DatabaseObjectType kind, string label, ConvertObjectKey? key = null)
    {
        Kind = kind;
        Label = label;
        Key = key;
    }

    public DatabaseObjectType Kind { get; }
    public string Label { get; }
    public ConvertObjectKey? Key { get; }
    public string DisplayName => Key?.DisplayName ?? Label;

    [ObservableProperty]
    private bool _isSelected = true;
}
