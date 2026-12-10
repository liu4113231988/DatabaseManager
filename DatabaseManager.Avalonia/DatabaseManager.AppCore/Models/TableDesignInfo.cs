using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;

namespace DatabaseManager.AppCore.Models;

/// <summary>表设计器可编辑子对象的通知基类。</summary>
public abstract class TableDesignObservable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}

/// <summary>
/// 表设计器领域模型（AppCore 层，UI 无关）。
/// 描述一张表的完整结构：列、主键、索引、外键、约束。
/// 由 <see cref="Services.ITableDesignService"/> 从数据库加载或由 UI 编辑后生成 CREATE/ALTER 脚本。
/// </summary>
public class TableDesignInfo
{
    internal TableDesignBaseline? Baseline { get; set; }

    /// <summary>所属数据库。</summary>
    public string DatabaseName { get; set; } = string.Empty;

    /// <summary>所属 Schema（可为空）。</summary>
    public string? Schema { get; set; }

    /// <summary>表名。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>是否为新建表（true=CREATE，false=ALTER）。</summary>
    public bool IsNew { get; set; }

    /// <summary>表注释。</summary>
    public string Comment { get; set; } = string.Empty;

    /// <summary>自增种子（SQL Server 等方言在 CREATE TABLE 的 IDENTITY 子句使用；为空表示方言默认 1）。</summary>
    public int? IdentitySeed { get; set; }

    /// <summary>自增增量（为空表示方言默认 1）。</summary>
    public int? IdentityIncrement { get; set; }

    /// <summary>列定义列表。</summary>
    public List<TableDesignColumn> Columns { get; set; } = new();

    /// <summary>主键定义（可为空）。</summary>
    public TableDesignKey? PrimaryKey { get; set; }

    /// <summary>索引列表。</summary>
    public List<TableDesignIndex> Indexes { get; set; } = new();

    /// <summary>外键列表。</summary>
    public List<TableDesignForeignKey> ForeignKeys { get; set; } = new();

    /// <summary>约束列表。</summary>
    public List<TableDesignConstraint> Constraints { get; set; } = new();
}

/// <summary>表设计器列定义。</summary>
public class TableDesignColumn : TableDesignObservable
{
    private string _name = string.Empty;

    public string? OriginalName { get; init; }
    public bool IsExisting => OriginalName is not null;
    internal string? DefaultConstraintName { get; init; }
    internal string? ColumnExtra { get; init; }
    internal string? NativeColumnType { get; init; }
    internal string? OriginalCharacterSet { get; init; }
    internal string? OriginalCollation { get; init; }
    internal bool GeneratedAlways { get; init; }
    public bool CanEditDefault { get; init; } = true;
    public bool CanEditStructure { get; init; } = true;
    public bool CanEditComment { get; init; } = true;
    private string _dataType = string.Empty;
    private long? _maxLength;
    private long? _precision;
    private long? _scale;
    private bool _isNullable = true;
    private bool _isIdentity;
    private string _defaultValue = string.Empty;
    private string _computeExp = string.Empty;
    private bool _isComputedPersisted;
    private string _characterSet = string.Empty;
    private string _collation = string.Empty;
    private int? _identitySeed;
    private int? _identityIncrement;
    private string _comment = string.Empty;
    private int _order;
    private bool _supportsLength = true;
    private bool _supportsPrecision = true;
    private bool _supportsScale = true;

    /// <summary>列名。</summary>
    public string Name { get => _name; set => SetProperty(ref _name, value); }

    /// <summary>数据类型。</summary>
    public string DataType { get => _dataType; set => SetProperty(ref _dataType, value); }

    /// <summary>长度。</summary>
    public long? MaxLength { get => _maxLength; set => SetProperty(ref _maxLength, value); }

    /// <summary>精度。</summary>
    public long? Precision { get => _precision; set => SetProperty(ref _precision, value); }

    /// <summary>小数位。</summary>
    public long? Scale { get => _scale; set => SetProperty(ref _scale, value); }

    /// <summary>是否允许为空。</summary>
    public bool IsNullable { get => _isNullable; set => SetProperty(ref _isNullable, value); }

