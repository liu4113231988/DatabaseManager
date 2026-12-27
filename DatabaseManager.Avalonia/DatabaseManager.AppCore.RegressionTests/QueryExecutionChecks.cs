using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;

internal static class QueryExecutionChecks
{
    public static async Task RunAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"database-manager-query-{Guid.NewGuid():N}.db");
        var connection = new ConnectionItem { Id=Guid.NewGuid().ToString(), Name = "Regression", DatabaseType = "Sqlite", Database = path };
        var service = new DefaultQueryService(new Connections(connection));
        try
        {
            File.WriteAllBytes(path, []);
            Check(!await service.BeginTransactionAsync(connection.Name), "Disconnected connections cannot begin transactions.");
            service.NotifyConnected(connection.Name);
            await Execute("CREATE TABLE items (id INTEGER PRIMARY KEY, value INTEGER)");
            await Execute("CREATE TABLE \"orders.with.dot\" (\"where value\" INTEGER); CREATE VIEW named_view AS SELECT id,value FROM items");
            var schemaService=new DefaultDbSchemaService(new Connections(connection));
            var expected=connection.Clone();
            var discovered=await schemaService.GetCompletionObjectsAsync(expected,path,null,"orders.with.dot");
            Check(discovered.Count==1 && discovered[0].Name=="orders.with.dot","SQLite exact completion object with dot in identifier.");
            var fields=await schemaService.GetCompletionColumnsAsync(expected,path,discovered[0].DbObject!,false);
            Check(fields.Select(c=>c.Name).SequenceEqual(new[]{"where value"}),"SQLite exact completion fields.");
            var views=await schemaService.GetCompletionObjectsAsync(expected,path,null,"named_view");
            Check(views.Count==1 && views[0].DatabaseObjectType==DatabaseInterpreter.Model.DatabaseObjectType.View,"SQLite exact completion view.");
            Check((await schemaService.GetCompletionColumnsAsync(expected,path,views[0].DbObject!,true)).Select(c=>c.Name).Order().SequenceEqual(new[]{"id","value"}),"SQLite completion view fields.");
            connection.Database=path+".other";
            try
            {
                bool rejected=false;
                try { await schemaService.GetCompletionObjectsAsync(expected,path,null,null); } catch(InvalidOperationException){rejected=true;}
                Check(rejected && !File.Exists(connection.Database),"Changed file profile must fail closed before metadata access.");
            }
            finally { connection.Database=path; }
            var inserted = await Execute("INSERT INTO items VALUES (1, 10), (2, 20)");
            Check(inserted.IsNonQuery && inserted.RowCount == 2, "INSERT must report two affected rows.");
            string correlatedSql="SELECT o.id FROM items o WHERE EXISTS(SELECT 1 FROM named_view i WHERE o.id=i.id) ORDER BY o.id";
            var context=DatabaseManager.AppCore.Common.SqlCompletion.Analyze(correlatedSql,correlatedSql.IndexOf("o.id=i",StringComparison.Ordinal)+2,DatabaseInterpreter.Model.DatabaseType.Sqlite)!;
            var source=DatabaseManager.AppCore.Common.SqlCompletion.ReferencesForQualifier(context,"o",DatabaseInterpreter.Model.DatabaseType.Sqlite).Single();
            var itemNodes=await schemaService.GetCompletionObjectsAsync(expected,path,source.Schema,source.Name);
            var itemFields=await schemaService.GetCompletionColumnsAsync(expected,path,itemNodes.Single().DbObject!,false);
            Check(itemFields.Select(c=>c.Name).SequenceEqual(new[]{"id","value"})&&(await Execute(correlatedSql)).Rows.Count==2,"SQLite correlated alias metadata and real query agree.");
            string wildcardSql="WITH a AS (SELECT v.* FROM named_view v), b AS (SELECT * FROM a) SELECT b.* FROM b ORDER BY id";
            var wildcard=DatabaseManager.AppCore.Common.SqlCompletion.Analyze(wildcardSql,wildcardSql.IndexOf("b.*",StringComparison.Ordinal)+2,DatabaseInterpreter.Model.DatabaseType.Sqlite)!.Tables.Single();
            Check(wildcard.WildcardSource?.WildcardSource?.Name=="named_view"&&(await Execute(wildcardSql)).Columns.SequenceEqual(new[]{"id","value"}),"SQLite wildcard CTE lineage matches real projected columns.");
            await Execute("CREATE TABLE completion_l(left_label text,id int,k int); CREATE TABLE completion_r(right_label text,id int,k int)");
            var projectionCatalog=new Dictionary<string,IReadOnlyList<string>>();
            foreach(var name in new[]{"completion_l","completion_r"})
            {
                var found=(await schemaService.GetCompletionObjectsAsync(expected,path,null,name)).Single();
                projectionCatalog[name]=(await schemaService.GetCompletionColumnsAsync(expected,path,found.DbObject!,false)).Select(c=>c.Name).ToArray();
            }
            foreach(string sql in new[]{
                "SELECT d.* FROM (SELECT * FROM completion_l l JOIN completion_r r USING(k,id)) d",
                "SELECT d.* FROM (SELECT l.*,r.right_label AS rhs FROM completion_l l JOIN completion_r r ON true) d",
                "SELECT d.* FROM (SELECT id AS first_id FROM completion_l INTERSECT SELECT id AS second_id FROM completion_r) d",
                "WITH RECURSIVE d AS (SELECT 1 AS n UNION ALL SELECT n+1 FROM d WHERE n<3) SELECT d.* FROM d"})
            {
                var shape=DatabaseManager.AppCore.Common.SqlCompletion.Analyze(sql,sql.IndexOf("d.*",StringComparison.Ordinal)+2,DatabaseInterpreter.Model.DatabaseType.Sqlite)!.Tables.Single();
                var projected=DatabaseManager.AppCore.Common.SqlCompletionProjection.ResolveColumns(shape,t=>projectionCatalog.GetValueOrDefault(t.Name),DatabaseInterpreter.Model.DatabaseType.Sqlite,true);
                var actual=await Execute(sql);
                Check(projected is not null&&projected.SequenceEqual(actual.Columns),"SQLite projected metadata agrees with actual SQL output: "+sql);
            }


            await Execute("CREATE UNIQUE INDEX completion_l_id_unique ON completion_l(id); INSERT INTO completion_r VALUES('source',1,3)");
            const string insertDml="INSERT INTO completion_l(left_label,id,k) VALUES('initial',1,2) RETURNING id";
            var targetList=DatabaseManager.AppCore.Common.SqlCompletion.Analyze(insertDml,insertDml.IndexOf("left_label",StringComparison.Ordinal)+2,DatabaseInterpreter.Model.DatabaseType.Sqlite)!;
            Check(targetList.TargetColumnsOnly&&targetList.Tables.Single().Name=="completion_l"&&(await Execute(insertDml)).Rows[0][0]=="1","SQLite INSERT target list and actual RETURNING.");
            const string upsert="INSERT INTO completion_l(left_label,id,k) VALUES('changed',1,2) ON CONFLICT(id) DO UPDATE SET left_label=excluded.left_label RETURNING left_label";
            var upsertContext=DatabaseManager.AppCore.Common.SqlCompletion.Analyze(upsert,upsert.IndexOf("excluded.left_label",StringComparison.Ordinal)+9,DatabaseInterpreter.Model.DatabaseType.Sqlite)!;
            var excluded=DatabaseManager.AppCore.Common.SqlCompletion.ReferencesForQualifier(upsertContext,"excluded",DatabaseInterpreter.Model.DatabaseType.Sqlite).Single();
            Check(DatabaseManager.AppCore.Common.SqlCompletionProjection.ResolveColumns(excluded,t=>projectionCatalog.GetValueOrDefault(t.Name),DatabaseInterpreter.Model.DatabaseType.Sqlite)!.Contains("left_label")&&(await Execute(upsert)).Rows[0][0]=="changed","SQLite excluded pseudorelation and actual ON CONFLICT update.");
            const string updateDml="UPDATE completion_l AS l SET left_label=r.right_label FROM completion_r AS r WHERE l.id=r.id RETURNING left_label";
            var updateContext=DatabaseManager.AppCore.Common.SqlCompletion.Analyze(updateDml,updateDml.IndexOf("left_label=",StringComparison.Ordinal)+3,DatabaseInterpreter.Model.DatabaseType.Sqlite)!;
            Check(updateContext.TargetColumnsOnly&&updateContext.Tables.Single().Name=="completion_l"&&(await Execute(updateDml)).Rows[0][0]=="source","SQLite UPDATE FROM uses unqualified assignment target.");
            const string deleteDml="DELETE FROM completion_l AS l WHERE l.id=1 RETURNING left_label";
            var deleteContext=DatabaseManager.AppCore.Common.SqlCompletion.Analyze(deleteDml,deleteDml.LastIndexOf("left_label",StringComparison.Ordinal)+3,DatabaseInterpreter.Model.DatabaseType.Sqlite)!;
            Check(deleteContext.TargetColumnsOnly&&deleteContext.Tables.Single().Name=="completion_l"&&(await Execute(deleteDml)).Rows[0][0]=="source","SQLite DELETE RETURNING exposes only target columns.");

            var builtinResult=await Execute("SELECT LOWER('Ab'), ROUND(1.25,1), COALESCE(NULL,'ok'), STRFTIME('%Y','2020-01-02')");
            Check(builtinResult.Rows[0][0]=="ab"&&builtinResult.Rows[0][2]=="ok"&&builtinResult.Rows[0][3]=="2020","SQLite curated built-in signatures.");
            Check((await Execute("SELECT 1 WHERE NULL IS NULL AND 'Alpha' LIKE 'A%' AND 2 BETWEEN 1 AND 3")).Rows.Count==1,"SQLite illustrated predicate syntax.");
            Check(await service.BeginTransactionAsync(connection.Name), "Transaction should begin.");
            Check(service.IsTransactionActive("REGRESSION"), "Transaction names must be case insensitive.");
            await Execute("UPDATE items SET value = value + 1 WHERE id = 1");
            Check((await Execute("SELECT value FROM items WHERE id = 1")).Rows[0][0] == "11", "UPDATE must execute exactly once in its transaction.");
            var independent = await service.ExecuteStandaloneAsync(connection, "SELECT value FROM items WHERE id = 1");
            Check(independent.IsSuccess && independent.Rows[0][0] == "10", "Background SQL must not share uncommitted interactive changes.");
            Check(await service.RollbackAsync("REGRESSION"), "Rollback should succeed.");
            Check(!service.IsAutoCommit(connection.Name), "Rollback must preserve manual commit mode.");
            Check(await service.SetAutoCommitAsync(connection.Name, true), "Return to auto commit after rollback.");
            Check((await Execute("SELECT value FROM items WHERE id = 1")).Rows[0][0] == "10", "Rollback must restore original data.");
            var typed = await Execute("SELECT NULL AS empty, '' AS blank, X'0102' AS blob");
            Check(typed.Rows[0][0] == string.Empty && typed.Rows[0][1] == string.Empty && typed.Rows[0][2] == "0x0102",
                "NULL, empty text and binary values must render consistently.");
            Check(typed.NullCellsByRow?[0]?[0] == true && typed.NullCellsByRow[0]?[1] != true && typed.NullCellsByRow[0]?[2] != true,
                "Only genuine NULL cells must be flagged after single-fetch reading.");
            var oversizedBlob = await Execute("SELECT zeroblob(9000000) AS payload; SELECT 7 AS after_blob;");
            Check(oversizedBlob.IsTruncated && oversizedBlob.Rows.Count == 0 && oversizedBlob.WarningMessage is not null,
                "Oversized BLOB must be bounded before hex expansion.");
            Check(oversizedBlob.ResultSets.Count == 2 && oversizedBlob.ResultSets[1].Rows[0][0] == "7",
                "Statements after an oversized BLOB must still execute.");
            Check(await service.BeginTransactionAsync(connection.Name), "Second transaction should begin.");
            await Execute("INSERT INTO items VALUES (3, 30)");
            Check(await service.CommitAsync(connection.Name), "Commit should succeed.");
            Check(!service.IsAutoCommit(connection.Name), "Commit must preserve manual commit mode.");
            Check(await service.SetAutoCommitAsync(connection.Name, true), "Return to auto commit after commit.");
            Check((await Execute("SELECT COUNT(*) FROM items")).Rows[0][0] == "3", "Committed insert must persist exactly once.");
            var batch = await Execute("SELECT value FROM items WHERE id = 1; UPDATE items SET value = 40 WHERE id = 1;");
            Check(batch.Rows[0][0] == "10", "Batch should preserve its first result.");
            var multiple = await Execute("SELECT 1 AS first; SELECT 2 AS second; SELECT 3 WHERE 0;");
            Check(multiple.ResultSets.Count == 3 && multiple.ResultSets[1].Rows[0][0] == "2" && multiple.ResultSets[2].Rows.Count == 0, "All result sets, including empty sets, must be retained.");
            var limited = await Execute("WITH RECURSIVE n(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM n WHERE x<100005) SELECT x FROM n; UPDATE items SET value=40 WHERE id=1;");
            Check(limited.IsTruncated && limited.Rows.Count == 100000 && limited.WarningMessage is not null, "Large results must be bounded with a warning.");
            Check((await Execute("SELECT value FROM items WHERE id = 1")).Rows[0][0] == "40", "Statements after a result set must execute.");
            var failure = await service.ExecuteAsync(connection.Name, "SELECT 1; SELECT * FROM missing_table;");
            Check(!failure.IsSuccess, "Errors in later statements must not be hidden.");
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            Check(!(await service.ExecuteAsync(connection.Name, "DELETE FROM items", cancellation.Token)).IsSuccess, "Cancelled execution must fail.");
            Check((await Execute("SELECT COUNT(*) FROM items")).Rows[0][0] == "3", "Cancelled execution must not modify data.");
            Check(await service.BeginTransactionAsync(connection.Name), "Close test transaction should begin.");
            await Execute("DELETE FROM items");
            await service.CloseConnectionAsync("REGRESSION");
            var standalone = await service.ExecuteStandaloneAsync(connection, "SELECT COUNT(*) FROM items");
            Check(standalone.IsSuccess && standalone.Rows[0][0] == "3", "Background SQL must work without an object-tree connection.");
            service.NotifyConnected(connection.Name);
            Check((await Execute("SELECT COUNT(*) FROM items")).Rows[0][0] == "3", "Disconnect must roll back pending changes.");
        }
        finally
        {
            await service.CloseConnectionAsync(connection.Name);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path);
        }

        var tasks = new DefaultTaskCenterService();
        var first = tasks.Register("Keep running", "Regression");
        for (int i = 0; i < 100; i++) tasks.Register($"Running {i}", "Regression");
        Check(tasks.RunningCount == 101 && tasks.Runs.Contains(first), "Task retention must not hide running work.");
        tasks.Cancel(first.Id);
        Check(first.Cts.IsCancellationRequested, "Oldest running task must remain cancellable.");
        foreach (var task in tasks.Runs) task.Cts.Dispose();

        async Task<QueryResult> Execute(string sql)
        {
            var result = await service.ExecuteAsync(connection.Name, sql);
            Check(result.IsSuccess, result.ErrorMessage ?? sql);
            return result;
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal sealed class Connections(params ConnectionItem[] connections) : IDbConnectionService
    {
        public int ReadCount { get; private set; }
        public IReadOnlyList<ConnectionItem> GetConnections()
        {
            ReadCount++;
            return connections;
        }
        public IReadOnlyList<ConnectionItem> GetConnections(string databaseType) => GetConnections();
        public ConnectionItem? GetConnectionById(string id) => connections.FirstOrDefault(c => c.Id == id);
        public Task<IReadOnlyList<ConnectionItem>> GetConnectionsAsync(CancellationToken cancellationToken = default) => Task.FromResult(GetConnections());
        public Task<ConnectionItem?> GetConnectionByIdAsync(string id, CancellationToken cancellationToken = default) => Task.FromResult(GetConnectionById(id));
        public Task<IReadOnlyList<string>> TestConnectionAsync(ConnectionItem item, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> SaveAsync(ConnectionItem item, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> IsNameExistedAsync(bool isAdd, string? accountId, string name, string? id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
