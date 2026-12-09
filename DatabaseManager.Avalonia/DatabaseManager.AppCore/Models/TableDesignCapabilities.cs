using System;
using DatabaseInterpreter.Model;

namespace DatabaseManager.AppCore.Models;

/// <summary>
/// 表设计器按方言统一的能力判定。供服务层脚本生成与界面层可编辑状态共用，避免能力不一致。
/// </summary>
public static class TableDesignCapabilities
{
    /// <summary>是否支持修改表/列注释。</summary>
    public static bool SupportsComment(DatabaseType databaseType)
        => databaseType is DatabaseType.SqlServer
            or DatabaseType.MySql
            or DatabaseType.Oracle
            or DatabaseType.Postgres
            or DatabaseType.KingbaseES;

    /// <summary>是否支持直接重命名现有主键约束。</summary>
    public static bool SupportsPrimaryKeyRename(DatabaseType databaseType)
        => databaseType is DatabaseType.Postgres or DatabaseType.KingbaseES or DatabaseType.Oracle;

    /// <summary>
    /// 对象名称比较规则：PostgreSQL/KingbaseES/Oracle 区分大小写，其余方言按不区分大小写处理。
    /// </summary>
    public static StringComparer NameComparer(DatabaseType databaseType)
        => databaseType is DatabaseType.Postgres or DatabaseType.KingbaseES or DatabaseType.Oracle
            ? StringComparer.Ordinal
            : StringComparer.OrdinalIgnoreCase;
}
