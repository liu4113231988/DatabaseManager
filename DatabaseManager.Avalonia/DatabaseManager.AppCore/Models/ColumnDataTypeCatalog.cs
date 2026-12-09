using System;
using System.Collections.Generic;
using System.Linq;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;

namespace DatabaseManager.AppCore.Models;

/// <summary>
/// 列数据类型候选与参数能力。
/// 候选和参数规则复用 DatabaseInterpreter 的 <see cref="DataTypeSpecification"/> 配置，保持与各方言一致。
/// </summary>
public static class ColumnDataTypeCatalog
{
    /// <summary>按数据库类型获取表设计器可选类型（过滤数组等内部类型，保留配置顺序）。</summary>
    public static IReadOnlyList<string> GetTypeNames(DatabaseType databaseType)
    {
        return DataTypeManager.GetDataTypeSpecifications(databaseType)
            .Select(item => item.Name)
            .Where(IsDesignerType)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>按数据库类型获取类型规格字典（不区分大小写）。</summary>
    public static Dictionary<string, DataTypeSpecification> GetSpecifications(DatabaseType databaseType)
    {
        var specifications = new Dictionary<string, DataTypeSpecification>(StringComparer.OrdinalIgnoreCase);

        foreach (var specification in DataTypeManager.GetDataTypeSpecifications(databaseType))
        {
            if (IsDesignerType(specification.Name))
            {
                specifications.TryAdd(specification.Name, specification);
            }
        }

        return specifications;
    }

    /// <summary>仅同步长度/精度/小数位的可用性，不改写已有取值（用于加载已有表结构）。</summary>
    public static void ConfigureCapabilities(TableDesignColumn column, DataTypeSpecification? specification)
    {
        if (specification is null)
        {
            column.SupportsLength = true;
            column.SupportsPrecision = true;
            column.SupportsScale = true;
            return;
        }

        string[] args = SplitArgs(specification.Args);
        column.SupportsLength = args.Contains("length", StringComparer.OrdinalIgnoreCase);
        column.SupportsPrecision = args.Contains("precision", StringComparer.OrdinalIgnoreCase)
            || args.Contains("dayScale", StringComparer.OrdinalIgnoreCase);
        column.SupportsScale = args.Contains("scale", StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 用户切换类型后同步参数能力：清空不适用参数，并为缺失的适用参数回填规格默认值。
    /// 自定义类型（specification 为空）保持原值不动。
    /// </summary>
    public static void ApplyType(TableDesignColumn column, DataTypeSpecification? specification)
    {
        ConfigureCapabilities(column, specification);
        if (specification is null)
            return;

        if (!column.SupportsLength)
            column.MaxLength = null;
        if (!column.SupportsPrecision)
            column.Precision = null;
        if (!column.SupportsScale)
            column.Scale = null;

        var defaults = GetDefaults(specification);

        if (column.SupportsLength && column.MaxLength is null)
        {
            long fallback = defaults.TryGetValue("length", out long lengthDefault) ? lengthDefault : 100;
            column.MaxLength = Clamp(specification, "length", fallback);
        }

        if (column.SupportsPrecision && column.Precision is null)
        {
            if (defaults.TryGetValue("precision", out long precisionDefault))
            {
                column.Precision = Clamp(specification, "precision", precisionDefault);
            }
            else if (defaults.TryGetValue("dayScale", out long dayScaleDefault))
            {
                column.Precision = Clamp(specification, "dayScale", dayScaleDefault);
            }
        }

        if (column.SupportsScale && column.Scale is null && defaults.TryGetValue("scale", out long scaleDefault))
        {
            column.Scale = Clamp(specification, "scale", scaleDefault);
        }
    }

    /// <summary>
    /// 将用户直接输入的 <c>varchar(50)</c> / <c>numeric(10,3)</c> 规范化为类型名 + 参数字段，
    /// 避免后续 ParseDataType 再次拼接长度导致重复括号。仅处理已知规格；自定义类型保持原样。
    /// </summary>
    public static bool TryNormalizeInputType(
        string? input,
        IReadOnlyDictionary<string, DataTypeSpecification> specifications,
        out string normalizedType,
        out long? maxLength,
        out long? precision,
        out long? scale)
    {
        normalizedType = input ?? string.Empty;
        maxLength = precision = scale = null;

        string text = input?.Trim() ?? string.Empty;
        int open = text.IndexOf('(');
        int close = text.LastIndexOf(')');
        if (open <= 0 || close <= open)
            return false;

        string baseName = text[..open].Trim();
        if (!specifications.TryGetValue(baseName, out var specification))
            return false;

        string[] arguments = SplitArgs(specification.Args);
        string[] values = text[(open + 1)..close]
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (values.Length == 0 || values.Length > arguments.Length)
            return false;

        for (int i = 0; i < arguments.Length && i < values.Length; i++)
        {
            if (!long.TryParse(values[i], out long value))
                continue;

            switch (arguments[i].ToLowerInvariant())
            {
                case "length":
                    maxLength = value;
                    break;
                case "precision":
                case "dayscale":
                    precision = value;
                    break;
                case "scale":
                    scale = value;
                    break;
            }
        }

        normalizedType = baseName;
        return true;
    }

    private static string[] SplitArgs(string? args)
    {
        return string.IsNullOrWhiteSpace(args)
            ? Array.Empty<string>()
            : args.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static Dictionary<string, long> GetDefaults(DataTypeSpecification specification)
    {
        var defaults = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        string[] args = SplitArgs(specification.Args);

        if (!string.IsNullOrWhiteSpace(specification.Default))
        {
            string[] values = specification.Default.Split(',', StringSplitOptions.TrimEntries);
            for (int i = 0; i < args.Length && i < values.Length; i++)
            {
                if (long.TryParse(values[i], out long value))
                {
                    defaults[args[i]] = value;
                }
            }
        }

        // DisplayDefault 主要用于长度型类型（如 SQL Server nvarchar 默认 50）。
        if (args.Length == 1 && long.TryParse(specification.DisplayDefault, out long displayDefault))
        {
            defaults[args[0]] = displayDefault;
        }

        return defaults;
    }

    private static long Clamp(DataTypeSpecification specification, string argument, long value)
    {
        ArgumentRange? range = DataTypeManager.GetArgumentRange(specification, argument);
        if (!range.HasValue)
            return value;

        int min = range.Value.Min;
        int max = range.Value.Max < min ? min : range.Value.Max;
        return Math.Clamp(value, min, max);
    }

    private static bool IsDesignerType(string? name)
    {
        return !string.IsNullOrWhiteSpace(name)
            && name.IndexOf('[') < 0
            && name.IndexOf(']') < 0;
    }
}
