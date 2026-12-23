using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using System.Text.Json;

namespace DatabaseManager.Avalonia.Views.Workbench;

/// <summary>查询 / 视图构建：可视化拼装 SELECT，生成结果只进入预览或送入新查询标签。</summary>
public sealed partial class QueryBuilderWindow : Window
{
    private readonly WorkbenchSupport _shell;
    private readonly Action<ConnectionItem, string> _openSql;
    private readonly QueryDesign _design = new();
    private readonly Dictionary<string, BuilderField> _allFields = new();
    private readonly Dictionary<string, BuilderCondition> _conditions = new();

    public QueryBuilderWindow(IServiceProvider services, Action<ConnectionItem, string> openSql, string? connectionName = null, string? database = null)
    {
        InitializeComponent();
        _openSql = openSql;
        _shell = new WorkbenchSupport
        {
            Window = this, Services = services, ConnectionBox = ConnectionBox, DatabaseBox = DatabaseBox, LoadButton = LoadButton,
            TableBox = TableBox, OutputBox = OperationOutput, ResultGrid = PreviewGrid, StatusText = OperationStatus,
            CancelButton = CancelButton, BodyGrid = BodyGrid, PageHost = PageScroll,
            InitialConnection = connectionName, InitialDatabase = database
        };

        AggregateBox.ItemsSource = new[] { "", "COUNT", "SUM", "AVG", "MIN", "MAX" }; AggregateBox.SelectedIndex = 0;
        AvailableTables.ItemTemplate = new FuncDataTemplate<ExportTableItem>((t, _) => new TextBlock { Text = t?.DisplayName });
        _shell.ContextCleared += () =>
        {
            AvailableTables.ItemsSource = Array.Empty<ExportTableItem>(); ClearDesign();
        };
        _shell.TablesLoaded += () => AvailableTables.ItemsSource = _shell.Tables;

        _shell.Bind(AddTableButton, AddTableAsync);
        _shell.BindAction(AddOutputButton, () => { _design.Fields.Add(Selected() with { Aggregate = Chosen(AggregateBox), Alias = AliasBox.Text ?? "" }); Refresh(); });
        _shell.BindAction(AddOrderButton, () => { _design.OrderBy.Add(Selected() with { Aggregate = Chosen(AggregateBox) }); Refresh(); });
        _shell.BindAction(AddJoinButton, () =>
        {
            if (!_allFields.TryGetValue(Chosen(LeftBox), out var left) || !_allFields.TryGetValue(Chosen(RightBox), out var right))
                throw new InvalidOperationException("请先加入表并选择关联字段。");
            if (_design.Tables.FindIndex(t => t.Alias == left.TableAlias) >= _design.Tables.FindIndex(t => t.Alias == right.TableAlias))
                throw new InvalidOperationException("请选择先加入的左表和之后加入的右表。");
            _design.Joins.Add(new(Chosen(JoinTypeBox), left.TableAlias, left.Column, right.TableAlias, right.Column)); Refresh();
        });
        _shell.BindAction(AddConditionButton, () =>
        {
            var field = Selected(); string group = GroupIdBox.Text?.Trim() ?? "1";
            if (!_conditions.TryGetValue(group, out var condition)) _conditions[group] = condition = new BuilderCondition();
            condition.Logic = Chosen(GroupLogicBox);
            condition.Children.Add(new() { TableAlias = field.TableAlias, Column = field.Column, Operator = Chosen(OperatorBox), Value = ValueBox.Text ?? "" });
            Refresh();
        });
        UndoOutputButton.Click += (_, _) => { if (_design.Fields.Count > 0) _design.Fields.RemoveAt(_design.Fields.Count - 1); Refresh(); };
        UndoJoinButton.Click += (_, _) => { if (_design.Joins.Count > 0) _design.Joins.RemoveAt(_design.Joins.Count - 1); Refresh(); };
        ClearConditionsButton.Click += (_, _) => { _conditions.Clear(); _design.Where = null; Refresh(); };
        ClearOrderButton.Click += (_, _) => { _design.OrderBy.Clear(); Refresh(); };
        ClearDesignButton.Click += (_, _) => ClearDesign();
        _shell.BindAction(PreviewSqlButton, () => _shell.SetOutput(Build()));
        _shell.BindAction(SendSqlButton, () => { var connection = _shell.Connection; var sql = Build(); _openSql(connection, sql); _shell.SetStatus("已打开查询标签，尚未执行。"); });

        _shell.Bind(SaveDesignButton, async ct =>
        {
            _ = Build(); var path = await _shell.SavePath("query-design.json");
            if (path != null) await SaveDesignAsync(path, ct);
        });
        _shell.Bind(LoadDesignButton, async ct =>
        {
            var path = await _shell.OpenPath("加载查询设计"); if (path != null) await LoadDesignAsync(path, ct);
        });

        WorkbenchSupport.WatchText(ViewNameBox, () => _shell.SetOutput(""));
        WorkbenchSupport.WatchText(ViewSchemaBox, () => _shell.SetOutput(""));
        RootLogicBox.SelectionChanged += (_,_) => _shell.SetOutput("");
        DescendingBox.IsCheckedChanged += (_,_) => _shell.SetOutput("");
        // 从左侧表列表拖拽到“已加入的表”区域即可加入
        DragDrop.SetAllowDrop(DropArea, true);
        DragDrop.SetAllowDrop(SelectedTables, true);
        AvailableTables.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(AvailableTables).Properties.IsLeftButtonPressed && AvailableTables.SelectedItem is ExportTableItem source)
            {
                var transfer = new DataTransfer();
                transfer.Add(DataTransferItem.CreateText(source.DisplayName));
                AppExceptionHandler.Run(
                    () => DragDrop.DoDragDropAsync(e, transfer, DragDropEffects.Copy),
                    "拖拽查询对象");
            }
        }, RoutingStrategies.Bubble, true);
        DragDrop.AddDragOverHandler(DropArea, (_, e) => e.DragEffects = DragDropEffects.Copy);
        DragDrop.AddDropHandler(DropArea, (_, _) => AddTableButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));

        _shell.Initialize();
        Refresh();
    }

    internal Task SaveDesignAsync(string path, CancellationToken ct)
    {
        _ = Build();
        string json = JsonSerializer.Serialize(_design, WorkbenchJsonContext.Default.QueryDesign);
        return WorkbenchFileOutput.PublishAsync(path, (temp, token) => File.WriteAllTextAsync(temp, json, token), ct);
    }

    internal async Task LoadDesignAsync(string path, CancellationToken ct)
    {
        if (new FileInfo(path).Length > 1024 * 1024) throw new ArgumentException("设计文件过大。");
        var loaded = JsonSerializer.Deserialize(await File.ReadAllTextAsync(path, ct), WorkbenchJsonContext.Default.QueryDesign) ?? throw new ArgumentException("设计无效。");
        _ = VisualQueryBuilder.Build(loaded, ConnectionHelper.ParseDatabaseType(_shell.Connection.DatabaseType));
        var connection = _shell.Connection;
        var fields = new Dictionary<string, BuilderField>();
        foreach (var t in loaded.Tables)
            foreach (var col in await _shell.Files.GetTableColumnsAsync(connection, t.Name, t.Schema, ct))
                fields[t.Alias + "." + col] = new(t.Alias, col);
        ct.ThrowIfCancellationRequested();
        var known = fields.Values.Select(f => (f.TableAlias, f.Column)).ToHashSet();
        void Require(string alias, string column)
        {
            if (!known.Contains((alias, column))) throw new InvalidOperationException($"当前数据库没有设计中引用的字段：{alias}.{column}，原设计未更改。");
        }
        void CheckCondition(BuilderCondition condition)
        {
            if (condition.Children.Count == 0) Require(condition.TableAlias, condition.Column);
            else foreach (var child in condition.Children) CheckCondition(child);
        }
        foreach (var f in loaded.Fields.Concat(loaded.OrderBy)) Require(f.TableAlias, f.Column);
        foreach (var join in loaded.Joins) { Require(join.LeftAlias, join.LeftColumn); Require(join.RightAlias, join.RightColumn); }
        if (loaded.Where != null) CheckCondition(loaded.Where);
        _design.Tables.Clear(); _design.Tables.AddRange(loaded.Tables);
        _design.Fields.Clear(); _design.Fields.AddRange(loaded.Fields);
        _design.Joins.Clear(); _design.Joins.AddRange(loaded.Joins);
        _design.OrderBy.Clear(); _design.OrderBy.AddRange(loaded.OrderBy);
        _design.Where = loaded.Where; _design.Descending = loaded.Descending;
        _conditions.Clear(); RootLogicBox.SelectedItem = "AND";
        if (loaded.Where is { Children.Count: > 0 } root)
        {
            RootLogicBox.SelectedItem = root.Logic;
            foreach (var child in root.Children) _conditions["加载-" + (_conditions.Count + 1)] = child;
        }
        else if (loaded.Where != null) _conditions["加载-1"] = loaded.Where;
        ViewNameBox.Text = loaded.ViewName ?? ""; ViewSchemaBox.Text = loaded.ViewSchema ?? "";
        _allFields.Clear(); foreach (var pair in fields) _allFields.Add(pair.Key, pair.Value);
        DescendingBox.IsChecked = loaded.Descending;
        Refresh();
    }

    private BuilderField Selected() => FieldBox.SelectedItem is string name && _allFields.TryGetValue(name, out var field)
        ? field : throw new InvalidOperationException("请选择字段。");

    private void ClearDesign()
    {
        _design.Tables.Clear(); _design.Fields.Clear(); _design.Joins.Clear(); _design.OrderBy.Clear();
        ViewNameBox.Text = ViewSchemaBox.Text = ""; DescendingBox.IsChecked = false; RootLogicBox.SelectedIndex = 0;
        _design.Where = null; _conditions.Clear(); _allFields.Clear(); _shell.ClearPreview(); Refresh();
    }

    private void Refresh()
    {
        _shell.SetOutput("");
        SelectedTables.ItemsSource = _design.Tables.Select(t => (string.IsNullOrEmpty(t.Schema) ? "" : t.Schema + ".") + $"{t.Name} AS {t.Alias}").ToArray();
        var field = FieldBox.SelectedItem; var left = LeftBox.SelectedItem; var right = RightBox.SelectedItem;
        FieldBox.ItemsSource = _allFields.Keys.ToArray(); LeftBox.ItemsSource = _allFields.Keys.ToArray(); RightBox.ItemsSource = _allFields.Keys.ToArray();
        FieldBox.SelectedIndex = _allFields.Count > 0 ? 0 : -1; LeftBox.SelectedIndex = FieldBox.SelectedIndex; RightBox.SelectedIndex = FieldBox.SelectedIndex;
        if (field is string f && _allFields.ContainsKey(f)) FieldBox.SelectedItem = f;
        if (left is string l && _allFields.ContainsKey(l)) LeftBox.SelectedItem = l;
        if (right is string r && _allFields.ContainsKey(r)) RightBox.SelectedItem = r;
        SummaryBox.Text = "输出：" + string.Join(", ", _design.Fields.Select(f => f.Aggregate + "(" + f.TableAlias + "." + f.Column + ")"))
            + "\n关联：" + string.Join("; ", _design.Joins.Select(j => $"{j.LeftAlias}.{j.LeftColumn} = {j.RightAlias}.{j.RightColumn}"))
            + "\n条件组：" + string.Join(", ", _conditions.Select(c => c.Key + "（" + c.Value.Children.Count + "）"));
    }

    private string Build()
    {
        if (_conditions.Count > 0) _design.Where = new BuilderCondition { Logic = Chosen(RootLogicBox), Children = _conditions.Values.ToList() };
        _design.Descending = DescendingBox.IsChecked == true;
        _design.ViewName = ViewNameBox.Text; _design.ViewSchema = ViewSchemaBox.Text;
        return VisualQueryBuilder.Build(_design, ConnectionHelper.ParseDatabaseType(_shell.Connection.DatabaseType));
    }

    private async Task AddTableAsync(CancellationToken ct)
    {
        var table = AvailableTables.SelectedItem as ExportTableItem ?? _shell.Table;
        var columns = await _shell.Files.GetTableColumnsAsync(_shell.Connection, table.Name, table.Schema, ct);
        ct.ThrowIfCancellationRequested();
        int n = _design.Tables.Count + 1; string alias;
        do { alias = "t" + n++; } while (_design.Tables.Any(t => t.Alias.Equals(alias, StringComparison.OrdinalIgnoreCase)));
        _design.Tables.Add(new BuilderTable(table.Name, table.Schema, alias));
        foreach (var column in columns) _allFields[alias + "." + column] = new BuilderField(alias, column);
        Refresh();
    }

    private static string Chosen(ComboBox combo) => combo.SelectedItem?.ToString() ?? "";
}
