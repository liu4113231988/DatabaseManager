using CommunityToolkit.Mvvm.ComponentModel;
using System.Collections.Generic;
using System.Linq;
using DatabaseInterpreter.Model;
using DatabaseInterpreter.Utility;

namespace DatabaseManager.AppCore.Models;

/// <summary>
/// Schema 预览结果（阶段 4 剩余项）。
/// 对应原 WinForms <c>frmSchemaPreviewer</c>：转换前预览目标 Schema 结构，允许编辑列定义后执行转换。
/// </summary>
public class ConvertPreviewResult
{
    /// <summary>是否成功。</summary>
    public bool IsSuccess { get; set; }

    /// <summary>结果消息。</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>是否已取消。</summary>
    public bool IsCanceled { get; set; }

    /// <summary>结果类型。</summary>
    public ConvertResultType ResultType { get; set; } = ConvertResultType.Information;

    /// <summary>转换翻译后的目标 Schema 结构（供预览/编辑）。</summary>
    public SchemaInfo? TranslatedSchemaInfo { get; set; }

    /// <summary>生成时的只读目标 SQL 快照，不执行。</summary>
    public string TargetSql { get; set; } = string.Empty;

    /// <summary>只读预检警告。无警告不代表 SQL 已执行验证。</summary>
    public string TargetPreflightSummary { get; set; } = string.Empty;

    /// <summary>预览过程日志。</summary>
    public List<string> Logs { get; } = new();
}

/// <summary>
/// Schema 映射加载结果（对应原 WinForms <c>frmSchemaMapping</c>）。
/// </summary>
public class SchemaMappingLoadResult
{
    /// <summary>是否成功。</summary>
    public bool IsSuccess { get; set; }

    /// <summary>消息。</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>源库 Schema 列表。</summary>
    public List<string> SourceSchemas { get; set; } = new();

    /// <summary>目标库 Schema 列表。</summary>
    public List<string> TargetSchemas { get; set; } = new();

    /// <summary>当前映射（含自动映射结果）。</summary>
    public List<SchemaMappingInfo> Mappings { get; set; } = new();
}

/// <summary>
/// Schema 预览列定义（UI 可编辑的列信息）。
/// 对应 <c>frmSchemaPreviewer</c> 的列网格行：列名 / 目标数据类型 / 长度 / 精度 / 小数位 / 默认值 / 当前内容最大长度。
/// </summary>
public partial class SchemaPreviewColumn : ObservableObject
{
    public string Name { get; init; } = string.Empty;

    [ObservableProperty]
    private string _dataType = string.Empty;

    // Preserve invalid text until validation. Nullable numeric grid bindings can keep the
    // previous property value after parse errors, which would otherwise execute a stale edit.
    [ObservableProperty]
    private string _maxLengthText = string.Empty;

    [ObservableProperty]
    private string _precisionText = string.Empty;

    [ObservableProperty]
    private string _scaleText = string.Empty;

    [ObservableProperty]
    private string _defaultValue = string.Empty;

    internal TableColumn SourceColumn { get; init; } = null!;

    public string? TypeEditRestriction => SourceColumn is not { } column ? null
        : DataTypeHelper.IsUserDefinedType(column) ? "自定义类型不能在转换预览中改写。"
        : column.IsComputed || column.IsGeneratedAlways ? "生成列的类型及参数不能在转换预览中改写。"
        : null;

    public string? DefaultEditRestriction => SourceColumn is { } column &&
        (column.IsIdentity || column.IsGeneratedAlways || column.IsComputed)
        ? "标识列或生成列的默认值不能在转换预览中修改。" : null;
}

/// <summary>
/// Schema 预览表节点（UI 友好）。
/// </summary>
public class SchemaPreviewTable
{
    /// <summary>表 Schema。</summary>
    public string Schema { get; set; } = string.Empty;

    /// <summary>表名。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>展示名。</summary>
    public string DisplayName => string.IsNullOrEmpty(Schema) ? Name : $"{Schema}.{Name}";

    /// <summary>该表的列集合（可编辑）。</summary>
    public List<SchemaPreviewColumn> Columns { get; set; } = new();

    /// <summary>列数。</summary>
    public int ColumnCount => Columns.Count;

    /// <summary>列名列表（用于下拉选择/展示）。</summary>
    public List<string> ColumnNames => Columns.Select(c => c.Name).ToList();
}

/// <summary>
/// 列映射项（对应 <c>DataImportColumnMapping</c> / <c>ForeignKeyColumn</c> 的 UI 友好封装）。
/// </summary>
public class ColumnMappingItem
{
    /// <summary>本表列名。</summary>
    public string SourceColumn { get; set; } = string.Empty;

    /// <summary>目标/引用表列名。</summary>
    public string TargetColumn { get; set; } = string.Empty;
}
