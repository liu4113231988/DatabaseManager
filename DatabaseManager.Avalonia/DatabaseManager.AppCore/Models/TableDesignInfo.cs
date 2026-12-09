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
    internal string? CharacterSet { get; init; }
    internal string? Collation { get; init; }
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

    /// <summary>索引包含的列名。</summary>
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

    /// <summary>更新级联。</summary>
    private bool _updateCascade;
    public bool UpdateCascade { get => _updateCascade; set => SetProperty(ref _updateCascade, value); }

    /// <summary>删除级联。</summary>
    private bool _deleteCascade;
    public bool DeleteCascade { get => _deleteCascade; set => SetProperty(ref _deleteCascade, value); }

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
