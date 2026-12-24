using System.Reflection;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Services;

internal static class SqlCompletionHardeningChecks
{
    public static async Task RunAsync()
    {
        var root=Path.Combine(Path.GetTempPath(),"dbm-completion-settings-"+Guid.NewGuid().ToString("N"));
        try
        {
            var path=Path.Combine(root,"app-settings.json");
            var settings=new DefaultAppSettingsService(path);
            Check(settings.Settings.SqlCompletionMode==SqlCompletionModes.Automatic&&settings.Settings.SqlCompletionReadMetadata,"Legacy settings default.");
            foreach(string mode in SqlCompletionModes.All)
            {
                settings.Settings.SqlCompletionMode=mode;
                settings.Settings.SqlCompletionReadMetadata=false;
                settings.SaveExplicit();
                var loaded=new DefaultAppSettingsService(path).Settings;
                Check(loaded.SqlCompletionMode==mode&&!loaded.SqlCompletionReadMetadata,"Completion preferences persist.");
            }
            settings.Settings.SqlCompletionMode="invalid";settings.SaveExplicit();
            Check(new DefaultAppSettingsService(path).Settings.SqlCompletionMode==SqlCompletionModes.Automatic,"Invalid mode normalization.");
        }
        finally {Directory.Delete(root,true);}

        // Generated catalog SQL only; no external source is contacted.
        const string identifier="Mi'xed\\name";
        foreach(var (type,declaring,method,expected) in new[]{
            (DatabaseType.Oracle,typeof(OracleInterpreter),"GetSqlForTables","OWNER='Mi''xed\\name'"),
            (DatabaseType.DM,typeof(OracleInterpreter),"GetSqlForTables","OWNER='Mi''xed\\name'"),
            (DatabaseType.MySql,typeof(MySqlInterpreter),"GetSqlForTables","CONVERT(X'"+Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(identifier))+"' USING utf8mb4)"),
            (DatabaseType.Postgres,typeof(PostgresInterpreter),"GetSqlForTableColumns","E'Mi''xed\\\\name'"),
            (DatabaseType.KingbaseES,typeof(PostgresInterpreter),"GetSqlForTableColumns","E'Mi''xed\\\\name'")})
        {
            var interpreter=DbInterpreterHelper.GetDbInterpreter(type,new ConnectionInfo{Database=identifier,UserId=identifier,ServerVersion="19.0.0"},new DbInterpreterOption{ObjectFetchMode=DatabaseObjectFetchMode.Simple});
            var filter=new SchemaInfoFilter{Strict=true,Schema=identifier,TableNames=[identifier]};
            var builder=declaring.GetMethod(method,BindingFlags.Instance|BindingFlags.NonPublic)!;
            var sql=(string)builder.Invoke(interpreter,[filter])!;
            Check(sql.Contains(expected,StringComparison.Ordinal),$"{type} metadata literal is incorrect: {sql}");
            foreach(string member in new[]{"GetSqlForViews","GetSqlForTableColumns"})
            {
                var detail=declaring.GetMethod(member,BindingFlags.Instance|BindingFlags.NonPublic)!;
                var args=detail.GetParameters().Length==2?new object[]{filter,false}:new object[]{filter};
                string detailSql=(string)detail.Invoke(interpreter,args)!;
                // PostgreSQL simple view lookup does not need a catalog
                // predicate; any returned filter literal must use E quoting.
                if(member=="GetSqlForViews"&&type is DatabaseType.Postgres or DatabaseType.KingbaseES)
                    Check(detailSql.Contains("E'Mi''xed",StringComparison.Ordinal),"PG view schema literal.");
                else Check(detailSql.Contains(type is DatabaseType.Oracle or DatabaseType.DM?"'Mi''xed":expected,StringComparison.Ordinal),$"{type} {member} literal escaped.");
            }
        }

        var budget=new SqlCompletionMetadataBudget(2,4,TimeSpan.FromSeconds(4));
        using var cancel=new CancellationTokenSource();
        int started=0,active=0,peak=0;
        var release=new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<int> Block(CancellationToken ignored)
        {
            Interlocked.Increment(ref started);
            var current=Interlocked.Increment(ref active);
            // With two slots, a volatile observation is sufficient for this assertion.
            if(current>=2)Interlocked.Exchange(ref peak,current);
            try{return await release.Task;}
            finally{Interlocked.Decrement(ref active);}
        }
        var first=budget.ReadAsync(Block,cancel.Token);
        var second=budget.ReadAsync(Block,cancel.Token);
        await Until(()=>Volatile.Read(ref started)==2);
        cancel.Cancel();
        await Canceled(first);await Canceled(second);
        var third=budget.ReadAsync(Block,CancellationToken.None);
        var fourth=budget.ReadAsync(Block,CancellationToken.None);
        try { await budget.ReadAsync(Block,CancellationToken.None);throw new Exception("Unbounded completion queue."); }
        catch(InvalidOperationException){}
        await Task.Delay(80);
        Check(started==2&&active==2,"Canceled UI must not free provider slots prematurely.");
        release.SetResult(7);
        Check((await third)==7&&(await fourth)==7&&peak==2&&started==4,"Slots release only when provider completes.");
        var shortBudget=new SqlCompletionMetadataBudget(1,2,TimeSpan.FromMilliseconds(120));
        var hold=new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timed=shortBudget.ReadAsync(_=>hold.Task,CancellationToken.None);
        await Canceled(timed);
        var blocked=shortBudget.ReadAsync(_=>Task.FromResult(9),CancellationToken.None);
        await Canceled(blocked);
        hold.SetResult(1);
        await Task.Delay(50);
        Check(await shortBudget.ReadAsync(_=>Task.FromResult(9),CancellationToken.None)==9,"Budget recovers after provider settles.");
        Console.WriteLine("SQL completion settings, generated metadata literals and process-wide cancellation budget passed.");
    }
    private static async Task Canceled(Task task)
    {
        try{await task;throw new Exception("Expected cancellation.");}catch(OperationCanceledException){}
    }
    private static async Task Until(Func<bool> condition)
    {
        for(int i=0;i<100&&!condition();i++)await Task.Delay(10);
        Check(condition(),"Timed out waiting for provider fixture.");
    }
    private static void Check(bool value,string message){if(!value)throw new InvalidOperationException(message);}
}
