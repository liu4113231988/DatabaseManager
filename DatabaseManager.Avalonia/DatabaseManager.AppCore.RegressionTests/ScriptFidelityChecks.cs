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
internal static partial class ScriptFidelityChecks
{
    public static void Run()
    {
        CheckMySqlExpressionQuoting();
        CheckMySqlQualifiedColumnsAndAliases();
        CheckPostgresPrecisionTypes();
        CheckOracleBareFunctionsAndResidualSyntax();
        CheckJoinDerivedTablesAndNestedSetOperations();
        CheckTopParenthesesDecodeAndUnsupportedConstructs();
        CheckPostgresCteAndRowLimits();
        CheckNvl2AndDateFormatTranslation();
        CheckStringAggregates();
        CheckFunctionSemanticEdges();
        CheckOracleOuterJoinRewrite();
        CheckOracleQualifiedKeywordColumns();

        Console.WriteLine("Script fidelity checks passed: no leaked quotation chars, MySQL qualified columns and aliases preserved, PostgreSQL precision types resolve, Oracle bare functions map, CTE/row limits, date formats and string aggregates translate, Oracle (+) outer joins rewrite to ANSI joins, unsafe constructs are blocked.");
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

    /// <summary>
    /// MySQL 源的未加引号限定列（t.id）曾被词法器并成 ".id" 而输出「列 t + 别名 .id」；
    /// 表别名带 AS、t.* 与表达式里的限定列也需要按目标方言正确生成。
    /// </summary>
    private static void CheckMySqlQualifiedColumnsAndAliases()
    {
        const string view = """
            CREATE VIEW v_alias AS
            SELECT a.id, a.amount * 2 AS total, a.name
            FROM acc AS a
            WHERE a.amount > 0
            """;

        string toPostgres = Translate(DatabaseType.MySql, DatabaseType.Postgres, view);

        Assert(toPostgres.Contains("a.\"id\"", StringComparison.Ordinal)
            && toPostgres.Contains("a.\"amount\" * 2 AS \"total\"", StringComparison.Ordinal)
            && toPostgres.Contains("a.\"name\"", StringComparison.Ordinal)
            && toPostgres.Contains("FROM \"acc\" AS a", StringComparison.Ordinal)
            && toPostgres.Contains("WHERE a.\"amount\" > 0", StringComparison.Ordinal),
            "MySQL 限定列与 AS 表别名应正确引用：" + toPostgres);
        Assert(!toPostgres.Contains("AS \".id\"", StringComparison.Ordinal)
            && !toPostgres.Contains("\"a\" AS", StringComparison.Ordinal)
            && !toPostgres.Contains("\"AS a\"", StringComparison.Ordinal),
            "MySQL 限定列不应被拆成列 + 别名：" + toPostgres);

        const string derived = """
            CREATE VIEW v_derived AS
            SELECT t.*, x.id
            FROM (SELECT id, amount FROM acc) AS x
            JOIN (SELECT id FROM log) t ON x.id = t.id
            """;

        string derivedSql = Translate(DatabaseType.MySql, DatabaseType.Postgres, derived);

        Assert(derivedSql.Contains("t.*", StringComparison.Ordinal)
            && derivedSql.Contains("x.\"id\"", StringComparison.Ordinal)
            && derivedSql.Contains(")x", StringComparison.Ordinal)
            && derivedSql.Contains("ON x.\"id\" = t.\"id\"", StringComparison.Ordinal),
            "MySQL 派生表星号、别名与连接谓词应正确转换：" + derivedSql);
    }

    /// <summary>Oracle 裸时间函数在列、条件与表达式里都必须换成目标写法；与 OR 组合的 (+) 必须显式拒绝。</summary>
    private static void CheckOracleBareFunctionsAndResidualSyntax()
    {
        const string bareFunctions = """
            CREATE OR REPLACE VIEW v_time AS
            SELECT SYSDATE AS ts, SYSTIMESTAMP AS sts, CURRENT_DATE AS d FROM dual
            """;

        string toPostgres = Translate(DatabaseType.Oracle, DatabaseType.Postgres, bareFunctions);

        Assert(toPostgres.Contains("CURRENT_TIMESTAMP AS \"ts\"", StringComparison.Ordinal)
            && toPostgres.Contains("CURRENT_TIMESTAMP AS \"sts\"", StringComparison.Ordinal)
            && toPostgres.Contains("DATE_TRUNC('second', CAST(STATEMENT_TIMESTAMP() AS timestamp)) AS \"d\"", StringComparison.Ordinal),
            "Oracle→Postgres 裸时间函数应映射为目标函数：" + toPostgres);
        Assert(!toPostgres.Contains("\"SYSDATE\"", StringComparison.OrdinalIgnoreCase)
            && !toPostgres.Contains("\"SYSTIMESTAMP\"", StringComparison.OrdinalIgnoreCase)
            && !toPostgres.Contains("\"CURRENT_DATE\"", StringComparison.OrdinalIgnoreCase),
            "Oracle→Postgres 不应输出带引号的裸函数名：" + toPostgres);

        string toSqlServer = Translate(DatabaseType.Oracle, DatabaseType.SqlServer, bareFunctions);

        Assert(toSqlServer.Contains("GETDATE() AS [ts]", StringComparison.Ordinal)
            && toSqlServer.Contains("SYSDATETIMEOFFSET() AS [sts]", StringComparison.Ordinal)
            && toSqlServer.Contains("GETDATE() AS [d]", StringComparison.Ordinal),
            "Oracle→SqlServer 裸时间函数应映射为目标函数：" + toSqlServer);

        string toMySql = Translate(DatabaseType.Oracle, DatabaseType.MySql, bareFunctions);

        Assert(toMySql.Contains("CURRENT_TIMESTAMP AS `ts`", StringComparison.Ordinal)
            && toMySql.Contains("CURRENT_TIMESTAMP(6) AS `sts`", StringComparison.Ordinal)
            && toMySql.Contains("CURRENT_TIMESTAMP AS `d`", StringComparison.Ordinal),
            "Oracle→MySql 裸时间函数应映射为目标函数：" + toMySql);

        string toSqlite = Translate(DatabaseType.Oracle, DatabaseType.Sqlite, bareFunctions);

        Assert(toSqlite.Contains("DATETIME('NOW', 'LOCALTIME') AS ts", StringComparison.Ordinal)
            && toSqlite.Contains("DATETIME('NOW', 'LOCALTIME') AS d", StringComparison.Ordinal),
            "Oracle→Sqlite 裸时间函数应映射为目标函数：" + toSqlite);

        const string embedded = """
            CREATE OR REPLACE VIEW v_recent AS
            SELECT id FROM acc WHERE created < SYSDATE AND updated < SYSTIMESTAMP
            """;

        string embeddedSql = Translate(DatabaseType.Oracle, DatabaseType.Postgres, embedded);

        Assert(embeddedSql.Contains("WHERE \"created\" < CURRENT_TIMESTAMP", StringComparison.Ordinal)
            && embeddedSql.Contains("\"updated\" < CURRENT_TIMESTAMP", StringComparison.Ordinal),
            "条件里的裸时间函数应按词替换为目标函数：" + embeddedSql);
        Assert(!embeddedSql.Contains("\"SYSDATE\"", StringComparison.OrdinalIgnoreCase)
            && !embeddedSql.Contains("\"SYSTIMESTAMP\"", StringComparison.OrdinalIgnoreCase),
            "条件里不应残留带引号的裸函数名：" + embeddedSql);

        const string literal = """
            CREATE OR REPLACE VIEW v_text AS
            SELECT 'SYSDATE' AS txt FROM acc
            """;

        string literalSql = Translate(DatabaseType.Oracle, DatabaseType.Postgres, literal);

        Assert(literalSql.Contains("'SYSDATE'", StringComparison.Ordinal)
            && !literalSql.Contains("CURRENT_TIMESTAMP", StringComparison.Ordinal),
            "字符串字面量里的 SYSDATE 必须保持原样：" + literalSql);

        string quotedClock = Translate(DatabaseType.Oracle, DatabaseType.Postgres,
            """CREATE OR REPLACE VIEW v_acc AS SELECT "SYSDATE" AS original_value, CURRENT_DATE AS clock_value FROM acc""");
        Assert(quotedClock.Contains("\"SYSDATE\" AS \"original_value\"", StringComparison.Ordinal), quotedClock);
        string textKeywords = Translate(DatabaseType.Oracle, DatabaseType.Postgres,
            "CREATE OR REPLACE VIEW v_acc AS SELECT 'ROWNUM and CONNECT BY' AS txt FROM acc");
        Assert(textKeywords.Contains("'ROWNUM and CONNECT BY'", StringComparison.Ordinal), textKeywords);
        AssertRejected(DatabaseType.Oracle, DatabaseType.Postgres,
            "CREATE OR REPLACE VIEW v_acc AS SELECT id FROM acc WHERE ROWNUM < 2", "ROWNUM");
        AssertRejected(DatabaseType.Oracle, DatabaseType.Postgres,
            "CREATE OR REPLACE VIEW v_acc AS SELECT id FROM acc WHERE updated < SYSDATE - 1", "numeric day");

        // 真实 SQLite 执行生成的视图：不仅比对文本，还验证没有把引号列变成当前时间，
        // 且 Oracle CURRENT_DATE 的时分秒没有被目标库截成午夜。
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """CREATE TABLE acc ("SYSDATE" TEXT); INSERT INTO acc VALUES ('stored-value');""";
            command.ExecuteNonQuery();
            command.CommandText = Translate(DatabaseType.Oracle, DatabaseType.Sqlite,
                """CREATE OR REPLACE VIEW v_acc AS SELECT "SYSDATE" AS original_value, CURRENT_DATE AS clock_value FROM acc""");
            command.ExecuteNonQuery();
            command.CommandText = "SELECT original_value, length(clock_value), time(clock_value) FROM v_acc";
            using var row = command.ExecuteReader();
            Assert(row.Read() && row.GetString(0) == "stored-value" && row.GetInt64(1) == 19 && !row.IsDBNull(2),
                "转换后的 Oracle 日期必须保留时分秒，带引号的实际列必须读取存储值。");
        }

        const string topLevelMinus = "CREATE OR REPLACE VIEW v_diff AS SELECT id FROM acc MINUS SELECT id FROM log";

        string topLevelSql = Translate(DatabaseType.Oracle, DatabaseType.Postgres, topLevelMinus);

        Assert(topLevelSql.Contains("EXCEPT", StringComparison.Ordinal) && !topLevelSql.Contains("MINUS", StringComparison.Ordinal),
            "顶层 MINUS 应转成 EXCEPT：" + topLevelSql);

        const string derivedTable = "CREATE OR REPLACE VIEW v_diff AS SELECT t.id FROM (SELECT id FROM acc MINUS SELECT id FROM log) t";

        string derivedSql = Translate(DatabaseType.Oracle, DatabaseType.Postgres, derivedTable);

        Assert(derivedSql.Contains("EXCEPT", StringComparison.Ordinal)
            && !derivedSql.Contains("MINUS", StringComparison.Ordinal)
            && derivedSql.Contains("FROM \"acc\"", StringComparison.Ordinal)
            && derivedSql.Contains("FROM \"log\"", StringComparison.Ordinal)
            && derivedSql.Contains(")t", StringComparison.Ordinal),
            "FROM 派生表里的集合运算应按目标方言递归转换：" + derivedSql);

        AssertRejected(DatabaseType.Oracle, DatabaseType.Postgres,
            "CREATE OR REPLACE VIEW v_outer AS SELECT a.id FROM acc a, log b WHERE a.id = b.id(+) OR a.x = 1",
            "cannot be combined with OR");
    }