    /// <summary>是否自增（标识列）。</summary>
    public bool IsIdentity { get => _isIdentity; set => SetProperty(ref _isIdentity, value); }

    /// <summary>默认值。</summary>
    public string DefaultValue { get => _defaultValue; set => SetProperty(ref _defaultValue, value); }

    /// <summary>是否计算列。</summary>
    public bool IsComputed => !string.IsNullOrEmpty(ComputeExp);

    /// <summary>计算表达式。</summary>
    public string ComputeExp
    {
        get => _computeExp;
        set
        {
            if (SetProperty(ref _computeExp, value))
                OnPropertyChanged(nameof(IsComputed));
        }
    }

    /// <summary>计算列是否持久化（SQL Server PERSISTED）。</summary>
    public bool IsComputedPersisted { get => _isComputedPersisted; set => SetProperty(ref _isComputedPersisted, value); }

    /// <summary>列级字符集（MySQL）。原始值由 ColumnExtra 保留，此处为可编辑值。</summary>
    public string CharacterSet { get => _characterSet; set => SetProperty(ref _characterSet, value); }

    /// <summary>列级排序规则。原始值由 Collation 保留，此处为可编辑值。</summary>
    public string Collation { get => _collation; set => SetProperty(ref _collation, value); }

    /// <summary>自增种子（仅新建列可设置）。</summary>
    public int? IdentitySeed { get => _identitySeed; set => SetProperty(ref _identitySeed, value); }

    /// <summary>自增增量（仅新建列可设置）。</summary>
    public int? IdentityIncrement { get => _identityIncrement; set => SetProperty(ref _identityIncrement, value); }

    /// <summary>列注释。</summary>
    public string Comment { get => _comment; set => SetProperty(ref _comment, value); }

    /// <summary>列顺序。</summary>
    public int Order { get => _order; set => SetProperty(ref _order, value); }

    /// <summary>当前数据类型是否使用长度参数（由表设计器按数据库类型规格维护）。</summary>
    public bool SupportsLength { get => _supportsLength; set => SetProperty(ref _supportsLength, value); }

    /// <summary>当前数据类型是否使用精度参数（由表设计器按数据库类型规格维护）。</summary>
    public bool SupportsPrecision { get => _supportsPrecision; set => SetProperty(ref _supportsPrecision, value); }

    /// <summary>当前数据类型是否使用小数位参数（由表设计器按数据库类型规格维护）。</summary>
    public bool SupportsScale { get => _supportsScale; set => SetProperty(ref _supportsScale, value); }

    /// <summary>数据类型下拉候选（由表设计器按当前连接数据库类型填充，仅供界面使用）。</summary>
    public IReadOnlyList<string> DataTypeOptions { get; set; } = Array.Empty<string>();
}

/// <summary>表设计器主键定义。</summary>
public class TableDesignKey : TableDesignObservable
{
    /// <summary>主键名称。</summary>
    private string _name = string.Empty;
    public string Name { get => _name; set => SetProperty(ref _name, value); }

    /// <summary>主键包含的列名。</summary>
    private List<string> _columns = new();

    /// <summary>内联编辑列名时使用的比较规则（由表设计器按方言设置）。</summary>
    public StringComparer NameComparer { get; set; } = StringComparer.OrdinalIgnoreCase;

    public List<string> Columns
    {
        get => _columns;
        set
        {
            _columns = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ColumnsDisplay));
        }
    }

    /// <summary>是否聚集。</summary>
    private bool _clustered = true;
    public bool Clustered { get => _clustered; set => SetProperty(ref _clustered, value); }

    /// <summary>列显示（英文逗号连接，可直接内联编辑）。</summary>
    public string ColumnsDisplay
    {
        get => TableDesignColumnParser.ToDisplay(Columns);
        set => Columns = TableDesignColumnParser.ParseColumns(value, NameComparer);
    }
}

/// <summary>表设计器索引定义。</summary>
public class TableDesignIndex : TableDesignObservable
{
    /// <summary>索引名称。</summary>
    private string _name = string.Empty;
    public string Name { get => _name; set => SetProperty(ref _name, value); }

