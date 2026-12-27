using System.Text.RegularExpressions;
using DatabaseConverter.Core;
using DatabaseConverter.Model;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;

/// <summary>
/// 回归检查：SQL Server → PostgreSQL 的例程/触发器脚本翻译后，不得残留 T-SQL 的 @ / @@，
/// 否则目标库执行会报语法错误（如 PostgreSQL 42601 在 "@" 或附近）。
/// </summary>
internal static class TranslationChecks
{
    public static void Run()
    {
        AssertNoAt("fn_params", "Function", @"
CREATE FUNCTION [dbo].[fn_add](@a INT, @b INT)
RETURNS INT
AS
BEGIN
    DECLARE @c INT;
    SET @c = @a + @b;
    RETURN @c;
END");

        // 无等价语义时不能用 0 伪造结果。
        AssertRejected("@@TRANCOUNT", @"
CREATE PROCEDURE [dbo].[sp_tran]
AS
BEGIN
    IF @@TRANCOUNT > 0
    BEGIN
        PRINT 'in tran';
    END
END");

        AssertRejected("cursor", @"
CREATE PROCEDURE [dbo].[sp_cursor]
AS
BEGIN
    DECLARE @id INT;
    DECLARE cur CURSOR FOR SELECT Id FROM dbo.t;
    OPEN cur;
    FETCH NEXT FROM cur INTO @id;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        PRINT @id;
        FETCH NEXT FROM cur INTO @id;
    END
    CLOSE cur;
    DEALLOCATE cur;
END");

        // 触发器正文不能使用 T-SQL 的 inserted/deleted 伪表：行级触发器无法表达整批行，
        // 这里改用不含伪表的正文，只验证 @ 变量的清理。
        AssertNoAt("trg_var", "TableTrigger", @"
CREATE TRIGGER [dbo].[trg_t] ON [dbo].[t] AFTER INSERT
AS
BEGIN
    DECLARE @x INT;
    SET @x = 1;
    PRINT @x;
END");

        // 字符串字面量中的 @ 必须原样保留（例如邮箱）。
        string quoted = Translate("Procedure", @"
CREATE PROCEDURE [dbo].[sp_mail]
AS
BEGIN
    PRINT 'contact: a@b.com';
END");
        Assert(quoted.Contains("a@b.com"), "字符串字面量中的 @ 不应被改写。");

        CheckPostgresRoutineAssignments();
        CheckNestedCastArguments();
        CheckParameterDefaults();
        CheckExceptionConditions();
        CheckSetOperationsAndRowLimits();

        Console.WriteLine("Translation checks passed: no residual T-SQL @/@@ after SqlServer→Postgres.");
    }

    private static void CheckPostgresRoutineAssignments()
    {
        string definition = Translate("Function", """
            CREATE FUNCTION dbo.Foo(@v_model VARCHAR(20), @v_zy NVARCHAR(20), @v_begt VARCHAR(30), @v_endt VARCHAR(30))
            RETURNS VARCHAR(500)
            AS
            BEGIN
                DECLARE @zs INT, @wc INT;
                DECLARE @rate DECIMAL(5,2);
                DECLARE @begt DATETIME;
                DECLARE @endt DATETIME;
                DECLARE @ret NCHAR(500);
                SET @begt = CONVERT(DATETIME,@v_begt,102);
                SET @endt = CONVERT(DATETIME,@v_endt,102);
                IF @v_model = 'mml'
                BEGIN
                    SELECT @zs = COUNT(*) FROM mml WHERE cqtime>=@begt AND cqtime<@endt;
                    IF @v_zy = N'汇总'
                        SELECT @wc = COUNT(*) FROM mml WHERE cqtime>=@begt AND cqtime<@endt AND mmlsta=8;
                    ELSE
                        SELECT @wc = COUNT(*) FROM mml WHERE zy=@v_zy AND cqtime>=@begt AND cqtime<@endt AND mmlsta=8;
                    SET @rate = CAST(CAST(@wc AS FLOAT)*100/CAST(@zs AS FLOAT) AS DECIMAL(5,2));
                    SET @ret = 'update opmmlzy set zs='+CAST(@zs AS VARCHAR)+',wc='+CAST(@wc AS VARCHAR)+',rate='+CAST(@rate AS VARCHAR);
                END
                RETURN @ret;
            END
            """, remind: true);
        if (Environment.GetEnvironmentVariable("DBM_TEST_TRANSLATION_OUTPUT") == "1")
            Console.WriteLine(definition);
        Assert(!Regex.IsMatch(definition, @"\b(?:datetime|nchar|convert)\b", RegexOptions.IgnoreCase),
            "PostgreSQL 例程中不能残留 SQL Server 类型或 CONVERT：" + definition);
        Assert(!definition.Contains("RAISE INFO", StringComparison.OrdinalIgnoreCase), "声明不是运行时日志。");
        Assert(Regex.Matches(definition, @"\bDECLARE\b", RegexOptions.IgnoreCase).Count == 1,
            "例程必须只有一个 DECLARE 区块：" + definition);
        Assert(Regex.Matches(definition, @"\bAND\b", RegexOptions.IgnoreCase).Count >= 6, "AND 必须保留词法边界：" + definition);
        Assert(definition.Contains("||"), "字符串拼接应使用 ||：" + definition);
        Assert(!Regex.IsMatch(definition, @"SELECT\s+V_\w+\s*=\s*COUNT", RegexOptions.IgnoreCase),
            "SELECT 变量赋值不能被输出为布尔比较：" + definition);
        Assert(definition.Contains("regexp_replace", StringComparison.OrdinalIgnoreCase),
            "CONVERT 日期样式 102 必须保留。");
        Assert(definition.Contains("ELSE", StringComparison.OrdinalIgnoreCase),
            "没有 BEGIN/END 的 ELSE 分支也必须生成。");
        Assert(definition.Contains("__dbm_assignment_row.value_0", StringComparison.OrdinalIgnoreCase),
            "查询结果应在循环体内赋值，而非直接用作循环变量。");
    }

    private static void CheckNestedCastArguments()
    {
        string view = Translate("View", """
            CREATE VIEW dbo.CastView AS
            SELECT CAST(CAST(1 AS float)*100/CAST(3 AS float)as decimal(5,2)) AS Rate;
            """);
        string definition = Translate("Function", """
            CREATE FUNCTION dbo.NestedCast(@wc INT, @zs INT)
            RETURNS DECIMAL(5,2)
            AS
            BEGIN
                RETURN CAST(CAST(@wc AS float)*100/CAST(@zs AS float)
                    AS
                    decimal(5,2));
            END
            """);
        if (Environment.GetEnvironmentVariable("DBM_TEST_TRANSLATION_OUTPUT") == "1")
            Console.WriteLine(definition);
        Assert(Regex.IsMatch(definition,
            @"CAST\s*\(\s*CAST\s*\(V_wc\s+AS\s+double precision\)\s*\*\s*100\s*/\s*CAST\s*\(V_zs\s+AS\s+double precision\)\s+AS\s+numeric\(5,\s*2\)\)",
            RegexOptions.IgnoreCase), "嵌套 CAST 必须保留两次浮点转换以及外层的精度：" + definition);
        string procedure = Translate("Procedure", """
            CREATE PROCEDURE dbo.CastProcedure
            AS
            BEGIN
                DECLARE @rate DECIMAL(5,2);
                SET @rate = CAST(CAST(1 AS float)*100/CAST(3 AS float)as decimal(5,2));
            END
            """);
        foreach (string sql in new[] { view, procedure })
        {
            Assert(Regex.IsMatch(sql,
                @"CAST\s*\(\s*CAST\s*\(1\s+AS\s+double precision\)\s*\*\s*100\s*/\s*CAST\s*\(3\s+AS\s+double precision\)\s+AS\s+numeric\(5,\s*2\)\)",
                RegexOptions.IgnoreCase), "视图和存储过程也必须保留嵌套 CAST：" + sql);
            if (Environment.GetEnvironmentVariable("DBM_TEST_TRANSLATION_OUTPUT") == "1")
                Console.WriteLine(sql);
        }

        // Ignore nested AS; line breaks and tabs are valid keyword boundaries.
        var formula = new FunctionFormula("CAST(CAST(@value AS float)\nas\tdecimal(5,2))");
        Assert(formula.GetArgs(" AS ").SequenceEqual(new[] { "CAST(@value AS float)", "decimal(5,2)" }),
            "只应在外层 AS 分割 CAST 参数。");

        formula = new FunctionFormula("CAST(COALESCE([name AS )], 'it''s AS (') /* inner /* AS */ AS */ AS decimal(5,2))");
        Assert(formula.GetArgs(" AS ").SequenceEqual(new[]
            { "COALESCE([name AS )], 'it''s AS (') /* inner /* AS */ AS */", "decimal(5,2)" }),
            "标识符、字面量与注释里的 AS 不是分隔符。");
    }

    /// <summary>
    /// 参数默认值属于调用契约：能表达的目标必须正确输出（Oracle 源的 DEFAULT 关键字不能重复），
    /// MySQL 没有参数默认值语法，必须显式拒绝而不是静默丢弃。
    /// </summary>
    private static void CheckParameterDefaults()
    {
        const string oracleSource = """
            CREATE OR REPLACE FUNCTION f_disc(p_amount NUMBER DEFAULT 100, p_label VARCHAR2 DEFAULT 'x') RETURN NUMBER IS
            BEGIN
              RETURN p_amount * 0.1;
            END;
            """;

        string toSqlServer = Translate<Function>(DatabaseType.Oracle, DatabaseType.SqlServer, oracleSource);
        Assert(Regex.IsMatch(toSqlServer, @"p_amount[^\r\n]*=100\b"),
            "Oracle 源默认值转 SQL Server 只输出 =值：" + toSqlServer);
        Assert(Regex.IsMatch(toSqlServer, @"p_label[^\r\n]*='x'"),
            "Oracle 源字符串默认值要保留：" + toSqlServer);
        Assert(!toSqlServer.Contains("DEFAULT", StringComparison.OrdinalIgnoreCase),
            "SQL Server 参数默认值不能带 DEFAULT 关键字：" + toSqlServer);

        string toPostgres = Translate<Function>(DatabaseType.Oracle, DatabaseType.Postgres, oracleSource);
        Assert(Regex.IsMatch(toPostgres, @"p_amount\s+numeric\s+DEFAULT 100\b"),
            "Oracle→PostgreSQL 参数默认值只出现一次 DEFAULT：" + toPostgres);
        Assert(Regex.IsMatch(toPostgres, @"p_label\s+character varying\(\d+\)\s+DEFAULT 'x'"),
            "Oracle→PostgreSQL 字符串默认值：" + toPostgres);
        Assert(!toPostgres.Contains("DEFAULT DEFAULT", StringComparison.OrdinalIgnoreCase),
            "DEFAULT 关键字不能重复：" + toPostgres);

        AssertRejected<Function>(DatabaseType.Oracle, DatabaseType.MySql, oracleSource, "default values");

        const string tsqlSource = """
            CREATE FUNCTION f_disc(@p_amount numeric(18,2) = 100.00)
            RETURNS numeric(18,2)
            AS
            BEGIN
              RETURN @p_amount * 0.1;
            END
            """;

        string tsqlToOracle = Translate<Function>(DatabaseType.SqlServer, DatabaseType.Oracle, tsqlSource);
        Assert(tsqlToOracle.Contains("DEFAULT 100.00", StringComparison.OrdinalIgnoreCase),
            "T-SQL 参数默认值转 Oracle 输出 DEFAULT：" + tsqlToOracle);

        string tsqlToPostgres = Translate<Function>(DatabaseType.SqlServer, DatabaseType.Postgres, tsqlSource);
        Assert(tsqlToPostgres.Contains("DEFAULT 100.00", StringComparison.OrdinalIgnoreCase),
            "T-SQL 参数默认值转 PostgreSQL 输出 DEFAULT：" + tsqlToPostgres);

        AssertRejected<Function>(DatabaseType.SqlServer, DatabaseType.MySql, tsqlSource, "default values");
    }

    /// <summary>
    /// 异常条件必须按目标方言映射（Oracle 的 DUP_VAL_ON_INDEX 不能原样写进 PostgreSQL / MySQL），
    /// 没有对应关系的条件、MySQL 的 HANDLER 声明必须显式拒绝，不能生成无法编译或语义丢失的脚本。
    /// </summary>
    private static void CheckExceptionConditions()
    {
        const string oracleNamed = """
            CREATE OR REPLACE PROCEDURE p_ins(p_id NUMBER) IS
            BEGIN
              INSERT INTO log(id) VALUES (p_id);
            EXCEPTION
              WHEN DUP_VAL_ON_INDEX THEN
                UPDATE log SET id = p_id WHERE id = 0;
              WHEN OTHERS THEN
                NULL;
            END;
            """;

        string postgres = Translate<Procedure>(DatabaseType.Oracle, DatabaseType.Postgres, oracleNamed);
        Assert(postgres.Contains("WHEN unique_violation THEN", StringComparison.OrdinalIgnoreCase)
               && postgres.Contains("WHEN OTHERS THEN", StringComparison.OrdinalIgnoreCase)
               && !postgres.Contains("DUP_VAL_ON_INDEX", StringComparison.OrdinalIgnoreCase)
               && Regex.IsMatch(postgres, @"WHEN OTHERS THEN\s+NULL;", RegexOptions.IgnoreCase),
            "Oracle 异常条件要映射成 PostgreSQL 条件名，空处理器补 NULL：" + postgres);

        string mySql = Translate<Procedure>(DatabaseType.Oracle, DatabaseType.MySql, oracleNamed);
        Assert(mySql.Contains("DECLARE EXIT HANDLER FOR 1062", StringComparison.OrdinalIgnoreCase)
               && mySql.Contains("DECLARE EXIT HANDLER FOR SQLEXCEPTION", StringComparison.OrdinalIgnoreCase)
               && !mySql.Contains("OTHERS", StringComparison.OrdinalIgnoreCase)
               && mySql.Contains("DO 0;", StringComparison.OrdinalIgnoreCase)
               && mySql.IndexOf("DECLARE EXIT HANDLER", StringComparison.OrdinalIgnoreCase)
                    < mySql.IndexOf("INSERT INTO", StringComparison.OrdinalIgnoreCase),
            "Oracle 异常要映射成 MySQL 处理器且声明在语句之前：" + mySql);

        string sqlServer = Translate<Procedure>(DatabaseType.Oracle, DatabaseType.SqlServer, """
            CREATE OR REPLACE PROCEDURE p_ins(p_id NUMBER) IS
            BEGIN
              INSERT INTO log(id) VALUES (p_id);
            EXCEPTION
              WHEN OTHERS THEN
                UPDATE log SET id = p_id WHERE id = 0;
            END;
            """);
        Assert(sqlServer.Contains("BEGIN TRY", StringComparison.OrdinalIgnoreCase)
               && sqlServer.Contains("BEGIN CATCH", StringComparison.OrdinalIgnoreCase)
               && Regex.IsMatch(sqlServer, @"BEGIN CATCH[\s\S]*UPDATE[\s\S]*END CATCH", RegexOptions.IgnoreCase)
               && !sqlServer.Contains("ERROR_NUMBER", StringComparison.OrdinalIgnoreCase)
               && !sqlServer.Contains("IF OTHERS", StringComparison.OrdinalIgnoreCase),
            "Oracle WHEN OTHERS 转 SQL Server 要生成 TRY/CATCH，不能生成 IF OTHERS = ERROR_NUMBER()：" + sqlServer);

        string sqlServerEmpty = Translate<Procedure>(DatabaseType.Oracle, DatabaseType.SqlServer, """
            CREATE OR REPLACE PROCEDURE p_ins(p_id NUMBER) IS
            BEGIN
              INSERT INTO log(id) VALUES (p_id);
            EXCEPTION
              WHEN OTHERS THEN
                NULL;
            END;
            """);
        Assert(Regex.IsMatch(sqlServerEmpty, @"BEGIN CATCH\s+DECLARE @__dbm_noop bit;\s+END CATCH", RegexOptions.IgnoreCase),
            "空的 WHEN OTHERS 处理器在 SQL Server 中要补一条无副作用语句：" + sqlServerEmpty);

        AssertRejected<Procedure>(DatabaseType.Oracle, DatabaseType.SqlServer, oracleNamed, "SQL Server");

        AssertRejected<Procedure>(DatabaseType.Oracle, DatabaseType.Postgres, """
            CREATE OR REPLACE PROCEDURE p_ins(p_id NUMBER) IS
            BEGIN
              INSERT INTO log(id) VALUES (p_id);
            EXCEPTION
              WHEN VALUE_ERROR THEN
                NULL;
            END;
            """, "VALUE_ERROR");

        const string mySqlHandler = """
            CREATE PROCEDURE p_ins(IN p_id INT)
            BEGIN
              DECLARE EXIT HANDLER FOR 1062
              BEGIN
                UPDATE log SET id = p_id WHERE id = 0;
              END;
              INSERT INTO log(id) VALUES (p_id);
            END
            """;

        AssertRejected<Procedure>(DatabaseType.MySql, DatabaseType.Postgres, mySqlHandler, "HANDLER");
        AssertRejected<Procedure>(DatabaseType.MySql, DatabaseType.Oracle, mySqlHandler, "HANDLER");
    }

    private static void CheckSetOperationsAndRowLimits()
    {
        // Oracle 源集合运算：UNION / INTERSECT / MINUS 不能被解析阶段丢弃，MINUS 转目标 EXCEPT。
        const string oracleCompound = "CREATE OR REPLACE VIEW v AS SELECT id FROM acc UNION SELECT id FROM log INTERSECT SELECT id FROM ok MINUS SELECT id FROM tmp;";
        string oracleToPostgres = Translate<View>(DatabaseType.Oracle, DatabaseType.Postgres, oracleCompound);
        Assert(oracleToPostgres.Contains("UNION") && oracleToPostgres.Contains("INTERSECT") && oracleToPostgres.Contains("EXCEPT")
               && !Regex.IsMatch(oracleToPostgres, @"\bMINUS\b") && oracleToPostgres.Contains("FROM \"tmp\""),
            "Oracle 集合运算转 PostgreSQL 应保留全部分支并把 MINUS 改成 EXCEPT：" + oracleToPostgres);
        string oracleToSqlServer = Translate<View>(DatabaseType.Oracle, DatabaseType.SqlServer, oracleCompound);
        Assert(oracleToSqlServer.Contains("UNION") && oracleToSqlServer.Contains("INTERSECT") && oracleToSqlServer.Contains("EXCEPT")
               && oracleToSqlServer.Contains("FROM [tmp]"),
            "Oracle 集合运算转 SQL Server 应保留全部分支：" + oracleToSqlServer);
        string oracleToMySql = Translate<View>(DatabaseType.Oracle, DatabaseType.MySql, oracleCompound);
        Assert(oracleToMySql.Contains("UNION") && oracleToMySql.Contains("INTERSECT") && oracleToMySql.Contains("EXCEPT")
               && oracleToMySql.Contains("FROM `tmp`"),
            "Oracle 集合运算转 MySQL 应保留全部分支：" + oracleToMySql);

        // SQLite 源：UNION / INTERSECT / EXCEPT 不能再被吞掉或覆盖。
        string sqliteToPostgres = Translate<View>(DatabaseType.Sqlite, DatabaseType.Postgres,
            "CREATE VIEW v AS SELECT id FROM acc UNION SELECT id FROM log INTERSECT SELECT id FROM ok EXCEPT SELECT id FROM tmp;");
        Assert(sqliteToPostgres.Contains("UNION") && sqliteToPostgres.Contains("INTERSECT")
               && sqliteToPostgres.Contains("EXCEPT") && sqliteToPostgres.Contains("FROM \"tmp\""),
            "SQLite 集合运算应保留全部分支：" + sqliteToPostgres);

        // 解析失败仍然报错，不能因为切换解析规则而静默忽略尾随内容。
        AssertRejected<View>(DatabaseType.Sqlite, DatabaseType.Postgres,
            "CREATE VIEW v AS SELECT id FROM acc; garbage here", "extraneous input");

        // MySQL 多个 UNION 不能互相覆盖，UNION DISTINCT 不能沿用上一个分支的类型。
        string mySqlToPostgres = Translate<View>(DatabaseType.MySql, DatabaseType.Postgres,
            "CREATE VIEW v AS SELECT id FROM acc UNION SELECT id FROM log UNION ALL SELECT id FROM tmp;");
        Assert(mySqlToPostgres.Contains("FROM \"acc\"") && mySqlToPostgres.Contains("FROM \"log\"")
               && mySqlToPostgres.Contains("FROM \"tmp\""),
            "MySQL 多分支 UNION 不能丢弃中间分支：" + mySqlToPostgres);
        string mySqlDistinct = Translate<View>(DatabaseType.MySql, DatabaseType.SqlServer,
            "CREATE VIEW v AS SELECT id FROM acc UNION ALL SELECT id FROM log UNION DISTINCT SELECT id FROM tmp;");
        Assert(Regex.IsMatch(mySqlDistinct, @"FROM \[log\]\s+UNION\s+SELECT \[id\]\s+FROM \[tmp\]",
                RegexOptions.IgnoreCase | RegexOptions.Singleline),
            "MySQL UNION DISTINCT 应输出 UNION 而不是沿用 UNION ALL：" + mySqlDistinct);

        // T-SQL 源 EXCEPT 转 PostgreSQL 不能输出非法 MINUS。
        string tsqlToPostgres = Translate<View>(DatabaseType.SqlServer, DatabaseType.Postgres,
            "CREATE VIEW v AS SELECT id FROM acc EXCEPT SELECT id FROM log;");
        Assert(tsqlToPostgres.Contains("EXCEPT") && !Regex.IsMatch(tsqlToPostgres, @"\bMINUS\b"),
            "T-SQL EXCEPT 转 PostgreSQL 应保留 EXCEPT：" + tsqlToPostgres);

        // ORDER BY / LIMIT 属于整个集合查询，必须落在所有分支之后。
        string postgresOrder = Translate<View>(DatabaseType.Postgres, DatabaseType.SqlServer,
            "CREATE VIEW v AS SELECT id FROM acc UNION SELECT id FROM log ORDER BY id LIMIT 5;");
        int unionIndex = postgresOrder.IndexOf("UNION", StringComparison.OrdinalIgnoreCase);
        int orderIndex = postgresOrder.IndexOf("ORDER BY", StringComparison.OrdinalIgnoreCase);
        Assert(unionIndex >= 0 && orderIndex > unionIndex && postgresOrder.Contains("FETCH NEXT 5 ROWS ONLY"),
            "集合查询的 ORDER BY / OFFSET 应在所有分支之后：" + postgresOrder);

        string sqliteOrder = Translate<View>(DatabaseType.Sqlite, DatabaseType.Postgres,
            "CREATE VIEW v AS SELECT id FROM acc UNION SELECT id FROM log ORDER BY id;");
        Assert(Regex.IsMatch(sqliteOrder, @"FROM ""log""\s+ORDER BY ""id""", RegexOptions.IgnoreCase | RegexOptions.Singleline),
            "SQLite 集合查询的 ORDER BY 应在所有分支之后：" + sqliteOrder);

        // MySQL 的 ORDER BY 不能丢失，LIMIT 单参数是行数，三/两种偏移写法参数顺序不能搞反。
        string mySqlOrdered = Translate<View>(DatabaseType.MySql, DatabaseType.Postgres,
            "CREATE VIEW v AS SELECT id FROM acc ORDER BY id DESC LIMIT 5;");
        Assert(mySqlOrdered.Contains("ORDER BY \"id\" DESC") && mySqlOrdered.Contains("LIMIT 5 OFFSET 0"),
            "MySQL ORDER BY 与 LIMIT 5 应保留并映射为 LIMIT 5 OFFSET 0：" + mySqlOrdered);

        string mySqlUnionOrdered = Translate<View>(DatabaseType.MySql, DatabaseType.Postgres,
            "CREATE VIEW v AS SELECT id FROM acc UNION SELECT id FROM log ORDER BY id LIMIT 5;");
        Assert(mySqlUnionOrdered.Contains("UNION")
               && Regex.IsMatch(mySqlUnionOrdered, @"FROM ""log""\s+ORDER BY ""id""\s+LIMIT 5 OFFSET 0",
                   RegexOptions.IgnoreCase | RegexOptions.Singleline),
            "MySQL 集合查询的 ORDER BY / LIMIT 应在所有分支之后：" + mySqlUnionOrdered);

        string mySqlComma = Translate<View>(DatabaseType.MySql, DatabaseType.Postgres,
            "CREATE VIEW v AS SELECT id FROM acc ORDER BY id LIMIT 5, 10;");
        Assert(mySqlComma.Contains("LIMIT 10 OFFSET 5"),
            "MySQL LIMIT offset, count 应映射为 LIMIT count OFFSET offset：" + mySqlComma);

        string mySqlOffset = Translate<View>(DatabaseType.MySql, DatabaseType.SqlServer,
            "CREATE VIEW v AS SELECT id FROM acc ORDER BY id LIMIT 10 OFFSET 5;");
        Assert(mySqlOffset.Contains("ORDER BY [id]")
               && mySqlOffset.Contains("OFFSET 5 ROWS FETCH NEXT 10 ROWS ONLY"),
            "MySQL LIMIT count OFFSET offset 应映射为 SQL Server OFFSET/FETCH：" + mySqlOffset);
    }

    private static string Translate<T>(DatabaseType sourceType, DatabaseType targetType, string sql)
        where T : ScriptDbObject, new()
    {
        var source = DbInterpreterHelper.GetDbInterpreter(sourceType, new ConnectionInfo(), new DbInterpreterOption());
        var target = DbInterpreterHelper.GetDbInterpreter(targetType, new ConnectionInfo(), new DbInterpreterOption
        {
            ScriptOutputMode = GenerateScriptOutputMode.WriteToString,
        });
        var option = new DbConverterOption { OutputRemindInformation = false, ContinueWhenErrorOccurs = true };
        var obj = new T { Definition = sql, Name = "probe" };
        new ScriptTranslator<T>(source, target, new[] { obj }) { Option = option, AutoMakeupSchemaName = false }.Translate();
        return obj.Definition ?? string.Empty;
    }

    private static void AssertRejected<T>(DatabaseType sourceType, DatabaseType targetType, string sql, string reason)
        where T : ScriptDbObject, new()
    {
        string? result = null;
        try
        {
            result = Translate<T>(sourceType, targetType, sql);
        }
        catch (Exception ex) when (ex.Message.Contains(reason, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        throw new InvalidOperationException($"{sourceType}→{targetType} 例程应拒绝并提示 '{reason}'，实际生成：{result}");
    }

    private static void AssertRejected(string reason, string sql)
    {
        try
        {
            Translate("Procedure", sql);
        }
        catch (Exception ex) when (ex.Message.Contains(reason, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        throw new InvalidOperationException($"Expected an explicit diagnostic: {reason}");
    }

    private static void AssertNoAt(string name, string kind, string sql)
    {
        string definition = Translate(kind, sql);
        int index = definition.IndexOf('@');

        Assert(index < 0, $"{name} 翻译后仍残留 @：{Snippet(definition, index)}");
    }

    private static string Translate(string kind, string sql, bool remind = false)
    {
        var source = DbInterpreterHelper.GetDbInterpreter(DatabaseType.SqlServer, new ConnectionInfo(), new DbInterpreterOption());
        var target = DbInterpreterHelper.GetDbInterpreter(DatabaseType.Postgres, new ConnectionInfo(), new DbInterpreterOption());
        var option = new DbConverterOption { OutputRemindInformation = remind, ContinueWhenErrorOccurs = true };

        switch (kind)
        {
            case "Function":
                {
                    var obj = new Function { Definition = sql };
                    new ScriptTranslator<Function>(source, target, new[] { obj }) { Option = option, AutoMakeupSchemaName = false }.Translate();
                    return obj.Definition ?? string.Empty;
                }
            case "Procedure":
                {
                    var obj = new Procedure { Definition = sql };
                    new ScriptTranslator<Procedure>(source, target, new[] { obj }) { Option = option, AutoMakeupSchemaName = false }.Translate();
                    return obj.Definition ?? string.Empty;
                }
            case "View":
                {
                    var obj = new View { Definition = sql };
                    new ScriptTranslator<View>(source, target, new[] { obj }) { Option = option, AutoMakeupSchemaName = false }.Translate();
                    return obj.Definition ?? string.Empty;
                }
            default:
                {
                    var obj = new TableTrigger { Definition = sql, Name = "trg_t", TableName = "t" };
                    new ScriptTranslator<TableTrigger>(source, target, new[] { obj }) { Option = option, AutoMakeupSchemaName = false }.Translate();
                    return obj.Definition ?? string.Empty;
                }
        }
    }

    private static string Snippet(string text, int index)
    {
        int start = Math.Max(0, index - 40);
        int length = Math.Min(80, text.Length - start);
        return text.Substring(start, length).Replace("\r", " ").Replace("\n", " ");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
