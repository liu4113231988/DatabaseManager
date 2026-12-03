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

        // @@TRANCOUNT 不在 VariableMapping 映射表中，曾原样进入 PostgreSQL 脚本。
        AssertNoAt("sp_trancount", "Procedure", @"
CREATE PROCEDURE [dbo].[sp_tran]
AS
BEGIN
    IF @@TRANCOUNT > 0
    BEGIN
        PRINT 'in tran';
    END
END");

        AssertNoAt("sp_cursor", "Procedure", @"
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

        AssertNoAt("trg_var", "TableTrigger", @"
CREATE TRIGGER [dbo].[trg_t] ON [dbo].[t] AFTER INSERT
AS
BEGIN
    DECLARE @x INT;
    SELECT @x = COUNT(*) FROM inserted;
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

        Console.WriteLine("Translation checks passed: no residual T-SQL @/@@ after SqlServer→Postgres.");
    }

    private static void AssertNoAt(string name, string kind, string sql)
    {
        string definition = Translate(kind, sql);
        int index = definition.IndexOf('@');

        Assert(index < 0, $"{name} 翻译后仍残留 @：{Snippet(definition, index)}");
    }

    private static string Translate(string kind, string sql)
    {
        var source = DbInterpreterHelper.GetDbInterpreter(DatabaseType.SqlServer, new ConnectionInfo(), new DbInterpreterOption());
        var target = DbInterpreterHelper.GetDbInterpreter(DatabaseType.Postgres, new ConnectionInfo(), new DbInterpreterOption());
        var option = new DbConverterOption { OutputRemindInformation = false, ContinueWhenErrorOccurs = true };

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
