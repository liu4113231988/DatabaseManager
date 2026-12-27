using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;
using DatabaseManager.Core.Model;
using Microsoft.Data.Sqlite;
using Npgsql;

internal static class DatabaseMenuChecks
{
    static void Require(bool b,string text) { if (!b) throw new InvalidOperationException(text); }
    public static async Task RunAsync()
    {
        var dir=Directory.CreateTempSubdirectory("dbmenu-fixture-");
        var source=new ConnectionItem {Id="menu-a",Name="source",DatabaseType="Sqlite",Database=Path.Combine(dir.FullName,"a.db")};
        var other=source.Clone();other.Id="menu-b";other.Database=Path.Combine(dir.FullName,"b.db");other.Name="other";
        File.WriteAllBytes(source.Database,[]);File.WriteAllBytes(other.Database,[]);
        var profiles=new QueryExecutionChecks.Connections(source,other);
        var query=new DefaultQueryService(profiles);
        async Task Sql(ConnectionItem c,string sql){var r=await query.ExecuteStandaloneAsync(c,sql);Require(r.IsSuccess,r.ErrorMessage??sql);}
        try
        {
            await Sql(source,"CREATE TABLE parent(id INTEGER PRIMARY KEY); CREATE TABLE child(id INTEGER, parent_id INTEGER REFERENCES parent(id)); CREATE TABLE \"odd' table\"(id INTEGER, a TEXT NOT NULL, b TEXT); INSERT INTO \"odd' table\" VALUES(1,'',''),(2,' x ',' y ');");
            // More than SQLite's 500 compound-query terms, with a real quoted identifier.
            using(var con=new SqliteConnection($"Data Source={source.Database}"))
            {
                await con.OpenAsync();
                using var trans=con.BeginTransaction();
                for(int i=0;i<505;i++){using var cmd=con.CreateCommand();cmd.Transaction=trans;cmd.CommandText=$"CREATE TABLE t_{i}(id INTEGER)";await cmd.ExecuteNonQueryAsync();}
                await trans.CommitAsync();
            }
            var stat=new DefaultStatisticService();
            var counts=await stat.CountTableRecordsAsync(source);
            Require(counts.Count==508 && counts.Single(x=>x.TableName=="odd' table").RecordCount==2,"Statistics must support >500 tables and apostrophes.");
            Require(new RecordCountItem("large",3_000_000_000L).RecordCount==3_000_000_000L,"Record counts must be 64-bit.");
            var lengths=await stat.GetTableColumnLengthsAsync(source);
            Require(lengths.Any(x=>x.TableName=="odd' table"&&x.ColumnName=="a"&&x.ContentMaxLength==3),"Column statistics must preserve quoted names.");
            using(var cts=new CancellationTokenSource())
            {
                bool stopped=false;try{await stat.CountTableRecordsAsync(source, m=>{if(m.StartsWith("统计 "))cts.Cancel();},cts.Token);}catch(OperationCanceledException){stopped=true;}
                Require(stopped,"Statistics must propagate provider cancellation.");
            }
            var diagnose=new DefaultDiagnoseService();
            var invalid=await diagnose.DiagnoseTableAsync(source,TableDiagnoseType.NotNullWithEmpty);
            Require(invalid.Any(x=>x.TableName=="odd' table"&&x.ObjectName=="a"&&x.RecordCount==1),"Diagnosis must handle >500 tables and quoted name.");
            invalid=await diagnose.DiagnoseTableAsync(source,TableDiagnoseType.EmptyValueRatherThanNull);
            Require(invalid.Any(x=>x.ObjectName=="b"&&x.RecordCount==1)&&!invalid.Any(x=>x.ObjectName=="a"),"Nullable empty-value diagnosis must exclude NOT NULL fields.");
            var dep=new DefaultDependencyService();
            var inc=await dep.FetchAsync(source,"Table",null,"parent",true);
            var outgoing=await dep.FetchAsync(source,"Table",null,"child",false);
            Require(inc.Any(n=>n.ObjectName=="child")&&!inc.Any(n=>n.ObjectName=="parent"),"Incoming dependencies must show referring table.");
            Require(outgoing.Any(n=>n.ObjectName=="parent")&&!outgoing.Any(n=>n.ObjectName=="child"),"Outgoing dependencies must show referenced table.");
            bool missing=false; try{await dep.FetchAsync(source,"Table",null,"missing table",true);}catch(InvalidOperationException){missing=true;}
            Require(missing,"Unknown dependency object must not claim empty success.");

            await Sql(source,"CREATE TABLE pages(data BLOB); INSERT INTO pages SELECT zeroblob(200000) FROM t_1 UNION ALL SELECT zeroblob(500000); DELETE FROM pages;");
            var indexes=new DefaultIndexFragmentationService();
            var fragments=await indexes.GetIndexFragmentationsAsync(source);
            Require(fragments.Count==1,"SQLite file-space fixture must expose one maintenance item.");
            bool wrong=false;try{await indexes.RebuildIndexesAsync(other,fragments);}catch(InvalidOperationException){wrong=true;}
            Require(wrong,"Fragmentation result from another database must be rejected.");
            var rebuilt=await indexes.RebuildIndexesAsync(source,fragments.Concat(fragments).ToArray());
            Require(rebuilt.Count==1&&rebuilt[0].IsOK,"SQLite maintenance must run VACUUM only once.");
            Require((await indexes.GetIndexFragmentationsAsync(source)).Count==0,"VACUUM must remove free pages.");
            var optimize=new DefaultOptimizeService();
            Require((await optimize.OptimizeAsync(source)).Single().IsOK,"SQLite optimize should return actual success.");

            var files=new DefaultExportImportService(profiles);
            // SQLite pools keep Windows read/write file handles open after commands dispose.
            // Release fixture pools before comparing the on-disk database bytes.
            SqliteConnection.ClearAllPools();
            var original=await File.ReadAllBytesAsync(source.Database);
            var unsafeResult=await files.ExportDataAsync(source,"parent",null,false,"CSV",source.Database);
            SqliteConnection.ClearAllPools();
            var afterExport=await File.ReadAllBytesAsync(source.Database);
            Require(!unsafeResult.IsSuccess&&original.SequenceEqual(afterExport),"Export must never replace source database.");
            var oldOutput=Path.Combine(dir.FullName,"prior.csv");await File.WriteAllTextAsync(oldOutput,"prior pages");
            var resume=await files.ExportDataAsync(source,"parent",null,false,"CSV",oldOutput,startPageNumber:2);
            Require(!resume.IsSuccess&&await File.ReadAllTextAsync(oldOutput)=="prior pages","Later-page export must not replace prior pages.");
            var transferTasks=new DefaultTaskCenterService();
            var exportVm=new ExportViewModel(profiles,files,transferTasks){SelectedConnection=source,SelectedFormat="CSV",FilePath=oldOutput,ConfirmOverwrite=_=>Task.FromResult(false)};
            using var wait=new CancellationTokenSource(TimeSpan.FromSeconds(12));
            while(exportVm.IsTablesLoading) await Task.Delay(10,wait.Token);
            exportVm.SelectedTable=exportVm.Tables.Single(t=>t.Name=="parent");
            await exportVm.ExportCommand.ExecuteAsync(null);
            Require(transferTasks.Runs.Count==0&&await File.ReadAllTextAsync(oldOutput)=="prior pages","Declining export replacement must preserve the existing file and not submit work.");
            var importFile=Path.Combine(dir.FullName,"input.csv");await File.WriteAllTextAsync(importFile,"id,parent_id\n1,1\n");
            var importVm=new ImportViewModel(profiles,files,transferTasks){SelectedConnection=source,UseColumnMapping=true,FirstRowIsColumnName=true};
            while(importVm.IsTablesLoading) await Task.Delay(10,wait.Token);
            importVm.SelectedTable=importVm.Tables.Single(t=>t.Name=="child");
            importVm.SetFilePath(importFile);await importVm.LoadPreviewAsync();
            Require(importVm.HasPreview,"Import preview must load.");
            await File.AppendAllTextAsync(importFile,"2,1\n");
            await importVm.ImportCommand.ExecuteAsync(null);
            Require(transferTasks.Runs.Count==0 && importVm.StatusMessage.Contains("变化"),"Changed source file must require new preview and mappings before import.");

        }
        finally { SqliteConnection.ClearAllPools();dir.Delete(true); }
        if(Environment.GetEnvironmentVariable("DBM_TEST_TEMP_DATABASES")=="1" && Environment.GetEnvironmentVariable("DBSMOKE_CONNSTR") is { Length: >0 } pg) await PostgresAsync(pg);
        Console.WriteLine("Database menu regressions passed: statistics, diagnosis, dependency directions, index scope, optimize, and export source protection.");
    }

