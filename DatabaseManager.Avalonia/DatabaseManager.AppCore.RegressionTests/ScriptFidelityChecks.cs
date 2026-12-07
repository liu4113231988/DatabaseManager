using DatabaseConverter.Core;
using DatabaseConverter.Model;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;

/// <summary>
/// 回归检查：脚本级翻译不能残留源方言语法，也不能因为类型写法差异而放弃转换。
/// 覆盖两类历史缺陷：
/// 1. 表达式型列（函数调用、算术运算）漏转引用符，生成 `concat(`a`.`name`, 'x')` 这类目标库执行不了的 SQL；
/// 2. PostgreSQL 把精度写在多词类型中间（timestamp(3) without time zone），被整体当作类型名而找不到映射。
/// </summary>
internal static class ScriptFidelityChecks
{
    public static void Run()
    {
        CheckMySqlExpressionQuoting();
        CheckPostgresPrecisionTypes();

        Console.WriteLine("Script fidelity checks passed: no leaked quotation chars, PostgreSQL precision types resolve.");
    }

    /// <summary>MySQL 源的表达式列必须换成目标方言引用符（或按目标方言去引号），否则目标库直接语法错误。</summary>
    private static void CheckMySqlExpressionQuoting()
    {
        const string view = """
            CREATE VIEW `v_acc` AS
            select concat(`a`.`name`, 'x') AS `nm`, `a`.`amount` + 1 AS `amt`
            from `acc` `a`
            """;

        string toSqlServer = Translate(DatabaseType.MySql, DatabaseType.SqlServer, view);

        Assert(!toSqlServer.Contains('`'), "MySQL→SqlServer 视图残留反引号：" + toSqlServer);
        Assert(toSqlServer.Contains("[a].[name]", StringComparison.Ordinal),
            "MySQL→SqlServer 的函数参数应使用方括号引用：" + toSqlServer);
        Assert(toSqlServer.Contains("[a].[amount] + 1", StringComparison.Ordinal),
            "MySQL→SqlServer 的算术表达式应使用方括号引用：" + toSqlServer);

        string toPostgres = Translate(DatabaseType.MySql, DatabaseType.Postgres, view);

        Assert(!toPostgres.Contains('`'), "MySQL→Postgres 视图残留反引号：" + toPostgres);
        Assert(toPostgres.Contains("\"a\".\"name\"", StringComparison.Ordinal),
            "MySQL→Postgres 的函数参数应使用双引号引用：" + toPostgres);

        string toOracle = Translate(DatabaseType.MySql, DatabaseType.Oracle, view);

        Assert(!toOracle.Contains('`'), "MySQL→Oracle 视图残留反引号：" + toOracle);

        // SQLite 不使用引用符（SupportQuotationChar = false），应去掉反引号而不是原样保留。
        string toSqlite = Translate(DatabaseType.MySql, DatabaseType.Sqlite, view);

        Assert(!toSqlite.Contains('`'), "MySQL→Sqlite 视图应去掉反引号：" + toSqlite);
        Assert(toSqlite.Contains("a.name", StringComparison.Ordinal),
            "MySQL→Sqlite 的标识符应保持可用：" + toSqlite);
    }

    /// <summary>PostgreSQL 的多词类型带精度时仍须命中映射，不能因为字符串拼接差异被拒绝。</summary>
    private static void CheckPostgresPrecisionTypes()
    {
        const string view = """
            CREATE OR REPLACE VIEW public.v_acc AS
            SELECT (a.created)::timestamp(3) without time zone AS created,
                   (a.updated)::timestamp(6) with time zone AS updated
            FROM public.acc a
            """;

        string toSqlServer = Translate(DatabaseType.Postgres, DatabaseType.SqlServer, view);

        Assert(toSqlServer.Contains("datetime2", StringComparison.OrdinalIgnoreCase),
            "PostgreSQL timestamp(3) without time zone 应映射为 datetime2：" + toSqlServer);
        Assert(toSqlServer.Contains("datetimeoffset", StringComparison.OrdinalIgnoreCase),
            "PostgreSQL timestamp with time zone 应映射为 datetimeoffset：" + toSqlServer);

        string toMySql = Translate(DatabaseType.Postgres, DatabaseType.MySql, view);

        Assert(toMySql.Contains("datetime", StringComparison.OrdinalIgnoreCase),
            "PostgreSQL timestamp 应映射为 MySQL datetime：" + toMySql);

        string toOracle = Translate(DatabaseType.Postgres, DatabaseType.Oracle, view);

        Assert(toOracle.Contains("timestamp", StringComparison.OrdinalIgnoreCase),
            "PostgreSQL timestamp 应映射为 Oracle timestamp：" + toOracle);
    }

    private static string Translate(DatabaseType sourceType, DatabaseType targetType, string definition)
    {
        var source = DbInterpreterHelper.GetDbInterpreter(sourceType, new ConnectionInfo(), new DbInterpreterOption());
        var target = DbInterpreterHelper.GetDbInterpreter(targetType, new ConnectionInfo(), new DbInterpreterOption
        {
            ScriptOutputMode = GenerateScriptOutputMode.WriteToString,
        });
        var option = new DbConverterOption { OutputRemindInformation = false, ContinueWhenErrorOccurs = true };

        var view = new View { Definition = definition, Name = "v_acc", Schema = "public" };

        new ScriptTranslator<View>(source, target, new[] { view }) { Option = option, AutoMakeupSchemaName = false }.Translate();

        return view.Definition ?? string.Empty;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
