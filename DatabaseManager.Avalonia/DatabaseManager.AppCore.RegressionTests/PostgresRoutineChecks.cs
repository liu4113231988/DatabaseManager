using DatabaseConverter.Core;
using DatabaseConverter.Model;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;

/// <summary>
/// 回归检查：带参数的 PostgreSQL 例程（PL/pgSQL 与 LANGUAGE sql）。
/// 语法只解析签名、正文是美元引用字符串，因此正文由转换器按受限子集自行翻译：
/// 能确定表达的必须生成可执行脚本，不能表达的必须带诊断拒绝。
/// </summary>
internal static class PostgresRoutineChecks
{
    public static void Run()
    {
        CheckParametersAreMapped();
        CheckPlPgSqlStatements();
        CheckSqlLanguageBody();
        CheckParameterDefaults();
        CheckTypeAliasesInCasts();
        CheckSelectIntoIsTargetChecked();
        CheckUnsupportedContractsAreRejected();

        Console.WriteLine("PostgreSQL routine checks passed: parameters, straight-line bodies, defaults and rejected contracts.");
    }

    /// <summary>参数类型要映射、正文里的参数引用要改成目标变量，不能变成带引用符的列名。</summary>
    private static void CheckParametersAreMapped()
    {
        string sql = Translate<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE FUNCTION public.f_add(a integer, b numeric(18,4))
            RETURNS integer AS $body$
            BEGIN
              RETURN a * 2;
            END;
            $body$ LANGUAGE plpgsql;
            """);

        Assert(sql.Contains("@a int", StringComparison.OrdinalIgnoreCase),
            "integer 参数应映射为 int 并使用目标变量前缀：" + sql);
        Assert(sql.Contains("@b numeric(18,4)", StringComparison.OrdinalIgnoreCase),
            "numeric(18,4) 参数的精度必须保留：" + sql);
        Assert(sql.Contains("RETURN @a * 2", StringComparison.OrdinalIgnoreCase),
            "正文中的参数引用必须改写成目标变量：" + sql);
        Assert(!sql.Contains("[a]", StringComparison.OrdinalIgnoreCase),
            "参数不能被当作列名加引用符：" + sql);
    }

    /// <summary>直筒式子集：DML、DECLARE、赋值、RETURN 都要保留语义；普通 UPDATE 不能变成连接更新。</summary>
    private static void CheckPlPgSqlStatements()
    {
        const string definition = """
            CREATE OR REPLACE PROCEDURE public.p_sync(p_id integer, p_name varchar)
            AS $body$
            DECLARE
              v_flag integer := 1;
            BEGIN
              INSERT INTO log(msg) VALUES ('begin; done');
              UPDATE acc SET name = p_name WHERE id = p_id;
              DELETE FROM tmp WHERE id = p_id;
              v_flag := v_flag + 1;
            END;
            $body$ LANGUAGE plpgsql;
            """;

        string sqlServer = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, definition);
        Assert(sqlServer.Contains("INSERT INTO [log]", StringComparison.OrdinalIgnoreCase), "INSERT 必须保留：" + sqlServer);
        Assert(sqlServer.Contains("UPDATE [acc]", StringComparison.OrdinalIgnoreCase), "UPDATE 目标表必须保留：" + sqlServer);
        Assert(sqlServer.Contains("DELETE FROM [tmp]", StringComparison.OrdinalIgnoreCase), "DELETE 必须保留（旧解析器在此空引用崩溃）：" + sqlServer);
        Assert(sqlServer.Contains("DECLARE @v_flag int = 1", StringComparison.OrdinalIgnoreCase), "带默认值的声明必须保留：" + sqlServer);
        Assert(sqlServer.Contains("SET @v_flag = @v_flag + 1", StringComparison.OrdinalIgnoreCase), "变量赋值必须保留：" + sqlServer);
        Assert(sqlServer.Contains("'begin; done'", StringComparison.Ordinal), "字符串里的分号不能被当成语句分隔：" + sqlServer);

        foreach (DatabaseType target in new[] { DatabaseType.MySql, DatabaseType.Oracle })
        {
            string sql = Translate<Procedure>(DatabaseType.Postgres, target, definition);

            Assert(sql.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                   && sql.Contains("acc", StringComparison.OrdinalIgnoreCase), $"{target} 的 UPDATE 必须保留目标表：" + sql);
            Assert(!sql.Contains("SELECT p_name FROM", StringComparison.OrdinalIgnoreCase),
                $"{target} 不能把普通 UPDATE 改写成连接更新：" + sql);
        }

        // Oracle 的声明区在 AS 之后、BEGIN 之前，必须换行输出，否则会拼成 "ASv_flag"。
        string oracle = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.Oracle, definition);
        Assert(!oracle.Contains("ASv_flag", StringComparison.OrdinalIgnoreCase),
            "Oracle 的变量声明不能和 AS 拼在同一行：" + oracle);
    }

    /// <summary>LANGUAGE sql 的单列 SELECT 正文等价于 RETURN 表达式。</summary>
    private static void CheckSqlLanguageBody()
    {
        string sql = Translate<Function>(DatabaseType.Postgres, DatabaseType.MySql, """
            CREATE OR REPLACE FUNCTION f_tax(p_amount numeric(18,2))
            RETURNS numeric(18,2) AS $$
              SELECT p_amount * 0.1
            $$ LANGUAGE sql;
            """);

        Assert(sql.Contains("RETURN p_amount * 0.1", StringComparison.OrdinalIgnoreCase),
            "LANGUAGE sql 的单列 SELECT 应转换为 RETURN 表达式：" + sql);
        Assert(sql.Contains("p_amount numeric(18,2)", StringComparison.OrdinalIgnoreCase),
            "LANGUAGE sql 函数的参数类型必须保留：" + sql);
    }

    /// <summary>参数默认值是调用契约的一部分：能表达的目标必须输出，表达不了的目标必须拒绝。</summary>
    private static void CheckParameterDefaults()
    {
        const string definition = """
            CREATE OR REPLACE FUNCTION f_rate(p_amount numeric(18,2) DEFAULT 100.00)
            RETURNS numeric(18,2) AS $$
            BEGIN
              RETURN p_amount * 0.1;
            END;
            $$ LANGUAGE plpgsql;
            """;

        string sqlServer = Translate<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, definition);
        Assert(sqlServer.Contains("=100.00", StringComparison.Ordinal), "SQL Server 应保留参数默认值：" + sqlServer);

        string oracle = Translate<Function>(DatabaseType.Postgres, DatabaseType.Oracle, definition);
        Assert(oracle.Contains("DEFAULT 100.00", StringComparison.OrdinalIgnoreCase), "Oracle 应保留参数默认值：" + oracle);

        AssertRejected<Function>(DatabaseType.Postgres, DatabaseType.MySql, definition, "default values");
    }

    /// <summary>无法保证语义的签名/正文必须显式拒绝，而不是生成看似可执行的脚本。</summary>
    private static void CheckUnsupportedContractsAreRejected()
    {
        AssertRejected<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE FUNCTION f_nums(n integer) RETURNS SETOF integer AS $$
            BEGIN
              RETURN NEXT n;
            END;
            $$ LANGUAGE plpgsql;
            """, "set-returning");