    /// <summary>
    /// JOIN 里的派生表必须按目标方言生成（不能把 "(SELECT ...) alias" 整体加引号）；
    /// PG 源的 AS 别名不能把 AS 一起包进引用符；Oracle 嵌套子查询的 MINUS 应转为 EXCEPT。
    /// </summary>
    private static void CheckJoinDerivedTablesAndNestedSetOperations()
    {
        const string pgJoin = "CREATE VIEW v AS SELECT a.id FROM acc a JOIN (SELECT id FROM log WHERE id > 0) AS b ON a.id = b.id";

        foreach (DatabaseType target in new[] { DatabaseType.MySql, DatabaseType.Postgres, DatabaseType.SqlServer, DatabaseType.Oracle, DatabaseType.Sqlite })
        {
            string sql = Translate(DatabaseType.Postgres, target, pgJoin);

            Assert(!sql.Contains("`AS b`", StringComparison.Ordinal)
                && !sql.Contains("[AS b]", StringComparison.Ordinal)
                && !sql.Contains("\"AS b\"", StringComparison.Ordinal)
                && !sql.Contains("((SELECT", StringComparison.Ordinal),
                "PostgreSQL JOIN 派生表不应把别名/AS 加引用符或重复包括号：" + target + " " + sql);
            Assert(sql.Contains("INNER JOIN (SELECT", StringComparison.OrdinalIgnoreCase)
                || sql.Contains("JOIN (SELECT", StringComparison.OrdinalIgnoreCase),
                "PostgreSQL JOIN 派生表应保留括号内的子查询：" + target + " " + sql);
            Assert(sql.Contains(" b ON", StringComparison.Ordinal),
                "PostgreSQL JOIN 派生表别名应裸写：" + target + " " + sql);
        }

        string pgAs = Translate(DatabaseType.Postgres, DatabaseType.MySql,
            "CREATE VIEW v AS SELECT a.id FROM acc AS a JOIN (SELECT id FROM log UNION ALL SELECT id FROM tmp) AS b ON a.id = b.id");

        Assert(pgAs.Contains("FROM `acc` AS a", StringComparison.Ordinal)
            && pgAs.Contains("INNER JOIN (SELECT `id` FROM `log` UNION ALL SELECT `id` FROM `tmp`) b ON", StringComparison.Ordinal),
            "PostgreSQL AS 表别名与 JOIN 集合运算派生表应按目标方言生成：" + pgAs);

        const string nestedMinus = "CREATE OR REPLACE VIEW v_diff AS SELECT id FROM acc WHERE id IN (SELECT id FROM log MINUS SELECT id FROM ok)";

        string toPostgres = Translate(DatabaseType.Oracle, DatabaseType.Postgres, nestedMinus);
        Assert(toPostgres.Contains("EXCEPT", StringComparison.Ordinal) && !toPostgres.Contains("MINUS", StringComparison.Ordinal),
            "Oracle WHERE IN 子查询里的 MINUS 应转为 EXCEPT：" + toPostgres);

        string toMySql = Translate(DatabaseType.Oracle, DatabaseType.MySql, nestedMinus);
        Assert(toMySql.Contains("EXCEPT", StringComparison.Ordinal) && !toMySql.Contains("MINUS", StringComparison.Ordinal),
            "Oracle WHERE IN 子查询里的 MINUS 应对 MySQL 转为 EXCEPT：" + toMySql);

        string toOracle = Translate(DatabaseType.Oracle, DatabaseType.Oracle, nestedMinus);
        Assert(toOracle.Contains("MINUS", StringComparison.Ordinal) && !toOracle.Contains("EXCEPT", StringComparison.Ordinal),
            "Oracle→Oracle 应保留 MINUS：" + toOracle);

        string joinMinus = Translate(DatabaseType.Oracle, DatabaseType.Postgres,
            "CREATE OR REPLACE VIEW v_diff AS SELECT a.id FROM acc a JOIN (SELECT id FROM log MINUS SELECT id FROM tmp) b ON a.id = b.id");
        Assert(joinMinus.Contains("EXCEPT", StringComparison.Ordinal) && !joinMinus.Contains("MINUS", StringComparison.Ordinal),
            "Oracle JOIN 派生表里的 MINUS 应转为 EXCEPT：" + joinMinus);

        string literalMinus = Translate(DatabaseType.Oracle, DatabaseType.Postgres,
            "CREATE OR REPLACE VIEW v_text AS SELECT 'MINUS' AS txt FROM acc WHERE note <> 'MINUS'");
        Assert(literalMinus.Contains("'MINUS'", StringComparison.Ordinal) && !literalMinus.Contains("EXCEPT", StringComparison.Ordinal),
            "字符串字面量里的 MINUS 不应被改写：" + literalMinus);

        string existsSql = Translate(DatabaseType.Oracle, DatabaseType.Postgres,
            "CREATE OR REPLACE VIEW v AS SELECT id FROM acc WHERE EXISTS (SELECT 1 FROM log WHERE log.id = acc.id)");
        Assert(existsSql.Contains("FROM \"log\" WHERE \"log\".\"id\"", StringComparison.Ordinal)
            && !existsSql.Contains("\"log\"()", StringComparison.Ordinal),
            "Oracle EXISTS 子查询里的表名限定列不能误判为函数：" + existsSql);
    }

