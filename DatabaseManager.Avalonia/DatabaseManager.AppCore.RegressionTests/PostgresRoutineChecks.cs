using DatabaseConverter.Core;
using DatabaseConverter.Model;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using System.Text.RegularExpressions;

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
        CheckControlFlow();
        CheckCaseStatement();
        CheckRaiseStatements();
        CheckConcatAndCastTargets();
        CheckCursorForLoops();
        CheckOrderByIsKept();
        CheckExceptionBlocks();
        CheckSqlLanguageBody();
        CheckSqlLanguageTableQuery();
        CheckParameterDefaults();
        CheckTypeAliasesInCasts();
        CheckSelectIntoIsTargetChecked();
        CheckUnsupportedContractsAreRejected();
        CheckSqlServerSequentialCursor();

        Console.WriteLine("PostgreSQL routine checks passed: parameters, straight-line bodies, control flow, cursor FOR loops, EXCEPTION blocks, ORDER BY, CASE, RAISE, concatenation, postfix casts, defaults and rejected contracts.");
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

    /// <summary>IF / ELSIF / ELSE / END IF 必须按块结构翻译，不能被分号切碎；分支里的 RETURN 要参与返回路径判定。</summary>
    private static void CheckControlFlow()
    {
        const string branching = """
            CREATE OR REPLACE PROCEDURE public.p_branch(p_id integer) AS $body$
            BEGIN
              IF p_id > 0 THEN
                INSERT INTO log(msg) VALUES ('ok');
              ELSIF p_id = 0 THEN
                UPDATE acc SET name = 'zero' WHERE id = p_id;
              ELSE
                DELETE FROM tmp WHERE id = p_id;
              END IF;
            END;
            $body$ LANGUAGE plpgsql;
            """;

        string sqlServer = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, branching);
        Assert(Regex.IsMatch(sqlServer, @"IF\s+@p_id\s*>\s*0", RegexOptions.IgnoreCase),
            "IF 条件里的参数必须改写成目标变量：" + sqlServer);
        Assert(Regex.IsMatch(sqlServer, @"ELSE\s+IF\s+@p_id\s*=\s*0", RegexOptions.IgnoreCase),
            "T-SQL 没有 ELSEIF 关键字，多分支必须输出 ELSE IF：" + sqlServer);
        Assert(!Regex.IsMatch(sqlServer, @"\bELSEIF\b", RegexOptions.IgnoreCase),
            "不能把 ELSEIF 原样输出到 T-SQL：" + sqlServer);
        Assert(sqlServer.Contains("INSERT INTO [log]", StringComparison.OrdinalIgnoreCase)
               && sqlServer.Contains("[acc]", StringComparison.OrdinalIgnoreCase)
               && sqlServer.Contains("[tmp]", StringComparison.OrdinalIgnoreCase),
            "每个分支的正文都要保留：" + sqlServer);

        string oracle = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.Oracle, branching);
        Assert(Regex.IsMatch(oracle, @"ELSIF\s+", RegexOptions.IgnoreCase) && oracle.Contains("END IF", StringComparison.OrdinalIgnoreCase),
            "Oracle 应输出 ELSIF ... END IF：" + oracle);

        // 分支里 RETURN：带 ELSE 且所有分支都返回时，整个 IF 就是函数的返回路径。
        const string returning = """
            CREATE OR REPLACE FUNCTION public.f_sign(p_v integer) RETURNS integer AS $body$
            BEGIN
              IF p_v > 0 THEN
                RETURN 1;
              ELSE
                RETURN -1;
              END IF;
            END;
            $body$ LANGUAGE plpgsql;
            """;

        string sign = Translate<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, returning);
        Assert(Regex.IsMatch(sign, @"IF\s+@p_v\s*>\s*0", RegexOptions.IgnoreCase),
            "函数分支的条件同样要改写参数：" + sign);
        Assert(Regex.IsMatch(sign, @"RETURN\s+1\b", RegexOptions.IgnoreCase)
               && Regex.IsMatch(sign, @"RETURN\s+-1\b", RegexOptions.IgnoreCase),
            "分支里的 RETURN 字面量不能加引用符：" + sign);
        // Msg 455：SQL Server 不做控制流分析，分支里的 RETURN 不算最后一条语句。
        Assert(Regex.IsMatch(sign, @"RETURN\s+NULL\s*;\s*END", RegexOptions.IgnoreCase),
            "分支返回的标量函数要补一条不可达的 RETURN 才符合 T-SQL 语法：" + sign);

        // 没有 ELSE 的 IF 无法保证所有路径都有返回值，必须拒绝。
        AssertRejected<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE FUNCTION public.f_maybe(p_v integer) RETURNS integer AS $body$
            BEGIN
              IF p_v > 0 THEN
                RETURN 1;
              END IF;
            END;
            $body$ LANGUAGE plpgsql;
            """, "on every path");

        // WHILE ... LOOP 交给各目标的循环生成器：T-SQL 是 WHILE ... BEGIN END，其余是 ... LOOP / ... DO。
        const string looping = """
            CREATE OR REPLACE PROCEDURE public.p_tick(p_max integer) AS $body$
            DECLARE
              v_i integer := 0;
            BEGIN
              WHILE v_i < p_max LOOP
                v_i := v_i + 1;
                INSERT INTO log(msg) VALUES ('tick');
              END LOOP;
            END;
            $body$ LANGUAGE plpgsql;
            """;

        string loopSqlServer = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, looping);
        Assert(Regex.IsMatch(loopSqlServer, @"WHILE\s+@v_i\s*<\s*@p_max", RegexOptions.IgnoreCase),
            "WHILE 条件里的变量必须改写成目标变量：" + loopSqlServer);
        Assert(loopSqlServer.Contains("SET @v_i = @v_i + 1", StringComparison.OrdinalIgnoreCase),
            "循环体里的赋值必须保留：" + loopSqlServer);
        Assert(!loopSqlServer.Contains("[v_i]", StringComparison.OrdinalIgnoreCase),
            "循环变量不能被当作列名加引用符：" + loopSqlServer);

        foreach (DatabaseType target in new[] { DatabaseType.Oracle, DatabaseType.MySql, DatabaseType.Postgres })
        {
            string sql = Translate<Procedure>(DatabaseType.Postgres, target, looping);
            string expected = target == DatabaseType.MySql ? "END WHILE" : "END LOOP";

            Assert(sql.Contains(expected, StringComparison.OrdinalIgnoreCase),
                $"{target} 应输出 {expected}：" + sql);
        }

        // FOR ... IN 1..n 展开成 WHILE；FOR ... IN SELECT 需要游标，必须拒绝。
        const string counting = """
            CREATE OR REPLACE PROCEDURE public.p_count(p_max integer) AS $body$
            DECLARE
              v_sum integer := 0;
            BEGIN
              FOR v_i IN 1..p_max LOOP
                v_sum := v_sum + v_i;
              END LOOP;
            END;
            $body$ LANGUAGE plpgsql;
            """;

        string forSqlServer = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, counting);
        Assert(Regex.IsMatch(forSqlServer, @"DECLARE\s+@v_i\s+INT", RegexOptions.IgnoreCase),
            "T-SQL 的整数 FOR 迭代变量必须显式声明：" + forSqlServer);
        Assert(Regex.IsMatch(forSqlServer, @"DECLARE @__dbm_for_end_1 INT\s*=\s*@p_max;", RegexOptions.IgnoreCase)
               && Regex.IsMatch(forSqlServer, @"WHILE\s+@v_i\s*<=\s*@__dbm_for_end_1", RegexOptions.IgnoreCase)
               && forSqlServer.Contains("IF @v_i=@__dbm_for_end_1 BREAK;", StringComparison.OrdinalIgnoreCase),
            "整数 FOR 要预先保存边界，并在最后一轮结束时避免自增溢出：" + forSqlServer);
        Assert(forSqlServer.Contains("SET @v_i= @v_i+1", StringComparison.OrdinalIgnoreCase),
            "整数 FOR 需要自增步进：" + forSqlServer);
        Assert(!forSqlServer.Contains("@@", StringComparison.Ordinal),
            "迭代变量不能既加 @ 又被处理器加一次：" + forSqlServer);
        Assert(forSqlServer.Contains("@v_sum = @v_sum + @v_i", StringComparison.OrdinalIgnoreCase),
            "循环体里的迭代变量引用必须改成目标变量：" + forSqlServer);

        string forOracle = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.Oracle, counting);
        Assert(Regex.IsMatch(forOracle, @"FOR\s+v_i\s+IN\s+1\.\.p_max\s+LOOP", RegexOptions.IgnoreCase),
            "Oracle 保留原生整数 FOR 写法：" + forOracle);
        Assert(!forOracle.Contains("\"v_i\"", StringComparison.Ordinal),
            "迭代变量不能被当成列名加引用符：" + forOracle);

        string forMySql = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.MySql, counting);
        Assert(forMySql.Contains("v_sum + v_i", StringComparison.OrdinalIgnoreCase),
            "MySQL 循环体里的迭代变量不能被加反引号：" + forMySql);
        Assert(Regex.IsMatch(forMySql, @"SET __dbm_for_end_1\s*=\s*p_max;[\s\S]*?(\w+):\s*WHILE v_i\s*<=\s*__dbm_for_end_1[\s\S]*?IF v_i\s*=\s*__dbm_for_end_1 THEN\s+LEAVE \1;", RegexOptions.IgnoreCase),
            "MySQL 整数 FOR 要预先保存边界，并从当前 WHILE 退出：" + forMySql);

        const string reverseLoop = """
            CREATE OR REPLACE PROCEDURE public.p_rev(p_max integer) AS $body$
            DECLARE
              v_sum integer := 0;
            BEGIN
              FOR v_i IN REVERSE p_max..1 LOOP
                v_sum := v_sum + v_i;
              END LOOP;
            END;
            $body$ LANGUAGE plpgsql;
            """;
        string reversed = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, reverseLoop);
        Assert(Regex.IsMatch(reversed, @"SET\s+@v_i\s*=\s*@p_max", RegexOptions.IgnoreCase)
               && Regex.IsMatch(reversed, @"DECLARE @__dbm_for_end_1 INT\s*=\s*1;", RegexOptions.IgnoreCase)
               && Regex.IsMatch(reversed, @"WHILE\s+@v_i\s*>=\s*@__dbm_for_end_1", RegexOptions.IgnoreCase),
            "REVERSE 区间要从上界往下走：" + reversed);
        string oracleReverse = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.Oracle, reverseLoop);
        Assert(Regex.IsMatch(oracleReverse, @"REVERSE\s+1\s*\.\.\s*p_max\s+LOOP", RegexOptions.IgnoreCase),
            "Oracle 的 REVERSE 区间仍按下界到上界书写：" + oracleReverse);
        string postgresReverse = Translate<Procedure>(DatabaseType.Oracle, DatabaseType.Postgres, oracleReverse);
        Assert(Regex.IsMatch(postgresReverse, @"REVERSE\s+p_max\s*\.\.\s*1\s+LOOP", RegexOptions.IgnoreCase),
            "PostgreSQL 的原生循环必须从上界往下走：" + postgresReverse);

        // FOR ... IN SELECT 是隐式游标：Oracle / PostgreSQL 原生支持（见 CheckCursorForLoops），
        // T-SQL / MySQL 需要按列声明带类型的变量，必须拒绝。
        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE PROCEDURE public.p_cursor_for(p_max integer) AS $body$
            BEGIN
              FOR v_row IN SELECT id FROM acc LOOP
                INSERT INTO log(msg) VALUES ('x');
              END LOOP;
            END;
            $body$ LANGUAGE plpgsql;
            """, "no equivalent in the target");

        // 裸 LOOP + EXIT WHEN：T-SQL 用 WHILE 1=1 + BREAK，Oracle 用 EXIT WHEN，MySQL 用带标签的 LEAVE。
        const string exiting = """
            CREATE OR REPLACE PROCEDURE public.p_exit(p_max integer) AS $body$
            DECLARE
              v_i integer := 0;
            BEGIN
              LOOP
                v_i := v_i + 1;
                EXIT WHEN v_i >= p_max;
              END LOOP;
            END;
            $body$ LANGUAGE plpgsql;
            """;

        string exitSqlServer = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, exiting);
        Assert(exitSqlServer.Contains("WHILE 1=1", StringComparison.OrdinalIgnoreCase),
            "裸 LOOP 在 T-SQL 里没有条件，应输出 WHILE 1=1：" + exitSqlServer);
        Assert(Regex.IsMatch(exitSqlServer, @"IF\s+@v_i\s*>=\s*@p_max\s+BEGIN\s+BREAK", RegexOptions.IgnoreCase),
            "EXIT WHEN 应生成条件 BREAK：" + exitSqlServer);

        string exitMySql = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.MySql, exiting);
        Assert(Regex.IsMatch(exitMySql, @"\bw\d+\s*:\s*LOOP", RegexOptions.IgnoreCase)
               && Regex.IsMatch(exitMySql, @"LEAVE\s+w\d+", RegexOptions.IgnoreCase),
            "MySQL 的裸 LOOP 需要标签才能 LEAVE：" + exitMySql);

        string exitOracle = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.Oracle, exiting);
        Assert(Regex.IsMatch(exitOracle, @"EXIT\s+WHEN\s+v_i\s*>=\s*p_max", RegexOptions.IgnoreCase),
            "Oracle 直接输出 EXIT WHEN：" + exitOracle);

        // 条件里的函数调用也要走函数名翻译与参数改写，不能被当成列名加引用符。
        string conditional = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE PROCEDURE public.p_fn(p_id integer) AS $body$
            BEGIN
              IF coalesce(p_id, 0) > 0 THEN
                INSERT INTO log(msg) VALUES ('ok');
              END IF;
            END;
            $body$ LANGUAGE plpgsql;
            """);

        Assert(Regex.IsMatch(conditional, @"IF\s+[A-Za-z_]+\s*\(\s*@p_id", RegexOptions.IgnoreCase),
            "IF 条件里的函数调用应保留调用形态并改写参数：" + conditional);
        Assert(!conditional.Contains("[coalesce]", StringComparison.OrdinalIgnoreCase),
            "条件里的函数名不能被当作列名加引用符：" + conditional);
    }

    /// <summary>CASE 语句：简单式与搜索式都要能翻译；T-SQL 没有该语句形态，必须展开成 IF / ELSE IF。</summary>
    private static void CheckCaseStatement()
    {
        const string simple = """
            CREATE OR REPLACE PROCEDURE public.p_case(p_kind integer) AS $body$
            DECLARE
              v_label varchar(20) := 'none';
            BEGIN
              CASE p_kind
                WHEN 1 THEN
                  v_label := 'one';
                WHEN 2 THEN
                  v_label := 'two';
                ELSE
                  v_label := 'other';
              END CASE;
              UPDATE acc SET name = v_label WHERE id = p_kind;
            END;
            $body$ LANGUAGE plpgsql;
            """;

        string sqlServer = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, simple);
        Assert(Regex.IsMatch(sqlServer, @"IF\s+@p_kind\s*=\s*1", RegexOptions.IgnoreCase),
            "简单式 CASE 在 T-SQL 里要展开成 IF <操作数>=<值>：" + sqlServer);
        Assert(Regex.IsMatch(sqlServer, @"ELSE\s+IF\s+@p_kind\s*=\s*2", RegexOptions.IgnoreCase),
            "第二个 WHEN 要展开成 ELSE IF：" + sqlServer);
        Assert(!Regex.IsMatch(sqlServer, @"\bCASE\b", RegexOptions.IgnoreCase),
            "T-SQL 没有 CASE 语句，不能原样输出：" + sqlServer);
        Assert(sqlServer.Contains("SET @v_label = 'one'", StringComparison.OrdinalIgnoreCase),
            "每个 WHEN 分支的正文都要保留：" + sqlServer);
        Assert(!sqlServer.Contains("[p_kind]", StringComparison.OrdinalIgnoreCase),
            "CASE 操作数不能被当成列名加引用符：" + sqlServer);

        foreach (DatabaseType target in new[] { DatabaseType.Oracle, DatabaseType.MySql, DatabaseType.Postgres })
        {
            string sql = Translate<Procedure>(DatabaseType.Postgres, target, simple);

            Assert(Regex.IsMatch(sql, @"CASE\s+p_kind\s+WHEN\s+1\s+THEN", RegexOptions.IgnoreCase),
                $"{target} 应保留原生简单式 CASE：" + sql);
            Assert(sql.Contains("END CASE", StringComparison.OrdinalIgnoreCase),
                $"{target} 必须以 END CASE 收尾：" + sql);
        }

        // 搜索式 CASE：没有操作数，WHEN 后面直接是条件。
        string searched = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE PROCEDURE public.p_scase(p_qty integer) AS $body$
            BEGIN
              CASE
                WHEN p_qty > 100 THEN
                  INSERT INTO log(msg) VALUES ('big');
                ELSE
                  INSERT INTO log(msg) VALUES ('small');
              END CASE;
            END;
            $body$ LANGUAGE plpgsql;
            """);

        Assert(Regex.IsMatch(searched, @"IF\s+@p_qty\s*>\s*100", RegexOptions.IgnoreCase),
            "搜索式 CASE 的 WHEN 条件要原样作为 IF 条件：" + searched);
        Assert(searched.Contains("INSERT INTO [log]", StringComparison.OrdinalIgnoreCase),
            "搜索式 CASE 的分支正文要保留：" + searched);

        const string withoutElse = """
            CREATE OR REPLACE PROCEDURE public.p_scase(p_qty integer) AS $body$
            BEGIN
              CASE
                WHEN p_qty > 100 THEN
                  INSERT INTO log(msg) VALUES ('big');
              END CASE;
            END;
            $body$ LANGUAGE plpgsql;
            """;
        string searchedOracle = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.Oracle, withoutElse);
        Assert(Regex.IsMatch(searchedOracle, @"CASE\s+WHEN\s+p_qty\s*>\s*100\s+THEN", RegexOptions.IgnoreCase),
            "搜索式 CASE 在 Oracle 里不能带操作数：" + searchedOracle);
        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, withoutElse, "CASE_NOT_FOUND");

        // 带 ELSE 的 CASE 覆盖全部取值，可以作为函数的返回路径。
        string function = Translate<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE FUNCTION public.f_case(p_kind integer) RETURNS integer AS $body$
            BEGIN
              CASE p_kind
                WHEN 1 THEN
                  RETURN 10;
                ELSE
                  RETURN 0;
              END CASE;
            END;
            $body$ LANGUAGE plpgsql;
            """);
        Assert(function.Contains("RETURN 10", StringComparison.OrdinalIgnoreCase)
               && function.Contains("RETURN 0", StringComparison.OrdinalIgnoreCase),
            "CASE 分支里的 RETURN 要保留：" + function);
        Assert(Regex.IsMatch(function, @"RETURN\s+NULL\s*;\s*END", RegexOptions.IgnoreCase),
            "SQL Server 要求标量函数最后一条语句字面是 RETURN（Msg 455），分支返回不够：" + function);

        // 没有 ELSE 的 CASE 可能一条分支都不匹配，函数不一定有返回值。
        AssertRejected<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE FUNCTION public.f_kind(p_kind integer) RETURNS integer AS $body$
            BEGIN
              CASE p_kind
                WHEN 1 THEN
                  RETURN 10;
              END CASE;
            END;
            $body$ LANGUAGE plpgsql;
            """, "on every path");

        // 一个 WHEN 带多个值（WHEN 1, 2 THEN）需要拆成分支，不能静默丢掉其中一个值。
        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE PROCEDURE public.p_multi(p_kind integer) AS $body$
            BEGIN
              CASE p_kind
                WHEN 1, 2 THEN
                  INSERT INTO log(msg) VALUES ('x');
              END CASE;
            END;
            $body$ LANGUAGE plpgsql;
            """, "several values");

        // 赋值右侧的 CASE 表达式走的是表达式翻译，不能被当成 CASE 语句。
        string expression = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE PROCEDURE public.p_casex(p_kind integer) AS $body$
            DECLARE
              v_note varchar(20);
            BEGIN
              v_note := CASE p_kind WHEN 1 THEN 'a' ELSE 'b' END;
              INSERT INTO log(msg) VALUES (v_note);
            END;
            $body$ LANGUAGE plpgsql;
            """);
        Assert(expression.Contains("SET @v_note = CASE @p_kind WHEN 1 THEN 'a' ELSE 'b' END",
                StringComparison.OrdinalIgnoreCase),
            "赋值里的 CASE 表达式要保持表达式形态：" + expression);
    }

    /// <summary>RAISE EXCEPTION / 非致命消息：四个目标都有等价写法；格式参数按目标拼成消息表达式，LOG/DEBUG 拒绝。</summary>
    private static void CheckRaiseStatements()
    {
        const string raising = """
            CREATE OR REPLACE PROCEDURE public.p_raise(p_id integer) AS $body$
            BEGIN
              IF p_id IS NULL THEN
                RAISE EXCEPTION 'p_id is null';
              END IF;
              UPDATE acc SET name = 'x' WHERE id = p_id;
            END;
            $body$ LANGUAGE plpgsql;
            """;

        string sqlServer = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, raising);
        Assert(sqlServer.Contains("THROW 50000, @__dbm_raise_1, 1;", StringComparison.OrdinalIgnoreCase)
               && sqlServer.Contains("CONVERT(nvarchar(max), 'p_id is null')", StringComparison.OrdinalIgnoreCase),
            "T-SQL 应用 THROW 中断过程，并保留消息：" + sqlServer);
        // 消息字面量里的参数名不是标识符，不能被改写成 @p_id。
        Assert(!sqlServer.Contains("'@p_id is null'", StringComparison.OrdinalIgnoreCase),
            "消息字面量里的参数名不能被改写成目标变量：" + sqlServer);

        string oracle = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.Oracle, raising);
        Assert(oracle.Contains("RAISE_APPLICATION_ERROR(-20000,'p_id is null')", StringComparison.OrdinalIgnoreCase),
            "Oracle 应输出 RAISE_APPLICATION_ERROR：" + oracle);

        string mySql = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.MySql, raising);
        Assert(mySql.Contains("SET __dbm_raise_1 = 'p_id is null';", StringComparison.OrdinalIgnoreCase)
               && mySql.Contains("SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT=__dbm_raise_1;", StringComparison.OrdinalIgnoreCase),
            "MySQL 应输出 SIGNAL SQLSTATE：" + mySql);

        string postgres = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.Postgres, raising);
        Assert(postgres.Contains("RAISE EXCEPTION 'p_id is null'", StringComparison.OrdinalIgnoreCase),
            "PostgreSQL 目标应保留原写法：" + postgres);

        // SQL Server 和 MySQL 需要先求值，再把变量交给 THROW 或 SIGNAL。
        const string dynamicMessage = """
            CREATE OR REPLACE PROCEDURE public.p_dyn(p_id integer) AS $body$
            DECLARE
              __dbm_raise_1 varchar(100) := 'bad';
            BEGIN
              RAISE EXCEPTION USING MESSAGE = __dbm_raise_1 || '%';
            END;
            $body$ LANGUAGE plpgsql;
            """;
        string dynamicSqlServer = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, dynamicMessage);
        Assert(dynamicSqlServer.Contains("@__dbm_raise_1 + '%'", StringComparison.OrdinalIgnoreCase)
               && dynamicSqlServer.Contains("N'%', N'%%'", StringComparison.OrdinalIgnoreCase)
               && dynamicSqlServer.Contains("THROW 50000, @__dbm_raise_2, 1;", StringComparison.OrdinalIgnoreCase),
            "THROW 消息应先求值并转义百分号，生成变量不能覆盖已有变量：" + dynamicSqlServer);
        string dynamicMySql = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.MySql, dynamicMessage);
        Assert(Regex.IsMatch(dynamicMySql, @"SET __dbm_raise_2 = CONCAT\(\s*__dbm_raise_1\s*,\s*'%'\s*\);", RegexOptions.IgnoreCase)
               && dynamicMySql.Contains("MESSAGE_TEXT=__dbm_raise_2;", StringComparison.OrdinalIgnoreCase),
            "SIGNAL 应引用已求值的局部变量：" + dynamicMySql);

        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE PROCEDURE public.p_named() AS $body$
            BEGIN RAISE unique_violation USING MESSAGE = 'duplicate'; END;
            $body$ LANGUAGE plpgsql;
            """, "SQLSTATE");
        string literalMessage = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE PROCEDURE public.p_literal() AS $body$
            BEGIN RAISE EXCEPTION USING MESSAGE = '100%'; END;
            $body$ LANGUAGE plpgsql;
            """);
        Assert(literalMessage.Contains("'100%'", StringComparison.Ordinal), literalMessage);

        // 非致命消息：NOTICE / WARNING / INFO 不中断流程，映射到各目标的消息输出。
        const string notice = """
            CREATE OR REPLACE PROCEDURE public.p_note(p_id integer) AS $body$
            BEGIN
              RAISE NOTICE 'checking %', p_id;
              RAISE WARNING 'plain';
              RAISE INFO USING MESSAGE = 'value ' || p_id;
            END;
            $body$ LANGUAGE plpgsql;
            """;
        string noticeSqlServer = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, notice);
        Assert(noticeSqlServer.Contains("PRINT CONCAT(N'checking ', ISNULL(CONVERT(nvarchar(max), @p_id), N'<NULL>'));", StringComparison.OrdinalIgnoreCase)
               && noticeSqlServer.Contains("PRINT N'plain';", StringComparison.OrdinalIgnoreCase)
               && noticeSqlServer.Contains("PRINT CONCAT(N'value ', ISNULL(CONVERT(nvarchar(max), @p_id), N'<NULL>'));", StringComparison.OrdinalIgnoreCase)
               && noticeSqlServer.Contains("IF @p_id IS NULL BEGIN ;THROW", StringComparison.OrdinalIgnoreCase),
            "T-SQL 应把非致命 RAISE 转成 PRINT：" + noticeSqlServer);

        string noticeOracle = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.Oracle, notice);
        Assert(noticeOracle.Contains("DBMS_OUTPUT.PUT_LINE(CONCAT('checking ', NVL(CONCAT('', p_id), '<NULL>')));", StringComparison.OrdinalIgnoreCase)
               && noticeOracle.Contains("DBMS_OUTPUT.PUT_LINE('plain');", StringComparison.OrdinalIgnoreCase)
               && noticeOracle.Contains("DBMS_OUTPUT.PUT_LINE(CONCAT('value ', NVL(CONCAT('', p_id), '<NULL>')));", StringComparison.OrdinalIgnoreCase)
               && noticeOracle.Contains("IF p_id IS NULL THEN RAISE_APPLICATION_ERROR", StringComparison.OrdinalIgnoreCase),
            "Oracle 应输出 DBMS_OUTPUT 消息：" + noticeOracle);

        string noticeMySql = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.MySql, notice);
        Assert(noticeMySql.Contains("SET __dbm_notice_1 = CONCAT('checking ', IFNULL(CAST(p_id AS CHAR), '<NULL>'));", StringComparison.OrdinalIgnoreCase)
               && noticeMySql.Contains("SET __dbm_notice_2 = 'plain';", StringComparison.OrdinalIgnoreCase)
               && Regex.Matches(noticeMySql, "SIGNAL SQLSTATE '01000'").Count == 3
               && noticeMySql.Contains("IF p_id IS NULL THEN SIGNAL SQLSTATE '22004'", StringComparison.OrdinalIgnoreCase)
               && !Regex.IsMatch(noticeMySql, @"\bSELECT\b", RegexOptions.IgnoreCase),
            "MySQL 消息不能变成业务结果集；格式参数 NULL 打印 <NULL>，USING MESSAGE 的 NULL 必须报错：" + noticeMySql);

        const string prefix = "CREATE OR REPLACE PROCEDURE public.p_notice(p_id integer, p_text text) AS $b$ BEGIN ";
        const string suffix = "; END; $b$ LANGUAGE plpgsql;";
        string chinese = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer,
            prefix + "RAISE NOTICE '中文提示'" + suffix);
        Assert(chinese.Contains("PRINT N'中文提示'"), chinese);
        string path = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.MySql,
            prefix + @"RAISE NOTICE 'C:\temp\x'" + suffix);
        Assert(path.Contains("CONVERT(X'433A5C74656D705C78' USING utf8mb4)"), path);
        _ = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.MySql,
            prefix + "RAISE WARNING '" + new string('x', 117) + "%', p_id" + suffix);
        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.MySql,
            prefix + "RAISE WARNING '" + new string('x', 118) + "%', p_id" + suffix, "128-character");
        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.MySql,
            prefix + "RAISE INFO '%', p_text" + suffix, "128-character");
        string constants = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.MySql,
            prefix + "RAISE INFO '% / % / %', '', NULL, '中文'" + suffix);
        Assert(constants.Contains("'<NULL>'") && constants.Contains("'中文'") && !constants.Contains("SELECT "),
            "常量格式参数的长度可证明，并要区分空字符串和 NULL：" + constants);
        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.MySql,
            prefix + "RAISE INFO '😀⚡'" + suffix, "utf8mb3");
        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.Oracle,
            prefix + "RAISE NOTICE USING MESSAGE = (p_id + 2)::text" + suffix, "computed USING MESSAGE");
        string escaped = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer,
            prefix + "RAISE INFO USING MESSAGE = 'it''s 100% + || 中文'" + suffix);
        Assert(escaped.Contains("PRINT N'it''s 100% + || 中文'"), escaped);

        // 字面量里的 % 与 + 不能被当作格式符或拼接运算符改写。
        string noticeLiteral = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.Oracle, """
            CREATE OR REPLACE PROCEDURE public.p_lit() AS $body$
            BEGIN RAISE NOTICE '100%% ready a+b'; END;
            $body$ LANGUAGE plpgsql;
            """);
        Assert(noticeLiteral.Contains("DBMS_OUTPUT.PUT_LINE('100% ready a+b');", StringComparison.Ordinal),
            "非致命消息的字面量应保留 % 与 +：" + noticeLiteral);

        // LOG / DEBUG 只写服务器日志，各目标没有对应的客户端消息通道。
        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE PROCEDURE public.p_log() AS $body$
            BEGIN RAISE LOG 'server side only'; END;
            $body$ LANGUAGE plpgsql;
            """, "server log");
        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE PROCEDURE public.p_debug() AS $body$
            BEGIN RAISE DEBUG 'server side only'; END;
            $body$ LANGUAGE plpgsql;
            """, "server log");

        // 格式参数：按目标拼成 CONCAT 消息表达式，%% 还原为字面量 %，后续语句坐标保持正确。
        const string formatted = """
            CREATE OR REPLACE PROCEDURE public.p_fmt(p_id integer, p_name varchar(50)) AS $body$
            BEGIN
              RAISE EXCEPTION 'it''s id=% (done %%) for %', p_id, p_name;
              UPDATE acc SET name = 'after' WHERE id = p_id;
            END;
            $body$ LANGUAGE plpgsql;
            """;
        string fmtSqlServer = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, formatted);
        Assert(fmtSqlServer.Contains("CONCAT(CONCAT(CONCAT(N'it''s id=', ISNULL(CONVERT(nvarchar(max), @p_id), N'<NULL>')), N' (done %) for '), ISNULL(CONVERT(nvarchar(max), @p_name), N'<NULL>'))", StringComparison.OrdinalIgnoreCase)
               && fmtSqlServer.Contains("THROW 50000, @__dbm_raise_1, 1;", StringComparison.OrdinalIgnoreCase)
               && fmtSqlServer.Contains("WHERE [id] = @p_id", StringComparison.OrdinalIgnoreCase),
            "T-SQL 应把格式参数拼成 CONCAT 并保留后续语句：" + fmtSqlServer);

        string fmtOracle = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.Oracle, formatted);
        Assert(fmtOracle.Contains("RAISE_APPLICATION_ERROR(-20000,CONCAT(CONCAT(CONCAT('it''s id=', NVL(CONCAT('', p_id), '<NULL>')), ' (done %) for '), NVL(CONCAT('', p_name), '<NULL>')));", StringComparison.OrdinalIgnoreCase)
               && fmtOracle.Contains("WHERE \"id\" = p_id", StringComparison.OrdinalIgnoreCase),
            "Oracle 应用二元嵌套 CONCAT 生成消息并保留后续语句：" + fmtOracle);

        string fmtMySql = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.MySql, formatted);
        Assert(fmtMySql.Contains("SET __dbm_raise_1 = CONCAT(CONCAT(CONCAT('it''s id=', IFNULL(CAST(p_id AS CHAR), '<NULL>')), ' (done %) for '), IFNULL(CAST(p_name AS CHAR), '<NULL>'));", StringComparison.OrdinalIgnoreCase)
               && fmtMySql.Contains("SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT=__dbm_raise_1;", StringComparison.OrdinalIgnoreCase)
               && fmtMySql.Contains("WHERE `id` = p_id", StringComparison.OrdinalIgnoreCase),
            "MySQL 应生成 CONCAT 消息并保留后续语句：" + fmtMySql);

        // 格式参数里的 :: 先归一化为 CAST，再随消息表达式一起映射到目标类型。
        string fmtCast = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE PROCEDURE public.p_fmt_cast(p_id integer) AS $body$
            BEGIN
              RAISE EXCEPTION '100%% done: id=%', p_id::varchar(20);
            END;
            $body$ LANGUAGE plpgsql;
            """);
        Assert(fmtCast.Contains("CONCAT(N'100% done: id=', ISNULL(CONVERT(nvarchar(max), CONVERT(varchar(20),@p_id)), N'<NULL>'))", StringComparison.OrdinalIgnoreCase),
            "格式参数里的后置转换应映射为目标类型：" + fmtCast);

        string escapedPercent = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.MySql, """
            CREATE OR REPLACE PROCEDURE public.p_percent() AS $body$
            BEGIN RAISE EXCEPTION '100%%'; END;
            $body$ LANGUAGE plpgsql;
            """);
        Assert(escapedPercent.Contains("SET __dbm_raise_1 = '100%';", StringComparison.Ordinal), escapedPercent);

        // 占位符数量必须与参数数量一致，否则 PostgreSQL 运行期也会报错。
        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE PROCEDURE public.p_fmt_few(p_id integer) AS $body$
            BEGIN
              RAISE EXCEPTION 'id=% and %', p_id;
            END;
            $body$ LANGUAGE plpgsql;
            """, "fewer arguments");

        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE PROCEDURE public.p_fmt_many(p_id integer, p_name varchar(50)) AS $body$
            BEGIN
              RAISE EXCEPTION 'id=%', p_id, p_name;
            END;
            $body$ LANGUAGE plpgsql;
            """, "placeholder(s)");

        // 裸 RAISE 重抛当前异常，语句本身没有消息，暂时不转换。
        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE PROCEDURE public.p_bare(p_id integer) AS $body$
            BEGIN
              RAISE;
            END;
            $body$ LANGUAGE plpgsql;
            """, "re-raises the current exception");

        // 其它 USING 选项（ERRCODE / DETAIL / HINT）没有跨方言对应物。
        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE PROCEDURE public.p_hint(p_id integer) AS $body$
            BEGIN
              RAISE EXCEPTION USING ERRCODE = '22012', MESSAGE = 'bad';
            END;
            $body$ LANGUAGE plpgsql;
            """, "USING clause");

        // T-SQL 标量函数里不允许 RAISERROR（side-effecting operator）。
        AssertRejected<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE FUNCTION public.f_raise(p_id integer) RETURNS integer AS $body$
            BEGIN
              IF p_id < 0 THEN
                RAISE EXCEPTION 'negative id';
              END IF;
              RETURN p_id;
            END;
            $body$ LANGUAGE plpgsql;
            """, "cannot raise errors");

        // 但 Oracle / PostgreSQL 的函数里 RAISE 是合法的。
        string oracleFunction = Translate<Function>(DatabaseType.Postgres, DatabaseType.Oracle, """
            CREATE OR REPLACE FUNCTION public.f_raise(p_id integer) RETURNS integer AS $body$
            BEGIN
              IF p_id < 0 THEN
                RAISE EXCEPTION 'negative id';
              END IF;
              RETURN p_id;
            END;
            $body$ LANGUAGE plpgsql;
            """);
        Assert(oracleFunction.Contains("RAISE_APPLICATION_ERROR(-20000,'negative id')",
                StringComparison.OrdinalIgnoreCase),
            "Oracle 函数里的 RAISE 应正常转换：" + oracleFunction);

        // MySQL 存储函数不能返回结果集（SELECT 会报 Error 1415），非致命消息在函数里拒绝。
        AssertRejected<Function>(DatabaseType.Postgres, DatabaseType.MySql, """
            CREATE OR REPLACE FUNCTION public.f_note(p_id integer) RETURNS integer AS $body$
            BEGIN
              RAISE NOTICE 'checking %', p_id;
              RETURN p_id;
            END;
            $body$ LANGUAGE plpgsql;
            """, "cannot emit messages");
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

    /// <summary>LANGUAGE sql 的末条单列查询读取表时，按标量子查询语义生成 RETURN (SELECT ...)。</summary>
    private static void CheckSqlLanguageTableQuery()
    {
        const string countQuery = """
            CREATE OR REPLACE FUNCTION public.f_cnt(p_min numeric(18,2))
            RETURNS integer AS $$
              SELECT count(*) FROM acc WHERE amount > p_min
            $$ LANGUAGE sql;
            """;

        string sqlServer = Translate<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, countQuery);
        Assert(Regex.IsMatch(sqlServer, @"RETURN\s*\(\s*SELECT count\(\*\)", RegexOptions.IgnoreCase)
               && sqlServer.Contains("FROM [acc]", StringComparison.OrdinalIgnoreCase)
               && sqlServer.Contains("[amount] > @p_min", StringComparison.OrdinalIgnoreCase)
               && !sqlServer.Contains("$$", StringComparison.Ordinal),
            "LANGUAGE sql 查表正文要生成 RETURN (SELECT ...)，表列加引用符、参数改目标变量：" + sqlServer);

        string oracle = Translate<Function>(DatabaseType.Postgres, DatabaseType.Oracle, countQuery);
        Assert(Regex.IsMatch(oracle, @"RETURN\s*\(\s*SELECT count\(\*\)[\s\S]*FROM ""acc""[\s\S]*""amount"" > p_min[\s\S]*\);", RegexOptions.IgnoreCase),
            "Oracle 的函数返回标量子查询：" + oracle);

        string mySql = Translate<Function>(DatabaseType.Postgres, DatabaseType.MySql, countQuery);
        Assert(Regex.IsMatch(mySql, @"RETURN\s*\(\s*SELECT count\(\*\)[\s\S]*FROM `acc`[\s\S]*`amount` > p_min[\s\S]*\);", RegexOptions.IgnoreCase),
            "MySQL 的函数返回标量子查询：" + mySql);

        string nameQuery = Translate<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE FUNCTION public.f_name(p_id integer)
            RETURNS varchar(200) AS $$
              SELECT name FROM acc WHERE id = p_id AND amount > 0
            $$ LANGUAGE sql;
            """);
        Assert(nameQuery.Contains("[name]", StringComparison.OrdinalIgnoreCase)
               && nameQuery.Contains("[id] = @p_id", StringComparison.OrdinalIgnoreCase),
            "字符串列查询要保留列引用和参数：" + nameQuery);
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

        // SQL Server 的 TRY/CATCH 无法保留 PostgreSQL 异常块的自动回滚语义。
        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE PROCEDURE p_ex(p_id integer) AS $$
            BEGIN
              INSERT INTO log(msg) VALUES ('one');
            EXCEPTION
              WHEN others THEN
                NULL;
            END;
            $$ LANGUAGE plpgsql;
            """, "rolls back");

        // SQL Server 标量函数不允许 PRINT（side-effecting operator），需要移到调用方或过程。
        AssertRejected<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE FUNCTION f_bad(p_flag boolean) RETURNS integer AS $$
            BEGIN
              RAISE NOTICE 'text';
              RETURN 0;
            END;
            $$ LANGUAGE plpgsql;
            """, "cannot print messages");

        // 末条查询必须是单列、非通配符，且不带 CTE / 集合运算。
        AssertRejected<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE FUNCTION f_pair(p_id integer) RETURNS integer AS $$
              SELECT id, amount FROM acc WHERE id = p_id
            $$ LANGUAGE sql;
            """, "single-column SELECT");

        AssertRejected<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE FUNCTION f_star(p_id integer) RETURNS integer AS $$
              SELECT * FROM acc WHERE id = p_id
            $$ LANGUAGE sql;
            """, "wildcard");

        AssertRejected<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE FUNCTION f_union(p_id integer) RETURNS integer AS $$
              SELECT id FROM acc UNION SELECT id FROM log
            $$ LANGUAGE sql;
            """, "CTE or set operation");

        AssertRejected<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE FUNCTION f_cte(p_id integer) RETURNS integer AS $$
              WITH x AS (SELECT id FROM acc) SELECT id FROM x
            $$ LANGUAGE sql;
            """, "CTE or set operation");

        AssertRejected<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE FUNCTION f_dml(p_id integer) RETURNS integer AS $$
            BEGIN
              INSERT INTO log(msg) VALUES ('x');
              RETURN p_id;
            END;
            $$ LANGUAGE plpgsql;
            """, "scalar function cannot contain");
    }

    /// <summary>重新生成 SELECT INTO 变量时必须保留首行和无结果的赋值语义：先置空，再只取一行。</summary>
    private static void CheckSelectIntoIsTargetChecked()
    {
        const string definition = """
            CREATE OR REPLACE PROCEDURE p_sel(p_id integer) AS $$
            DECLARE
              v_name varchar;
            BEGIN
              SELECT name INTO v_name FROM acc WHERE id = p_id ORDER BY id LIMIT 5;
              INSERT INTO log(msg) VALUES (v_name);
            END;
            $$ LANGUAGE plpgsql;
            """;

        string oracle = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.Oracle, definition);
        Assert(oracle.Contains("v_name := NULL;", StringComparison.Ordinal),
            "Oracle 目标必须先把 INTO 变量置空，避免无数据时抛 NO_DATA_FOUND：" + oracle);
        Assert(oracle.Contains("INTO", StringComparison.Ordinal)
               && oracle.Contains("FETCH NEXT 1 ROWS ONLY", StringComparison.Ordinal),
            "Oracle 目标必须把 SELECT INTO 限制为单行：" + oracle);
        Assert(!oracle.Contains("FETCH NEXT 5 ROWS ONLY", StringComparison.Ordinal)
               && oracle.IndexOf("ORDER BY", StringComparison.OrdinalIgnoreCase)
                  < oracle.IndexOf("FETCH NEXT 1 ROWS ONLY", StringComparison.OrdinalIgnoreCase),
            "Oracle 目标必须先排序再限制首行：" + oracle);

        string mySql = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.MySql, definition);
        Assert(mySql.Contains("SET v_name = NULL;", StringComparison.Ordinal),
            "MySQL 目标必须先把 INTO 变量置空，避免无数据时保留旧值：" + mySql);
        Assert(mySql.Contains("LIMIT 0,1", StringComparison.Ordinal)
               && !mySql.Contains("LIMIT 0,5", StringComparison.Ordinal),
            "MySQL 目标必须把 SELECT INTO 限制为单行：" + mySql);

        string sqlServer = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, definition);
        Assert(sqlServer.Contains("SET @v_name = NULL;", StringComparison.Ordinal),
            "SQL Server 目标必须先把 INTO 变量置空，避免无数据时保留旧值：" + sqlServer);
        Assert(sqlServer.Contains("TOP 1", StringComparison.Ordinal)
               && sqlServer.Contains("@v_name=", StringComparison.Ordinal),
            "SQL Server 目标必须用单行赋值查询：" + sqlServer);
        Assert(sqlServer.IndexOf("SET @v_name = NULL;", StringComparison.Ordinal)
               < sqlServer.IndexOf("TOP 1", StringComparison.Ordinal),
            "SQL Server 目标必须先把变量置空再执行赋值查询：" + sqlServer);

        // 多列 INTO 必须各列来自同一行，且目标列与变量一一对应。
        string multi = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE PROCEDURE p_two(p_id integer) AS $$
            DECLARE
              v_name varchar;
              v_amount integer;
            BEGIN
              SELECT name, amount INTO v_name, v_amount FROM acc WHERE id = p_id ORDER BY id;
              INSERT INTO log(msg) VALUES (v_name);
            END;
            $$ LANGUAGE plpgsql;
            """);
        Assert(multi.Contains("SET @v_name = NULL;", StringComparison.Ordinal)
               && multi.Contains("SET @v_amount = NULL;", StringComparison.Ordinal)
               && multi.Contains("@v_name=", StringComparison.Ordinal)
               && multi.Contains("@v_amount=", StringComparison.Ordinal),
            "多列 SELECT INTO 必须逐列先置空再在同一行赋值：" + multi);

        // 偏移会改变取到的是哪一行，且 PG 语法包不保留 OFFSET 值，必须拒绝而不是静默丢行。
        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.Oracle, """
            CREATE OR REPLACE PROCEDURE p_off(p_id integer) AS $$
            DECLARE
              v_name varchar;
            BEGIN
              SELECT name INTO v_name FROM acc WHERE id = p_id LIMIT 1 OFFSET 1;
              INSERT INTO log(msg) VALUES (v_name);
            END;
            $$ LANGUAGE plpgsql;
            """, "OFFSET");
    }

    /// <summary>PostgreSQL 源的类型别名（varchar / int4 / float8）在 CAST 里也要能命中映射。</summary>
    private static void CheckTypeAliasesInCasts()
    {
        string sql = Translate<View>(DatabaseType.Postgres, DatabaseType.SqlServer,
            "CREATE VIEW public.v_probe AS SELECT (a.amount)::varchar(20) AS txt FROM acc a;");

        Assert(sql.Contains("varchar(20)", StringComparison.OrdinalIgnoreCase),
            "CAST 到 varchar(20) 应映射为目标类型而不是报无映射：" + sql);
    }

    /// <summary>
    /// 例程正文里的表达式不经过列翻译器，拼接符和后置类型转换要单独按目标方言处理：
    /// || 只能出现在 PostgreSQL / Oracle；:: 在目标库没有安全映射时显式拒绝。
    /// </summary>
    private static void CheckConcatAndCastTargets()
    {
        const string concat = """
            CREATE OR REPLACE FUNCTION public.f_label(p_v integer) RETURNS varchar AS $body$
            DECLARE
              v_name varchar(100);
            BEGIN
              v_name := 'id=' || p_v;
              RETURN v_name || '-ok';
            END;
            $body$ LANGUAGE plpgsql;
            """;

        string sqlServer = Translate<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, concat);
        Assert(sqlServer.Contains("'id=' + @p_v"),
            "SQL Server 目标必须把 || 换成 +（|| 在 T-SQL 里是语法错误）：" + sqlServer);
        Assert(sqlServer.Contains("@v_name + '-ok'"),
            "变量与字面量拼接同样要换运算符：" + sqlServer);

        string mySql = Translate<Function>(DatabaseType.Postgres, DatabaseType.MySql, concat);
        Assert(mySql.Contains("CONCAT('id='"),
            "MySQL 目标必须把 || 换成 CONCAT（在 MySQL 里 || 是逻辑或）：" + mySql);
        Assert(!mySql.Contains("||"), "MySQL 目标不能残留 ||：" + mySql);

        foreach (DatabaseType target in new[] { DatabaseType.Oracle, DatabaseType.Postgres })
        {
            string sql = Translate<Function>(DatabaseType.Postgres, target, concat);
            Assert(sql.Contains("'id=' || p_v"), $"{target} 支持 ||，必须保留原运算符：" + sql);
        }

        // 两侧都是变量时没有字面量可以依赖，MySQL 也必须整体改写成 CONCAT。
        string variables = Translate<Function>(DatabaseType.Postgres, DatabaseType.MySql, """
            CREATE OR REPLACE FUNCTION public.f_join(p_a varchar, p_b varchar) RETURNS varchar AS $body$
            BEGIN
              RETURN p_a || p_b;
            END;
            $body$ LANGUAGE plpgsql;
            """);
        Assert(variables.Contains("CONCAT(p_a, p_b)"),
            "变量之间的拼接在 MySQL 里必须整体改写成 CONCAT：" + variables);

        // 打开全局「转换拼接符」选项时结果必须一致：不能因为选项开关而残留 ||。
        string withOption = Translate<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE FUNCTION public.f_join(p_a varchar, p_b varchar) RETURNS varchar AS $body$
            BEGIN
              RETURN p_a || p_b;
            END;
            $body$ LANGUAGE plpgsql;
            """, convertConcatChar: true);
        Assert(withOption.Contains("@p_a + @p_b"),
            "打开拼接符选项后 T-SQL 目标同样要换成 +：" + withOption);

        // 字面量里的 || 是普通文本：既不能改写，也不能触发残留检查。
        string literal = Translate<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE FUNCTION public.f_lit() RETURNS varchar AS $body$
            BEGIN
              RETURN 'a || b';
            END;
            $body$ LANGUAGE plpgsql;
            """);
        Assert(literal.Contains("'a || b'"),
            "字符串字面量里的 || 必须原样保留：" + literal);

        // :: 后置转换在目标库没有等价语法：解析前要改写成 CAST(... AS ...) 并映射目标类型，
        // 且改写后变量 token 的坐标仍要能还原出正确名字（转换后还有变量/嵌套转换时最容易错位）。
        const string castFunction = """
            CREATE OR REPLACE FUNCTION public.f_cast(p_a integer, p_b varchar) RETURNS varchar AS $body$
            BEGIN
              RETURN (p_a::varchar(20) || '-' || p_b)::varchar(40);
            END;
            $body$ LANGUAGE plpgsql;
            """;

        string castSqlServer = Translate<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, castFunction);
        Assert(!castSqlServer.Contains("::", StringComparison.Ordinal)
               && castSqlServer.Contains("CONVERT(varchar(20),@p_a)", StringComparison.Ordinal)
               && castSqlServer.Contains("CONVERT(varchar(40),(", StringComparison.Ordinal)
               && castSqlServer.Contains("@p_b", StringComparison.Ordinal),
            "SQL Server 目标必须把 :: 改写为 CAST 并保留转换后的变量引用：" + castSqlServer);

        string castOracle = Translate<Function>(DatabaseType.Postgres, DatabaseType.Oracle, castFunction);
        Assert(!castOracle.Contains("::", StringComparison.Ordinal)
               && castOracle.Contains("TO_CHAR(p_a)", StringComparison.Ordinal)
               && castOracle.Contains("TO_CHAR((TO_CHAR(p_a) || '-' || p_b))", StringComparison.Ordinal),
            "Oracle 目标必须把 :: 改写为 CAST/TO_CHAR 且不丢失嵌套表达式：" + castOracle);

        string castMySql = Translate<Function>(DatabaseType.Postgres, DatabaseType.MySql, castFunction);
        Assert(!castMySql.Contains("::", StringComparison.Ordinal)
               && castMySql.Contains("CONCAT(CONVERT(p_a,CHAR) , '-' , p_b)", StringComparison.Ordinal)
               && castMySql.Contains("CONVERT((CONCAT(", StringComparison.Ordinal),
            "MySQL 目标必须把 :: 改写为 CONVERT/CAST 并保留转换后的变量引用：" + castMySql);

        // 赋值与 DML 里的 :: 走语句级改写，连续两条语句都要命中且坐标不能互相影响。
        const string castProcedure = """
            CREATE OR REPLACE PROCEDURE public.p_cast(p_id integer) AS $$
            DECLARE
              v_name varchar(20);
            BEGIN
              v_name := p_id::varchar(20);
              INSERT INTO log(msg) VALUES (v_name::varchar(10));
            END;
            $$ LANGUAGE plpgsql;
            """;

        string castProcedureSqlServer = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, castProcedure);
        Assert(castProcedureSqlServer.Contains("SET @v_name = CONVERT(varchar(20),@p_id)", StringComparison.Ordinal)
               && castProcedureSqlServer.Contains("VALUES(CONVERT(varchar(10),@v_name))", StringComparison.Ordinal),
            "赋值与 INSERT 里的 :: 都要改写成目标 CAST 且变量名正确：" + castProcedureSqlServer);

        string castProcedureOracle = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.Oracle, castProcedure);
        Assert(castProcedureOracle.Contains("v_name := TO_CHAR(p_id)", StringComparison.Ordinal)
               && castProcedureOracle.Contains("VALUES(TO_CHAR(v_name))", StringComparison.Ordinal),
            "Oracle 赋值与 INSERT 里的 :: 都要改写成 TO_CHAR：" + castProcedureOracle);

        string castProcedureMySql = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.MySql, castProcedure);
        Assert(castProcedureMySql.Contains("SET v_name = CONVERT(p_id,CHAR)", StringComparison.Ordinal)
               && castProcedureMySql.Contains("VALUES(CONVERT(v_name,CHAR))", StringComparison.Ordinal),
            "MySQL 赋值与 INSERT 里的 :: 都要改写成 CONVERT：" + castProcedureMySql);

        // 字符串字面量里的 :: 是普通文本：不能改写，也不能触发残留检查。
        string castLiteral = Translate<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE FUNCTION public.f_cast_lit(p_b varchar) RETURNS varchar AS $body$
            BEGIN
              RETURN 'a::b' || p_b;
            END;
            $body$ LANGUAGE plpgsql;
            """);
        Assert(castLiteral.Contains("'a::b'", StringComparison.Ordinal)
               && castLiteral.Contains("@p_b", StringComparison.Ordinal),
            "字符串字面量里的 :: 必须原样保留且不影响后续变量：" + castLiteral);

        // LANGUAGE sql 正文里的 :: 走同一套改写，生成 RETURN CAST(...)。
        string sqlBodyCast = Translate<Function>(DatabaseType.Postgres, DatabaseType.SqlServer, """
            CREATE OR REPLACE FUNCTION public.f_sqlcast(p_v integer) RETURNS varchar AS $$
              SELECT p_v::varchar(20)
            $$ LANGUAGE sql;
            """);
        Assert(sqlBodyCast.Contains("RETURN CONVERT(varchar(20),@p_v)", StringComparison.Ordinal)
               && !sqlBodyCast.Contains("::", StringComparison.Ordinal),
            "LANGUAGE sql 函数正文的 :: 也要改写成目标 CAST：" + sqlBodyCast);

        // 目标就是 PostgreSQL 时 :: 是原生写法，不能误拒。
        string postgres = Translate<Function>(DatabaseType.Postgres, DatabaseType.Postgres, """
            CREATE OR REPLACE FUNCTION public.f_cast(p_v integer) RETURNS varchar AS $body$
            BEGIN
              RETURN p_v::varchar;
            END;
            $body$ LANGUAGE plpgsql;
            """);
        Assert(postgres.Contains("::varchar"), "PostgreSQL 目标应保留 ::：" + postgres);
    }

    /// <summary>
    /// 隐式游标循环 FOR rec IN SELECT ...：Oracle / PostgreSQL 原生支持，
    /// T-SQL / MySQL 缺少结果行类型，必须拒绝；记录变量不能加引用符。
    /// </summary>
    private static void CheckCursorForLoops()
    {
        const string definition = """
            CREATE OR REPLACE PROCEDURE public.p_loop(p_min integer) AS $body$
            DECLARE
              v_total integer := 0;
            BEGIN
              FOR r IN SELECT id, amount FROM acc WHERE amount > p_min LOOP
                v_total := v_total + r.amount;
              END LOOP;
              INSERT INTO log(msg) VALUES ('done');
            END;
            $body$ LANGUAGE plpgsql;
            """;

        string oracle = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.Oracle, definition);
        Assert(Regex.IsMatch(oracle, @"FOR\s+r\s+IN\s*\(\s*SELECT\s+" + Regex.Escape("\"id\",\"amount\"")),
            "Oracle 应生成 FOR r IN (SELECT ...) LOOP：" + oracle);
        Assert(oracle.Contains("r.\"amount\"", StringComparison.Ordinal),
            "记录变量本身不能加引用符（\"r\" 会找不到隐式记录）：" + oracle);
        Assert(!oracle.Contains("\"r\".", StringComparison.Ordinal),
            "记录变量不能变成带引用符的限定符：" + oracle);

        // 反向：Oracle 的隐式游标循环转到 PostgreSQL 时同样保留。
        string postgres = Translate<Procedure>(DatabaseType.Oracle, DatabaseType.Postgres, """
            CREATE OR REPLACE PROCEDURE p_loop(p_min NUMBER) AS
              v_total NUMBER := 0;
            BEGIN
              FOR r IN (SELECT id, amount FROM acc WHERE amount > p_min) LOOP
                v_total := v_total + r.amount;
              END LOOP;
            END;
            """);
        Assert(Regex.IsMatch(postgres, @"FOR\s+r\s+IN\s+SELECT\s+", RegexOptions.IgnoreCase),
            "Oracle 的隐式游标循环应生成 PostgreSQL 的 FOR ... IN SELECT ... LOOP：" + postgres);
        Assert(!postgres.Contains("\"r\"", StringComparison.Ordinal),
            "记录变量不能加引用符：" + postgres);

        // SELECT * 的字段取决于表的列，正文里的 r.<字段> 无从对应。
        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.Oracle, """
            CREATE OR REPLACE PROCEDURE public.p_star() AS $body$
            BEGIN
              FOR r IN SELECT * FROM acc LOOP
                INSERT INTO log(msg) VALUES ('x');
              END LOOP;
            END;
            $body$ LANGUAGE plpgsql;
            """, "SELECT * FROM");

        // 没有别名的表达式列在隐式记录里没有名字。
        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.Oracle, """
            CREATE OR REPLACE PROCEDURE public.p_expr() AS $body$
            BEGIN
              FOR r IN SELECT id + 1 FROM acc LOOP
                INSERT INTO log(msg) VALUES ('x');
              END LOOP;
            END;
            $body$ LANGUAGE plpgsql;
            """, "has no name");

        // 动态 SQL 不在子集内。
        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.Oracle, """
            CREATE OR REPLACE PROCEDURE public.p_dyn(p_sql text) AS $body$
            BEGIN
              FOR r IN EXECUTE p_sql LOOP
                INSERT INTO log(msg) VALUES ('x');
              END LOOP;
            END;
            $body$ LANGUAGE plpgsql;
            """, "dynamic SQL");

        foreach (DatabaseType target in new[] { DatabaseType.SqlServer, DatabaseType.MySql })
        {
            AssertRejected<Procedure>(DatabaseType.Postgres, target, definition, "no equivalent in the target");
        }

        // 其他源方言同样没有隐式记录循环：Oracle 的游标 FOR 转到 MySQL 也不能静默丢掉循环体。
        AssertRejected<Procedure>(DatabaseType.Oracle, DatabaseType.MySql, """
            CREATE OR REPLACE PROCEDURE p_loop(p_min NUMBER) AS
            BEGIN
              FOR r IN (SELECT id, amount FROM acc WHERE amount > p_min) LOOP
                INSERT INTO log(msg) VALUES ('x');
              END LOOP;
            END;
            """, "no equivalent in the target");
    }

    /// <summary>
    /// ORDER BY 以前被 PostgreSQL 解析器静默丢弃（结果行序变成未定义），
    /// 其他来源则把 "id DESC" 整个当成标识符加引用符。现在必须保留方向、只给列名加引用符。
    /// </summary>
    private static void CheckOrderByIsKept()
    {
        string oracle = Translate<View>(DatabaseType.Postgres, DatabaseType.Oracle,
            "CREATE VIEW public.v_ord AS SELECT a.id, a.name FROM acc a WHERE a.amount > 1 ORDER BY a.id DESC;");
        Assert(oracle.Contains("ORDER BY a.\"id\" DESC", StringComparison.OrdinalIgnoreCase),
            "PostgreSQL 源的 ORDER BY 不能丢，方向要保留，限定符保持不带引用符：" + oracle);

        string postgres = Translate<View>(DatabaseType.Oracle, DatabaseType.Postgres,
            "CREATE OR REPLACE VIEW v_ord AS SELECT id, name FROM acc ORDER BY id DESC;");
        Assert(postgres.Contains("ORDER BY \"id\" DESC", StringComparison.OrdinalIgnoreCase),
            "Oracle 源的 ORDER BY 不能把方向一起加引用符：" + postgres);

        // 表达式型排序键：函数名/关键字/字面量保持原样，表达式内部的列引用逐段加引用符。
        string expressionOracle = Translate<View>(DatabaseType.Postgres, DatabaseType.Oracle,
            "CREATE VIEW public.v_ord AS SELECT a.id, a.name, a.amount FROM acc a "
            + "ORDER BY LOWER(a.name) DESC, a.amount + 1, CASE WHEN a.amount > 0 THEN a.id ELSE 0 END ASC;");
        Assert(expressionOracle.Contains("ORDER BY LOWER(a.\"name\") DESC", StringComparison.OrdinalIgnoreCase),
            "表达式排序键里的函数调用应保留、列名应加引用符：" + expressionOracle);
        Assert(expressionOracle.Contains("a.\"amount\" + 1", StringComparison.OrdinalIgnoreCase),
            "算术表达式排序键里的列引用应加引用符、字面量保持原样：" + expressionOracle);
        Assert(expressionOracle.Contains("CASE WHEN a.\"amount\" > 0 THEN a.\"id\" ELSE 0 END ASC",
                StringComparison.OrdinalIgnoreCase),
            "CASE 表达式排序键的关键字应保留、列引用应加引用符：" + expressionOracle);

        string expressionSqlServer = Translate<View>(DatabaseType.Postgres, DatabaseType.SqlServer,
            "CREATE VIEW public.v_ord AS SELECT a.id, a.name, a.amount FROM acc a "
            + "ORDER BY COALESCE(a.name, 'x') ASC, CAST(a.amount AS varchar(20)) DESC;");
        Assert(expressionSqlServer.Contains("ISNULL(a.[name],'x') ASC", StringComparison.OrdinalIgnoreCase)
               && expressionSqlServer.Contains("CONVERT(varchar(20),a.[amount]) DESC",
                   StringComparison.OrdinalIgnoreCase),
            "SQL Server 目标的表达式排序键应只在列引用处使用方括号、函数与类型名不加引用符："
            + expressionSqlServer);
    }

    /// <summary>
    /// PL/pgSQL 最外层的 EXCEPTION 段需保留整块自动回滚的语义。
    /// </summary>
    private static void CheckExceptionBlocks()
    {
        const string definition = """
            CREATE OR REPLACE PROCEDURE public.p_try(p_id integer) AS $body$
            BEGIN
              DELETE FROM acc WHERE id = p_id;
              INSERT INTO log(msg) VALUES ('ok');
            EXCEPTION WHEN OTHERS THEN
              INSERT INTO log(msg) VALUES ('failed');
            END;
            $body$ LANGUAGE plpgsql;
            """;

        string postgres = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.Postgres, definition);
        Assert(Regex.IsMatch(postgres,
                @"DELETE[\s\S]*INSERT INTO[\s\S]*EXCEPTION\s+WHEN OTHERS THEN[\s\S]*INSERT INTO",
                RegexOptions.IgnoreCase),
            "PostgreSQL 必须先输出受保护语句、再输出 EXCEPTION 段：" + postgres);

        string emptyHandler = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.Postgres, """
            CREATE OR REPLACE PROCEDURE public.p_quiet(p_sql text) AS $body$
            BEGIN
              INSERT INTO log(msg) VALUES (p_sql);
            EXCEPTION WHEN OTHERS THEN
              NULL;
            END;
            $body$ LANGUAGE plpgsql;
            """);
        Assert(Regex.IsMatch(emptyHandler, @"WHEN OTHERS THEN\s+NULL;", RegexOptions.IgnoreCase),
            "空处理器应保留 NULL;：" + emptyHandler);

        // 两条路径都返回的函数才能保留返回值契约。
        string function = Translate<Function>(DatabaseType.Postgres, DatabaseType.Postgres, """
            CREATE OR REPLACE FUNCTION public.f_safe(p_a varchar) RETURNS varchar AS $body$
            DECLARE
              v_r varchar(200);
            BEGIN
              v_r := p_a || '-x';
              RETURN v_r;
            EXCEPTION WHEN OTHERS THEN
              RETURN 'error';
            END;
            $body$ LANGUAGE plpgsql;
            """);
        Assert(Regex.IsMatch(function, @"EXCEPTION\s+WHEN OTHERS THEN[\s\S]*RETURN 'error'", RegexOptions.IgnoreCase),
            "处理器的 RETURN 不能丢：" + function);

        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.SqlServer, definition, "rolls back");
        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.Oracle, definition, "rolls back");
        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.MySql, definition, "first statement of a block");

        // 常量条件不是标识符：以前 IF 1 = 1 会被整个加引用符，生成 IF "1 = 1" THEN。
        string constantCondition = Translate<Procedure>(DatabaseType.Postgres, DatabaseType.Oracle, """
            CREATE OR REPLACE PROCEDURE public.p_const() AS $body$
            BEGIN
              IF 1 = 1 THEN
                INSERT INTO log(msg) VALUES ('x');
              END IF;
            END;
            $body$ LANGUAGE plpgsql;
            """);
        Assert(Regex.IsMatch(constantCondition, @"IF\s+1 = 1\s+THEN", RegexOptions.IgnoreCase),
            "常量条件必须原样输出，不能被当成标识符：" + constantCondition);
        Assert(!constantCondition.Contains("\"1 = 1\"", StringComparison.Ordinal),
            "常量条件不能加引用符：" + constantCondition);

        // 嵌套的异常块会改变处理器包住哪些语句，只能拒绝。
        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.Oracle, """
            CREATE OR REPLACE PROCEDURE public.p_nested(p_id integer) AS $body$
            BEGIN
              BEGIN
                DELETE FROM acc WHERE id = p_id;
              EXCEPTION WHEN OTHERS THEN
                INSERT INTO log(msg) VALUES ('inner');
              END;
              INSERT INTO log(msg) VALUES ('after');
            END;
            $body$ LANGUAGE plpgsql;
            """, "outermost");

        // 具名条件需要跨方言的错误码映射。
        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.Oracle, """
            CREATE OR REPLACE PROCEDURE public.p_named(p_id integer) AS $body$
            BEGIN
              DELETE FROM acc WHERE id = p_id;
            EXCEPTION WHEN unique_violation THEN
              INSERT INTO log(msg) VALUES ('dup');
            END;
            $body$ LANGUAGE plpgsql;
            """, "error-code mapping");

        // PostgreSQL 要求 WHEN OTHERS 是最后一个处理器，转换器只接受单独一个。
        AssertRejected<Procedure>(DatabaseType.Postgres, DatabaseType.Oracle, """
            CREATE OR REPLACE PROCEDURE public.p_two() AS $body$
            BEGIN
              DELETE FROM acc;
            EXCEPTION WHEN OTHERS THEN
              INSERT INTO log(msg) VALUES ('a');
              WHEN OTHERS THEN
              INSERT INTO log(msg) VALUES ('b');
            END;
            $body$ LANGUAGE plpgsql;
            """, "single WHEN OTHERS");

    }

    private static void CheckSqlServerSequentialCursor()
    {
        const string source = """
            CREATE PROCEDURE [dbo].[mark_overdue]
            AS
            BEGIN
              DECLARE item_cursor CURSOR -- the query starts on the next line
              FOR SELECT ticket_id FROM ticket WHERE state NOT IN (10,20,80)
              OPEN item_cursor
              DECLARE @ticket_id int
              FETCH NEXT FROM item_cursor INTO @ticket_id
              WHILE @@FETCH_STATUS = 0
              BEGIN
                DECLARE @deadline datetime, @now datetime
                SELECT @deadline=due_at FROM ticket WHERE ticket_id=@ticket_id;
                SELECT @now=GETDATE();
                IF @now>@deadline
                  UPDATE ticket SET is_overdue=1 WHERE ticket_id=@ticket_id;
                FETCH NEXT FROM item_cursor INTO @ticket_id
              END
              CLOSE item_cursor
              DEALLOCATE item_cursor
            END
            """;
        string sql = Translate<Procedure>(DatabaseType.SqlServer, DatabaseType.Postgres, source);
        Assert(Regex.IsMatch(sql, @"NO SCROLL CURSOR\s+FOR", RegexOptions.IgnoreCase), "需要生成 PostgreSQL 顺序游标：" + sql);
        Assert(Regex.Matches(sql, @"FETCH NEXT FROM", RegexOptions.IgnoreCase).Count == 2
            && Regex.Matches(sql, @":=\s*FOUND;", RegexOptions.IgnoreCase).Count == 2,
            "首读和循环尾的 FETCH 必须立即保存各自的状态：" + sql);
        Assert(Regex.IsMatch(sql, @"WHILE\s+__dbm_cursor_found_\d+\s+LOOP", RegexOptions.IgnoreCase)
            && sql.Contains("%TYPE", StringComparison.OrdinalIgnoreCase)
            && sql.Contains("clock_timestamp()", StringComparison.OrdinalIgnoreCase)
            && sql.Contains("CLOSE", StringComparison.OrdinalIgnoreCase)
            && !sql.Contains("@@FETCH_STATUS", StringComparison.OrdinalIgnoreCase)
            && !sql.Contains("DEALLOCATE", StringComparison.OrdinalIgnoreCase),
            "应保存失败时的变量值、逐次取时并关闭游标：" + sql);

        _ = Translate<Procedure>(DatabaseType.SqlServer, DatabaseType.Postgres,
            source.Replace("CURSOR --", "CURSOR LOCAL FORWARD_ONLY STATIC READ_ONLY --"));
        foreach (var (from, to, reason) in new[]
        {
            ("CURSOR --", "CURSOR GLOBAL SCROLL DYNAMIC --", "declaration options"),
            ("FETCH NEXT", "FETCH PRIOR", "both FETCH NEXT"),
            ("IF @now>@deadline", "IF @@FETCH_STATUS=0", "additional status reads"),
            ("IF @now>@deadline", "EXEC dbo.other_proc; IF @now>@deadline", "nested calls"),
            ("SET is_overdue=1", "SET state=1", "may change the rows"),
            ("WHERE ticket_id=@ticket_id;", "WHERE CURRENT OF item_cursor;", "positioned updates"),
            ("IF @now>@deadline", "IF @now>@deadline CONTINUE; IF @now>@deadline", "unsupported statement")
        })
        {
            AssertRejected<Procedure>(DatabaseType.SqlServer, DatabaseType.Postgres, source.Replace(from, to), reason);
        }
    }

    private static string Translate<T>(DatabaseType sourceType, DatabaseType targetType, string definition,
        bool convertConcatChar = false)
        where T : ScriptDbObject, new()
    {
        var source = DbInterpreterHelper.GetDbInterpreter(sourceType, new ConnectionInfo(), new DbInterpreterOption());
        var target = DbInterpreterHelper.GetDbInterpreter(targetType, new ConnectionInfo(), new DbInterpreterOption
        {
            ScriptOutputMode = GenerateScriptOutputMode.WriteToString,
        });
        var option = new DbConverterOption
        {
            OutputRemindInformation = false,
            ContinueWhenErrorOccurs = true,
            ConvertConcatChar = convertConcatChar
        };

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
