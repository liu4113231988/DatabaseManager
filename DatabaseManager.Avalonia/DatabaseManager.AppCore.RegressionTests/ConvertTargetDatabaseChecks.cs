using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;
using Npgsql;

internal static class ConvertTargetDatabaseChecks
{
    public static async Task RunAsync()
    {
        var source = new ConnectionItem { Id = "source", DatabaseType = "SqlServer", Database = "source" };
        var profile = new ConnectionItem { Id = "target", DatabaseType = "Postgres", Database = "postgres" };
        var tasks = new DefaultTaskCenterService();
        var vm = new ConvertViewModel(new QueryExecutionChecks.Connections(source, profile), new DefaultConvertService(), tasks);
        await vm.RefreshConnectionsAsync();
        Check(vm.SourceConnection == source && vm.TargetConnection is null,
            "Opening the conversion dialog must not guess a target profile.");
        vm.TargetConnection = profile;
        Check(vm.RequiresTargetDatabase && vm.SelectedTargetDatabase is null
              && vm.TargetDatabaseChoices is ["postgres"], "A saved default is an option, not an implicit target.");
        await vm.ExecuteCommand.ExecuteAsync(null);
        Check(tasks.Runs.Count == 0 && vm.StatusMessage.Contains("实际写入"), "Missing database must block writes.");
        await vm.PreviewCommand.ExecuteAsync(null);
        Check(!vm.HasPreview && vm.StatusMessage.Contains("实际写入"), "Missing database must block preview.");
        Check(!await vm.EnsureSchemaMappingsLoadedAsync(), "Missing database must block mapping.");
        vm.SelectedTargetDatabase = "not in the list";
        await vm.ExecuteCommand.ExecuteAsync(null);
        Check(tasks.Runs.Count == 0, "An invalid catalog choice must not fall back to the configured database.");
        vm.SelectedTargetDatabase = "postgres";
        await vm.RefreshConnectionsAsync();
        Check(vm.SelectedTargetDatabase == "postgres" && vm.TargetConnection == profile,
            "Refreshing an unchanged profile can keep its explicitly selected database.");
        vm.TargetConnection = profile.Clone();
        Check(vm.SelectedTargetDatabase is null, "Replacing the target connection must clear the database selection.");

        if (Environment.GetEnvironmentVariable("DBM_OBJECT_SCOPE_POSTGRES") is { Length: > 0 } connectionString)
            await RunPostgresAsync(connectionString);
        Console.WriteLine("Conversion target database selection checks passed.");
    }

    private static async Task RunPostgresAsync(string connectionString)
    {
        var config = new NpgsqlConnectionStringBuilder(connectionString);
        using var quoting = new NpgsqlCommandBuilder();
        string prefix = "dbm_target_" + Guid.NewGuid().ToString("N")[..10];
        string from = prefix + "_src", defaultDb = prefix + "_default", targetDb = prefix + "_Empty";
        var names = new[] { from, defaultDb, targetDb };
        var created = new List<string>();
        NpgsqlConnection Database(string name) => new(new NpgsqlConnectionStringBuilder(connectionString)
        { Database = name, Pooling = false }.ConnectionString);
        ConnectionItem Endpoint(string database) => new()
        {
            DatabaseType = "Postgres", Server = config.Host!, Port = config.Port.ToString(),
            Database = database, UserId = config.Username, Password = config.Password
        };

        await using var admin = Database(config.Database!);
        await admin.OpenAsync();
        static async Task<object?> Sql(NpgsqlConnection db, string sql)
        {
            await using var cmd = new NpgsqlCommand(sql, db);
            return await cmd.ExecuteScalarAsync();
        }
        try
        {
            foreach (var name in names)
            {
                await Sql(admin, $"CREATE DATABASE {quoting.QuoteIdentifier(name)} TEMPLATE template0");
                created.Add(name);
            }
            await using var src = Database(from);
            await using var wrong = Database(defaultDb);
            await using var dst = Database(targetDb);
            await src.OpenAsync();
            await wrong.OpenAsync();
            await dst.OpenAsync();
            await Sql(src, """CREATE TABLE public."Notes"(id int PRIMARY KEY); INSERT INTO public."Notes" VALUES (42);""");
            await Sql(wrong, """CREATE TABLE public."Notes"(id int PRIMARY KEY); INSERT INTO public."Notes" VALUES (99);""");
            Check(await Sql(dst, """SELECT to_regclass('public."Notes"')::text""") is DBNull, "Destination fixture must start empty.");

            var profile = Endpoint(defaultDb);
            var service = new DefaultConvertService();
            var tasks = new DefaultTaskCenterService();
            var vm = new ConvertViewModel(new ProfileDbConnectionService(null!), service, tasks)
            { SourceConnection = Endpoint(from), TargetConnection = profile, UseTransaction = true };
            await vm.LoadTargetDatabasesCommand.ExecuteAsync(null);
            Check(vm.TargetDatabaseChoices.Contains(targetDb, StringComparer.Ordinal) && vm.SelectedTargetDatabase is null,
                "Catalog discovery must preserve exact PostgreSQL names without automatically selecting any.");

            vm.SelectedTargetDatabase = defaultDb;
            async Task<TaskRun> Execute()
            {
                var finished = new TaskCompletionSource<TaskRun>(TaskCreationOptions.RunContinuationsAsynchronously);
                void Complete(TaskRun run) => finished.TrySetResult(run);
                tasks.TaskFinished += Complete;
                try
                {
                    await vm.ExecuteCommand.ExecuteAsync(null);
                    return await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
                }
                finally { tasks.TaskFinished -= Complete; }
            }
            var conflict = await Execute();
            Check(conflict.State == TaskRunState.Failed && conflict.ResultSummary.Contains($"target database '{defaultDb}'"),
                "A real duplicate must still block the migration and name the database: " + conflict.ResultSummary);

            await vm.PreviewCommand.ExecuteAsync(null);
            Check(vm.HasPreview, "Preview should be generated for the first explicit choice.");
            vm.SelectedTargetDatabase = targetDb;
            Check(!vm.HasPreview && vm.SchemaMappings.Count == 0, "Changing the target must invalidate preview and schema mapping.");
            Check(await vm.EnsureSchemaMappingsLoadedAsync(), "Schema mapping should be usable for the selected target database.");
            var result = await Execute();
            Check(result.State == TaskRunState.Completed, "Empty selected database must accept the migration: " + result.ResultSummary);
            Check(Equals(42, await Sql(dst, """SELECT id FROM public."Notes" """))
                  && Equals(99, await Sql(wrong, """SELECT id FROM public."Notes" """)) && profile.Database == defaultDb,
                "Only the selected empty database should receive data; do not modify the default database or saved profile.");
        }
        finally
        {
            foreach (var name in created)
                await Sql(admin, $"DROP DATABASE {quoting.QuoteIdentifier(name)} WITH (FORCE)");
        }
    }

    private static void Check(bool value, string error)
    {
        if (!value) throw new InvalidOperationException(error);
    }
}