    /// <summary>
    /// SQL Server TOP (n) 括号不能带进 LIMIT / FETCH；Oracle DECODE 应展开为 CASE；
    /// DISTINCT ON 与 APPLY 在语义无法等价时须显式拒绝而不是静默改写。
    /// </summary>
    private static void CheckTopParenthesesDecodeAndUnsupportedConstructs()
    {
        const string top = "CREATE VIEW v AS SELECT TOP (5) id FROM acc ORDER BY id";

        string toMySql = Translate(DatabaseType.SqlServer, DatabaseType.MySql, top);
        string toSqlite = Translate(DatabaseType.SqlServer, DatabaseType.Sqlite, top);
        string toPostgres = Translate(DatabaseType.SqlServer, DatabaseType.Postgres, top);
        string toOracle = Translate(DatabaseType.SqlServer, DatabaseType.Oracle, top);

        Assert(System.Text.RegularExpressions.Regex.IsMatch(toMySql, @"LIMIT 0,5\s*;") && !toMySql.Contains("(5)", StringComparison.Ordinal),
            "SQL Server TOP (5) → MySQL 不应输出 LIMIT 0,(5)：" + toMySql);
        Assert(System.Text.RegularExpressions.Regex.IsMatch(toSqlite, @"LIMIT 0,5\s*;") && !toSqlite.Contains("(5)", StringComparison.Ordinal),
            "SQL Server TOP (5) → SQLite 不应输出 LIMIT 0,(5)：" + toSqlite);
        Assert(System.Text.RegularExpressions.Regex.IsMatch(toPostgres, @"LIMIT 5\s*;"), "SQL Server TOP (5) → Postgres 应输出 LIMIT 5：" + toPostgres);
        Assert(System.Text.RegularExpressions.Regex.IsMatch(toOracle, @"FETCH NEXT 5 ROWS ONLY\s*;"), "SQL Server TOP (5) → Oracle 应输出 FETCH NEXT 5：" + toOracle);

        string decode = Translate(DatabaseType.Oracle, DatabaseType.Postgres,
            "CREATE OR REPLACE VIEW v AS SELECT DECODE(status, 1, 'a', 2, 'b', 'c') AS s FROM acc");
        Assert(decode.Contains("CASE \"status\" WHEN 1 THEN 'a' WHEN 2 THEN 'b' ELSE 'c' END", StringComparison.Ordinal)
            && !decode.Contains("DECODE", StringComparison.OrdinalIgnoreCase),
            "Oracle DECODE 应展开为 CASE 表达式：" + decode);

        string nested = Translate(DatabaseType.Oracle, DatabaseType.MySql,
            "CREATE OR REPLACE VIEW v AS SELECT DECODE(NVL(status, 0), 1, DECODE(kind, 'x', 'a', 'b'), 'z') AS s FROM acc");
        Assert(nested.Contains("CASE IFNULL(`status`,0) WHEN 1 THEN CASE `kind` WHEN 'x' THEN 'a' ELSE 'b' END ELSE 'z' END", StringComparison.Ordinal),
            "嵌套 DECODE 与 NVL 应一并转换：" + nested);

        string decodeLiteral = Translate(DatabaseType.Oracle, DatabaseType.Postgres,
            "CREATE OR REPLACE VIEW v AS SELECT 'DECODE(1,1,2)' AS txt FROM acc");
        Assert(decodeLiteral.Contains("'DECODE(1,1,2)'", StringComparison.Ordinal) && !decodeLiteral.Contains("CASE", StringComparison.Ordinal),
            "字符串字面量里的 DECODE 不应被改写：" + decodeLiteral);

        string decodeSame = Translate(DatabaseType.Oracle, DatabaseType.Oracle,
            "CREATE OR REPLACE VIEW v AS SELECT DECODE(status, 1, 'a', 'b') AS s FROM acc");
        Assert(decodeSame.Contains("DECODE(status, 1, 'a', 'b')", StringComparison.Ordinal),
            "Oracle→Oracle 应保留 DECODE 原文：" + decodeSame);

        AssertRejected(DatabaseType.Postgres, DatabaseType.MySql,
            "CREATE VIEW v AS SELECT DISTINCT ON (id) id, name FROM acc ORDER BY id, created DESC",
            "DISTINCT ON");
        AssertRejected(DatabaseType.SqlServer, DatabaseType.Postgres,
            "CREATE VIEW v AS SELECT a.id, b.val FROM acc a OUTER APPLY (SELECT TOP 1 val FROM log l WHERE l.id = a.id) b",
            "APPLY");
    }

