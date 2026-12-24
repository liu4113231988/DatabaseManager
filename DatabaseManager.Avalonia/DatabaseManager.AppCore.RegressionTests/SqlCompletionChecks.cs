using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Common;
using DatabaseManager.AppCore.Models;

internal static class SqlCompletionChecks
{
    public static void Run()
    {
        var group = new DbObjectTreeNode { NodeType = DbObjectTreeNodeType.Folder };
        var connection = new DbObjectTreeNode
        {
            Name = "server", NodeType = DbObjectTreeNodeType.Connection,
            Connection = new() { Name = "server", DatabaseType = "Postgres", Database = "alpha" },
        };
        group.AddChild(connection);
        var users = Table("users", "public");
        var salesUsers = Table("users", "sales");
        var orders = Table("orders", "public");
        var upper = Table("Users", "public");
        Table("u", "public");
        Table("users", "public", "beta");
        var roots = new[] { group };
        Check(SqlCompletion.Objects(roots, "SERVER", "alpha").Count() == 5, "Grouped connections and current database filter.");
        Check(!SqlCompletion.Objects(roots, "server", "Alpha").Any(), "PostgreSQL database names are case sensitive.");

        var from = Context("SELECT * FROM |");
        Check(from.ExpectsTable && !from.ExpectsColumn, "FROM expects tables, not keywords or columns.");
        var schema = Context("SELECT * FROM sales.us|");
        Check(schema.ExpectsTable && schema.Qualifiers.SequenceEqual(new[] { "sales" }) && schema.Prefix == "us", "Schema-qualified table prefix.");
        Check(Context("SELECT na| FROM public.users u").ExpectsColumn, "SELECT fields resolve sources after the caret.");
        Check(Context("SELECT * FROM public.users WHERE na|").ExpectsColumn, "WHERE expects columns.");
        Check(Context("SELECT * FROM public.users ORDER BY na|").ExpectsColumn, "ORDER BY expects columns.");
        Check(Context("SELECT * FROM public.users u, |").ExpectsTable, "Comma-separated FROM tables.");

        Resolve("SELECT * FROM public.users u WHERE u.|",users);
        Resolve("SELECT * FROM public.users AS u WHERE (u.na| IS NOT NULL)",users);
        Resolve("SELECT * FROM public.users u JOIN public.orders o ON o.|",orders);
        Resolve("SELECT * FROM public.users AS \"user alias\" WHERE \"user alias\".|",users);
        Resolve("SELECT * FROM public.users u WHERE u.id IN (1,2) AND u.|",users);
        Resolve("SELECT * FROM public.users u INTERSECT SELECT * FROM public.orders o WHERE o.|",orders);
        Resolve("SELECT * FROM public.users u EXCEPT SELECT * FROM public.orders o WHERE o.|",orders);
        Resolve("SELECT * FROM public.users u JOIN public.orders o ON true, public.\"Users\" t WHERE t.|",upper);
        Check(Context("SELECT * FROM public.users u WHERE |").TriggerAtBoundary,"WHERE space must trigger contextual completion.");
        Check(Context("SELECT * FROM public.users u JOIN public.orders o ON |").TriggerAtBoundary,"ON space must trigger contextual completion.");
        Check(Context("SELECT * FROM public.users u JOIN public.orders o USING (id, |)").IsUsing &&
            !Context("SELECT * FROM public.users u JOIN public.orders o USING (id, |)").ExpectsTable,"USING column list must not look like a new source.");
        Check(Context("SELECT * FROM public.users WHERE id > |").TriggerAtBoundary,"Comparison-operator completion.");
        Check(Context("UPDATE public.users u SET |").ExpectsColumn,"UPDATE SET fields.");
        Check(Context("SELECT * FROM public.users GROUP BY |").ExpectsColumn &&
            Context("SELECT * FROM public.users HAVING |").ExpectsColumn &&
            Context("SELECT * FROM public.users ORDER BY |").ExpectsColumn,"Grouping/ordering fields.");
        var cte=Context("WITH r AS (SELECT id, upper(name) AS label FROM public.orders) SELECT r.| FROM r");
        Check(cte.Tables.Single().OutputColumns!.SequenceEqual(new[]{"id","label"}),"Named CTE projection.");
        Check(Context("WITH r(a,b) AS (SELECT * FROM public.orders) SELECT r.| FROM r").Tables.Single().OutputColumns!.SequenceEqual(new[]{"a","b"}),"Explicit CTE output names.");
        Check(Context("WITH r AS (SELECT id FROM public.orders) SELECT * FROM |").CommonTableNames!.Contains("r"),"CTE name candidate.");
        Check(Context("SELECT s.| FROM (SELECT o.id, count(*) AS total FROM public.orders o GROUP BY o.id) s").Tables.Single().OutputColumns!.SequenceEqual(new[]{"id","total"}),"Derived table explicit projection.");
        Check(Context("SELECT s.| FROM (SELECT * FROM public.orders) s").Tables.Single().WildcardSource?.Name=="orders","Single source wildcard lineage.");
        Check(Context("SELECT s.| FROM (SELECT id,id FROM public.orders) s").Tables.Single().OutputColumns!.Count==0,"Duplicate derived names must not be guessed.");
        Resolve("SELECT * FROM public.users u WHERE EXISTS (SELECT 1 FROM public.orders o WHERE u.|)",users);
        Resolve("SELECT * FROM public.users u WHERE EXISTS (SELECT 1 FROM public.orders u WHERE u.|)",orders);
        Resolve("SELECT * FROM public.users u WHERE EXISTS (SELECT 1 FROM public.orders o WHERE EXISTS (SELECT 1 WHERE u.|))",users);
        Resolve("SELECT (SELECT u.|), id FROM public.users u",users);
        Resolve("SELECT * FROM public.users u JOIN (SELECT u.| FROM public.orders o) d ON true",null);
        Resolve("SELECT * FROM public.users u WHERE EXISTS (WITH r AS (SELECT u.|) SELECT * FROM r)",null);
        Resolve("SELECT * FROM public.users u WHERE EXISTS (SELECT 1 FROM public.orders u JOIN public.\"Users\" u ON true WHERE u.|)",null);
        Resolve("SELECT * FROM public.users u JOIN public.orders o ON t.| JOIN public.\"Users\" t ON true",null);
        Resolve("SELECT * FROM public.users AS \"outer user\" WHERE EXISTS (SELECT 1 WHERE \"outer user\".|)",users);
        Check(Context("SELECT id AS output_id FROM public.users ORDER BY |").OrderOutputNames!.SequenceEqual(new[]{"output_id"}),"ORDER BY sees explicit projection aliases.");
        Check(Context("SELECT id AS output_id FROM public.users WHERE |").OrderOutputNames is null,"WHERE must not see output aliases.");
        Check(Context("SELECT id AS output_id, name AS output_id FROM public.users ORDER BY |").OrderOutputNames!.Count==0,"Duplicate output aliases stay ambiguous.");
        Check(Context("SELECT id AS output_id, output_id FROM public.users ORDER BY |").OrderOutputNames!.Count==0,"Duplicate alias/direct output stays ambiguous.");
        Check(Context("SELECT id AS first_output FROM public.users UNION SELECT id AS second_output FROM public.orders ORDER BY |").RestrictUnboundQualifier,"Set ORDER must not expose last-branch aliases.");
        Check(Context("SELECT d.| FROM (SELECT u.* FROM public.users u) d").Tables.Single().WildcardSource?.Name=="users","Qualified single-table wildcard source.");
        var chain=Context("WITH a AS (SELECT * FROM public.users), b AS (SELECT * FROM a) SELECT b.| FROM b").Tables.Single();
        Check(chain.WildcardSource?.WildcardSource?.Name=="users","Sequential CTE wildcard lineage.");
        Check(Context("WITH r AS (SELECT * FROM public.users UNION SELECT * FROM public.orders) SELECT r.| FROM r").Tables.Single().WildcardSource?.Name=="users","Set output follows first branch.");
        Check(Context("SELECT d.| FROM (SELECT *, id AS another FROM public.users) d").Tables.Single().ProjectionParts?.Count==2,"Mixed projection preserves ordered wildcard and name.");
        Check(Context("SELECT d.| FROM (SELECT * FROM public.users JOIN public.orders ON true) d").Tables.Single().ProjectionParts?.Single().Sources?.Count==2,"Explicit JOIN wildcard preserves ordered sources.");
        Check(Context("WITH RECURSIVE r AS (SELECT * FROM r) SELECT r.| FROM r").Tables.Single().WildcardSource is null,"Recursive wildcard cannot resolve to a physical table.");
        var pg=DatabaseType.Postgres;
        SqlCompletionContext Dialect(string sql,DatabaseType type)
            => SqlCompletion.Analyze(sql.Remove(sql.IndexOf('|'),1),sql.IndexOf('|'),type)!;
        string[]? Physical(SqlCompletionTable t)=>t.Name switch {"users"=>["name","id"],"orders"=>["id","amount"],_=>null};
        IReadOnlyList<string>? Projection(string sql,DatabaseType type=DatabaseType.Postgres,bool raw=false)
            =>SqlCompletionProjection.ResolveColumns(Dialect(sql,type).Tables.Single(),Physical,type,raw);
        Check(Projection("SELECT d.| FROM (SELECT * FROM public.users u JOIN public.orders o ON true) d")!.SequenceEqual(new[]{"name","amount"}),"Duplicates across wildcard sources must not be offered.");
        Check(Projection("SELECT d.| FROM (SELECT u.*, o.amount AS total FROM public.users u JOIN public.orders o ON true) d")!.SequenceEqual(new[]{"name","id","total"}),"Qualified mixed wildcard preserves output order.");
        Check(Projection("SELECT d.| FROM (SELECT * FROM public.users u JOIN public.orders o USING (id)) d",pg,true)!.SequenceEqual(new[]{"id","name","amount"}),"PG USING key first.");
        Check(Projection("SELECT d.| FROM (SELECT * FROM public.users u JOIN public.orders o USING (id)) d",DatabaseType.Sqlite,true)!.SequenceEqual(new[]{"name","id","amount"}),"SQLite USING retains left order.");
        Check(Projection("SELECT d.| FROM (SELECT * FROM public.users u NATURAL JOIN public.orders o) d") is null,"Natural wildcard remains unknown.");
        Check(Projection("SELECT d.| FROM (SELECT * FROM public.users u JOIN public.orders o USING (id) JOIN public.users x ON true) d") is null,"Complex merged wildcard remains unknown.");
        Check(Projection("SELECT d.| FROM (SELECT u.*, x.* FROM public.users u JOIN public.missing x ON true) d") is null,"Pending source must not introduce partial/ambiguous output.");
        Check(Projection("WITH a AS(SELECT id, 1+2 FROM public.users) SELECT d.| FROM (SELECT * FROM a) d") is null,"Partial unnamed shape cannot be expanded.");
        Check(Projection("WITH a(x) AS(SELECT id,name FROM public.users) SELECT a.| FROM a")!.SequenceEqual(new[]{"x","name"}),"Partial CTE list preserves known remainder.");
        Check(Projection("WITH a(x) AS(SELECT * FROM public.users) SELECT d.| FROM (SELECT * FROM a) d") is null,"Partial list over wildcard cannot fabricate complete shape.");
        Check(Projection("WITH a(x) AS(SELECT * FROM public.users) SELECT a.| FROM a")!.SequenceEqual(new[]{"x"}),"Explicit known prefix remains available directly.");

        Check(Dialect("SELECT id AS first_output FROM public.users UNION SELECT id AS second_output FROM public.orders ORDER BY |",pg).OrderProjection?.OutputColumns?.SequenceEqual(new[]{"first_output"})==true,"Set ORDER uses first branch name only.");
        Check(Projection("WITH r AS (SELECT id AS first_output FROM public.users EXCEPT SELECT id AS other FROM public.orders) SELECT r.| FROM r")!.SequenceEqual(new[]{"first_output"}),"EXCEPT inherits first branch names.");
        Check(Projection("WITH RECURSIVE r AS (SELECT 1 AS n UNION ALL SELECT n+1 FROM r WHERE n<3) SELECT r.| FROM r")!.SequenceEqual(new[]{"n"}),"Recursive CTE inherits anchor name.");
        Check(Projection("WITH RECURSIVE r AS (SELECT 1 AS n UNION ALL SELECT r.| FROM r WHERE n<3) SELECT * FROM r")!.SequenceEqual(new[]{"n"}),"Recursive member sees anchor output.");
        var lateral=Dialect("SELECT * FROM public.users u CROSS JOIN LATERAL(SELECT u.|) d JOIN public.orders f ON true",pg);
        Check(SqlCompletion.ReferencesForQualifier(lateral,"u",pg).Single().Name=="users"&&SqlCompletion.ReferencesForQualifier(lateral,"f",pg).Count==0,"Explicit LATERAL sees preceding but not future source.");
        var apply=Dialect("SELECT * FROM dbo.users u CROSS APPLY(SELECT u.|) d JOIN dbo.orders f ON 1=1",DatabaseType.SqlServer);
        Check(SqlCompletion.ReferencesForQualifier(apply,"u",DatabaseType.SqlServer).Single().Name=="users"&&SqlCompletion.ReferencesForQualifier(apply,"f",DatabaseType.SqlServer).Count==0,"SQL Server APPLY sees left source.");

        Check(Context("WITH RECURSIVE r AS (SELECT * FROM s), s(x) AS (SELECT 1) SELECT r.| FROM r").Tables.Single().WildcardSource?.OutputColumns?.Single()=="x","Forward recursive explicit names shadow physical table.");
        Check(Context("SELECT * FROM public.users u JOIN public.orders o ON true JOIN public.\"Users\" t USING (id, |) JOIN public.u x ON true").Tables.Count==3,"USING only considers sources before active join.");
        Check(Context("SELECT * FROM public.users u JOIN public.orders o USING (id, |)").UsedUsingColumns!.SequenceEqual(new[]{"id"}),"USING excludes already named fields.");
        Check(Context("SELECT * FROM public.users u, public.orders o JOIN public.\"Users\" t USING (|)").Tables.Count==0,"Comma-join precedence is not guessed.");
        Resolve("SELECT * FROM public.users u WHERE EXISTS (SELECT public.orders.| FROM public.users i)",null);
        Resolve("SELECT * FROM public.users WHERE EXISTS (SELECT public.users.| FROM public.orders o)",users);

        Resolve("SELECT u.na| FROM public.users AS u", users);
        Resolve("SELECT o.| FROM public.users u JOIN public.orders o ON u.id=o.id", orders);
        Resolve("SELECT u.| FROM public.users u; SELECT u.id FROM public.orders u", users);
        Resolve("SELECT u.id FROM public.users u; SELECT u.| FROM public.orders u", orders);
        Resolve("SELECT u.id FROM public.users u UNION SELECT u.| FROM public.orders u", orders);
        Resolve("SELECT COALESCE(u.na|, '') FROM public.users u", users);
        Resolve("SELECT * FROM public.users u WHERE EXISTS (SELECT u.| FROM public.orders u)", orders);
        Resolve("SELECT (SELECT u.id FROM public.orders u), u.| FROM public.users u", users);
        Resolve("SELECT 'FROM public.orders u', u.| FROM public.users u", users);
        Resolve("SELECT ';' AS x; SELECT u.| FROM public.users u; SELECT * FROM public.orders", users);
        Resolve("SELECT 1; /* outer ; /* inner ; */ still ; */ SELECT u.| FROM public.users u", users);
        Resolve("SELECT $tag$ ; FROM fake $tag$; SELECT u.| FROM public.users u", users);
        Resolve("SELECT \"a;\"\"b\", [a;]]b], `a;``b`; SELECT u.| FROM public.users u", users);
        Resolve("SELECT foo$tag$; SELECT u.| FROM public.users u", users);
        Resolve("-- ; SELECT * FROM fake\nSELECT u.| FROM public.users u", users);
        Check(Context("SELECT 1;|").StartOffset == 9, "Completion offsets after a statement terminator must remain absolute.");
        Resolve("SELECT $$ FROM public.orders u $$, u.| FROM public.users u", users);
        Resolve("SELECT u.| FROM public.users u /* JOIN public.orders u */", users);
        Resolve("SELECT u.| FROM sales.users u", salesUsers);
        Resolve("SELECT U.| FROM public.\"Users\" U", upper);
        Resolve("SELECT \"U\".| FROM public.users \"U\"", users);
        Resolve("SELECT u.| FROM public.users \"U\"", null);
        Resolve("SELECT u.| FROM public.users u JOIN public.orders u ON true", null);
        Resolve("SELECT unknown.| FROM public.users u", null);
        Resolve("SELECT users.|", null);
        Resolve("SELECT public.users.|", users);
        Resolve("SELECT beta.public.users.|", null);
        connection.Connection!.DatabaseType = "SqlServer";
        Resolve("SELECT beta.public.users.|", SqlCompletion.Objects(roots, "server", "beta").Single());
        connection.Connection.DatabaseType = "MySql";
        Resolve("SELECT u.| FROM beta.users u", SqlCompletion.Objects(roots, "server", "beta").Single());
        connection.Connection.DatabaseType = "Postgres";
        Resolve("SELECT u.| FROM (SELECT id FROM public.orders) u", null);
        Resolve("WITH users AS (SELECT id FROM public.orders) SELECT u.| FROM users u", null);

        Resolve("WITH recent AS (SELECT id FROM public.orders) SELECT u.| FROM recent r JOIN public.users u ON true", users);
        Resolve("WITH users AS (SELECT id FROM public.orders) SELECT u.| FROM public.users u", users);
        Resolve("WITH recent(id) AS (SELECT id FROM public.orders), users AS (SELECT id FROM recent) SELECT u.| FROM users u", null);
        Resolve("WITH RECURSIVE recent AS (SELECT id FROM public.orders) SELECT o.| FROM public.orders o", orders);
        Resolve("SELECT (WITH users AS (SELECT id FROM public.orders) SELECT id FROM users), u.| FROM public.users u", users);
        Resolve("WITH recent AS (SELECT u.| FROM public.users u) SELECT * FROM recent", users);

        foreach (string text in new[] { "SELECT 'FROM fake f|", "SELECT 'it''s a literal|", "-- SELECT u.|",
                     "SELECT /* outer /* inner */ u.|", "SELECT $tag$ FROM users u; u.|$tag$", "SELECT @va|" })
            Check(Parse(text) is null, "Comments, strings and parameters must not trigger completion: " + text);
        var middle = Context("SELECT na|me FROM public.users");
        Check(middle.StartOffset == 7 && middle.EndOffset == 11 && middle.Prefix == "na", "Replace the complete identifier, including its existing suffix.");
        Check(Context("SELECT [order d|] FROM items").Prefix == "order d", "Quoted identifiers with spaces.");
        Check(SqlCompletion.Unquote("[a]]b]") == "a]b" && SqlCompletion.Unquote("\"a\"\"b\"") == "a\"b", "Escaped identifier delimiters.");
        Check(SqlCompletion.IdentifierEquals("USERS", "users", DatabaseType.Oracle), "Oracle unquoted identifiers fold to uppercase.");
        Check(!SqlCompletion.IdentifierEquals("Users", "users", DatabaseType.Postgres), "PostgreSQL quoted mixed-case objects cannot be resolved from unquoted SQL.");
        Console.WriteLine("SQL completion context checks passed.");

        DbObjectTreeNode Table(string name, string schemaName, string database = "alpha")
        {
            var node = new DbObjectTreeNode { Name = name, NodeType = DbObjectTreeNodeType.DbObject,
                DatabaseObjectType = DatabaseObjectType.Table, Schema = schemaName, DatabaseName = database };
            connection.AddChild(node);
            return node;
        }

        void Resolve(string text, DbObjectTreeNode? expected)
            => Check(ReferenceEquals(SqlCompletion.TableAtDot(roots, "server", "alpha", Context(text)), expected), "Wrong completion table: " + text);
    }

    private static SqlCompletionContext? Parse(string text)
    {
        int caret = text.IndexOf('|');
        return SqlCompletion.Analyze(text.Remove(caret, 1), caret);
    }

    private static SqlCompletionContext Context(string text) => Parse(text) ?? throw new InvalidOperationException("Missing context: " + text);
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
