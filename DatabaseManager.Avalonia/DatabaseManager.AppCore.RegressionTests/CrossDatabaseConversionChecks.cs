using DatabaseConverter.Core;
using DatabaseConverter.Model;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;

internal static class CrossDatabaseConversionChecks
{
    private const DatabaseType SqlServer = DatabaseType.SqlServer;
    private const DatabaseType Postgres = DatabaseType.Postgres;

    public static void Run()
    {
        Types();
        SchemaQualifiedChildren();
        ObjectContracts();
        Console.WriteLine("Cross-database conversion checks passed: types, full schema identity, view and routine contracts.");
    }

    private static DbInterpreter Interpreter(DatabaseType dbType) =>
        DbInterpreterHelper.GetDbInterpreter(dbType, new ConnectionInfo { Database = "mydb", ServerVersion = dbType == DatabaseType.Oracle ? "19.0.0" : "8.0.36" }, new DbInterpreterOption());

    private static string Map(DatabaseType source, DatabaseType target, string dataType)
    {
        var dst = Interpreter(target);
        var column = new TableColumn { DataType = dataType };
        TranslateHelper.TranslateTableColumnDataType(new DataTypeTranslator(Interpreter(source), dst) { Option = new() }, column);
        return dst.ParseDataType(column);
    }

    private static void Types()
    {
        Has("numeric(19,4)", Map(SqlServer, Postgres, "money"));
        Has("numeric(10,4)", Map(SqlServer, Postgres, "smallmoney"));
        Has("uuid", Map(SqlServer, Postgres, "uniqueidentifier"));
        Has("timestamp(6)", Map(SqlServer, Postgres, "datetime2(6)"));
        Has("integer", Map(Postgres, DatabaseType.KingbaseES, "integer"));
        Has("integer", Map(DatabaseType.KingbaseES, Postgres, "integer"));
        Has("smallint", Map(Postgres, SqlServer, "smallserial"));
        Has("smallint", Map(DatabaseType.MySql, Postgres, "boolean"));
        Reject("precision 70", () => Map(Postgres, SqlServer, "numeric(70,20)"));
        Reject("6 fractional", () => Map(SqlServer, Postgres, "datetime2(7)"));
        Reject("UTC offset", () => Map(SqlServer, Postgres, "datetimeoffset(6)"));
        Reject("exact decimal", () => Map(SqlServer, DatabaseType.Sqlite, "money"));
        Reject("spatial extension", () => Map(DatabaseType.MySql, DatabaseType.Sqlite, "point"));
        Reject("array", () => Map(Postgres, SqlServer, "bytea[]"));
        Reject("No mapping", () => Map(Postgres, SqlServer, "int2vector"));
    }

    private static void SchemaQualifiedChildren()
    {
        foreach (DatabaseType target in new[] { Postgres, DatabaseType.Oracle, DatabaseType.MySql })
        {
            var schema = new SchemaInfo
            {
                Tables = new() { new Table { Name = "events", Schema = "s1" }, new Table { Name = "events", Schema = "s2" } },
                TableColumns = new()
                {
                    new TableColumn { Schema = "s1", TableName = "events", Name = "col_a", DataType = "integer" },
                    new TableColumn { Schema = "s2", TableName = "events", Name = "col_b", DataType = "integer" }
                }
            };
            var generator = DbScriptGeneratorHelper.GetDbScriptGenerator(Interpreter(target));
            string[] tables = generator.GenerateSchemaScripts(schema).ToString().Split("CREATE TABLE", StringSplitOptions.RemoveEmptyEntries);
            Check(tables.Length == 2 && tables[0].Contains("col_a") && !tables[0].Contains("col_b")
                && tables[1].Contains("col_b") && !tables[1].Contains("col_a"), $"{target} joined children by unqualified table name: {string.Join(" | ", tables)}");
        }
    }

    private static string Translate<T>(DatabaseType source, DatabaseType target, string definition, bool allowDiagnosing = false)
        where T : ScriptDbObject, new()
    {
        var dst = Interpreter(target);
        var obj = new T { Definition = definition, Schema = dst.DefaultSchema, Name = "probe" };
        var translator = new ScriptTranslator<T>(Interpreter(source), dst, new[] { obj })
        {
            Option = new DbConverterOption { CollectTranslateResultAfterTranslated = true, SchemaMappings = new() { new SchemaMappingInfo { SourceSchema = "dbo", TargetSchema = "public" } } },
            ContinueWhenErrorOccurs = allowDiagnosing
        };
        translator.Translate();
        if (allowDiagnosing)
        {
            Check(translator.FailureCount == 1 && translator.TranslateResults.Single().HasError &&
                translator.TranslateResults.Single().Data == null, "An unsupported source object was reported as runnable target SQL.");
            return translator.TranslateResults.Single().Error.ToString()!;
        }

        Check(translator.FailureCount == 0 && !translator.TranslateResults.Single().HasError, "Expected a successful translation.");
        return obj.Definition;
    }