    /// <summary>
    /// PostgreSQL 的 CTE 正文、OFFSET（含 LIMIT n OFFSET m 与 OFFSET m FETCH）、FETCH FIRST
    /// 之前解析不完整或丢失，会抛 ArgumentNullException 或静默丢掉偏移；WITH TIES / LIMIT ALL /
    /// ILIKE 在目标库无等价写法时必须显式拒绝而不是输出非法 SQL。
    /// </summary>
    private static void CheckPostgresCteAndRowLimits()
    {
        const string cte = "CREATE VIEW v AS WITH c(id, nm) AS (SELECT id, name FROM acc WHERE id > 0), d AS (SELECT id FROM c) SELECT id FROM d";

        string toSqlServer = Translate(DatabaseType.Postgres, DatabaseType.SqlServer, cte);
        Assert(toSqlServer.Contains("WITH [c]", StringComparison.Ordinal)
            && toSqlServer.Contains("([id],[nm])", StringComparison.Ordinal)
            && toSqlServer.Contains("SELECT [id],[name]", StringComparison.Ordinal)
            && toSqlServer.Contains("FROM [d]", StringComparison.Ordinal),
            "PostgreSQL CTE 的列名、正文与主查询都应转换：" + toSqlServer);

        string toMySql = Translate(DatabaseType.Postgres, DatabaseType.MySql, cte);
        Assert(toMySql.Contains("WITH `c`", StringComparison.Ordinal)
            && toMySql.Contains("(`id`,`nm`)", StringComparison.Ordinal)
            && toMySql.Contains("FROM `d`", StringComparison.Ordinal),
            "PostgreSQL CTE → MySQL 应保留列名并加反引号：" + toMySql);

        string toSqlite = Translate(DatabaseType.Postgres, DatabaseType.Sqlite, cte);
        Assert(toSqlite.Contains("WITH c", StringComparison.Ordinal)
            && toSqlite.Contains("(id,nm)", StringComparison.Ordinal)
            && toSqlite.Contains("SELECT id,name", StringComparison.Ordinal),
            "PostgreSQL CTE → SQLite 应保留列名与正文：" + toSqlite);

        string limitOffset = Translate(DatabaseType.Postgres, DatabaseType.MySql,
            "CREATE VIEW v AS SELECT id FROM acc ORDER BY id LIMIT 5 OFFSET 2");
        Assert(limitOffset.Contains("LIMIT 2,5", StringComparison.Ordinal),
            "LIMIT n OFFSET m 的偏移量不能丢失：" + limitOffset);

        string offsetFetch = Translate(DatabaseType.Postgres, DatabaseType.SqlServer,
            "CREATE VIEW v AS SELECT id FROM acc ORDER BY id OFFSET 2 ROWS FETCH NEXT 5 ROWS ONLY");
        Assert(offsetFetch.Contains("OFFSET 2 ROWS FETCH NEXT 5 ROWS ONLY", StringComparison.Ordinal),
            "OFFSET m FETCH NEXT n ROWS ONLY 的偏移量不能丢失：" + offsetFetch);

        string fetchFirst = Translate(DatabaseType.Postgres, DatabaseType.Oracle,
            "CREATE VIEW v AS SELECT id FROM acc ORDER BY id FETCH FIRST 5 ROWS ONLY");
        Assert(fetchFirst.Contains("FETCH NEXT 5 ROWS ONLY", StringComparison.Ordinal),
            "FETCH FIRST n ROWS ONLY 应输出行数：" + fetchFirst);

        AssertRejected(DatabaseType.Postgres, DatabaseType.MySql,
            "CREATE VIEW v AS SELECT id FROM acc ORDER BY amount FETCH FIRST 5 ROWS WITH TIES",
            "WITH TIES");
        AssertRejected(DatabaseType.Postgres, DatabaseType.Sqlite,
            "CREATE VIEW v AS SELECT id FROM acc LIMIT ALL OFFSET 3",
            "LIMIT ALL");
        AssertRejected(DatabaseType.Postgres, DatabaseType.Oracle,
            "CREATE VIEW v AS SELECT id FROM acc WHERE name ILIKE 'a%'",
            "ILIKE");
        AssertRejected(DatabaseType.SqlServer, DatabaseType.MySql,
            "CREATE VIEW v AS SELECT TOP (5) WITH TIES id, amount FROM acc ORDER BY amount",
            "WITH TIES");

        string literal = Translate(DatabaseType.Postgres, DatabaseType.MySql,
            "CREATE VIEW v AS SELECT id FROM acc WHERE name = 'ILIKE'");
        Assert(literal.Contains("'ILIKE'", StringComparison.Ordinal),
            "字面量里的 ILIKE 不应触发守卫：" + literal);
    }

