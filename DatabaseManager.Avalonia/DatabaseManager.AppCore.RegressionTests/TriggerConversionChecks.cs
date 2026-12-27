using DatabaseConverter.Core;
using DatabaseConverter.Model;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;

/// <summary>
/// 回归检查：触发器与 Oracle 无括号函数。
/// 触发器的时机与可见行集不能只靠文本替换保持，无法表达时必须报错，
/// 不允许生成空正文、`FROM "NEW"` 或把 BEFORE 静默改成 INSTEAD OF。
/// </summary>
internal static class TriggerConversionChecks
{
    public static void Run()
    {
        CheckSqlServerTriggerToPostgres();
        CheckStatementLevelPseudoTablesAreRejected();
        CheckBeforeTriggerIsRejected();
        CheckOracleRowAssignment();
        CheckMySqlRowRecordReferences();

        Console.WriteLine("Trigger conversion checks passed: faithful trigger emitted, unsafe semantics rejected with diagnostics.");
    }

    /// <summary>MySQL 语法包不认 NEW.col / OLD.col：解析前包成反引号标识符，生成时记录名必须还原成不带引用符的 NEW/OLD。</summary>
    private static void CheckMySqlRowRecordReferences()
    {
        const string definition = """
            CREATE TRIGGER tr_acc BEFORE UPDATE ON acc FOR EACH ROW
            BEGIN
              SET NEW.updated = CURRENT_TIMESTAMP;
              INSERT INTO log(msg) VALUES (CONCAT('old=', OLD.name, ' new=', NEW.name));
            END
            """;

        string postgres = Translate(DatabaseType.MySql, DatabaseType.Postgres, definition);
        Assert(postgres.Contains("NEW.\"updated\" := CURRENT_TIMESTAMP", StringComparison.Ordinal),
            "MySQL 的 SET NEW.col 应转换为 PostgreSQL 的 NEW.\"col\" := 赋值：" + postgres);
        Assert(postgres.Contains("OLD.\"name\"", StringComparison.Ordinal)
               && postgres.Contains("NEW.\"name\"", StringComparison.Ordinal),
            "OLD.col / NEW.col 读取应保留记录名并只引用列名：" + postgres);
        Assert(!postgres.Contains("\"NEW\"", StringComparison.Ordinal)
               && !postgres.Contains("\"OLD\"", StringComparison.Ordinal),
            "触发器记录名不能被当作表名加引用符：" + postgres);
        Assert(postgres.Contains("'old='", StringComparison.Ordinal) && postgres.Contains("' new='", StringComparison.Ordinal),
            "变量替换不能改写字符串字面量里的 old/new 文本：" + postgres);

        string oracle = Translate(DatabaseType.MySql, DatabaseType.Oracle, definition);
        Assert(oracle.Contains(":NEW.\"updated\"", StringComparison.Ordinal),
            "Oracle 目标应把 NEW 记录映射成 :NEW 并只引用列名：" + oracle);
        Assert(oracle.Contains("'old='", StringComparison.Ordinal)
               && !oracle.Contains("':OLD='", StringComparison.Ordinal),
            "Oracle 目标的字符串字面量不能被替换成 :OLD：" + oracle);

        AssertRejected(DatabaseType.MySql, DatabaseType.SqlServer, definition, "row-level NEW/OLD");
        AssertRejected(DatabaseType.MySql, DatabaseType.Sqlite, definition, "SQLite triggers cannot assign");
    }

    /// <summary>可安全表达的触发器必须真的生成"函数 + CREATE TRIGGER"，且不能出现双重引用（""func_x""）。</summary>
    private static void CheckSqlServerTriggerToPostgres()
    {
        const string definition = """
            CREATE TRIGGER [dbo].[tr_acc] ON [dbo].[acc] AFTER INSERT AS
            BEGIN
                INSERT INTO dbo.audit(msg) VALUES ('row added');
            END
            """;

        string sql = Translate(DatabaseType.SqlServer, DatabaseType.Postgres, definition);

        Assert(sql.Contains("CREATE TRIGGER", StringComparison.OrdinalIgnoreCase),
            "SQL Server→Postgres 触发器必须生成 CREATE TRIGGER 语句：" + sql);
        Assert(sql.Contains("EXECUTE PROCEDURE", StringComparison.OrdinalIgnoreCase),
            "SQL Server→Postgres 触发器必须绑定触发器函数：" + sql);
        Assert(!sql.Contains("\"\"", StringComparison.Ordinal),
            "触发器函数名不能被重复引用（生成 \"\"func_x\"\"）：" + sql);
        Assert(sql.Contains("'row added'", StringComparison.Ordinal),
            "触发器正文的字符串字面量必须保留：" + sql);
    }

