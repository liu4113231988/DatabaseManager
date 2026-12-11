using DatabaseInterpreter.Model;

namespace DatabaseManager.AppCore.Models;

/// <summary>
/// 数据库转换选项。对应 <c>DatabaseConverter</c> 的 <c>DbConverterOption</c> 关键配置。
/// </summary>
public class ConvertOptions
{
    /// <summary>是否在目标服务器上执行生成的脚本。</summary>
    public bool ExecuteScriptOnTargetServer { get; set; } = true;

    /// <summary>是否使用事务包裹目标端脚本执行。</summary>
    public bool UseTransaction { get; set; }

    /// <summary>是否使用 BulkCopy 批量迁移数据（MySql/SqlServer/Postgres/Oracle/Sqlite 支持，其他类型自动回退逐行插入）。</summary>
    public bool BulkCopy { get; set; }

    /// <summary>脚本对象出错时是否继续。</summary>
    public bool ContinueWhenErrorOccurs { get; set; }

    /// <summary>目标端不存在 Schema 时是否创建。</summary>
    public bool CreateSchemaIfNotExists { get; set; }

    /// <summary>是否将 Nchar/Nvarchar 转为双字符宽度的 Char/Varchar。</summary>
    public bool NcharToDoubleChar { get; set; } = true;

    /// <summary>是否在预览后执行转换。</summary>
    public bool NeedPreview { get; set; }

    /// <summary>
    /// 转换后的数据校验模式。默认不校验，避免影响既有调用方的耗时；
    /// 交互式转换可在界面上开启。
    /// </summary>
    public ConvertVerifyMode VerifyMode { get; set; } = ConvertVerifyMode.None;

    /// <summary>明确选中的源 Schema；空字符串表示无独立 Schema，null 表示高级映射范围。</summary>
    public string? SourceSchema { get; set; }

    /// <summary>明确选中的目标 Schema；空字符串表示无独立 Schema，null 表示高级映射范围。</summary>
    public string? TargetSchema { get; set; }

    /// <summary>Schema 映射（源 Schema → 目标 Schema）。</summary>
    public List<SchemaMappingInfo> SchemaMappings { get; set; } = new();

    /// <summary>源对象白名单。未设置时沿用原转换范围。</summary>
    public ConvertObjectSelection? ObjectSelection { get; set; }
}

/// <summary>转换后校验模式。</summary>
public enum ConvertVerifyMode
{
    /// <summary>不校验。</summary>
    None = 0,

    /// <summary>只比较源/目标表行数。</summary>
    RowCount = 1,

    /// <summary>比较行数，并逐行计算与数据库方言无关的内容校验和。</summary>
    Checksum = 2,
}

/// <summary>单张表的转换后校验结果。</summary>
public class ConvertTableVerification
{
    /// <summary>源表名（含 Schema）。</summary>
    public string SourceTable { get; set; } = string.Empty;

    /// <summary>目标表名（含 Schema）。</summary>
    public string TargetTable { get; set; } = string.Empty;

    /// <summary>源表行数。</summary>
    public long SourceRows { get; set; } = -1;

    /// <summary>目标表行数。</summary>
    public long TargetRows { get; set; } = -1;

    /// <summary>是否完成校验且一致。</summary>
    public bool IsVerified { get; set; }

    /// <summary>是否因无可比较列或类型不受支持而跳过校验。</summary>
    public bool IsSkipped { get; set; }

    /// <summary>读取或比较失败，未能得出一致或不一致的结论。</summary>
    public bool CheckFailed { get; set; }

    /// <summary>校验说明（不一致时会给出第一处差异）。</summary>
    public string Message { get; set; } = string.Empty;
}

/// <summary>
/// 数据库转换结果（AppCore 层 UI 无关模型）。
/// </summary>
public class ConvertResult
{
    /// <summary>结果类型：信息 / 警告 / 错误。</summary>
    public ConvertResultType ResultType { get; set; } = ConvertResultType.Information;

    /// <summary>结果消息（成功/失败描述）。</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>是否已取消。</summary>
    public bool IsCanceled { get; set; }

    /// <summary>旧预览已失效，必须重新生成后才可执行。</summary>
    public bool RequiresNewPreview { get; set; }

    /// <summary>转换过程中产生的反馈日志（供 UI 展示）。</summary>
    public List<string> Logs { get; } = new();

    /// <summary>转换后的逐表校验结果（未开启校验时为空）。</summary>
    public List<ConvertTableVerification> TableVerifications { get; } = new();

    /// <summary>转换模式。</summary>
    public string Mode { get; set; } = string.Empty;
}

/// <summary>转换结果类型。</summary>
public enum ConvertResultType
{
    Information = 0,
    Warning = 1,
    Error = 2,
}

/// <summary>转换模式。</summary>
public static class ConvertMode
{
    public const string Schema = "Schema";
    public const string Data = "Data";
    public const string SchemaAndData = "SchemaAndData";
}