    /// <summary>Oracle NVL2 与 Oracle/MySQL 日期格式串必须按目标方言转换；无等价格式符时显式拒绝。</summary>
    private static void CheckNvl2AndDateFormatTranslation()
    {
        const string nvl2 = "CREATE OR REPLACE VIEW v AS SELECT NVL2(a, NVL(b, 0), c) AS x FROM acc";
        Assert(Translate(DatabaseType.Oracle, DatabaseType.SqlServer, nvl2)
                .Contains("(CASE WHEN [a] IS NOT NULL THEN ISNULL([b],0) ELSE [c] END)", StringComparison.Ordinal),
            "Oracle NVL2 → SQL Server 应展开为 CASE：" + nvl2);
        Assert(Translate(DatabaseType.Oracle, DatabaseType.MySql, nvl2)
                .Contains("(CASE WHEN `a` IS NOT NULL THEN IFNULL(`b`,0) ELSE `c` END)", StringComparison.Ordinal),
            "Oracle NVL2 → MySQL 应展开为 CASE：" + nvl2);
        Assert(Translate(DatabaseType.Oracle, DatabaseType.Postgres, nvl2)
                .Contains("(CASE WHEN \"a\" IS NOT NULL THEN COALESCE(\"b\",0) ELSE \"c\" END)", StringComparison.Ordinal),
            "Oracle NVL2 → PostgreSQL 应展开为 CASE：" + nvl2);
        Assert(Translate(DatabaseType.Oracle, DatabaseType.Sqlite, nvl2)
                .Contains("(CASE WHEN a IS NOT NULL THEN IFNULL(b,0) ELSE c END)", StringComparison.Ordinal),
            "Oracle NVL2 → SQLite 应展开为 CASE：" + nvl2);
        Assert(Translate(DatabaseType.Oracle, DatabaseType.Oracle, nvl2).Contains("NVL2(a, NVL(b, 0), c)", StringComparison.Ordinal),
            "Oracle→Oracle 应保留 NVL2 原文。");
        Assert(Translate(DatabaseType.Oracle, DatabaseType.MySql,
                "CREATE OR REPLACE VIEW v AS SELECT 'NVL2(a, b, c)' AS txt FROM acc").Contains("'NVL2(a, b, c)'", StringComparison.Ordinal),
            "字符串字面量里的 NVL2 不应被展开。");

        const string mySqlFormat = "CREATE VIEW v AS SELECT DATE_FORMAT(dt, '%Y-%m-%d %H:%i:%s') AS x FROM acc";
        Assert(Translate(DatabaseType.MySql, DatabaseType.SqlServer, mySqlFormat)
                .Contains("FORMAT([dt], N'yyyy-MM-dd HH\\:mm\\:ss', 'en-US')", StringComparison.Ordinal),
            "MySQL DATE_FORMAT → SQL Server 应转成 FORMAT：" + mySqlFormat);
        Assert(Translate(DatabaseType.MySql, DatabaseType.Postgres, mySqlFormat)
                .Contains("TO_CHAR(\"dt\", 'YYYY-MM-DD HH24:MI:SS')", StringComparison.Ordinal),
            "MySQL DATE_FORMAT → PostgreSQL 应转成 TO_CHAR：" + mySqlFormat);
        Assert(Translate(DatabaseType.MySql, DatabaseType.Oracle, mySqlFormat)
                .Contains("TO_CHAR(\"dt\", 'YYYY-MM-DD HH24:MI:SS')", StringComparison.Ordinal),
            "MySQL DATE_FORMAT → Oracle 应转成 TO_CHAR：" + mySqlFormat);
        Assert(Translate(DatabaseType.MySql, DatabaseType.Sqlite, mySqlFormat)
                .Contains("STRFTIME('%Y-%m-%d %H:%M:%S', dt)", StringComparison.Ordinal),
            "MySQL DATE_FORMAT → SQLite 应转成 STRFTIME：" + mySqlFormat);

        string escapedLiteral = Translate(DatabaseType.MySql, DatabaseType.SqlServer,
            "CREATE VIEW v AS SELECT DATE_FORMAT(dt, '%Y/%m/%d day %H:%i') AS x FROM acc");
        Assert(escapedLiteral.Contains("N'yyyy\\/MM\\/dd \\d\\a\\y HH\\:mm'", StringComparison.Ordinal),
            "SQL Server FORMAT 格式串里的字面量字母必须转义：" + escapedLiteral);

        const string oracleFormat = "CREATE OR REPLACE VIEW v AS SELECT TO_CHAR(dt, 'YYYY-MM-DD HH24:MI:SS') AS x FROM acc";
        Assert(Translate(DatabaseType.Oracle, DatabaseType.MySql, oracleFormat)
                .Contains("DATE_FORMAT(dt, '%Y-%m-%d %H:%i:%s')", StringComparison.Ordinal),
            "Oracle TO_CHAR → MySQL 应转成 DATE_FORMAT：" + oracleFormat);
        Assert(Translate(DatabaseType.Oracle, DatabaseType.SqlServer, oracleFormat)
                .Contains("FORMAT(dt, N'yyyy-MM-dd HH\\:mm\\:ss', 'en-US')", StringComparison.Ordinal),
            "Oracle TO_CHAR → SQL Server 应转成 FORMAT：" + oracleFormat);
        Assert(Translate(DatabaseType.Oracle, DatabaseType.Sqlite, oracleFormat)
                .Contains("STRFTIME('%Y-%m-%d %H:%M:%S', dt)", StringComparison.Ordinal),
            "Oracle TO_CHAR → SQLite 应转成 STRFTIME：" + oracleFormat);
        Assert(Translate(DatabaseType.Oracle, DatabaseType.Postgres, oracleFormat).Contains("TO_CHAR(dt,'YYYY-MM-DD HH24:MI:SS')", StringComparison.Ordinal),
            "Oracle TO_CHAR → PostgreSQL 保持兼容写法。");

        AssertRejected(DatabaseType.Oracle, DatabaseType.MySql,
            "CREATE OR REPLACE VIEW v AS SELECT TO_CHAR(dt, 'YYYY-FMMM-FMDD') AS x FROM acc",
            "no verified MySql equivalent");
        AssertRejected(DatabaseType.MySql, DatabaseType.Sqlite,
            "CREATE VIEW v AS SELECT DATE_FORMAT(dt, '%Y-%c-%e') AS x FROM acc",
            "no verified Sqlite equivalent");
    }

