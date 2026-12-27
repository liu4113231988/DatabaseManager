using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Common;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;

namespace DatabaseManager.AppCore.ViewModels;

/// <summary>
/// 表设计器 ViewModel（AppCore 层）。
/// 负责表结构（列/主键/索引/外键/约束）的加载、编辑集合维护、CREATE/ALTER 脚本生成与保存。
/// </summary>
public partial class TableDesignerViewModel : ViewModelBase
{
    private readonly ITableDesignService _designService;
    private TableDesignBaseline? _baseline;
    private string? _previewFingerprint;

    public TableDesignScriptResult? PreparedPreview { get; private set; }


    /// <summary>列定义集合。</summary>
    public ObservableCollection<TableDesignColumn> Columns { get; } = new();

    /// <summary>主键（可为空）。</summary>
    [ObservableProperty]
    private TableDesignKey? _primaryKey;

    /// <summary>索引集合。</summary>
    public ObservableCollection<TableDesignIndex> Indexes { get; } = new();

    /// <summary>外键集合。</summary>
    public ObservableCollection<TableDesignForeignKey> ForeignKeys { get; } = new();

    /// <summary>约束集合。</summary>
    public ObservableCollection<TableDesignConstraint> Constraints { get; } = new();

    /// <summary>当前连接数据库类型对应的数据类型候选。</summary>
    public ObservableCollection<string> DataTypeOptions { get; } = new();

    /// <summary>当前数据库方言（由表设计服务按连接返回）。</summary>
    public DatabaseType DatabaseDialect { get; private set; } = DatabaseType.Unknown;

    private readonly Dictionary<string, DataTypeSpecification> _dataTypeSpecifications = new(StringComparer.OrdinalIgnoreCase);
    private bool _isApplyingDesign;
    private bool _primaryKeyIsNew;

    /// <summary>当前连接名。</summary>
    [ObservableProperty]
    private string _connectionName = string.Empty;

    /// <summary>当前数据库名。</summary>
    [ObservableProperty]
    private string _databaseName = string.Empty;

    /// <summary>当前 Schema（可为空）。</summary>
    [ObservableProperty]
    private string _schema = string.Empty;

    /// <summary>表名。</summary>
    [ObservableProperty]
    private string _tableName = string.Empty;

    /// <summary>表注释。</summary>
    [ObservableProperty]
    private string _comment = string.Empty;

    /// <summary>自增种子（仅 CREATE 生效）。</summary>
    [ObservableProperty]
    private int? _identitySeed;

    /// <summary>自增增量（仅 CREATE 生效）。</summary>
    [ObservableProperty]
    private int? _identityIncrement;

    /// <summary>是否为新建表。</summary>
    [ObservableProperty]
    private bool _isNew;

    /// <summary>是否已加载。</summary>
    [ObservableProperty]
    private bool _isLoaded;

    /// <summary>是否正忙。</summary>
    [ObservableProperty]
    private bool _isBusy;

    /// <summary>状态消息。</summary>
    [ObservableProperty]
    private string _statusMessage = string.Empty;

    /// <summary>生成的脚本预览。</summary>
    [ObservableProperty]
    private string _previewScript = string.Empty;

    /// <summary>是否有未保存改动。</summary>
    [ObservableProperty]
    private bool _hasChanges;

    /// <summary>当前方言是否支持表注释修改。</summary>
    [ObservableProperty]
    private bool _canEditTableComment;

    /// <summary>主键名称是否可编辑：新建表、新建主键，或方言支持重命名约束。</summary>
    public bool CanEditPrimaryKeyName => IsNew
        || _primaryKeyIsNew
        || TableDesignCapabilities.SupportsPrimaryKeyRename(DatabaseDialect);

    /// <summary>分区明细（只读元数据）。</summary>
    public ObservableCollection<TablePartitionItem> PartitionItems { get; } = new();

    /// <summary>分区摘要。</summary>
    [ObservableProperty]
    private string _partitionSummary = string.Empty;

    /// <summary>可回放/可编辑的分区 DDL。</summary>
    [ObservableProperty]
    private string _partitionDefinition = string.Empty;

