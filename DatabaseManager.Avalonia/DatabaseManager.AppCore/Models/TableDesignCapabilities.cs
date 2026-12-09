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
    /// 是否允许在分区页编辑 DDL 脚本并显式提交执行。
    /// SQLite 无分区 ALTER 语法；其余方言支持用户编辑脚本后由数据库执行。
    /// </summary>
    public static bool SupportsPartitionAlter(DatabaseType databaseType)
        => databaseType is not DatabaseType.Sqlite and not DatabaseType.Unknown;

    /// <summary>是否支持列级字符集/排序规则编辑（MySQL 与 MariaDB 风格方言）。</summary>
    public static bool SupportsColumnCharset(DatabaseType databaseType)
        => databaseType == DatabaseType.MySql;

    /// <summary>
    /// 对象名称比较规则：PostgreSQL/KingbaseES/Oracle 区分大小写，其余方言按不区分大小写处理。
    /// </summary>
    public static StringComparer NameComparer(DatabaseType databaseType)
        => databaseType is DatabaseType.Postgres or DatabaseType.KingbaseES or DatabaseType.Oracle
            ? StringComparer.Ordinal
            : StringComparer.OrdinalIgnoreCase;
}