    /// <summary>是否唯一。</summary>
    private bool _isUnique;
    public bool IsUnique { get => _isUnique; set => SetProperty(ref _isUnique, value); }

    /// <summary>索引类型候选（供界面下拉绑定）。</summary>
    public static readonly string[] IndexTypes = { "NORMAL", "UNIQUE", "BITMAP", "FULLTEXT", "HASH" };

    /// <summary>实例级索引类型候选，便于 XAML 绑定。</summary>
    public string[] IndexTypeOptions => IndexTypes;

    /// <summary>索引类型：NORMAL / UNIQUE / BITMAP / FULLTEXT / HASH（留空表示默认）。</summary>
    private string _indexType = string.Empty;
    public string IndexType { get => _indexType; set => SetProperty(ref _indexType, value); }

    /// <summary>降序列名集合（大小写规则与 NameComparer 一致）。</summary>
    private HashSet<string> _descendingColumns = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> DescendingColumns
    {
        get => _descendingColumns;
        set
        {
            _descendingColumns = value ?? new(StringComparer.OrdinalIgnoreCase);
            OnPropertyChanged();
        }
    }

    /// <summary>INCLUDE 包含列（SQL Server/PostgreSQL/Oracle，不参与键排序）。</summary>
    private List<string> _includedColumns = new();
    public List<string> IncludedColumns
    {
        get => _includedColumns;
        set
        {
            _includedColumns = value ?? new();
            OnPropertyChanged();
            OnPropertyChanged(nameof(IncludedColumnsDisplay));
        }
    }

    /// <summary>包含列显示（逗号分隔，可直接内联编辑）。</summary>
    public string IncludedColumnsDisplay
    {
        get => TableDesignColumnParser.ToDisplay(IncludedColumns);
        set => IncludedColumns = TableDesignColumnParser.ParseColumns(value, NameComparer);
    }

    /// <summary>降序列显示（逗号分隔，可直接内联编辑）。</summary>
    public string DescendingDisplay
    {
        get => TableDesignColumnParser.ToDisplay(DescendingColumns);
        set => DescendingColumns = new HashSet<string>(
            TableDesignColumnParser.ParseColumns(value, NameComparer), NameComparer);
    }

    /// <summary>索引包含的键列名。</summary>
    private List<string> _columns = new();

    /// <summary>内联编辑列名时使用的比较规则（由表设计器按方言设置）。</summary>
    public StringComparer NameComparer { get; set; } = StringComparer.OrdinalIgnoreCase;

    public List<string> Columns
    {
        get => _columns;
        set
        {
            _columns = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ColumnsDisplay));
        }
    }

    /// <summary>列显示（英文逗号连接，可直接内联编辑）。</summary>
    public string ColumnsDisplay
    {
        get => TableDesignColumnParser.ToDisplay(Columns);
        set => Columns = TableDesignColumnParser.ParseColumns(value, NameComparer);
    }
}

/// <summary>表设计器外键定义。</summary>
public class TableDesignForeignKey : TableDesignObservable
{
    /// <summary>外键名称。</summary>
    private string _name = string.Empty;
    public string Name { get => _name; set => SetProperty(ref _name, value); }

    /// <summary>外键列 → 引用列 映射。</summary>
    private List<ForeignKeyMapping> _columns = new();

    /// <summary>内联编辑列映射时使用的比较规则（由表设计器按方言设置）。</summary>
    public StringComparer NameComparer { get; set; } = StringComparer.OrdinalIgnoreCase;