    private static void ObjectContracts()
    {
        string sql = Translate<View>(SqlServer, Postgres,
            "CREATE VIEW dbo.probe (first_col, second_col) AS SELECT 1 AS a, 2 AS b;");
        Has("(\"first_col\", \"second_col\") AS", sql);
        sql = Translate<View>(DatabaseType.MySql, Postgres,
            "CREATE VIEW `mydb`.`probe` AS SELECT 'mydb.foo' AS literal;");
        Has("'mydb.foo' AS \"literal\"", sql);
        sql = Translate<View>(Postgres, SqlServer,
            "CREATE VIEW public.probe AS SELECT 'v::integer' AS literal, (5::numeric(5,2) / 2) AS value;");
        Has("'v::integer' AS [literal]", sql);
        Has("CONVERT(numeric(5,2),5)", sql);
        Has("AS [value]", sql);
        sql = Translate<View>(Postgres, SqlServer,
            "CREATE VIEW public.probe AS SELECT (-5::numeric(5,2))::integer AS result;");
        Has("CONVERT(int", sql);
        Has("CONVERT(numeric(5,2),5)", sql);
        Has("SCHEMABINDING", Translate<View>(SqlServer, Postgres,
            "CREATE VIEW dbo.probe WITH SCHEMABINDING AS SELECT t.id FROM dbo.t AS t;", true));
        sql = Translate<Function>(SqlServer, Postgres,
            "CREATE FUNCTION dbo.probe() RETURNS TABLE AS RETURN (SELECT CAST(42 AS INT) AS answer);");
        Has("RETURNS TABLE(\"answer\" integer)", sql);
        Has("RETURN QUERY", sql);
        Has("INOUT integer", Translate<Procedure>(SqlServer, Postgres,
            "CREATE PROCEDURE dbo.probe @x INT OUTPUT AS BEGIN SET @x = @x + 1; END;"));
        Has("result set", Translate<Procedure>(SqlServer, Postgres,
            "CREATE PROCEDURE dbo.probe AS BEGIN IF 1=1 SELECT 42 AS answer; END;", true));
        Has("RETURN status", Translate<Procedure>(SqlServer, Postgres,
            "CREATE PROCEDURE dbo.probe AS BEGIN RETURN 2; END;", true));
        Has("does not support", Translate<Procedure>(SqlServer, DatabaseType.Sqlite,
            "CREATE PROCEDURE dbo.probe AS BEGIN PRINT 'x'; END;", true));
        Has("RETURN 1;", Translate<Function>(Postgres, SqlServer,
            "CREATE OR REPLACE FUNCTION public.probe() RETURNS integer AS $body$BEGIN RETURN 1; END;$body$ LANGUAGE plpgsql;"));
        Has("SET @i = 1", Translate<Procedure>(Postgres, SqlServer,
            "CREATE OR REPLACE PROCEDURE public.probe() LANGUAGE plpgsql AS $$DECLARE i integer; BEGIN i := 1; END;$$;"));
        Has("non-fatal message", Translate<Procedure>(Postgres, SqlServer,
            "CREATE OR REPLACE PROCEDURE public.probe() LANGUAGE plpgsql AS $$BEGIN RAISE NOTICE 'text'; END;$$;", true));

        // T-SQL 的 TRY / CATCH 两条语句序列曾被互换并重复：语法包把两个块都挂在 sql_clauses() 上，
        // 解析器却把整个 sql_clauses() 当 TRY 体、把 try_clauses() 当 CATCH 体。
        sql = Translate<Procedure>(SqlServer, DatabaseType.Oracle,
            "CREATE PROCEDURE dbo.probe AS BEGIN BEGIN TRY DELETE FROM dbo.t; END TRY BEGIN CATCH INSERT INTO dbo.log(msg) VALUES ('x'); END CATCH END");
        Check(sql.IndexOf("DELETE", StringComparison.OrdinalIgnoreCase) < sql.IndexOf("EXCEPTION", StringComparison.OrdinalIgnoreCase),
            "The TRY body must be emitted before the exception section: " + sql);
        Check(sql.Split("DELETE FROM", StringSplitOptions.None).Length == 2,
            "The TRY body must appear exactly once: " + sql);
        Check(sql.Split("INSERT INTO", StringSplitOptions.None).Length == 2,
            "The CATCH body must appear exactly once: " + sql);
    }

    private static void Reject(string reason, Func<string> call)
    {
        try { _ = call(); }
        catch (NotSupportedException e) when (e.Message.Contains(reason, StringComparison.OrdinalIgnoreCase)) { return; }
        throw new InvalidOperationException($"Missing diagnostic: {reason}");
    }

    private static void Has(string expected, string actual) =>
        Check(actual.Contains(expected, StringComparison.OrdinalIgnoreCase), $"Expected {expected} in {actual}");

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