    partial void OnPartitionDefinitionChanged(string value)
    {
        if (_isApplyingDesign || !_isPartitionDefinitionEditable)
            return;
        MarkEdited();
    }

    /// <summary>是否读取到分区信息。</summary>
    [ObservableProperty]
    private bool _hasPartitionInfo;

    /// <summary>分区 DDL 是否处于可编辑状态（默认只读回放）。</summary>
    [ObservableProperty]
    private bool _isPartitionDefinitionEditable;

    private TableDesignKey? _observedPrimaryKey;

    public TableDesignerViewModel(ITableDesignService designService)
    {
        _designService = designService;
        Indexes.CollectionChanged += OnDesignCollectionChanged;
        ForeignKeys.CollectionChanged += OnDesignCollectionChanged;
        Constraints.CollectionChanged += OnDesignCollectionChanged;
        Columns.CollectionChanged += OnDesignCollectionChanged;
    }

    partial void OnPrimaryKeyChanged(TableDesignKey? value)
    {
        if (_observedPrimaryKey is not null)
        {
            _observedPrimaryKey.PropertyChanged -= OnDesignItemPropertyChanged;
        }
        _observedPrimaryKey = value;
        if (value is not null)
        {
            value.NameComparer = TableDesignCapabilities.NameComparer(DatabaseDialect);
            value.PropertyChanged += OnDesignItemPropertyChanged;
        }
        MarkEdited();
        OnPropertyChanged(nameof(CanEditPrimaryKeyName));
    }

    partial void OnIsNewChanged(bool value) => OnPropertyChanged(nameof(CanEditPrimaryKeyName));

    partial void OnTableNameChanged(string value) => MarkEdited();
    partial void OnSchemaChanged(string value) => MarkEdited();
    partial void OnCommentChanged(string value) => MarkEdited();

    private void MarkEdited()
    {
        if (_isApplyingDesign) return;
        HasChanges = true;
        PreviewScript = string.Empty;
    }

