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
        SqlCompletionContext? Lex(string s,DatabaseType dialect)=>SqlCompletion.Analyze(s.Remove(s.IndexOf('|'),1),s.IndexOf('|'),dialect);
        Check(Lex("SELECT E'prefix\\' FROM public.fake f WHERE f.|' AS t",pg) is null,"PG E escape literal must not expose fake tables.");
        Check(Lex("SELECT 'prefix\\' FROM fake f WHERE f.|' AS t",DatabaseType.MySql) is null,"MySQL mode-dependent escape is opaque.");
        Check(Lex("SELECT 'prefix\\' FROM fake f WHERE f.|' AS t",pg) is null,"PG unknown standard_conforming_strings must fail closed.");
        Check(Lex("SELECT 1; # SELECT f.| FROM fake f",DatabaseType.MySql) is null,"MySQL hash comment is opaque.");
        Check(Lex("SELECT q'[it's FROM fake f WHERE f.|]' FROM dual",DatabaseType.Oracle) is null,"Oracle alternative quote is opaque.");
        Check(Lex("SELECT E'prefix\\' ; text' AS literal; SELECT u.| FROM public.users u",pg)!.Tables.Single().Name=="users","PG escaped quote and semicolon preserve real statement.");
        Check(Lex("SELECT a.| FROM dbo.alpha a\nGO 2 -- batch\nSELECT a.id FROM dbo.beta a",DatabaseType.SqlServer)!.Tables.Single().Name=="alpha","SQL Server GO isolates next batch.");
        Check(Lex("SELECT a.id FROM dbo.alpha a\nGO\nSELECT a.| FROM dbo.beta a",DatabaseType.SqlServer)!.Tables.Single().Name=="beta","SQL Server GO isolates previous batch.");
        Check(Lex("SELECT a.| FROM dbo.alpha a\nSELECT a.id FROM dbo.beta a",DatabaseType.SqlServer)!.Tables.Single().Name=="alpha","Consecutive T-SQL SELECTs stay isolated.");
        Check(Lex("SELECT a.| FROM dbo.alpha a WHERE a.x='\nGO\n' UNION ALL SELECT b.id FROM dbo.beta b",DatabaseType.SqlServer)!.Tables.Single().Name=="alpha","Do not split GO in literal or SELECT in set operation.");
        Check(Lex("SELECT a.| FROM #alpha a",DatabaseType.SqlServer)!.Tables.Single().Name=="#alpha","T-SQL temporary identifier is not MySQL comment.");
        Check(Lex("SELECT a.| FROM dbo.alpha a\nUPDATE dbo.beta SET x=2",DatabaseType.SqlServer)!.Tables.Single().Name=="alpha","Next T-SQL DML cannot leak into prior SELECT.");
        Check(Lex("SELECT $标签$ FROM fake f WHERE f.| $标签$",pg) is null,"Unicode dollar tag is opaque.");
        Check(Lex("DELIMITER //\nSELECT f.| FROM fake f//",DatabaseType.MySql) is null,"Unknown client delimiter is fail-closed.");
        foreach(string op in new[]{"IS DISTINCT FROM","IS NOT DISTINCT FROM"})
        {
            var predicate=Lex("SELECT u.id FROM public.users u JOIN public.orders o ON u.id "+op+" o.|",pg)!;
            Check(!predicate.ExpectsTable&&predicate.ExpectsColumn&&predicate.Tables.Count==2&&SqlCompletion.ReferencesForQualifier(predicate,"o",pg).Single().Name=="orders","DISTINCT FROM is predicate not source.");
            Check(Lex("SELECT * FROM public.users u WHERE u.id "+op+" |",pg)!.TriggerAtBoundary,"DISTINCT FROM operand triggers fields.");
        }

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

        var insertList=Dialect("INSERT INTO public.users (id, na|me) VALUES (1,'x')",pg);
        Check(insertList.TargetColumnsOnly&&insertList.Tables.Single().Name=="users"&&insertList.UsedTargetColumns!.SequenceEqual(new[]{"id"}),"INSERT target list uses exact table and excludes already named columns.");
        Check(insertList.StartOffset==insertList.EndOffset-4,"INSERT column replacement includes suffix.");
        var chinese=Dialect("INSERT INTO \"设备\".\"测点\" (\"状态 值\", |) VALUES (1,2)",pg);
        Check(chinese.TargetColumnsOnly&&chinese.Tables.Single().Schema=="\"设备\""&&chinese.Tables.Single().Name=="\"测点\""&&chinese.UsedTargetColumns!.Single()=="\"状态 值\"","Quoted Chinese target and used column preserve identifier spelling.");
        Check(Dialect("INSERT INTO public.users(id) VALUES (|)",pg).Tables.Count==0,"VALUES must not pretend destination rows are in scope.");
        var insertSelect=Dialect("INSERT INTO public.users(id) SELECT o.| FROM public.orders o",pg);
        Check(SqlCompletion.ReferencesForQualifier(insertSelect,"o",pg).Single().Name=="orders"&&insertSelect.Tables.All(t=>t.Name!="users"),"INSERT SELECT source scope does not leak destination.");
        var assignment=Dialect("UPDATE public.users u SET id=1, | FROM public.orders o WHERE u.id=o.id",pg);
        Check(assignment.TargetColumnsOnly&&assignment.Tables.Single().Name=="users"&&assignment.UsedTargetColumns!.Contains("id"),"UPDATE SET left side is unqualified target only.");
        Check(Dialect("UPDATE public.users u SET (id, |)=(1,2)",pg).UsedTargetColumns!.Contains("id"),"Tuple assignment target list.");
        Check(SqlCompletion.TableAtDot(roots,"server","alpha",Dialect("UPDATE public.users u SET u.| FROM public.orders o",pg)) is null,"Qualified assignment LHS not suggested.");
        var rhs=Dialect("UPDATE public.users u SET name=o.| FROM public.orders o WHERE u.id=o.id",pg);
        Check(!rhs.TargetColumnsOnly&&SqlCompletion.ReferencesForQualifier(rhs,"o",pg).Single().Name=="orders","UPDATE RHS sees FROM source.");
        var correlatedUpdate=Dialect("UPDATE public.users u SET name=(SELECT o.id FROM public.orders o WHERE o.id=u.|)",pg);
        Check(SqlCompletion.ReferencesForQualifier(correlatedUpdate,"u",pg).Single().Name=="users","UPDATE expression subquery sees target.");
        var derivedUpdate=Dialect("UPDATE public.users u SET name=x.id FROM (SELECT u.| FROM public.orders o) x",pg);
        Check(SqlCompletion.ReferencesForQualifier(derivedUpdate,"u",pg).Count==0,"UPDATE ordinary FROM-derived query cannot see target.");
        var conflict=Dialect("INSERT INTO public.users(id,name) VALUES(1,'x') ON CONFLICT(id, |) DO UPDATE SET name=excluded.name",pg);
        Check(conflict.TargetColumnsOnly&&conflict.UsedTargetColumns!.Contains("id"),"Conflict index columns use target metadata.");
        var excluded=Dialect("INSERT INTO public.users AS u(id,name) VALUES(1,'x') ON CONFLICT(id) DO UPDATE SET name=excluded.|",pg);
        Check(SqlCompletion.ReferencesForQualifier(excluded,"excluded",pg).Single().WildcardSource?.Name=="users","Excluded pseudorelation uses pinned target metadata.");
        Check(SqlCompletion.ReferencesForQualifier(Dialect("INSERT INTO public.users(id) VALUES(1) ON CONFLICT(id) WHERE excluded.| DO NOTHING",pg),"excluded",pg).Count==0,"Excluded not visible in conflict index predicate.");
        var usingDelete=Dialect("DELETE FROM public.users u USING public.| WHERE u.id=1",pg);
        Check(usingDelete.ExpectsTable&&!usingDelete.IsUsing,"DELETE USING expects source table, not join column.");
        var deleteWhere=Dialect("DELETE FROM public.users u USING public.orders o WHERE o.|",pg);
        Check(SqlCompletion.ReferencesForQualifier(deleteWhere,"o",pg).Single().Name=="orders","PG DELETE USING source scope.");
        var returning=Dialect("DELETE FROM public.users u USING public.orders o WHERE u.id=o.id RETURNING o.|",pg);
        Check(SqlCompletion.ReferencesForQualifier(returning,"o",pg).Single().Name=="orders","PG RETURNING sees USING source.");
        var sqliteReturning=Dialect("UPDATE users AS u SET name='x' RETURNING |",DatabaseType.Sqlite);
        Check(sqliteReturning.TargetColumnsOnly&&sqliteReturning.Tables.Single().Name=="users","SQLite RETURNING targets only unqualified target fields.");
        var mergeOn=Dialect("MERGE INTO public.users u USING public.orders o ON o.| WHEN MATCHED THEN UPDATE SET name='x'",pg);
        Check(SqlCompletion.ReferencesForQualifier(mergeOn,"o",pg).Single().Name=="orders","MERGE ON resolves explicit source.");
        Check(Dialect("MERGE INTO public.users u USING public.orders o ON u.id=o.id WHEN MATCHED THEN UPDATE SET |",pg).Tables.Count==0,"MERGE action-specific scope remains conservative.");
        var serverTarget=Dialect("UPDATE u SET | FROM dbo.users u JOIN dbo.orders o ON u.id=o.id",DatabaseType.SqlServer);
        Check(serverTarget.TargetColumnsOnly&&serverTarget.Tables.Single().Name=="users"&&serverTarget.Tables.Single().Schema=="dbo","SQL Server UPDATE alias resolves through FROM rather than a table named u.");
        Check(Dialect("UPDATE u SET | FROM dbo.users x",DatabaseType.SqlServer).Tables.Count==0,"Unresolved SQLServer UPDATE alias not guessed.");
        Check(Dialect("UPDATE users u JOIN orders o ON u.id=o.id SET |",DatabaseType.MySql).Tables.Count==0,"Unverified multi-target UPDATE is not guessed.");
        Check(Dialect("DELETE FROM u FROM dbo.users u WHERE u.|",DatabaseType.SqlServer).Tables.Count==0,"Unverified SQLServer multi-target DELETE is not guessed.");
        Check(Dialect("UPDATE public.users u SET name='x' FROM public.orders o JOIN public.users v USING (|)",pg).Tables.Count==0,"DML target must not be included in unrelated FROM JOIN USING.");
        Check(Dialect("UPDATE dbo.users SET name='x' OUTPUT inserted.|",DatabaseType.SqlServer).Tables.Count==0,"Unverified SQLServer OUTPUT pseudorelation is not guessed.");

        Check(Dialect("SELECT id FROM public.orders; INSERT INTO public.users (|)",pg).Tables.Single().Name=="users","DML scope stays in active statement.");
        Check(SqlCompletionFunctions.For(DatabaseType.Postgres).Any(f=>f.Name=="DATE_TRUNC")&&SqlCompletionFunctions.For(DatabaseType.Postgres).All(f=>f.Name!="GETDATE"),"PostgreSQL built-ins are dialect-specific.");
        Check(SqlCompletionFunctions.For(DatabaseType.SqlServer).Any(f=>f.Name=="GETDATE")&&SqlCompletionFunctions.For(DatabaseType.SqlServer).All(f=>f.Name!="DATE_TRUNC"),"SQL Server built-ins do not include PostgreSQL-only functions.");
        Check(SqlCompletionFunctions.For(DatabaseType.Sqlite).Any(f=>f.Name=="STRFTIME")&&SqlCompletionFunctions.For(DatabaseType.Sqlite).All(f=>f.Name!="NOW"),"SQLite built-in syntax.");
        Check(Dialect("SELECT LOW| FROM public.users",pg).CanSuggestFunctions&&!Dialect("SELECT * FROM LOW|",pg).CanSuggestFunctions,"Built-ins only in expression context.");
        Check(!Dialect("SELECT \"LOW|\" FROM public.users",pg).CanSuggestFunctions,"Quoted identifiers cannot become built-in calls.");
        Check(Dialect("SELECT * FROM public.users WHERE id IS N|",pg).PredicateHint==SqlPredicateHint.Is,"IS predicate context.");
        Check(Dialect("SELECT * FROM public.users WHERE id IS NOT |",pg).PredicateHint==SqlPredicateHint.IsNot,"IS NOT predicate context.");
        Check(SqlCompletionFunctions.PredicateChoices(SqlPredicateHint.IsNot,DatabaseType.SqlServer).SequenceEqual(new[]{"NULL"}),"SQL Server conservative IS NOT alternatives.");
        Check(Dialect("SELECT * FROM public.users WHERE id NOT |",pg).PredicateHint==SqlPredicateHint.InfixNot,"Infix NOT predicate.");
        Check(Dialect("SELECT * FROM public.users WHERE NOT |",pg).PredicateHint==SqlPredicateHint.None,"Unary NOT retains expression completion.");
        Check(Dialect("SELECT * FROM public.users WHERE id BETWEEN 1 |",pg).PredicateHint==SqlPredicateHint.BetweenSeparator,"BETWEEN binds first separator AND.");
        Check(Dialect("SELECT * FROM public.users WHERE id |",pg).PredicateHint==SqlPredicateHint.AfterOperand,"Completed operand offers predicates.");
        Check(Dialect("SELECT * FROM public.users WHERE id=1 |",pg).PredicateHint==SqlPredicateHint.AfterPredicate,"Completed comparison suggests conjunctions.");
        Check(Dialect("SELECT * FROM public.users WHERE name LIKE 'a%' |",pg).PredicateHint==SqlPredicateHint.AfterLike,"Completed LIKE also allows ESCAPE.");
        Check(Dialect("SELECT * FROM public.users WHERE id BETWEEN 1 AND 2 |",pg).PredicateHint==SqlPredicateHint.AfterPredicate,"Completed BETWEEN suggests conjunctions.");

        Check(Dialect("SELECT * FROM public.users WHERE name LIKE |",pg).TriggerAtBoundary&&Dialect("SELECT * FROM public.users WHERE name LIKE |",pg).CanSuggestFunctions,"LIKE operand triggers expression and functions.");
        Check(Dialect("SELECT COUNT(|) FROM public.users",pg).ActiveFunction=="COUNT","COUNT argument context.");
        SqlFunctionHelp? Help(string sql,DatabaseType type=DatabaseType.Postgres)
            =>SqlCompletion.AnalyzeFunctionHelp(sql.Remove(sql.IndexOf('|'),1),sql.IndexOf('|'),type);
        Check(Help("SELECT COALESCE(name, 'a,b|', id) FROM public.users") is { ArgumentIndex:1,Function.Name:"COALESCE" },"Literal comma does not change active parameter.");
        Check(Help("SELECT COALESCE(name, /* comma, */ ROUND(1, |)) FROM public.users") is { ArgumentIndex:1,Function.Name:"ROUND" },"Nested function and comment parsing.");
        Check(Help("SELECT COALESCE(ROUND(1,2), |) FROM public.users") is { ArgumentIndex:1,Function.Name:"COALESCE" },"Outer signature returns after nested call.");
        Check(Help("SELECT CAST(name AS |) FROM public.users") is { ArgumentIndex:1,Function.Name:"CAST" },"CAST AS separates target type.");
        Check(SqlCompletionFunctions.CastTypes(pg).Contains("JSONB")&&SqlCompletionFunctions.CastTypes(DatabaseType.SqlServer).Contains("NVARCHAR")&&SqlCompletionFunctions.CastTypes(DatabaseType.Sqlite).SequenceEqual(new[]{"INTEGER","REAL","TEXT","BLOB","NUMERIC"}),"CAST type options are dialect-specific.");

        Check(Help("SELECT public.LOWER(|) FROM public.users") is null&&Help("SELECT COALESCE(custom_fn(|),1)") is null,"Unknown/qualified user routines must not receive fabricated signatures.");
        Check(Help("SELECT pg_catalog.lower(|)")?.Function.Name=="LOWER","Explicit pg_catalog built-in signature.");
        Check(Help("INSERT INTO count(|) VALUES (1)") is null,"DML table named like function is not a call.");
        Check(Help("SELECT COALESCE((SELECT | FROM public.users),1)") is null,"Subquery hides unrelated outer signature.");
        Check(Help("SELECT COALESCE(name, /* | */ id) FROM public.users") is null,"No function help when editing comment.");
        Check(Help("SELECT NOW(|)",DatabaseType.Sqlite) is null,"Do not claim NOW function on SQLite.");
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
        var otherCase=Table("case_only","public","BETA");
        var exactCatalog=SqlCompletionCatalog.Build(roots,"server")!;
        Check(exactCatalog.Objects("beta").All(n=>!ReferenceEquals(n,otherCase))&&exactCatalog.Objects("BETA").Single()==otherCase,"Never merge differently cased MySQL catalogs.");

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
