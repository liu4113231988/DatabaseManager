using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;
using DatabaseManager.Avalonia.Views;
using DatabaseManager.Avalonia.Views.Workbench;

namespace DatabaseManager.Avalonia.Smoke;

internal static class ToolScopeSmokeChecks
{
    public static async Task RunAsync(ConnectionItem fixture, IDbConnectionService connections, IQueryService query,
        string folder, IServiceProvider services)
    {
        static T C<T>(Window w, string name) where T : Control => w.FindControl<T>(name)!;
        static void Click(Window window, string name) => C<Button>(window, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        static async Task Wait(Func<bool> ok, string description)
        {
            for (int n = 0; n < 200 && !ok(); n++) await Task.Delay(20);
            if (!ok()) throw new InvalidOperationException(description);
        }

        // Real temporary SQLite: a changed persisted route cannot receive generated rows.
        var create = await query.ExecuteStandaloneAsync(fixture, "CREATE TABLE tool_insert_fixture (value INTEGER NOT NULL)");
        if (!create.IsSuccess) throw new Exception(create.ErrorMessage);
        var generator = new TestDataWindow(services, fixture.Name, fixture.Database);
        generator.Show(); await Wait(() => C<ComboBox>(generator, "ConnectionBox").SelectedItem != null, "Generator startup.");
        Click(generator,"LoadButton"); await Wait(() => C<ComboBox>(generator,"TableBox").ItemCount >= 2, "Load tables.");
        var tables = C<ComboBox>(generator,"TableBox");
        tables.SelectedItem = tables.Items.OfType<ExportTableItem>().Single(t => t.Name == "tool_insert_fixture");
        C<TextBox>(generator,"RowCountBox").Text = "2";
        async Task Generate()
        {
            Click(generator,"ReadColumnsButton"); await Wait(() => C<Button>(generator,"ReadColumnsButton").IsEnabled, "Read fields.");
            Click(generator,"GenerateButton"); await Wait(() => C<Controls.ReadOnlyTextView>(generator,"OperationOutput").Text?.Contains("已生成 2 行") == true, "Generate preview.");
        }
        async Task Confirm(bool change)
        {
            Click(generator,"WriteButton"); await Wait(() => generator.OwnedWindows.Any(w => w.Title == "写入测试数据"),"Write confirmation.");
            var dialog = generator.OwnedWindows.Single(w => w.Title == "写入测试数据");
            string saved = fixture.Database;
            try
            {
                if (change) fixture.Database = Path.Combine(folder, "unused-alternate.db");
                dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "是")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Wait(() => C<Button>(generator,"WriteButton").IsEnabled, "Write/cancel.");
                if (change && !C<TextBlock>(generator,"OperationStatus").Text!.Contains("不会写入"))
                    throw new InvalidOperationException("Persisted profile change was not refused.");
            }
            finally { fixture.Database = saved; }
        }
        await Generate(); await Confirm(true);
        var count = await query.ExecuteStandaloneAsync(fixture, "SELECT COUNT(*) FROM tool_insert_fixture");
        if (count.Rows[0][0] != "0" || File.Exists(Path.Combine(folder, "unused-alternate.db"))) throw new Exception("Changed route wrote data.");
        await Generate(); await Confirm(false);
        count = await query.ExecuteStandaloneAsync(fixture, "SELECT COUNT(*) FROM tool_insert_fixture");
        if (count.Rows[0][0] != "2") throw new Exception("Confirmed fixture write failed.");
        generator.Close();

        var ai = new AiSqlWindow(services, fixture.Name, fixture.Database);
        ai.Show(); await Wait(() => C<ComboBox>(ai, "ConnectionBox").SelectedItem != null, "AI tool startup.");
        var consent = C<CheckBox>(ai,"ConsentBox"); consent.IsChecked = true; C<TextBox>(ai,"EndpointBox").Text = "https://example.invalid/v1";
        await Wait(() => consent.IsChecked == false,"Changing endpoint must require new consent.");
        consent.IsChecked = true; C<TextBox>(ai,"RequestBox").Text = "新请求";
        await Wait(() => consent.IsChecked == false,"Changing the payload must require new consent.");
        ai.Close(); // Never send to an external endpoint.
        var missing = new QueryBuilderWindow(services,(_,_)=>{},"removed profile","different_db");
        missing.Show(); await Wait(() => C<TextBlock>(missing,"OperationStatus").Text?.Contains("无法唯一定位") == true,"Missing initial profile.");
        if (C<ComboBox>(missing,"ConnectionBox").SelectedItem != null || C<TextBox>(missing,"DatabaseBox").Text == "different_db")
            throw new Exception("Missing profile must not silently use another connection.");
        missing.Close();

        string output = Path.Combine(folder, "atomic-output.txt"); await File.WriteAllTextAsync(output,"old");
        foreach (bool cancel in new[]{false,true})
        {
            using var cts = new CancellationTokenSource();
            try
            {
                await WorkbenchFileOutput.PublishAsync(output, async (p,ct) =>
                {
                    await File.WriteAllTextAsync(p,"partial",ct);
                    if (cancel) cts.Cancel(); else throw new IOException("fixture write failure");
                }, cts.Token);
                throw new Exception("Faulting export returned success.");
            }
            catch (OperationCanceledException) when (cancel) { }
            catch (IOException) when (!cancel) { }
            if (await File.ReadAllTextAsync(output) != "old" || Directory.GetFiles(folder, ".dbm-*.tmp").Length != 0)
                throw new Exception("Canceled/failed export changed the previous file or leaked staging data.");
        }
        await WorkbenchFileOutput.PublishAsync(output,(p,ct)=>File.WriteAllTextAsync(p,"new",ct), default);
        if (await File.ReadAllTextAsync(output) != "new") throw new Exception("Completed export failed to publish.");

        var code = new DefaultCodeGenerateService(new DatabaseManager.AppCore.Templating.DefaultTemplateStore());
        var codeFolder = Directory.CreateDirectory(Path.Combine(folder,"generated"));
        var wanted = (await code.GetTargetsAsync(fixture)).Where(t => t.Name == "tool_insert_fixture").ToArray();
        if (wanted.Length != 1) throw new Exception("Missing code generation target.");
        var generated = await code.GenerateAsync(fixture,wanted,"CSharp","Demo",false,codeFolder.FullName);
        var sourceFile = codeFolder.GetFiles("*.cs").Single();
        if (!generated.IsOK || sourceFile.Length == 0) throw new Exception("No generated C# file.");
        await File.WriteAllTextAsync(sourceFile.FullName,"user edit");
        try { await code.GenerateAsync(fixture,wanted,"CSharp","Demo",false,codeFolder.FullName); throw new Exception("Code generation replaced existing files."); }
        catch (IOException) { }
        if (await File.ReadAllTextAsync(sourceFile.FullName)!="user edit" || codeFolder.GetDirectories(".dbm-code-*").Length!=0)
            throw new Exception("Code generation failed to protect existing files.");

        var settingsStub = new ProbeSettings();
        var settings = new SettingsWindow(settingsStub); settings.Show(); await Task.Delay(50);
        var save = settings.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content,"保存"));
        C<TextBox>(settings,"TxtMaxRows").Text = "bad";
        save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (settings.Saved || settingsStub.Calls != 0 || C<TextBlock>(settings,"SaveError").Text?.Contains("整数") != true)
            throw new Exception("Invalid settings were silently accepted.");
        C<TextBox>(settings,"TxtMaxRows").Text = "12000";
        C<CheckBox>(settings,"ChkDeleteConfirm").IsChecked = false;
        save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (settings.Saved || !settings.IsVisible || settingsStub.Calls != 1 || !settingsStub.Settings.RequireDeleteNameConfirmation ||
            settingsStub.Settings.QueryResultMaxRows == 12000) throw new Exception("Failed explicit settings save changed active settings.");
        settings.Close();

        var json = new JsonViewerViewModel { JsonText = "[" + string.Join(",", Enumerable.Range(0, 4000)) + "]" };
        await json.BuildTreeCommand.ExecuteAsync(null);
        if (json.TreeNodes.Single().Children.Count != 2999 || !json.StatusMessage.Contains("3000") ||
            !json.JsonText.EndsWith(",3999]")) throw new Exception("Large JSON tree must be visibly bounded without truncating the source.");
        json.JsonText = "[1,2,3]"; var oldTree = json.BuildTreeCommand.ExecuteAsync(null); json.JsonText = "[42]";
        await oldTree;
        if (json.TreeNodes.Count != 0 || json.JsonText != "[42]") throw new Exception("An obsolete JSON tree replaced current text.");
        await json.FormatCommand.ExecuteAsync(null);
        if (json.TreeNodes.Single().Children.Single().ValueText != "42") throw new Exception("JSON formatting or tree result changed.");

        var monitorStub = new ProbeSessions();
        var monitor = new SessionMonitorWindow(monitorStub, connections);
        monitor.Show(); var profiles=C<ComboBox>(monitor,"CmbConnection"); await Wait(()=>profiles.ItemCount>0,"Monitor startup.");
        var second = fixture.Clone(); second.Name="Second"; profiles.ItemsSource = new[]{fixture,second}; profiles.SelectedItem=fixture;
        Click(monitor,"BtnRefresh"); var old=monitorStub.Read;
        profiles.SelectedItem=second; Click(monitor,"BtnRefresh"); var current=monitorStub.Read;
        if (ReferenceEquals(old,current) || !monitorStub.Tokens[0].IsCancellationRequested) throw new Exception("Previous monitor read not canceled.");
        var snapshot=new DbSessionSnapshot(); snapshot.Sessions.Add(new DbSessionInfo{SessionId="12",User="sample-user"});
        current.SetResult(snapshot); await Wait(()=>C<DataGrid>(monitor,"SessionsGrid").ItemsSource == snapshot.Sessions,"Current snapshot.");
        old.SetResult(new DbSessionSnapshot()); await Task.Delay(70);
        var sessions=C<DataGrid>(monitor,"SessionsGrid");
        if (sessions.ItemsSource!=snapshot.Sessions) throw new Exception("Late old-connection sessions replaced current results.");
        sessions.SelectedItem=snapshot.Sessions.Single(); Click(monitor,"BtnKill"); await Wait(()=>monitor.OwnedWindows.Any(),"Session confirmation.");
        var question=monitor.OwnedWindows.Single(); profiles.SelectedItem=fixture;
        question.GetVisualDescendants().OfType<Button>().Single(b=>Equals(b.Content,"是")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(70);
        if (monitorStub.Kills!=0 || sessions.ItemsSource!=null || C<Button>(monitor,"BtnKill").IsEnabled) throw new Exception("Stale session reached termination.");
        Click(monitor,"BtnRefresh");
        monitorStub.Read.SetResult(snapshot);
        await Wait(()=>sessions.ItemsSource==snapshot.Sessions,"Reload original session list.");
        sessions.SelectedItem=snapshot.Sessions.Single(); Click(monitor,"BtnKill");
        await Wait(()=>monitor.OwnedWindows.Any(),"Session route confirmation.");
        string originalRoute=fixture.Database;
        try
        {
            fixture.Database=Path.Combine(folder,"changed-after-snapshot.db");
            monitor.OwnedWindows.Single().GetVisualDescendants().OfType<Button>().Single(b=>Equals(b.Content,"是")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Wait(()=>sessions.ItemsSource==null,"Changed persisted route cleared the snapshot.");
            if (monitorStub.Kills != 0) throw new Exception("A changed persisted profile reached session termination.");
        }
        finally { fixture.Database=originalRoute; }
        monitor.Close();

        var stats=new ProbeProfile(); var profiler=new QueryProfilerWindow(stats,connections);
        profiler.SetContext(fixture.Name,"SELECT 42","expected_db"); profiler.Show(); await Wait(()=>C<TextBox>(profiler,"TxtDatabase").Text=="expected_db","Profiler lost query database.");
        Click(profiler,"BtnRun"); await Wait(()=>stats.Target!=null,"Profiler did not execute.");
        if (stats.Target!.Database!="expected_db" || fixture.Database=="expected_db") throw new Exception("Profiler used/mutated the saved default.");
        Click(profiler,"BtnCancel"); await Wait(()=>C<Button>(profiler,"BtnRun").IsEnabled,"Profiler cancellation.");
        if (!stats.Token.IsCancellationRequested || !C<TextBlock>(profiler,"TxtSummary").Text!.Contains("取消")) throw new Exception("Profiler cancellation not observed.");
        profiler.Close();
    }
    private sealed class ProbeSettings : IAppSettingsService
    {
        public AppSettings Settings { get; } = new(); public int Calls;
        public void Save() { Calls++; throw new IOException("fixture permission denied"); }
    }
    private sealed class ProbeSessions : IDbSessionService
    {
        public TaskCompletionSource<DbSessionSnapshot> Read = new();
        public List<CancellationToken> Tokens = [];
        public int Kills;
        public bool IsSupported(string t) => true;
        public Task<DbSessionSnapshot> GetSnapshotAsync(ConnectionItem c, CancellationToken ct = default)
        { Tokens.Add(ct); Read=new(); return Read.Task; }
        public Task<(bool Success,string? Error)> KillSessionAsync(ConnectionItem c,string s,CancellationToken ct=default)
        { Kills++; return Task.FromResult<(bool,string?)>((true,null)); }
    }
    private sealed class ProbeProfile : IQueryProfilerService
    {
        public ConnectionItem? Target; public CancellationToken Token;
        public bool SupportsAnalyze(string t) => false;
        public async Task<QueryProfileResult> ProfileAsync(ConnectionItem c,string sql,int runs,bool analyze,CancellationToken ct=default)
        { Target=c; Token=ct; await Task.Delay(Timeout.Infinite,ct); return new(); }
    }

}