    private static async Task PostgresAsync(string raw)
    {
        var config=new NpgsqlConnectionStringBuilder(raw);
        await using var admin=new NpgsqlConnection(config.ConnectionString);await admin.OpenAsync();
        var name="dbmenu_"+Guid.NewGuid().ToString("N");
        async Task Exec(NpgsqlConnection c,string s){await using var cmd=new NpgsqlCommand(s,c);await cmd.ExecuteNonQueryAsync();}
        await Exec(admin,$"CREATE DATABASE {name}");
        var target=new ConnectionItem{Id="pg",Name="pg",DatabaseType="Postgres",Server=config.Host!,Port=config.Port.ToString(),Database=name,UserId=config.Username,Password=config.Password};
        try
        {
            var cs=new NpgsqlConnectionStringBuilder(raw){Database=name};
            await using var con=new NpgsqlConnection(cs.ConnectionString);await con.OpenAsync();
            await Exec(con,"CREATE SCHEMA a; CREATE SCHEMA b; CREATE SCHEMA ext; CREATE TABLE a.parent(id integer PRIMARY KEY); CREATE TABLE a.child(id integer REFERENCES a.parent(id)); CREATE VIEW a.v AS SELECT * FROM a.parent; CREATE TABLE b.parent(id integer); CREATE TABLE b.sample(n integer); CREATE TABLE a.sample(n integer); CREATE INDEX ix_same ON a.sample(n); CREATE INDEX ix_same ON b.sample(n); CREATE INDEX ix_hash ON b.sample USING hash(n);");
            var deps=new DefaultDependencyService();
            var incoming=await deps.FetchAsync(target,"Table","a","parent",true);
            Require(incoming.Any(x=>x.Schema=="a"&&x.ObjectName=="child")&&incoming.Any(x=>x.Schema=="a"&&x.ObjectName=="v")&&!incoming.Any(x=>x.ObjectName=="parent"),"PostgreSQL incoming FK/view direction");
            var outgoing=await deps.FetchAsync(target,"Table","a","child",false);
            Require(outgoing.Any(x=>x.Schema=="a"&&x.ObjectName=="parent"),"PostgreSQL outgoing FK direction");
            bool ambiguous=false;try{await deps.FetchAsync(target,"Table",null,"parent",true);}catch(InvalidOperationException){ambiguous=true;}
            Require(ambiguous,"Ambiguous schema must not be silently merged.");
            var indexes=new DefaultIndexFragmentationService();
            bool missing=false;try{await indexes.GetIndexFragmentationsAsync(target);}catch(InvalidOperationException e){missing=e.Message.Contains("pgstattuple");}
            Require(missing,"Missing extension must be explained, not silently installed.");
            await Exec(con,"CREATE EXTENSION pgstattuple WITH SCHEMA ext; INSERT INTO a.sample SELECT i FROM generate_series(1,15000) i ORDER BY md5(i::text); INSERT INTO b.sample SELECT i FROM generate_series(1,15000) i ORDER BY md5(i::text);");
            var result=await indexes.GetIndexFragmentationsAsync(target);
            Require(result.Any(x=>x.Schema=="a"&&x.IndexName=="ix_same")&&result.Any(x=>x.Schema=="b"&&x.IndexName=="ix_same")&&!result.Any(x=>x.IndexName=="ix_hash"),"pgstatindex must use schema-safe OIDs and exclude non-B-tree indexes.");
            var rebuilt=await indexes.RebuildIndexesAsync(target,[result.Single(x=>x.Schema=="a"&&x.IndexName=="ix_same")]);
            Require(rebuilt is [{IsOK:true}],"Rebuild one exact PostgreSQL index.");
        }
        finally { NpgsqlConnection.ClearAllPools();await Exec(admin,$"DROP DATABASE {name} WITH (FORCE)"); }
    }
}
