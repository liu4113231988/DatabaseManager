using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;
using Npgsql;

internal static class PostgresP0Checks
{
    public static async Task RunAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable("DBSMOKE_CONNSTR");
        if (string.IsNullOrWhiteSpace(connectionString)) { Console.WriteLine("PostgreSQL integration skipped: DBSMOKE_CONNSTR is unset."); return; }
        var builder = new NpgsqlConnectionStringBuilder(connectionString) { Timeout = 10, CommandTimeout = 30 };
        var connection = new ConnectionItem { Id = Guid.NewGuid().ToString(), Name = "P0-PG-Test", DatabaseType = "Postgres", Server = builder.Host!, Port = builder.Port.ToString(), Database = builder.Database!, UserId = builder.Username, Password = builder.Password };
        var connections = new QueryExecutionChecks.Connections(connection);
        var query = new DefaultQueryService(connections);
        query.NotifyConnected(connection.Name);
        string schema = "dbm_p0_" + Guid.NewGuid().ToString("N");
        await using var db = new NpgsqlConnection(builder.ConnectionString);
        await db.OpenAsync();
        bool created = false;
        try
        {
            var schemaService = new DefaultDbSchemaService(connections);
            var explorer = new ObjectsExplorerViewModel(schemaService);
            explorer.LoadConnections([connection]);
            var connectionNode = explorer.FindConnectionNode(connection.Name)!;
            await explorer.ConnectAsync(connectionNode);
            var loginRoles = connectionNode.Children.Single(n => n.PrincipalKind == DbPrincipalKind.User);
            var groupRoles = connectionNode.Children.Single(n => n.PrincipalKind == DbPrincipalKind.Role);
            Check(connectionNode.IsConnectionActive && !loginRoles.IsLoaded && !groupRoles.IsLoaded,
                "PG cluster roles must be lazy after connecting to the configured database.");
            await explorer.LoadPrincipalFolderAsync(loginRoles);
            await explorer.LoadPrincipalFolderAsync(groupRoles);
            await using (var currentRole = new NpgsqlCommand("SELECT current_user", db))
            {
                var name = (string)(await currentRole.ExecuteScalarAsync())!;
                Check(loginRoles.Children.Any(n => n.Name == name) && !groupRoles.Children.Any(n => n.Name == name),
                    "PG catalog must put the current login in the login role folder.");
            }
            await using (var noLogin = new NpgsqlCommand("SELECT rolname FROM pg_catalog.pg_roles WHERE rolcanlogin = false", db))
            await using (var reader = await noLogin.ExecuteReaderAsync())
            {
                var expected = new HashSet<string>(StringComparer.Ordinal);
                while (await reader.ReadAsync())
                    expected.Add(reader.GetString(0));
                Check(groupRoles.IsLoaded && expected.SetEquals(groupRoles.Children.Where(n => !n.IsPlaceholder).Select(n => n.Name)),
                    "PG no-login roles must agree with the live catalog.");
            }

            await Run($"CREATE SCHEMA {schema}"); created = true;
            await Run($"CREATE TABLE {schema}.parents(id integer PRIMARY KEY); INSERT INTO {schema}.parents VALUES(10),(20); CREATE TABLE {schema}.items(id integer PRIMARY KEY, parent_id integer REFERENCES {schema}.parents(id), name text, payload bytea); INSERT INTO {schema}.items VALUES(1,10,'alpha',decode('0102','hex'))");
            await Run($"CREATE TABLE {schema}.\"search.dot\" (name text, uid uuid, detail jsonb); INSERT INTO {schema}.\"search.dot\" VALUES ('literal%_','12345678-1234-1234-1234-123456789abc','{{\"x\":\"literal%_\"}}'), ('literalXX','12345678-1234-1234-1234-123456789abd','{{\"x\":\"literalXX\"}}')");
            var expectedProfile=connection.Clone();
            if(Environment.GetEnvironmentVariable("DBM_TEST_TEMP_DATABASES")=="1")
            {
                string specialDb="dbm_cmp_"+Guid.NewGuid().ToString("N")+"'\\Quoted";
                string quotedDb="\""+specialDb+"\"";
                await Run($"CREATE DATABASE {quotedDb}");
                try
                {
                    var specialBuilder=new NpgsqlConnectionStringBuilder(builder.ConnectionString){Database=specialDb};
                    await using var specialConnection=new NpgsqlConnection(specialBuilder.ConnectionString);
                    await specialConnection.OpenAsync();
                    await using(var create=new NpgsqlCommand("CREATE TABLE public.\"name'\\value\"(actual_column int)",specialConnection))
                        await create.ExecuteNonQueryAsync();
                    var specialProfile=connection.Clone();specialProfile.Database=specialDb;
                    var specialService=new DefaultDbSchemaService(new QueryExecutionChecks.Connections(specialProfile));
                    var specialNode=(await specialService.GetCompletionObjectsAsync(specialProfile,specialDb,"public","name'\\value")).Single();
                    Check((await specialService.GetCompletionColumnsAsync(specialProfile,specialDb,specialNode.DbObject!,false)).Select(c=>c.Name).SequenceEqual(new[]{"actual_column"}),"PG quoted database/catalog and table metadata.");
                }
                finally{await Run($"DROP DATABASE {quotedDb} WITH (FORCE)");}
            }

            var discovered=await schemaService.GetCompletionObjectsAsync(expectedProfile,connection.Database,schema,"search.dot");
            Check(discovered.Count==1 && discovered[0].Name=="search.dot" && discovered[0].Schema==schema,"PG exact metadata discovery, including a dot-containing identifier.");
            var fields=await schemaService.GetCompletionColumnsAsync(expectedProfile,connection.Database,discovered[0].DbObject!,false);
            Check(fields.Select(c=>c.Name).Order().SequenceEqual(new[]{"detail","name","uid"}),"PG exact completion fields.");
            // Two schemas differing only in case, with apostrophe/backslash
            // in the quoted owner. No cross-owner column mixing is permitted.
            string special=schema+"_'\\Case";
            string other=special.ToLowerInvariant();
            string Quote(string name)=>"\""+name.Replace("\"","\"\"")+"\"";
            try
            {
                await Run($"CREATE SCHEMA {Quote(special)}; CREATE SCHEMA {Quote(other)}; CREATE TABLE {Quote(special)}.sample(exact_col int); CREATE TABLE {Quote(other)}.sample(wrong_col int)");
                var specialNode=(await schemaService.GetCompletionObjectsAsync(expectedProfile,connection.Database,special,"sample")).Single();
                var specialFields=await schemaService.GetCompletionColumnsAsync(expectedProfile,connection.Database,specialNode.DbObject!,false);
                Check(specialFields.Select(c=>c.Name).SequenceEqual(new[]{"exact_col"}),"Quoted PG schema and strict column identity.");
                var distinctSql=$"SELECT p.id FROM {schema}.parents p JOIN {schema}.items i ON p.id IS NOT DISTINCT FROM i.parent_id";
                var distinctContext=DatabaseManager.AppCore.Common.SqlCompletion.Analyze(distinctSql,distinctSql.IndexOf("i.parent_id",StringComparison.Ordinal)+2,DatabaseInterpreter.Model.DatabaseType.Postgres)!;
                Check(!distinctContext.ExpectsTable&&distinctContext.Tables.Count==2&&(await query.ExecuteStandaloneAsync(connection,distinctSql)).IsSuccess,"Actual PG DISTINCT FROM predicate agrees with completion.");
            }
            finally {await Run($"DROP SCHEMA IF EXISTS {Quote(special)} CASCADE; DROP SCHEMA IF EXISTS {Quote(other)} CASCADE");}
            Check((await schemaService.GetCompletionObjectsAsync(expectedProfile,connection.Database,schema,"missing_object")).Count==0,"No match must not introduce an unrelated object.");
            const string outerName="p";
            string correlatedSql=$"SELECT p.id FROM {schema}.parents p WHERE EXISTS (SELECT 1 FROM {schema}.items i WHERE p.id=i.parent_id)";
            var context=DatabaseManager.AppCore.Common.SqlCompletion.Analyze(correlatedSql,correlatedSql.IndexOf("p.id=i",StringComparison.Ordinal)+2,DatabaseInterpreter.Model.DatabaseType.Postgres)!;
            var source=DatabaseManager.AppCore.Common.SqlCompletion.ReferencesForQualifier(context,outerName,DatabaseInterpreter.Model.DatabaseType.Postgres).Single();
            var parentNodes=await schemaService.GetCompletionObjectsAsync(expectedProfile,connection.Database,source.Schema,source.Name);
            var parentFields=await schemaService.GetCompletionColumnsAsync(expectedProfile,connection.Database,parentNodes.Single().DbObject!,false);
            var correlatedResult=await query.ExecuteStandaloneAsync(connection,correlatedSql);
            Check(parentFields.Select(c=>c.Name).SequenceEqual(new[]{"id"})&&correlatedResult.IsSuccess&&correlatedResult.Rows.Count==1&&correlatedResult.Rows[0][0]=="10","PG correlated alias catalog and query agree.");
            string wildcardSql=$"WITH a AS (SELECT i.* FROM {schema}.items i), b AS (SELECT * FROM a) SELECT b.* FROM b ORDER BY id";
            var wildcard=DatabaseManager.AppCore.Common.SqlCompletion.Analyze(wildcardSql,wildcardSql.IndexOf("b.*",StringComparison.Ordinal)+2,DatabaseInterpreter.Model.DatabaseType.Postgres)!.Tables.Single();
            Check(wildcard.WildcardSource?.WildcardSource?.Name=="items","PG wildcard lineage points to actual source.");
            var itemNodes=await schemaService.GetCompletionObjectsAsync(expectedProfile,connection.Database,schema,"items");
            var itemFields=await schemaService.GetCompletionColumnsAsync(expectedProfile,connection.Database,itemNodes.Single().DbObject!,false);
            var wildcardResult=await query.ExecuteStandaloneAsync(connection,wildcardSql);
            Check(wildcardResult.IsSuccess&&itemFields.Select(c=>c.Name).SequenceEqual(wildcardResult.Columns),"PG wildcard metadata matches actual projected columns.");
            await Run($"CREATE TABLE {schema}.completion_l(left_label text,id int,k int); CREATE TABLE {schema}.completion_r(right_label text,id int,k int)");
            var projectionCatalog=new Dictionary<string,IReadOnlyList<string>>();
            foreach(var name in new[]{"completion_l","completion_r"})
            {
                var found=(await schemaService.GetCompletionObjectsAsync(expectedProfile,connection.Database,schema,name)).Single();
                projectionCatalog[name]=(await schemaService.GetCompletionColumnsAsync(expectedProfile,connection.Database,found.DbObject!,false)).Select(c=>c.Name).ToArray();
            }
            foreach(string sql in new[]{
                $"SELECT d.* FROM (SELECT * FROM {schema}.completion_l l JOIN {schema}.completion_r r USING(k,id)) d",
                $"SELECT d.* FROM (SELECT l.*,r.right_label AS rhs FROM {schema}.completion_l l JOIN {schema}.completion_r r ON true) d",
                $"SELECT d.* FROM (SELECT id AS first_id FROM {schema}.completion_l UNION SELECT id AS second_id FROM {schema}.completion_r) d",
                "WITH RECURSIVE d AS (SELECT 1 AS n UNION ALL SELECT n+1 FROM d WHERE n<3) SELECT d.* FROM d"})
            {
                var shape=DatabaseManager.AppCore.Common.SqlCompletion.Analyze(sql,sql.IndexOf("d.*",StringComparison.Ordinal)+2,DatabaseInterpreter.Model.DatabaseType.Postgres)!.Tables.Single();
                var projected=DatabaseManager.AppCore.Common.SqlCompletionProjection.ResolveColumns(shape,t=>projectionCatalog.GetValueOrDefault(t.Name),DatabaseInterpreter.Model.DatabaseType.Postgres,true);
                var actual=await query.ExecuteStandaloneAsync(connection,sql);
                Check(actual.IsSuccess&&projected is not null&&projected.SequenceEqual(actual.Columns),"PG projected metadata agrees with actual SQL output: "+sql);
            }
            string lateralSql=$"SELECT l.id,d.result FROM {schema}.completion_l l CROSS JOIN LATERAL(SELECT l.id AS result) d";
            var lateral=DatabaseManager.AppCore.Common.SqlCompletion.Analyze(lateralSql,lateralSql.IndexOf("l.id AS result",StringComparison.Ordinal)+2,DatabaseInterpreter.Model.DatabaseType.Postgres)!;
            Check(DatabaseManager.AppCore.Common.SqlCompletion.ReferencesForQualifier(lateral,"l",DatabaseInterpreter.Model.DatabaseType.Postgres).Single().Name=="completion_l"
                &&(await query.ExecuteStandaloneAsync(connection,lateralSql)).IsSuccess,"PG actual LATERAL left reference.");
            // Disposable tables already created for projection checks: verify
            // DML syntax, target identity and returned fields using actual PG.
            await Run($"CREATE UNIQUE INDEX completion_l_id_unique ON {schema}.completion_l(id); INSERT INTO {schema}.completion_r VALUES('source',1,3)");
            string insertDml=$"INSERT INTO {schema}.completion_l(left_label,id,k) VALUES('initial',1,2) RETURNING id";
            int listCaret=insertDml.IndexOf("left_label",StringComparison.Ordinal)+2;
            var targetList=DatabaseManager.AppCore.Common.SqlCompletion.Analyze(insertDml,listCaret,DatabaseInterpreter.Model.DatabaseType.Postgres)!;
            Check(targetList.TargetColumnsOnly&&targetList.Tables.Single().Name=="completion_l"&&
                (await query.ExecuteStandaloneAsync(connection,insertDml)).Rows[0][0]=="1","PG INSERT target list and actual RETURNING.");
            string upsert=$"INSERT INTO {schema}.completion_l AS l(left_label,id,k) VALUES('changed',1,2) ON CONFLICT(id) DO UPDATE SET left_label=excluded.left_label RETURNING left_label";
            var upsertContext=DatabaseManager.AppCore.Common.SqlCompletion.Analyze(upsert,upsert.IndexOf("excluded.left_label",StringComparison.Ordinal)+9,DatabaseInterpreter.Model.DatabaseType.Postgres)!;
            var excluded=DatabaseManager.AppCore.Common.SqlCompletion.ReferencesForQualifier(upsertContext,"excluded",DatabaseInterpreter.Model.DatabaseType.Postgres).Single();
            Check(DatabaseManager.AppCore.Common.SqlCompletionProjection.ResolveColumns(excluded,t=>projectionCatalog.GetValueOrDefault(t.Name),DatabaseInterpreter.Model.DatabaseType.Postgres)!.Contains("left_label")
                &&(await query.ExecuteStandaloneAsync(connection,upsert)).Rows[0][0]=="changed","PG excluded pseudorelation and actual ON CONFLICT update.");
            string updateDml=$"UPDATE {schema}.completion_l l SET left_label=r.right_label FROM {schema}.completion_r r WHERE l.id=r.id RETURNING l.left_label,r.right_label";
            var updateContext=DatabaseManager.AppCore.Common.SqlCompletion.Analyze(updateDml,updateDml.IndexOf("left_label=",StringComparison.Ordinal)+3,DatabaseInterpreter.Model.DatabaseType.Postgres)!;
            var updateResult=await query.ExecuteStandaloneAsync(connection,updateDml);
            Check(updateContext.TargetColumnsOnly&&updateContext.Tables.Single().Name=="completion_l"&&updateResult.IsSuccess&&updateResult.Rows[0][0]=="source","PG UPDATE target assignment and FROM/RETURNING actual columns.");
            string mergeDml=$"MERGE INTO {schema}.completion_l l USING {schema}.completion_r r ON l.id=r.id WHEN MATCHED THEN UPDATE SET k=r.k WHEN NOT MATCHED THEN INSERT(id,k,left_label) VALUES(r.id,r.k,r.right_label)";
            var mergeContext=DatabaseManager.AppCore.Common.SqlCompletion.Analyze(mergeDml,mergeDml.IndexOf("r.id WHEN",StringComparison.Ordinal)+2,DatabaseInterpreter.Model.DatabaseType.Postgres)!;
            Check(DatabaseManager.AppCore.Common.SqlCompletion.ReferencesForQualifier(mergeContext,"r",DatabaseInterpreter.Model.DatabaseType.Postgres).Single().Name=="completion_r"&&(await query.ExecuteStandaloneAsync(connection,mergeDml)).IsSuccess,"PG MERGE ON scope and actual statement.");
            string deleteDml=$"DELETE FROM {schema}.completion_l l USING {schema}.completion_r r WHERE l.id=r.id RETURNING l.id,r.right_label";
            var deleteContext=DatabaseManager.AppCore.Common.SqlCompletion.Analyze(deleteDml,deleteDml.IndexOf("r.right_label",StringComparison.Ordinal)+2,DatabaseInterpreter.Model.DatabaseType.Postgres)!;
            var deleted=await query.ExecuteStandaloneAsync(connection,deleteDml);
            Check(DatabaseManager.AppCore.Common.SqlCompletion.ReferencesForQualifier(deleteContext,"r",DatabaseInterpreter.Model.DatabaseType.Postgres).Single().Name=="completion_r"&&deleted.IsSuccess&&deleted.Rows[0][1]=="source","PG DELETE USING source and actual RETURNING.");
            const string builtinSql="SELECT LOWER('Ab') AS lower_name, ROUND(1.25::numeric,1) AS rounded, COALESCE(NULL,'ok') AS choice, DATE_TRUNC('day',TIMESTAMP '2020-01-02 13:30:00') AS day";
            var builtinResult=await query.ExecuteStandaloneAsync(connection,builtinSql);
            Check(builtinResult.IsSuccess&&builtinResult.Rows[0][0]=="ab"&&builtinResult.Rows[0][2]=="ok","PG curated built-in signatures execute in isolated fixture.");
            var predicateResult=await query.ExecuteStandaloneAsync(connection,"SELECT 1 WHERE NULL IS NULL AND 'Alpha' ILIKE 'a%' AND 2 BETWEEN 1 AND 3");
            Check(predicateResult.IsSuccess&&predicateResult.Rows.Count==1,"PG illustrated predicate syntax is valid.");
            var dataSearch = await new DefaultFullDataSearchService().SearchAsync(connection,"literal%_",new FullDataSearchOptions {Database=connection.Database,Schema=schema});
            var match = dataSearch.Tables.SingleOrDefault(t=>t.TableName=="search.dot");
            Check(dataSearch.Error is null && match?.Error is null && match?.Rows.Count==1, "PG search must handle UUID/jsonb, wildcard text and dot-containing identifier");
            var selectedSql=DefaultFullDataSearchService.BuildMatchSelectSql(DatabaseInterpreter.Model.DatabaseType.Postgres,match!,"literal%_");
            var selectedResult=await query.ExecuteStandaloneAsync(connection,selectedSql!);
            Check(selectedResult.IsSuccess && selectedResult.Rows.Count==1 && selectedResult.Rows[0][0]=="literal%_", "PG generated SELECT must match exactly the searched literal.");
            var multi = await query.ExecuteAsync(connection.Name, "SELECT 1 AS first; SELECT 2 AS second; SELECT 3 WHERE false;");
            Check(multi.IsSuccess && multi.ResultSets.Count == 3 && multi.ResultSets[1].Rows[0][0] == "2", "PG multiple result sets.");
            var targetDatabase = connection.Database;
            connection.Database = "dbm_missing_configured_database";
            try
            {
                var editor = new QueryEditorViewModel(query) { ConnectionName = connection.Name, DatabaseName = targetDatabase };
                await editor.BeginTransactionAsync();
                Check(editor.IsTransactionActive, "PG toolbar must begin the transaction in the tab database, overriding the configured database.");
            }
            finally { connection.Database = targetDatabase; }
            var wrongDatabase = await query.ExecuteAsync(connection.Name, "SELECT 1", databaseName: "dbm_other_database");
            Check(!wrongDatabase.IsSuccess && wrongDatabase.ErrorMessage!.Contains("事务"), "Transactions must reject a different database context.");
            await query.ExecuteAsync(connection.Name, $"UPDATE {schema}.items SET name='uncommitted' WHERE id=1");
            Check((await query.ExecuteStandaloneAsync(connection, $"SELECT name FROM {schema}.items")).Rows[0][0] == "alpha", "PG standalone isolation.");
            Check(await query.RollbackAsync(connection.Name), "PG rollback.");
            Check(await query.SetAutoCommitAsync(connection.Name, true), "PG restore auto commit.");
            var planResult = await new DefaultExecutionPlanService().ExplainAsync(connection, $"SELECT * FROM {schema}.items WHERE id=1", true);
            var plan = ExecutionPlanParser.Parse(planResult);
            Check(planResult.IsSuccess && plan.Count > 0 && plan[0].Milliseconds.HasValue, "PG real execution plan metrics.");
            var edit = new DefaultDataEditService(connections);
            var metadata = await edit.GetTableMetadataAsync(connection.Name, connection.Database, "items", schema);
            Check(metadata.IsSuccess, "PG metadata: " + metadata.ErrorMessage);
            var choices = await ForeignKeyValueService.LoadAsync(connection, metadata.TableInfo, CancellationToken.None);
            Check(choices.Count == 1 && choices[0].Values.Rows.Count == 2, "PG foreign key choices.");
            var tab = new QueryTabViewModel(query, edit) { ConnectionName = connection.Name, DatabaseName = connection.Database, SqlText = $"SELECT * FROM {schema}.items", DangerousSqlConfirmationEnabled = false, AutoRefreshAfterSave = false };
            await tab.ExecuteAsync();
            Check(tab.IsResultEditable, "PG result editable: " + tab.EditReadOnlyReason);
            var values = tab.Columns.Select((_,i) => tab.Rows[0][i]).ToArray();
            values[tab.Columns.IndexOf("payload")] = "0xAABB";
            values[tab.Columns.IndexOf("parent_id")] = "20";
            tab.ApplyFormValues(tab.Rows[0], values);
            await tab.SaveEditsCommand.ExecuteAsync(null);
            Check(!tab.HasPendingChanges, "PG form save: " + tab.StatusMessage);
            var saved = await query.ExecuteAsync(connection.Name, $"SELECT encode(payload,'hex'),parent_id FROM {schema}.items");
            Check(saved.Rows[0][0] == "aabb" && saved.Rows[0][1] == "20", "PG binary and foreign key roundtrip.");
            using var canceled = new CancellationTokenSource(); canceled.Cancel();
            Check(!(await query.ExecuteAsync(connection.Name, $"DELETE FROM {schema}.items", canceled.Token)).IsSuccess, "PG cancellation.");
            await Run($"CREATE TABLE {schema}.row_edit(id integer PRIMARY KEY, note text, optional_text text);"
                + $" INSERT INTO {schema}.row_edit VALUES (1,'original',NULL),(2,'to delete','');");
            var conflictEditor = new QueryTabViewModel(query, edit) { ConnectionName = connection.Name,
                DatabaseName = connection.Database, SqlText = $"SELECT * FROM {schema}.row_edit ORDER BY id", AutoRefreshAfterSave = false };
            await conflictEditor.ExecuteAsync();
            conflictEditor.ReplaceValues(1, "original", "my edit", true);
            await Run($"UPDATE {schema}.row_edit SET optional_text='other session' WHERE id=1;");
            await conflictEditor.SaveEditsAsync();
            Check(conflictEditor.HasPendingChanges && conflictEditor.StatusMessage.Contains("修改或删除")
                && (await query.ExecuteStandaloneAsync(connection, $"SELECT note FROM {schema}.row_edit WHERE id=1")).Rows[0][0] == "original",
                "PostgreSQL must reject edits based on a stale NULL snapshot.");
            conflictEditor.RevertEdits();
            await conflictEditor.ExecuteAsync();
            conflictEditor.RemoveRowForEdit(conflictEditor.Rows.Single(row => row[0] == "2"));
            await conflictEditor.SaveEditsAsync();
            Check(!conflictEditor.HasPendingChanges
                && (await query.ExecuteStandaloneAsync(connection, $"SELECT count(*) FROM {schema}.row_edit")).Rows[0][0] == "1",
                "PostgreSQL delete-only save must delete exactly one row with empty text.");
            var fileFolder = Path.Combine(Path.GetTempPath(), "dbm-pg-files-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(fileFolder);
            try
            {
                await Run($"CREATE TABLE {schema}.imports(id integer PRIMARY KEY, name text)");
                var input = Path.Combine(fileFolder, "input.csv");
                await File.WriteAllTextAsync(input, "id,name\r\n1,imported\r\n");
                var files = new DefaultExportImportService(connections);
                var operations = new ScheduledOperations(connections, files, null, null, null);
                var importJob = new ScheduleDefinition { TaskType = ScheduleTaskTypes.Import, ExportSchema = schema, ExportTable = "imports", ExportFilePath = input };
                importJob.BindSource(connection);
                await operations.RunAsync(importJob, new TaskRun("import", "test"), CancellationToken.None);
                Check((await query.ExecuteAsync(connection.Name, $"SELECT name FROM {schema}.imports")).Rows[0][0] == "imported", "PG scheduled import.");
                var exported = await files.ExportDataAsync(connection, "imports", schema, false, "Csv", Path.Combine(fileFolder, "output.csv"));
                Check(exported.IsSuccess && File.Exists(exported.FilePath), "PG export: " + exported.Message);
                await VerifySqlReplayAsync(connection, files, fileFolder);

            }
            finally { Directory.Delete(fileFolder, true); }
            Console.WriteLine("PostgreSQL P0 integration passed: multi-results, transaction isolation, plan metrics, foreign keys, binary editing, cancellation.");
        }
        finally
        {
            await query.CloseConnectionAsync(connection.Name);
            if (created) await Run($"DROP SCHEMA {schema} CASCADE");
        }
        async Task VerifySqlReplayAsync(ConnectionItem item, DefaultExportImportService files, string folder)
        {
            string other = schema + "_shadow";
            string owner = schema + " Mixed";
            const string table = "Replay Items";
            try
            {
                await Run($"CREATE SCHEMA \"{owner}\"; CREATE SCHEMA {other};");
                await Run($"CREATE TABLE \"{owner}\".\"{table}\" (id integer PRIMARY KEY, \"Display Name\" text);"
                    + $" CREATE TABLE {other}.\"{table}\" (id integer PRIMARY KEY, \"Display Name\" text);"
                    + $" INSERT INTO \"{owner}\".\"{table}\" VALUES (1, 'quoted '' value');"
                    + $" INSERT INTO {other}.\"{table}\" VALUES (9, 'sentinel');");

                await Run($"ALTER TABLE \"{owner}\".\"{table}\" ADD COLUMN doubled integer GENERATED ALWAYS AS (id * 2) STORED;");
                var destination = Path.Combine(folder, "schema-replay.sql");
                var export = await files.ExportDataAsync(item, table, owner, false, "SQL", destination);
                Check(export.IsSuccess, "Qualified SQL export: " + export.Message);
                string script = await File.ReadAllTextAsync(destination);
                await Run($"TRUNCATE \"{owner}\".\"{table}\";");
                await Run($"SET search_path TO {other}, public");
                Check(!script.Contains("\"doubled\"", StringComparison.Ordinal),
                    "Generated columns must not appear in the INSERT column list.");
                await Run(script);
                await using var check = new NpgsqlCommand($"SELECT (SELECT \"Display Name\" FROM \"{owner}\".\"{table}\" WHERE id=1),"
                    + $" (SELECT count(*) FROM {other}.\"{table}\"), (SELECT \"Display Name\" FROM {other}.\"{table}\" WHERE id=9)", db);
                await using (var read = await check.ExecuteReaderAsync())
                    Check(await read.ReadAsync() && !read.IsDBNull(0) && read.GetString(0) == "quoted ' value"
                        && read.GetInt64(1) == 1 && read.GetString(2) == "sentinel",
                        "SQL replay must write only to the explicitly selected schema, never the search_path shadow table.");

                var ambiguous = await files.ExportDataAsync(item, table, null, false, "SQL", destination);
                Check(!ambiguous.IsSuccess && ambiguous.Message.Contains("架构") && await File.ReadAllTextAsync(destination) == script,
                    "An unqualified name shared by two schemas must be rejected without replacing the previous script.");

                var binary = await files.ExportDataAsync(item, "items", schema, false, "SQL", destination);
                Check(!binary.IsSuccess && binary.Message.Contains("参数") && await File.ReadAllTextAsync(destination) == script,
                    "SQL export must not overwrite a valid script with one requiring unbound binary parameters.");

            }
            finally
            {
                await Run($"RESET search_path; DROP SCHEMA IF EXISTS \"{owner}\" CASCADE; DROP SCHEMA IF EXISTS {other} CASCADE;");
            }
        }

        async Task Run(string sql) { await using var command = new NpgsqlCommand(sql, db); await command.ExecuteNonQueryAsync(); }
    }
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