    public List<ForeignKeyMapping> Columns
    {
        get => _columns;
        set
        {
            _columns = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ColumnsDisplay));
        }
    }

    /// <summary>引用表 Schema。</summary>
    private string _referencedSchema = string.Empty;
    public string ReferencedSchema { get => _referencedSchema; set => SetProperty(ref _referencedSchema, value); }

    /// <summary>引用表名。</summary>
    private string _referencedTableName = string.Empty;
    public string ReferencedTableName { get => _referencedTableName; set => SetProperty(ref _referencedTableName, value); }

    /// <summary>更新级联（兼容属性；首选 UpdateAction）。</summary>
    private bool _updateCascade;
    public bool UpdateCascade
    {
        get => _updateCascade;
        set
        {
            if (SetProperty(ref _updateCascade, value))
            {
                if (value) UpdateAction = "CASCADE";
                else if (UpdateAction == "CASCADE") UpdateAction = "NO ACTION";
            }
        }
    }

    /// <summary>删除级联（兼容属性；首选 DeleteAction）。</summary>
    private bool _deleteCascade;
    public bool DeleteCascade
    {
        get => _deleteCascade;
        set
        {
            if (SetProperty(ref _deleteCascade, value))
            {
                if (value) DeleteAction = "CASCADE";
                else if (DeleteAction == "CASCADE") DeleteAction = "NO ACTION";
            }
        }
    }

    /// <summary>ON UPDATE 引用动作：NO ACTION / RESTRICT / CASCADE / SET NULL / SET DEFAULT。</summary>
    private string _updateAction = "NO ACTION";
    public string UpdateAction
    {
        get => _updateAction;
        set
        {
            if (SetProperty(ref _updateAction, NormalizeAction(value)))
            {
                bool cascade = _updateAction == "CASCADE";
                if (_updateCascade != cascade) SetProperty(ref _updateCascade, cascade, nameof(UpdateCascade));
            }
        }
    }

    /// <summary>ON DELETE 引用动作：NO ACTION / RESTRICT / CASCADE / SET NULL / SET DEFAULT。</summary>
    private string _deleteAction = "NO ACTION";
    public string DeleteAction
    {
        get => _deleteAction;
        set
        {
            if (SetProperty(ref _deleteAction, NormalizeAction(value)))
            {
                bool cascade = _deleteAction == "CASCADE";
                if (_deleteCascade != cascade) SetProperty(ref _deleteCascade, cascade, nameof(DeleteCascade));
            }
        }
    }

    /// <summary>可用的引用动作清单（供界面下拉绑定）。</summary>
    public static readonly string[] ReferentialActions = { "NO ACTION", "RESTRICT", "CASCADE", "SET NULL", "SET DEFAULT" };

    /// <summary>实例级动作候选，便于 XAML 绑定。</summary>
    public string[] ActionOptions => ReferentialActions;

    private static string NormalizeAction(string? value)
    {
        string normalized = string.IsNullOrWhiteSpace(value) ? "NO ACTION" : value.Trim().ToUpperInvariant();
        return ReferentialActions.Contains(normalized, StringComparer.Ordinal) ? normalized : "NO ACTION";
    }

    /// <summary>列映射显示（本表列=引用列，可直接内联编辑）。</summary>
    public string ColumnsDisplay
    {
        get => TableDesignColumnParser.ToDisplay(Columns);
        set => Columns = TableDesignColumnParser.ParseMappings(value, NameComparer);
    }

    public void SelectLocalColumns(IEnumerable<string> selectedColumns)
    {
            Columns = selectedColumns.Select(name =>
                Columns.FirstOrDefault(mapping => NameComparer.Equals(mapping.ColumnName, name))
                ?? new ForeignKeyMapping { ColumnName = name, ReferencedColumnName = name }).ToList();
    }
}

/// <summary>外键列映射（本表列 → 引用表列）。</summary>
public class ForeignKeyMapping
{
    /// <summary>本表列名。</summary>
    public string ColumnName { get; set; } = string.Empty;

    /// <summary>引用表列名。</summary>
    public string ReferencedColumnName { get; set; } = string.Empty;
}

/// <summary>表设计器检查约束定义。</summary>
public class TableDesignConstraint : TableDesignObservable
{
    /// <summary>约束名称。</summary>
    private string _name = string.Empty;
    public string Name { get => _name; set => SetProperty(ref _name, value); }

    /// <summary>约束表达式（Check 定义）。</summary>
    private string _definition = string.Empty;
    public string Definition { get => _definition; set => SetProperty(ref _definition, value); }
}

/// <summary>表分区只读展示项。</summary>
public class TablePartitionItem
{
    public string Name { get; set; } = string.Empty;
    public string HighValue { get; set; } = string.Empty;
    public string Tablespace { get; set; } = string.Empty;
    public int Order { get; set; }
}