    /// <summary>
    /// STRING_AGG / GROUP_CONCAT / LISTAGG 的名称、分隔符与排序位置在各方言不同，
    /// 必须按目标方言重写；SQLite 无 ORDER BY/DISTINCT 聚合、SQL Server 无 DISTINCT 聚合时显式拒绝。
    /// </summary>
    private static void CheckStringAggregates()
    {
        const string pgAgg = "CREATE VIEW v AS SELECT grp, STRING_AGG(name, ',') AS names FROM acc GROUP BY grp";
        Assert(Translate(DatabaseType.Postgres, DatabaseType.MySql, pgAgg)
                .Contains("GROUP_CONCAT(`name` SEPARATOR ',')", StringComparison.Ordinal),
            "PostgreSQL STRING_AGG → MySQL 应转成 GROUP_CONCAT：" + pgAgg);
        Assert(Translate(DatabaseType.Postgres, DatabaseType.Oracle, pgAgg)
                .Contains("LISTAGG(\"name\", ',')", StringComparison.Ordinal),
            "PostgreSQL STRING_AGG → Oracle 应转成 LISTAGG：" + pgAgg);
        Assert(Translate(DatabaseType.Postgres, DatabaseType.Sqlite, pgAgg)
                .Contains("GROUP_CONCAT(name, ',')", StringComparison.Ordinal),
            "PostgreSQL STRING_AGG → SQLite 应转成 GROUP_CONCAT：" + pgAgg);

        const string pgOrdered = "CREATE VIEW v AS SELECT grp, STRING_AGG(name, ',' ORDER BY id) AS names FROM acc GROUP BY grp";
        Assert(Translate(DatabaseType.Postgres, DatabaseType.SqlServer, pgOrdered)
                .Contains("STRING_AGG([name], ',') WITHIN GROUP (ORDER BY CASE WHEN [id] IS NULL THEN 1 ELSE 0 END, [id])", StringComparison.Ordinal),
            "带 ORDER BY 的 STRING_AGG → SQL Server 应改用 WITHIN GROUP：" + pgOrdered);
        Assert(Translate(DatabaseType.Postgres, DatabaseType.MySql, pgOrdered)
                .Contains("GROUP_CONCAT(`name` ORDER BY CASE WHEN `id` IS NULL THEN 1 ELSE 0 END, `id` SEPARATOR ',')", StringComparison.Ordinal),
            "带 ORDER BY 的 STRING_AGG → MySQL 应调整参数顺序：" + pgOrdered);

        const string mySqlAgg = "CREATE VIEW v AS SELECT grp, GROUP_CONCAT(name ORDER BY id SEPARATOR ',') AS names FROM acc GROUP BY grp";
        Assert(Translate(DatabaseType.MySql, DatabaseType.Postgres, mySqlAgg)
                .Contains("STRING_AGG(\"name\", ',' ORDER BY \"id\" NULLS FIRST)", StringComparison.Ordinal),
            "MySQL GROUP_CONCAT → PostgreSQL 应转成 STRING_AGG：" + mySqlAgg);
        Assert(Translate(DatabaseType.MySql, DatabaseType.SqlServer, mySqlAgg)
                .Contains("STRING_AGG([name], ',') WITHIN GROUP (ORDER BY [id])", StringComparison.Ordinal),
            "MySQL GROUP_CONCAT → SQL Server 应转成 STRING_AGG：" + mySqlAgg);
        Assert(Translate(DatabaseType.MySql, DatabaseType.Oracle, mySqlAgg)
                .Contains("LISTAGG(\"name\", ',') WITHIN GROUP (ORDER BY \"id\" NULLS FIRST)", StringComparison.Ordinal),
            "MySQL GROUP_CONCAT → Oracle 应转成 LISTAGG：" + mySqlAgg);

        const string mySqlDistinct = "CREATE VIEW v AS SELECT grp, GROUP_CONCAT(DISTINCT name SEPARATOR '|') AS names FROM acc GROUP BY grp";
        Assert(Translate(DatabaseType.MySql, DatabaseType.Postgres, mySqlDistinct)
                .Contains("STRING_AGG(DISTINCT \"name\", '|')", StringComparison.Ordinal),
            "MySQL GROUP_CONCAT DISTINCT → PostgreSQL 应保留 DISTINCT：" + mySqlDistinct);
        Assert(Translate(DatabaseType.MySql, DatabaseType.Oracle, mySqlDistinct)
                .Contains("LISTAGG(DISTINCT \"name\", '|')", StringComparison.Ordinal),
            "MySQL GROUP_CONCAT DISTINCT → Oracle 应保留 DISTINCT：" + mySqlDistinct);

        const string oracleAgg = "CREATE OR REPLACE VIEW v AS SELECT grp, LISTAGG(name, ',') WITHIN GROUP (ORDER BY id) AS names FROM acc GROUP BY grp";
        Assert(Translate(DatabaseType.Oracle, DatabaseType.Postgres, oracleAgg)
                .Contains("STRING_AGG(\"name\", ',' ORDER BY \"id\")", StringComparison.Ordinal),
            "Oracle LISTAGG → PostgreSQL 应转成 STRING_AGG：" + oracleAgg);
        Assert(Translate(DatabaseType.Oracle, DatabaseType.MySql, oracleAgg)
                .Contains("GROUP_CONCAT(`name` ORDER BY CASE WHEN `id` IS NULL THEN 1 ELSE 0 END, `id` SEPARATOR ',')", StringComparison.Ordinal),
            "Oracle LISTAGG → MySQL 应转成 GROUP_CONCAT：" + oracleAgg);
        Assert(Translate(DatabaseType.Oracle, DatabaseType.SqlServer, oracleAgg)
                .Contains("STRING_AGG([name], ',') WITHIN GROUP (ORDER BY CASE WHEN [id] IS NULL THEN 1 ELSE 0 END, [id])", StringComparison.Ordinal),
            "Oracle LISTAGG → SQL Server 应转成 STRING_AGG：" + oracleAgg);
        Assert(Translate(DatabaseType.Oracle, DatabaseType.Oracle, oracleAgg).Contains("LISTAGG(name, ',') WITHIN GROUP (ORDER BY id)", StringComparison.Ordinal),
            "Oracle→Oracle 应保留 LISTAGG 原文。");

        AssertRejected(DatabaseType.Oracle, DatabaseType.Sqlite, oracleAgg, "no verified Sqlite equivalent");
        AssertRejected(DatabaseType.MySql, DatabaseType.Sqlite, mySqlAgg, "no verified Sqlite equivalent");
        AssertRejected(DatabaseType.MySql, DatabaseType.SqlServer, mySqlDistinct, "no verified SqlServer equivalent");
        Assert(Translate(DatabaseType.MySql, DatabaseType.Postgres,
                "CREATE VIEW v AS SELECT 'GROUP_CONCAT(name)' AS txt FROM acc").Contains("'GROUP_CONCAT(name)'", StringComparison.Ordinal),
            "字符串字面量里的 GROUP_CONCAT 不应被改写。");
    }

