using DatabaseConverter.Core;
using DatabaseConverter.Model;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using Microsoft.Data.Sqlite;

internal static class QueryShapeSafetyChecks
{
    public static void Run()
    {
        CheckCteColumnsAndOffset();
        CheckUnsafeQueryShapes();
        CheckNullOrdering();
        Console.WriteLine("Query shape safety checks passed.");
    }

    private static void CheckCteColumnsAndOffset()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "CREATE TABLE acc(id INTEGER NOT NULL); INSERT INTO acc VALUES(1),(2),(3),(4);";
        cmd.ExecuteNonQuery();
        string cte = Translate(DatabaseType.Postgres, DatabaseType.Sqlite,
            "CREATE VIEW v AS WITH c(x) AS (SELECT id FROM acc), d(y) AS (SELECT x FROM c) SELECT y FROM d ORDER BY y OFFSET 2");
        cmd.CommandText = cte;
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT y FROM v_acc ORDER BY y";
        using (var reader = cmd.ExecuteReader())
        {
            var results = new List<long>();
            while (reader.Read()) results.Add(reader.GetInt64(0));
            Require(results.SequenceEqual(new long[]{3,4}), "CTE secondary column alias and offset: " + cte);
        }
        string fetch = Translate(DatabaseType.Postgres, DatabaseType.Sqlite,
            "CREATE VIEW v AS SELECT id FROM acc ORDER BY id FETCH FIRST ROW ONLY");
        cmd.CommandText = "DROP VIEW v_acc; " + fetch;
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT COUNT(*) FROM v_acc";
        Require((long)cmd.ExecuteScalar()! == 1, "FETCH FIRST ROW ONLY defaults to one: " + fetch);
    }


    private static void CheckNullOrdering()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "CREATE TABLE acc(id INTEGER); INSERT INTO acc VALUES(NULL),(2),(1);";
        cmd.ExecuteNonQuery();
        cmd.CommandText = Translate(DatabaseType.Postgres, DatabaseType.Sqlite,
            "CREATE VIEW v AS SELECT id FROM acc ORDER BY id LIMIT 1");
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT id FROM v_acc";
        Require((long)cmd.ExecuteScalar()! == 1L, "PostgreSQL ASC default NULLS LAST must not become SQLite NULLS FIRST.");
        cmd.CommandText = "DROP VIEW v_acc; " + Translate(DatabaseType.Postgres, DatabaseType.Sqlite,
            "CREATE VIEW v AS SELECT id FROM acc ORDER BY id DESC LIMIT 1");
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT id FROM v_acc";
        Require(cmd.ExecuteScalar() is DBNull, "PostgreSQL DESC default NULLS FIRST must not become SQLite NULLS LAST.");
    }

    private static void CheckUnsafeQueryShapes()
    {
        foreach (var target in new[]{DatabaseType.Sqlite, DatabaseType.Postgres, DatabaseType.MySql, DatabaseType.Oracle})
            Reject(DatabaseType.SqlServer,target, "CREATE VIEW v AS SELECT TOP (50) PERCENT id FROM acc ORDER BY id", "PERCENT");
        Reject(DatabaseType.Postgres, DatabaseType.MySql,
            "CREATE VIEW v AS WITH RECURSIVE t(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM t WHERE n<3) SELECT n FROM t", "RECURSIVE");
        Reject(DatabaseType.Postgres, DatabaseType.SqlServer,
            "CREATE VIEW v AS SELECT id FROM acc ORDER BY id LIMIT 0", "LIMIT 0");
        Reject(DatabaseType.Postgres, DatabaseType.MySql,
            "CREATE VIEW v AS SELECT id FROM acc ORDER BY id NULLS FIRST", "NULLS FIRST");
        Reject(DatabaseType.Postgres, DatabaseType.Sqlite,
            "CREATE VIEW v AS WITH c AS MATERIALIZED (SELECT id FROM acc) SELECT id FROM c", "MATERIALIZED");
        Reject(DatabaseType.Postgres, DatabaseType.Sqlite,
            "CREATE VIEW v AS SELECT d.x FROM (SELECT id FROM acc) AS d(x)", "alias column list");
    }

    private static string Translate(DatabaseType sourceType, DatabaseType targetType, string definition)
    {
        var source = DbInterpreterHelper.GetDbInterpreter(sourceType, new ConnectionInfo(), new DbInterpreterOption());
        var target = DbInterpreterHelper.GetDbInterpreter(targetType, new ConnectionInfo(), new DbInterpreterOption { ScriptOutputMode = GenerateScriptOutputMode.WriteToString });
        var view = new View { Definition = definition, Name = "v_acc", Schema = "public" };
        new ScriptTranslator<View>(source, target, new[]{view}) { Option = new DbConverterOption { OutputRemindInformation=false, ContinueWhenErrorOccurs=true }, AutoMakeupSchemaName = false }.Translate();
        return view.Definition ?? "";
    }

    private static void Reject(DatabaseType source, DatabaseType target, string sql, string reason)
    {
        try { var result = Translate(source,target,sql); throw new InvalidOperationException("Unexpectedly translated: " + result); }
        catch (Exception ex) when (ex is not InvalidOperationException) { Require(ex.ToString().Contains(reason, StringComparison.OrdinalIgnoreCase), ex.ToString()); }
    }
    private static void Require(bool value, string message) { if(!value) throw new InvalidOperationException(message); }
}