        AssertRejected<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE FUNCTION f_t(a integer) RETURNS TABLE(id integer, nm varchar) AS $$
            BEGIN
              RETURN QUERY SELECT a, 'x'::varchar;
            END;
            $$ LANGUAGE plpgsql;
            """, "RETURNS clause");

        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE PROCEDURE p_o(IN a integer, OUT b integer) AS $$
            BEGIN
              b := a + 1;
            END;
            $$ LANGUAGE plpgsql;
            """, "OUT");

        AssertRejected<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE FUNCTION "MyFunc"("A" integer) RETURNS integer AS $$
            BEGIN
              RETURN "A";
            END;
            $$ LANGUAGE plpgsql;
            """, "Quoted parameter");

        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE PROCEDURE p_branch(p_id integer) AS $$
            BEGIN
              IF p_id > 0 THEN
                INSERT INTO log(msg) VALUES ('ok');
              END IF;
            END;
            $$ LANGUAGE plpgsql;
            """, "outside the converted subset");

        AssertRejected<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE FUNCTION f_bad(p_flag boolean) RETURNS integer AS $$
            BEGIN
              RAISE NOTICE 'text';
            END;
            $$ LANGUAGE plpgsql;
            """, "outside the converted subset");

        AssertRejected<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE FUNCTION f_cnt(p_min integer) RETURNS integer AS $$
              SELECT count(*) FROM acc WHERE amount > p_min
            $$ LANGUAGE sql;
            """, "single-column SELECT");

        AssertRejected<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE FUNCTION f_dml(p_id integer) RETURNS integer AS $$
            BEGIN
              INSERT INTO log(msg) VALUES ('x');
              RETURN p_id;
            END;
            $$ LANGUAGE plpgsql;
            """, "scalar function cannot contain");
    }

    /// <summary>SELECT ... INTO &lt;变量&gt; 只有 T-SQL 生成器能正确表达，其它目标必须拒绝。</summary>
    private static void CheckSelectIntoIsTargetChecked()
    {
        const string definition = """
            CREATE OR REPLACE PROCEDURE p_sel(p_id integer) AS $$
            DECLARE
              v_name varchar;
            BEGIN
              SELECT name INTO v_name FROM acc WHERE id = p_id;
              INSERT INTO log(msg) VALUES (v_name);
            END;
            $$ LANGUAGE plpgsql;
            """;

        string sqlServer = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, definition);
        Assert(sqlServer.Contains("INTO @v_name", StringComparison.OrdinalIgnoreCase),
            "SQL Server 应生成 SELECT ... INTO 变量：" + sqlServer);

        foreach (DatabaseType target in new[] { DatabaseType.MySql, DatabaseType.Oracle })
        {
            AssertRejected<Procedure>(DatabaseType.Postgres, target, definition, "SELECT ... INTO");
        }
    }

    /// <summary>PostgreSQL 源的类型别名（varchar / int4 / float8）在 CAST 里也要能命中映射。</summary>
    private static void CheckTypeAliasesInCasts()
    {
        string sql = Translate<View>(DatabaseType.Postgres, DatabaseType.SqlServer,
            "CREATE VIEW public.v_probe AS SELECT (a.amount)::varchar(20) AS txt FROM acc a;");

        Assert(sql.Contains("varchar(20)", StringComparison.OrdinalIgnoreCase),
            "CAST 到 varchar(20) 应映射为目标类型而不是报无映射：" + sql);
    }

    private static string Translate<T>(DatabaseType sourceType, DatabaseType targetType, string definition)
        where T : ScriptDbObject, new()
    {
        var source = DbInterpreterHelper.GetDbInterpreter(sourceType, new ConnectionInfo(), new DbInterpreterOption());
        var target = DbInterpreterHelper.GetDbInterpreter(targetType, new ConnectionInfo(), new DbInterpreterOption
        {
            ScriptOutputMode = GenerateScriptOutputMode.WriteToString,
        });
        var option = new DbConverterOption { OutputRemindInformation = false, ContinueWhenErrorOccurs = true };

        var script = new T { Definition = definition, Name = "probe" };

        new ScriptTranslator<T>(source, target, new[] { script }) { Option = option, AutoMakeupSchemaName = false }.Translate();

        return script.Definition ?? string.Empty;
    }

    private static void AssertRejected<T>(DatabaseType sourceType, DatabaseType targetType, string definition, string reason)
        where T : ScriptDbObject, new()
    {
        string? sql = null;

        try
        {
            sql = Translate<T>(sourceType, targetType, definition);
        }
        catch (Exception ex) when (ex.Message.Contains(reason, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        throw new InvalidOperationException(
            $"{sourceType}→{targetType} 例程应拒绝并提示 '{reason}'，实际生成：{sql}");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