    /// <summary>T-SQL 的 inserted/deleted 是整批行的伪表，行级触发器无法表达，必须拒绝。</summary>
    private static void CheckStatementLevelPseudoTablesAreRejected()
    {
        const string definition = """
            CREATE TRIGGER [dbo].[tr_acc] ON [dbo].[acc] AFTER INSERT AS
            BEGIN
                UPDATE dbo.acc SET updated = GETDATE() WHERE id IN (SELECT id FROM inserted);
            END
            """;

        foreach (DatabaseType target in new[] { DatabaseType.Postgres, DatabaseType.MySql, DatabaseType.Oracle })
        {
            AssertRejected(DatabaseType.SqlServer, target, definition, "pseudo tables");
        }
    }

    /// <summary>SQL Server 没有 BEFORE 触发器，改成 INSTEAD OF 会改变触发语义。</summary>
    private static void CheckBeforeTriggerIsRejected()
    {
        const string definition = """
            CREATE TRIGGER tr_acc BEFORE INSERT ON public.acc
            FOR EACH ROW EXECUTE FUNCTION public.fn_acc();
            """;

        AssertRejected(DatabaseType.Postgres, DatabaseType.SqlServer, definition, "BEFORE triggers");
    }

    /// <summary>Oracle 的 :NEW.col := SYSDATE 既要能解析，也要换成目标库的时间函数。</summary>
    private static void CheckOracleRowAssignment()
    {
        const string definition = """
            CREATE OR REPLACE TRIGGER tr_acc BEFORE INSERT ON acc FOR EACH ROW
            BEGIN
              :NEW.updated := SYSDATE;
            END;
            """;

        string sql = Translate(DatabaseType.Oracle, DatabaseType.Postgres, definition);

        Assert(sql.Contains("NEW.updated := CURRENT_TIMESTAMP", StringComparison.OrdinalIgnoreCase),
            "Oracle 的 :NEW 赋值应保留并映射 SYSDATE：" + sql);
        Assert(!sql.Contains("\"SYSDATE\"", StringComparison.OrdinalIgnoreCase),
            "SYSDATE 不能作为带引号的列名输出：" + sql);
    }

    private static string Translate(DatabaseType sourceType, DatabaseType targetType, string definition)
    {
        var source = DbInterpreterHelper.GetDbInterpreter(sourceType, new ConnectionInfo(), new DbInterpreterOption());
        var target = DbInterpreterHelper.GetDbInterpreter(targetType, new ConnectionInfo(), new DbInterpreterOption
        {
            ScriptOutputMode = GenerateScriptOutputMode.WriteToString,
        });
        var option = new DbConverterOption { OutputRemindInformation = false, ContinueWhenErrorOccurs = true };

        var trigger = new TableTrigger { Definition = definition, Name = "tr_acc", TableName = "acc" };

        new ScriptTranslator<TableTrigger>(source, target, new[] { trigger }) { Option = option, AutoMakeupSchemaName = false }.Translate();

        return trigger.Definition ?? string.Empty;
    }

    private static void AssertRejected(DatabaseType sourceType, DatabaseType targetType, string definition, string reason)
    {
        try
        {
            string sql = Translate(sourceType, targetType, definition);

            throw new InvalidOperationException(
                $"{sourceType}→{targetType} 触发器应拒绝并提示 '{reason}'，实际生成：{sql}");
        }
        catch (Exception ex) when (ex.Message.Contains(reason, StringComparison.OrdinalIgnoreCase))
        {
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
