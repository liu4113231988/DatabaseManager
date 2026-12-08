using DatabaseInterpreter.Model;

namespace DatabaseManager.AppCore.Models;

/// <summary>源对象身份；触发器按所属对象区分，PostgreSQL 例程按参数签名区分。</summary>
public sealed record ConvertObjectKey(DatabaseObjectType Kind, string Schema, string Name,
    string Parent = "", string Signature = "")
{
    public string DisplayName => string.Concat(
        string.IsNullOrEmpty(Schema) ? "" : Schema + ".",
        string.IsNullOrEmpty(Parent) ? "" : Parent + ".", Name,
        Kind is DatabaseObjectType.Function or DatabaseObjectType.Procedure && Signature.Length > 0 ? "(" + Signature + ")" : "");

    internal static ConvertObjectKey From(DatabaseObjectType kind, DatabaseObject value) => new(
        kind, value.Schema ?? "", value.Name,
        (value as TableTrigger)?.TableName ?? "", (value as ScriptDbObject)?.IdentitySignature ?? "");
}

/// <summary>Objects == null 表示选中类型的所有对象；空集合表示一个都不选。</summary>
public sealed record ConvertObjectSelection(DatabaseObjectType Types, IReadOnlySet<ConvertObjectKey>? Objects)
{
    public const DatabaseObjectType Supported = DatabaseObjectType.Table | DatabaseObjectType.View |
        DatabaseObjectType.Procedure | DatabaseObjectType.Function | DatabaseObjectType.Trigger |
        DatabaseObjectType.Sequence | DatabaseObjectType.Type;
}