    /// <summary>
    /// Oracle 旧式外连接 col(+) 必须改写为 ANSI LEFT/RIGHT JOIN ... ON (...)：
    /// (+) 侧的空值过滤进入 ON，未标记的条件留在 WHERE；无法等价改写的组合显式拒绝。
    /// </summary>
    private static void CheckOracleOuterJoinRewrite()
    {
        const string basic = "CREATE OR REPLACE VIEW v_outer AS SELECT a.id FROM acc a, log b WHERE a.id = b.id(+)";

        string toPostgres = Translate(DatabaseType.Oracle, DatabaseType.Postgres, basic);

        Assert(toPostgres.Contains("LEFT JOIN \"log\" b ON a.\"id\" = b.\"id\"", StringComparison.Ordinal)
            && !toPostgres.Contains("(+)", StringComparison.Ordinal),
            "Oracle (+) 应改写为 PostgreSQL LEFT JOIN：" + toPostgres);

        Assert(Translate(DatabaseType.Oracle, DatabaseType.SqlServer, basic)
                .Contains("LEFT JOIN [log] b ON a.[id] = b.[id]", StringComparison.Ordinal),
            "Oracle (+) 应改写为 SQL Server LEFT JOIN。");
        Assert(Translate(DatabaseType.Oracle, DatabaseType.MySql, basic)
                .Contains("LEFT JOIN `log` b ON a.`id` = b.`id`", StringComparison.Ordinal),
            "Oracle (+) 应改写为 MySQL LEFT JOIN。");
        Assert(Translate(DatabaseType.Oracle, DatabaseType.Sqlite, basic)
                .Contains("LEFT JOIN log b ON a.id = b.id", StringComparison.Ordinal),
            "Oracle (+) 应改写为 SQLite LEFT JOIN。");

        string sameOracle = Translate(DatabaseType.Oracle, DatabaseType.Oracle, basic);
        Assert(sameOracle.Contains("b.id(+)", StringComparison.Ordinal)
            && !sameOracle.Contains("LEFT JOIN", StringComparison.OrdinalIgnoreCase),
            "Oracle→Oracle 应保留原 (+) 写法：" + sameOracle);

        const string filtered =
            "CREATE OR REPLACE VIEW v AS SELECT a.id FROM acc a, log b WHERE a.id = b.id(+) AND b.flag(+) = 'Y' AND a.k > 0";
        string filteredSql = Translate(DatabaseType.Oracle, DatabaseType.Postgres, filtered);
        Assert(filteredSql.Contains("LEFT JOIN \"log\" b ON a.\"id\" = b.\"id\" AND b.\"flag\" = 'Y'", StringComparison.Ordinal)
            && filteredSql.Contains("WHERE a.\"k\" > 0", StringComparison.Ordinal),
            "Nullable 侧过滤条件应进入 ON，未标记的条件留在 WHERE：" + filteredSql);

        string functionOn = Translate(DatabaseType.Oracle, DatabaseType.MySql,
            "CREATE OR REPLACE VIEW v AS SELECT a.id FROM acc a, log b WHERE a.id = b.id(+) AND NVL(b.flag(+), 'N') = 'N'");
        Assert(functionOn.Contains("LEFT JOIN `log` b ON a.`id` = b.`id` AND IFNULL(b.`flag`,'N') = 'N'", StringComparison.Ordinal),
            "(+) 条件里的函数仍应按目标方言翻译：" + functionOn);

        string reversed = Translate(DatabaseType.Oracle, DatabaseType.Postgres,
            "CREATE OR REPLACE VIEW v AS SELECT a.id FROM acc a, log b WHERE a.id(+) = b.id");
        Assert(reversed.Contains("RIGHT JOIN \"log\" b ON a.\"id\" = b.\"id\"", StringComparison.Ordinal),
            "(+) 在左侧时应改写成 RIGHT JOIN：" + reversed);

        string chain = Translate(DatabaseType.Oracle, DatabaseType.Postgres,
            "CREATE OR REPLACE VIEW v AS SELECT a.id, b.pid FROM acc a, log b, tmp c WHERE a.id = b.id(+) AND b.pid = c.id(+)");
        Assert(chain.Contains("LEFT JOIN \"log\" b ON a.\"id\" = b.\"id\"", StringComparison.Ordinal)
            && chain.Contains("LEFT JOIN \"tmp\" c ON b.\"pid\" = c.\"id\"", StringComparison.Ordinal)
            && !chain.Contains("p\"id\"", StringComparison.Ordinal),
            "链式 (+) 外连接应按原顺序生成连续的 LEFT JOIN：" + chain);

        string star = Translate(DatabaseType.Oracle, DatabaseType.Postgres,
            "CREATE OR REPLACE VIEW v AS SELECT a.id FROM acc a, log b, tmp c WHERE a.id = b.id(+) AND a.k = c.id(+)");
        Assert(star.Contains("LEFT JOIN \"log\" b ON a.\"id\" = b.\"id\"", StringComparison.Ordinal)
            && star.Contains("LEFT JOIN \"tmp\" c ON a.\"k\" = c.\"id\"", StringComparison.Ordinal)
            && !star.Contains("CROSS JOIN", StringComparison.OrdinalIgnoreCase),
            "多个表均 (+) 连接同一保留表时应生成并列的 LEFT JOIN：" + star);

        string crossLeft = Translate(DatabaseType.Oracle, DatabaseType.Postgres,
            "CREATE OR REPLACE VIEW v AS SELECT a.id FROM acc a, log b, tmp c WHERE a.id = b.id(+) AND a.k = c.k");
        Assert(crossLeft.Contains("LEFT JOIN \"log\" b ON a.\"id\" = b.\"id\"", StringComparison.Ordinal)
            && crossLeft.Contains("CROSS JOIN \"tmp\" c", StringComparison.Ordinal)
            && crossLeft.Contains("WHERE a.\"k\" = c.\"k\"", StringComparison.Ordinal),
            "未参与外连接的表应保留为 CROSS JOIN 且条件留在 WHERE：" + crossLeft);

        string filteredStar = Translate(DatabaseType.Oracle, DatabaseType.Postgres,
            "CREATE OR REPLACE VIEW v AS SELECT a.id FROM acc a, log b, tmp c WHERE c.k(+) = a.k AND c.j(+) = b.j");
        Assert(filteredStar.Contains("CROSS JOIN \"log\" b", StringComparison.Ordinal)
            && filteredStar.Contains("LEFT JOIN \"tmp\" c ON c.\"k\" = a.\"k\" AND c.\"j\" = b.\"j\"", StringComparison.Ordinal),
            "最后一张表被多张前置表 (+) 连接时应合并到同一 ON：" + filteredStar);

        string orRemain = Translate(DatabaseType.Oracle, DatabaseType.Postgres,
            "CREATE OR REPLACE VIEW v AS SELECT a.id FROM acc a, log b WHERE a.id = b.id(+) AND (a.x = 1 OR a.y = 2)");
        Assert(orRemain.Contains("LEFT JOIN \"log\" b ON a.\"id\" = b.\"id\"", StringComparison.Ordinal)
            && orRemain.Contains("WHERE (a.\"x\" = 1 OR a.\"y\" = 2)", StringComparison.Ordinal),
            "未标记的 OR 条件应原样保留在 WHERE：" + orRemain);

        string literal = Translate(DatabaseType.Oracle, DatabaseType.Postgres,
            "CREATE OR REPLACE VIEW v AS SELECT a.id FROM acc a, log b WHERE a.id = b.id(+) AND a.note = '(+)'");
        Assert(literal.Contains("LEFT JOIN \"log\" b ON a.\"id\" = b.\"id\"", StringComparison.Ordinal)
            && literal.Contains("a.\"note\" = '(+)'", StringComparison.Ordinal),
            "字符串字面量里的 (+) 不应被改写：" + literal);

        AssertRejected(DatabaseType.Oracle, DatabaseType.Postgres,
            "CREATE OR REPLACE VIEW v AS SELECT a.id FROM acc a, log b WHERE a.id(+) = b.id(+)",
            "more than one outer-joined table");
        AssertRejected(DatabaseType.Oracle, DatabaseType.Postgres,
            "CREATE OR REPLACE VIEW v AS SELECT a.id FROM acc a, log b WHERE id(+) = b.id",
            "must be qualified");
        AssertRejected(DatabaseType.Oracle, DatabaseType.Postgres,
            "CREATE OR REPLACE VIEW v AS SELECT a.id FROM acc a, log b WHERE b.flag(+) = 'Y'",
            "no join predicate");
        AssertRejected(DatabaseType.Oracle, DatabaseType.Postgres,
            "CREATE OR REPLACE VIEW v AS SELECT a.id FROM acc a JOIN log b ON a.id = b.id, tmp c WHERE a.id = c.id(+)",
            "cannot be combined with ANSI JOIN");

        CheckMultiTableOuterJoinRows();

        // 在真实 SQLite 上执行转换后的视图，验证 NULL 扩展行与可空侧过滤语义。
        using var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE acc (id INTEGER);
            CREATE TABLE log (id INTEGER, flag TEXT);
            INSERT INTO acc VALUES (1), (2), (3);
            INSERT INTO log VALUES (1, 'A'), (2, 'B');
            """;
        command.ExecuteNonQuery();

        command.CommandText = Translate(DatabaseType.Oracle, DatabaseType.Sqlite,
            "CREATE OR REPLACE VIEW v AS SELECT a.id AS acc_id, b.flag AS log_flag FROM acc a, log b WHERE a.id = b.id(+) AND b.flag(+) = 'B'");
        command.ExecuteNonQuery();

        command.CommandText = "SELECT acc_id, log_flag FROM v_acc ORDER BY acc_id";
        using var reader = command.ExecuteReader();
        var rows = new List<(long Id, string? Flag)>();
        while (reader.Read())
            rows.Add((reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1)));

        Assert(rows.Count == 3
            && rows[0] == (1, null)
            && rows[1] == (2, "B")
            && rows[2] == (3, null),
            "转换后的 (+) 外连接视图应保留左侧未匹配行，且可空侧过滤条件进入 ON：" +
            string.Join(";", rows.Select(row => $"{row.Id}:{row.Flag ?? "NULL"}")));
    }

    private static void CheckMultiTableOuterJoinRows()
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE acc(id INTEGER);
            CREATE TABLE log(id INTEGER);
            CREATE TABLE tmp(id INTEGER);
            INSERT INTO acc VALUES (1),(2);
            INSERT INTO log VALUES (1),(3);
            INSERT INTO tmp VALUES (41),(42);
            """;
        command.ExecuteNonQuery();

        void ExpectRows(string sourceQuery, params string[] expected)
        {
            command.CommandText = "DROP VIEW IF EXISTS v_acc";
            command.ExecuteNonQuery();
            command.CommandText = Translate(DatabaseType.Oracle, DatabaseType.Sqlite, "CREATE OR REPLACE VIEW v AS " + sourceQuery);
            command.ExecuteNonQuery();
            command.CommandText = "SELECT * FROM v_acc";
            using var read = command.ExecuteReader();
            var rows = new List<string>();
            while (read.Read())
                rows.Add(string.Join("|", Enumerable.Range(0, read.FieldCount)
                    .Select(i => read.IsDBNull(i) ? "NULL" : read.GetValue(i).ToString())));
            Assert(rows.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)),
                $"Unexpected converted outer join rows for {sourceQuery}: {string.Join(";", rows)}");
        }

        const string separate = " FROM tmp c, acc a, log b WHERE a.id(+) = b.id";
        ExpectRows("SELECT c.id AS tmp_id, a.id AS a_id, b.id AS b_id" + separate,
            "41|1|1", "42|1|1", "41|NULL|3", "42|NULL|3");
        command.CommandText = "DELETE FROM tmp";
        command.ExecuteNonQuery();
        ExpectRows("SELECT c.id AS tmp_id, a.id AS a_id, b.id AS b_id" + separate);
        command.CommandText = "INSERT INTO tmp VALUES (1),(2),(3),(4)";
        command.ExecuteNonQuery();
        ExpectRows("SELECT c.id AS cid, a.id AS aid, b.id AS bid FROM acc a, log b, tmp c WHERE a.id(+) = c.id AND b.id(+) = c.id",
            "1|1|1", "2|2|NULL", "3|NULL|3", "4|NULL|NULL");
        ExpectRows("SELECT '𠀀😀' AS txt, a.id AS aid, b.id AS bid FROM acc a, log b WHERE a.id = b.id(+) AND '😀' = '😀'",
            "𠀀😀|1|1", "𠀀😀|2|NULL");

        ExpectRows("SELECT a.id AS aid, b.id AS bid FROM acc a, log b WHERE a.id=b.id(+) AND b.id(+)IS NULL",
            "1|NULL", "2|NULL");

        // All grammars share the UTF-16 source-span contract, including the PG
        // postfix-cast normalization that rewrites the original source text.
        foreach (var (sourceType, definition) in new[]
        {
            (DatabaseType.Postgres, "CREATE VIEW v AS SELECT '😀'::text AS txt, a.id FROM acc a WHERE a.id = 2"),
            (DatabaseType.MySql, "CREATE VIEW v AS SELECT '😀' AS txt, a.id * 2 AS id FROM acc a WHERE a.id = 1"),
            (DatabaseType.SqlServer, "CREATE VIEW v AS SELECT '😀' AS txt, a.id FROM acc a WHERE a.id = 2")
        })
        {
            command.CommandText = "DROP VIEW IF EXISTS v_acc";
            command.ExecuteNonQuery();
            command.CommandText = Translate(sourceType, DatabaseType.Sqlite, definition);
            command.ExecuteNonQuery();
            command.CommandText = "SELECT txt, id FROM v_acc";
            using var read = command.ExecuteReader();
            Assert(read.Read() && read.GetString(0) == "😀" && read.GetInt64(1) == 2 && !read.Read(),
                $"{sourceType} → SQLite should preserve supplementary text and subsequent token offsets.");
        }

        AssertRejected(DatabaseType.Oracle, DatabaseType.Sqlite, "CREATE VIEW v AS SELECT *" + separate,
            "explicit column list");
        AssertRejected(DatabaseType.Oracle, DatabaseType.Postgres,
            "CREATE VIEW v AS SELECT a.id FROM acc a, log b WHERE a.id(+) = b.id AND a.id = b.id(+)",
            "cyclic");
    }

    /// <summary>
    /// Oracle 非保留关键字作列名（a.id / b.pid / a.user_id / a.name）曾被误判为函数：
    /// 函数名加引号后的整体替换会改掉同级表达式里的同名子串（b.pid → b.p"id"）。
    /// </summary>
    private static void CheckOracleQualifiedKeywordColumns()
    {
        string sql = Translate(DatabaseType.Oracle, DatabaseType.Postgres,
            "CREATE OR REPLACE VIEW v AS SELECT a.id, b.pid, a.user_id, a.name, c.id2 FROM acc a, log b, tmp c WHERE a.id = b.id AND b.pid = c.id AND a.name = 'x'");

        Assert(sql.Contains("a.\"id\"", StringComparison.Ordinal)
            && sql.Contains("b.\"pid\"", StringComparison.Ordinal)
            && sql.Contains("a.\"user_id\"", StringComparison.Ordinal)
            && sql.Contains("a.\"name\"", StringComparison.Ordinal)
            && sql.Contains("c.\"id2\"", StringComparison.Ordinal)
            && sql.Contains("WHERE a.\"id\" = b.\"id\" AND b.\"pid\" = c.\"id\"", StringComparison.Ordinal),
            "Oracle 限定关键字列名应只引用列本身，不应改坏同表达式里的其他子串：" + sql);
        Assert(!sql.Contains("p\"id\"", StringComparison.Ordinal)
            && !sql.Contains("user_\"id\"", StringComparison.Ordinal)
            && !sql.Contains("\"id\"2", StringComparison.Ordinal),
            "关键字列名不应被当成函数做子串替换：" + sql);
    }

    private static void AssertRejected(DatabaseType sourceType, DatabaseType targetType, string definition, string reason)
    {
        try
        {
            Translate(sourceType, targetType, definition);
        }
        catch (Exception ex)
        {
            Assert(ex.Message.Contains(reason, StringComparison.OrdinalIgnoreCase),
                $"拒绝原因应包含 {reason}，实际为：{ex.Message}");
            return;
        }

        throw new InvalidOperationException($"应拒绝：{reason}");
    }

    private static string Translate(DatabaseType sourceType, DatabaseType targetType, string definition, string schema = "public")
    {
        var source = DbInterpreterHelper.GetDbInterpreter(sourceType, new ConnectionInfo(), new DbInterpreterOption());
        var target = DbInterpreterHelper.GetDbInterpreter(targetType, new ConnectionInfo(), new DbInterpreterOption
        {
            ScriptOutputMode = GenerateScriptOutputMode.WriteToString,
        });
        var option = new DbConverterOption { OutputRemindInformation = false, ContinueWhenErrorOccurs = true };

        var view = new View { Definition = definition, Name = "v_acc", Schema = schema };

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