    private void OnDesignCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        MarkEdited();
        if (e.OldItems is not null)
        {
            foreach (object item in e.OldItems) UnsubscribeDesignItem(item);
        }
        if (e.NewItems is not null)
        {
            foreach (object item in e.NewItems)
            {
                if (item is TableDesignColumn column)
                    PrepareColumn(column);

                SubscribeDesignItem(item);
            }
        }
    }

    private void SubscribeDesignItem(object item)
    {
        if (item is INotifyPropertyChanged notifier)
        {
            notifier.PropertyChanged -= OnDesignItemPropertyChanged;
            notifier.PropertyChanged += OnDesignItemPropertyChanged;
        }
    }

    private void UnsubscribeDesignItem(object item)
    {
        if (item is INotifyPropertyChanged notifier)
        {
            notifier.PropertyChanged -= OnDesignItemPropertyChanged;
        }
    }

    private void OnDesignItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isApplyingDesign
            && sender is TableDesignColumn column
            && e.PropertyName == nameof(TableDesignColumn.DataType))
        {
            // 兼容用户直接输入 varchar(50)/numeric(10,3)：拆成类型名与参数字段，
            // 否则后续 ParseDataType 会再次拼接长度，生成 varchar(50)(100) 之类的重复参数。
            if (ColumnDataTypeCatalog.TryNormalizeInputType(
                    column.DataType, _dataTypeSpecifications,
                    out string normalized, out long? length, out long? precision, out long? scale))
            {
                column.DataType = normalized; // 重入的处理会按新类型回填默认参数
                if (length.HasValue) column.MaxLength = length.Value;
                if (precision.HasValue) column.Precision = precision.Value;
                if (scale.HasValue) column.Scale = scale.Value;
                MarkEdited();
                return;
            }

            ColumnDataTypeCatalog.ApplyType(column, FindSpecification(column.DataType));
        }

        MarkEdited();
    }

    /// <summary>为列挂接当前方言的候选类型与参数可用性（不修改已有取值）。</summary>
    private void PrepareColumn(TableDesignColumn column)
    {
        column.DataTypeOptions = DataTypeOptions;
        ColumnDataTypeCatalog.ConfigureCapabilities(column, FindSpecification(column.DataType));
    }

    private DataTypeSpecification? FindSpecification(string? dataType)
    {
        if (string.IsNullOrWhiteSpace(dataType))
            return null;

        string name = dataType.Trim();

        // 兼容形如 varchar(50) 的历史数据/自定义输入。
        int parenthesisIndex = name.IndexOf('(');
        if (parenthesisIndex >= 0)
            name = name[..parenthesisIndex].Trim();

        return _dataTypeSpecifications.TryGetValue(name, out var specification) ? specification : null;
    }

    /// <summary>加载指定表的结构（isNew=true 时为新建空表）。</summary>
    public async Task<bool> LoadAsync(
        string connectionName,
        string databaseName,
        string tableName,
        string? schema,
        bool isNew)
    {
        ConnectionName = connectionName;
        DatabaseName = databaseName;
        TableName = tableName;
        Schema = schema ?? string.Empty;
        IsNew = isNew;

        return await LoadCoreAsync();
    }

    private async Task<bool> LoadCoreAsync()
    {
        IsBusy = true;
        StatusMessage = IsNew ? $"准备新建表 {TableName}..." : $"正在加载表 {TableName} 结构...";

        try
        {
            var result = await _designService.LoadTableAsync(
                ConnectionName,
                DatabaseName,
                TableName,
                string.IsNullOrEmpty(Schema) ? null : Schema,
                IsNew);

            if (!result.IsSuccess)
            {
                StatusMessage = $"加载失败：{result.ErrorMessage}";
                return false;
            }

            _baseline = result.Design.Baseline;
            PreparedPreview = null;
            _previewFingerprint = null;
            ApplyDatabaseType(result.DatabaseType);
            Apply(result.Design);
            await LoadPartitionAsync();
            IsLoaded = true;
            HasChanges = false;
            PreviewScript = string.Empty;
            StatusMessage = IsNew ? "新建表：请填写列定义后点击「保存」。"
                : $"已加载表 {TableName} 结构，共 {Columns.Count} 列。";
            return true;
        }
        catch (Exception ex)
        {
            StatusMessage = $"加载失败：{ex.Message}";
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplyDatabaseType(string? databaseTypeName)
    {
        DatabaseDialect = Enum.TryParse<DatabaseType>(databaseTypeName, true, out var dialect)
            ? dialect
            : DatabaseType.Unknown;

        DataTypeOptions.Clear();
        _dataTypeSpecifications.Clear();

        foreach (string name in ColumnDataTypeCatalog.GetTypeNames(DatabaseDialect))
        {
            DataTypeOptions.Add(name);
        }

        foreach (var pair in ColumnDataTypeCatalog.GetSpecifications(DatabaseDialect))
        {
            _dataTypeSpecifications[pair.Key] = pair.Value;
        }

        CanEditTableComment = TableDesignCapabilities.SupportsComment(DatabaseDialect);
        IsPartitionDefinitionEditable = TableDesignCapabilities.SupportsPartitionAlter(DatabaseDialect);
        OnPropertyChanged(nameof(CanEditPrimaryKeyName));
    }

    private void Apply(TableDesignInfo design)
    {
        _isApplyingDesign = true;
        try
        {
            TableName = design.Name;
            Schema = design.Schema ?? string.Empty;
            Comment = design.Comment;
            IdentitySeed = design.IdentitySeed;
            IdentityIncrement = design.IdentityIncrement;
            IsNew = design.IsNew;

            Columns.Clear();
            foreach (var col in design.Columns)
            {
                Columns.Add(col);
            }

            var nameComparer = TableDesignCapabilities.NameComparer(DatabaseDialect);
            _primaryKeyIsNew = design.PrimaryKey is null;
            PrimaryKey = design.PrimaryKey is null
                ? null
                : new TableDesignKey
                {
                    Name = design.PrimaryKey.Name,
                    Clustered = design.PrimaryKey.Clustered,
                    Columns = new(design.PrimaryKey.Columns),
                    NameComparer = nameComparer,
                };

            Indexes.Clear();
            foreach (var idx in design.Indexes)
            {
                idx.NameComparer = nameComparer;
                Indexes.Add(idx);
            }

            ForeignKeys.Clear();
            foreach (var fk in design.ForeignKeys)
            {
                fk.NameComparer = nameComparer;
                ForeignKeys.Add(fk);
            }

            Constraints.Clear();
            foreach (var c in design.Constraints)
            {
                Constraints.Add(c);
            }
        }
        finally
        {
            _isApplyingDesign = false;
        }
    }

    /// <summary>新增一列。</summary>
    [RelayCommand]
    private void AddColumn()
    {
        string dataType = PickDefaultDataType();
        var col = new TableDesignColumn
        {
            Name = $"Column_{Columns.Count + 1}",
            DataType = dataType,
            MaxLength = 100,
            IsNullable = true,
            Order = Columns.Count + 1,
        };

        ColumnDataTypeCatalog.ApplyType(col, FindSpecification(dataType));

        Columns.Add(col);
        HasChanges = true;
        StatusMessage = $"已新增列 {col.Name}。";
    }

    /// <summary>新建列优先使用当前方言中常见的字符类型。</summary>
    private string PickDefaultDataType()
    {
        string[] preferred = { "varchar", "varchar2", "nvarchar", "character varying", "nvarchar2", "text" };

        foreach (string candidate in preferred)
        {
            string? match = DataTypeOptions.FirstOrDefault(item =>
                string.Equals(item, candidate, StringComparison.OrdinalIgnoreCase));

            if (match is not null)
                return match;
        }

        return DataTypeOptions.FirstOrDefault() ?? "varchar";
    }

    /// <summary>删除指定列。</summary>
    [RelayCommand]
    private void RemoveColumn(TableDesignColumn? column)
    {
        if (column is null || !Columns.Remove(column))
            return;

        HasChanges = true;
        StatusMessage = $"已删除列 {column.Name}。";
    }

    /// <summary>新增索引。</summary>
    [RelayCommand]
    private void AddIndex()
    {
        var idx = new TableDesignIndex
        {
            Name = $"IX_{TableName}_{Indexes.Count + 1}",
            NameComparer = TableDesignCapabilities.NameComparer(DatabaseDialect),
        };
        Indexes.Add(idx);
        HasChanges = true;
        StatusMessage = "已新增索引，请选择列。";
    }

    /// <summary>删除指定索引。</summary>
    [RelayCommand]
    private void RemoveIndex(TableDesignIndex? index)
    {
        if (index is null || !Indexes.Remove(index))
            return;

        HasChanges = true;
        StatusMessage = $"已删除索引 {index.Name}。";
    }

    /// <summary>新增外键。</summary>
    [RelayCommand]
    private void AddForeignKey()
    {
        var fk = new TableDesignForeignKey
        {
            Name = $"FK_{TableName}_{ForeignKeys.Count + 1}",
            NameComparer = TableDesignCapabilities.NameComparer(DatabaseDialect),
        };
        ForeignKeys.Add(fk);
        HasChanges = true;
        StatusMessage = "已新增外键，请填写引用表与列映射。";
    }

    /// <summary>删除指定外键。</summary>
    [RelayCommand]
    private void RemoveForeignKey(TableDesignForeignKey? fk)
    {
        if (fk is null || !ForeignKeys.Remove(fk))
            return;

        HasChanges = true;
        StatusMessage = $"已删除外键 {fk.Name}。";
    }

    /// <summary>新增约束。</summary>
    [RelayCommand]
    private void AddConstraint()
    {
        var c = new TableDesignConstraint { Name = $"CK_{TableName}_{Constraints.Count + 1}" };
        Constraints.Add(c);
        HasChanges = true;
        StatusMessage = "已新增约束，请填写检查表达式。";
    }

    /// <summary>删除指定约束。</summary>
    [RelayCommand]
    private void RemoveConstraint(TableDesignConstraint? c)
    {
        if (c is null || !Constraints.Remove(c))
            return;

        HasChanges = true;
        StatusMessage = $"已删除约束 {c.Name}。";
    }

    /// <summary>
    /// 确保主键对象存在。新建的主键尚未落库，名称可自由编辑；
    /// 已加载的主键只有在方言支持 RENAME CONSTRAINT 时才允许改名。
    /// </summary>
    public void EnsurePrimaryKey()
    {
        if (PrimaryKey is not null)
            return;

        PrimaryKey = new TableDesignKey { Name = $"PK_{TableName}" };
        _primaryKeyIsNew = true;
        OnPropertyChanged(nameof(CanEditPrimaryKeyName));
    }

    /// <summary>清除主键定义，并允许之后重新添加时命名。</summary>
    public void ClearPrimaryKey()
    {
        PrimaryKey = null;
        _primaryKeyIsNew = true;
        OnPropertyChanged(nameof(CanEditPrimaryKeyName));
    }

    /// <summary>预览生成脚本（不执行）。</summary>
    [RelayCommand]
    private async Task GeneratePreviewAsync()
    {
        PreviewScript = string.Empty;
        PreparedPreview = null;
        _previewFingerprint = null;
        if (!Validate())
            return;

        IsBusy = true;
        StatusMessage = "正在生成脚本...";

        try
        {
            var draft = BuildDesign();
            var fingerprint = TableDesignFingerprint.Capture(draft);
            var result = await _designService.GenerateScriptsAsync(ConnectionName, DatabaseName, draft);

            if (!result.IsSuccess)
            {
                StatusMessage = $"生成失败：{result.ErrorMessage}";
                return;
            }

            if (fingerprint != TableDesignFingerprint.Capture(BuildDesign()))
            {
                StatusMessage = "设计已更改，请重新生成预览。";
                return;
            }

            _previewFingerprint = fingerprint;
            PreparedPreview = result;
            PreviewScript = result.Script;
            StatusMessage = result.HasScripts
                ? "已生成脚本，可点击「保存」执行。"
                : "结构无变化，无需生成脚本。";
        }
        catch (Exception ex)
        {
            StatusMessage = $"生成失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>仅保存已预览的脚本。</summary>
    [RelayCommand]
    private async Task SaveAsync(TableDesignScriptResult? approvedPreview)
    {
        if (!Validate())
            return;

        var preview = approvedPreview ?? PreparedPreview;
        if (preview is null || !ReferenceEquals(preview, PreparedPreview)
            || _previewFingerprint != TableDesignFingerprint.Capture(BuildDesign()))
        {
            StatusMessage = "设计已更改或没有可执行的预览，请重新生成预览。";
            return;
        }

        IsBusy = true;
        StatusMessage = "正在保存表结构...";

        try
        {
            var result = await _designService.SavePreviewAsync(preview);

            if (!result.IsSuccess)
            {
                StatusMessage = $"保存失败：{result.ErrorMessage}";
                return;
            }

            HasChanges = false;
            StatusMessage = result.ScriptCount > 0
                ? $"保存成功，执行了 {result.ScriptCount} 条脚本。"
                : "结构无变化，无需保存。";

            // 保存成功后重载最新结构（获取真实定义）。
            IsNew = false;
            await LoadCoreAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = $"保存失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>保存/预览前的结构校验：名称、参数范围以及主键/索引/外键的列引用。</summary>
    private bool Validate()
    {
        if (string.IsNullOrWhiteSpace(TableName))
        {
            StatusMessage = "表名不能为空。";
            return false;
        }

        if (IsNew && Columns.Count == 0)
        {
            StatusMessage = "新建表至少需要一列。";
            return false;
        }

        var comparer = TableDesignCapabilities.NameComparer(DatabaseDialect);
        var columnNames = new HashSet<string>(comparer);
        foreach (var col in Columns)
        {
            if (string.IsNullOrWhiteSpace(col.Name))
            {
                StatusMessage = "存在列名为空的列，请修正。";
                return false;
            }

            if (!columnNames.Add(col.Name))
            {
                StatusMessage = $"列名 {col.Name} 重复，请修正。";
                return false;
            }

            if (string.IsNullOrWhiteSpace(col.DataType))
            {
                StatusMessage = $"列 {col.Name} 未指定数据类型。";
                return false;
            }

            if (col.MaxLength.HasValue && col.MaxLength.Value <= 0)
            {
                StatusMessage = $"列 {col.Name} 的长度必须大于 0。";
                return false;
            }

            if ((col.Precision.HasValue && col.Precision.Value < 0)
                || (col.Scale.HasValue && col.Scale.Value < 0)
                || (col.Precision.HasValue && col.Scale.HasValue && col.Scale.Value > col.Precision.Value))
            {
                StatusMessage = $"列 {col.Name} 的精度/小数位无效：精度与小数位不得为负，且小数位不得大于精度。";
                return false;
            }

            if (col.IsComputed && !string.IsNullOrWhiteSpace(col.DefaultValue))
            {
                StatusMessage = $"计算列 {col.Name} 不能同时设置默认值，请修正。";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(col.CharacterSet) && !IsSimpleIdentifier(col.CharacterSet))
            {
                StatusMessage = $"列 {col.Name} 的字符集包含非法字符。";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(col.Collation) && !IsSimpleIdentifier(col.Collation))
            {
                StatusMessage = $"列 {col.Name} 的排序规则包含非法字符。";
                return false;
            }
        }

        if (IsNew && (IdentitySeed.HasValue || IdentityIncrement.HasValue))
        {
            if (IdentitySeed is <= 0 || IdentityIncrement is <= 0)
            {
                StatusMessage = "自增种子与增量必须为正整数。";
                return false;
            }
        }

        if (PrimaryKey is not null)
        {
            foreach (string name in PrimaryKey.Columns)
            {
                if (!columnNames.Contains(name))
                {
                    StatusMessage = $"主键引用了不存在的列 {name}，请修正。";
                    return false;
                }
            }
        }

        foreach (var index in Indexes)
        {
            if (string.IsNullOrWhiteSpace(index.Name))
            {
                StatusMessage = "存在名称为空的索引，请修正。";
                return false;
            }

            if (index.Columns.Count == 0)
            {
                StatusMessage = $"索引 {index.Name} 未选择列，请修正。";
                return false;
            }

            foreach (string name in index.Columns)
            {
                if (!columnNames.Contains(name))
                {
                    StatusMessage = $"索引 {index.Name} 引用了不存在的列 {name}，请修正。";
                    return false;
                }
            }

            foreach (string name in index.IncludedColumns)
            {
                if (!columnNames.Contains(name))
                {
                    StatusMessage = $"索引 {index.Name} 的包含列引用了不存在的列 {name}，请修正。";
                    return false;
                }
                if (index.Columns.Contains(name, comparer))
                {
                    StatusMessage = $"索引 {index.Name} 的包含列 {name} 与键列重复，请修正。";
                    return false;
                }
            }

            foreach (string name in index.DescendingColumns)
            {
                if (!index.Columns.Contains(name, comparer))
                {
                    StatusMessage = $"索引 {index.Name} 的降序列 {name} 不在键列中，请修正。";
                    return false;
                }
            }
        }

        foreach (var fk in ForeignKeys)
        {
            if (string.IsNullOrWhiteSpace(fk.Name))
            {
                StatusMessage = "存在名称为空的外键，请修正。";
                return false;
            }

            if (string.IsNullOrWhiteSpace(fk.ReferencedTableName))
            {
                StatusMessage = $"外键 {fk.Name} 未指定引用表，请修正。";
                return false;
            }

            if (fk.Columns.Count == 0)
            {
                StatusMessage = $"外键 {fk.Name} 未选择列映射，请修正。";
                return false;
            }

            foreach (var mapping in fk.Columns)
            {
                if (!columnNames.Contains(mapping.ColumnName))
                {
                    StatusMessage = $"外键 {fk.Name} 引用了不存在的本表列 {mapping.ColumnName}，请修正。";
                    return false;
                }

                if (string.IsNullOrWhiteSpace(mapping.ReferencedColumnName))
                {
                    StatusMessage = $"外键 {fk.Name} 的列 {mapping.ColumnName} 未指定引用列，请修正。";
                    return false;
                }
            }
        }

        foreach (var constraint in Constraints)
        {
            if (string.IsNullOrWhiteSpace(constraint.Name) || string.IsNullOrWhiteSpace(constraint.Definition))
            {
                StatusMessage = "检查约束的名称或表达式不能为空，请修正。";
                return false;
            }
        }

        return true;
    }

    /// <summary>字符集/排序规则等方言标识符仅允许字母、数字、下划线，防止注入 DDL。</summary>
    private static bool IsSimpleIdentifier(string value)
        => value.All(c => char.IsLetterOrDigit(c) || c == '_');

    /// <summary>构建 <see cref="TableDesignInfo"/> 用于生成脚本。</summary>
    private TableDesignInfo BuildDesign()
    {
        return new TableDesignInfo
        {
            Baseline = _baseline,
            DatabaseName = DatabaseName,
            Schema = string.IsNullOrEmpty(Schema) ? null : Schema,
            Name = TableName,
            IsNew = IsNew,
            Comment = Comment,
            IdentitySeed = IdentitySeed,
            IdentityIncrement = IdentityIncrement,
            Columns = new(Columns),
            PrimaryKey = PrimaryKey,
            Indexes = new(Indexes),
            ForeignKeys = new(ForeignKeys),
            Constraints = new(Constraints),
        };
    }

    /// <summary>读取分区元数据；失败不阻断表结构加载。</summary>
    private async Task LoadPartitionAsync()
    {
        if (IsNew)
        {
            ResetPartitionState();
            return;
        }

        try
        {
            var result = await _designService.LoadPartitionAsync(
                ConnectionName, DatabaseName, TableName, string.IsNullOrEmpty(Schema) ? null : Schema);

            PartitionItems.Clear();
            foreach (var item in result.Items)
            {
                PartitionItems.Add(item);
            }
            PartitionSummary = result.IsSuccess
                ? result.Summary
                : $"分区信息加载失败：{result.ErrorMessage}";
            PartitionDefinition = result.Definition;
            HasPartitionInfo = result.IsSuccess
                && (PartitionItems.Count > 0 || !string.IsNullOrWhiteSpace(PartitionDefinition));
        }
        catch (Exception ex)
        {
            ResetPartitionState();
            PartitionSummary = $"分区信息加载失败：{ex.Message}";
        }
    }

    /// <summary>刷新分区 Tab。</summary>
    [RelayCommand]
    private async Task RefreshPartitionAsync()
    {
        await LoadPartitionAsync();
        StatusMessage = "已刷新分区信息。";
    }

    /// <summary>执行用户在分区页编辑的 DDL 脚本（显式提交，事务内执行并在失败时回滚）。</summary>
    [RelayCommand]
    private async Task ApplyPartitionScriptAsync()
    {
        if (IsBusy || IsNew)
            return;
        if (!IsPartitionDefinitionEditable)
        {
            StatusMessage = "当前方言不支持在此编辑分区脚本。";
            return;
        }
        if (string.IsNullOrWhiteSpace(PartitionDefinition))
        {
            StatusMessage = "分区脚本为空，无需执行。";
            return;
        }

        IsBusy = true;
        StatusMessage = "正在执行分区脚本...";
        try
        {
            var result = await _designService.ExecuteScriptAsync(
                ConnectionName, DatabaseName, PartitionDefinition);

            if (!result.IsSuccess)
            {
                StatusMessage = $"分区脚本执行失败：{result.ErrorMessage}";
                return;
            }

            StatusMessage = $"分区脚本执行成功，已执行 {result.ScriptCount} 条语句。";
            HasChanges = false;
            await LoadPartitionAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = $"分区脚本执行失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ResetPartitionState()
    {
        PartitionItems.Clear();
        PartitionSummary = string.Empty;
        PartitionDefinition = string.Empty;
        HasPartitionInfo = false;
    }

    /// <summary>清空设计状态。</summary>
    public void Clear()
    {
        Columns.Clear();
        Indexes.Clear();
        ForeignKeys.Clear();
        Constraints.Clear();
        PrimaryKey = null;
        TableName = string.Empty;
        Schema = string.Empty;
        Comment = string.Empty;
        IsLoaded = false;
        IsNew = false;
        _primaryKeyIsNew = false;
        CanEditTableComment = false;
        OnPropertyChanged(nameof(CanEditPrimaryKeyName));
        HasChanges = false;
        PreviewScript = string.Empty;
        StatusMessage = string.Empty;
        DatabaseDialect = DatabaseType.Unknown;
        DataTypeOptions.Clear();
        _dataTypeSpecifications.Clear();
        ResetPartitionState();
    }
}
