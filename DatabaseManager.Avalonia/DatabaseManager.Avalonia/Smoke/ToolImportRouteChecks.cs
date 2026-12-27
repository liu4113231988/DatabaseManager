using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;
using DatabaseManager.Avalonia.Views;
using DatabaseManager.Avalonia.Views.Workbench;
using Microsoft.Extensions.DependencyInjection;
using System.Net;

namespace DatabaseManager.Avalonia.Smoke;

internal static class ToolImportRouteChecks
{
    static T Get<T>(Window w, string id) where T:Control => w.FindControl<T>(id)!;
    static void Click(Window w, string id) => Get<Button>(w,id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    static async Task Until(Func<bool> condition, string step)
    {
        for (int i=0;i<300 && !condition();i++) await Task.Delay(20);
        if (!condition()) throw new Exception("Tool route check: " + step);
    }
    public static async Task RunAsync(ConnectionItem original, string folder)
    {
        var first = original.Clone(); first.Id="other"; first.Name="first"; first.Database=Path.Combine(folder,"other.db");
        var profile = original.Clone(); profile.Database=Path.Combine(folder,"default.db");
        await File.WriteAllBytesAsync(first.Database, []); await File.WriteAllBytesAsync(profile.Database, []);
        var connection = new FixtureProfiles(first,profile); var query = new DefaultQueryService(connection);
        foreach (var c in new[]{first,profile,original})
        {
            var result = await query.ExecuteStandaloneAsync(c,"CREATE TABLE requested(value INTEGER NOT NULL)");
            if (!result.IsSuccess) throw new Exception(result.ErrorMessage);
        }
        using var services = new ServiceCollection().AddSingleton<IDbConnectionService>(connection)
            .AddSingleton<IExportImportService>(new DefaultExportImportService(connection))
            .AddSingleton<IDataEditService>(new DefaultDataEditService(connection))
            .AddSingleton<ITaskCenterService>(new DefaultTaskCenterService()).AddTransient<ImportViewModel>().BuildServiceProvider();
        var external = new ExternalImportWindow(services,profile.Name,original.Database);
        external.Show(); await Until(()=>Get<Button>(external,"LoadButton").IsEnabled && Get<ComboBox>(external,"ConnectionBox").SelectedItem==profile,"external target");
        Click(external,"LoadButton"); await Until(()=>Get<Button>(external,"LoadButton").IsEnabled,"load objects");
        var tables = Get<ComboBox>(external,"TableBox");
        tables.SelectedItem=tables.Items.OfType<ExportTableItem>().Single(t=>t.Name=="requested");
        var file=Path.Combine(folder,"external-source.csv"); await File.WriteAllTextAsync(file,"value\n29\n");
        external.UseSnapshot(file); Click(external,"MapImportButton");
        await Until(()=>external.OwnedWindows.OfType<ImportWindow>().Any(),"open wizard");
        var wizard=external.OwnedWindows.OfType<ImportWindow>().Single();
        var vm=(ImportViewModel)wizard.DataContext!;
        await Until(()=>vm.SelectedTable?.Name=="requested" && vm.HasPreview && !vm.IsBusy && !vm.IsTablesLoading,"select requested table");
        if (vm.SelectedConnection is not { } chosen || chosen.Id!=profile.Id || chosen.Database!=original.Database ||
            Get<ComboBox>(wizard,"ComboTable").SelectedItem!=vm.SelectedTable || vm.Connections.Count!=1)
            throw new Exception("Import wizard ignored its parent target.");
        // A persisted route change invalidates the reviewed target before any task is registered.
        var saved=profile.Database; profile.Database=first.Database;
        await vm.ImportCommand.ExecuteAsync(null);
        if (!vm.StatusMessage.Contains("不会导入") || services.GetRequiredService<ITaskCenterService>().Runs.Count!=0)
            throw new Exception("Edited saved route was not rejected.");
        profile.Database=saved;
        await vm.ImportCommand.ExecuteAsync(null);
        await Until(()=>!vm.IsBusy,"actual SQLite import");
        if (services.GetRequiredService<ITaskCenterService>().Runs.Single().State!=TaskRunState.Completed)
            throw new Exception("Scoped import failed: "+vm.StatusMessage);
        foreach (var c in new[]{first,profile,original})
        {
            var result=await query.ExecuteStandaloneAsync(c,"SELECT COUNT(*) FROM requested WHERE value=29");
            if (!result.IsSuccess || result.Rows[0][0]!=(ReferenceEquals(c,original)?"1":"0")) throw new Exception("Wrong import database.");
        }
        wizard.Close(); external.Close();

        var fake = new Answers();
        var ai = new AiSqlWindow(services,profile.Name,original.Database,fake); ai.Show();
        await Until(()=>Get<Button>(ai,"LoadButton").IsEnabled && Get<ComboBox>(ai,"ConnectionBox").SelectedItem==profile,"AI startup");
        Get<TextBox>(ai,"KeyEnvBox").Text=""; Get<TextBox>(ai,"ModelBox").Text="fixture"; Get<TextBox>(ai,"RequestBox").Text="first";
        async Task Request()
        {
            Get<CheckBox>(ai,"ConsentBox").IsChecked=true; Click(ai,"AskButton");
            await Until(()=>Get<Button>(ai,"AskButton").IsEnabled,"AI answer");
        }
        await Request();
        if (!Get<Button>(ai,"CopyButton").IsEnabled || Get<Controls.ReadOnlyTextView>(ai,"OperationOutput").Text!="SELECT 29;") throw new Exception("Fresh answer not available.");
        Get<TextBox>(ai,"RequestBox").Text="new request";
        if (Get<Button>(ai,"CopyButton").IsEnabled || Get<Controls.ReadOnlyTextView>(ai,"OperationOutput").Text!="") throw new Exception("Edited request retained stale answer.");
        await Request(); fake.Error=true; await Request();
        if (Get<Button>(ai,"CopyButton").IsEnabled || Get<Controls.ReadOnlyTextView>(ai,"OperationOutput").Text!="" || fake.Count!=3)
            throw new Exception("Failed retry retained the previous answer.");
        ai.Close();

        var admin = new ConnectionItem { Id="admin-fixture",Name="local fixture",DatabaseType="Postgres",Database="one" };
        var guard = new AdminService(); var security = new UserManagementWindow(guard,new FixtureProfiles(admin));
        security.Show(); await security.LoadConnectionsAsync(admin);
        security.GetVisualDescendants().OfType<Button>().Single(b=>Equals(b.Content,"新建角色")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Get<TextBox>(security,"TxtFormUser").Text="example_role"; Click(security,"BtnFormConfirm");
        await Until(()=>security.OwnedWindows.Any(),"role confirmation"); admin.Database="two";
        var confirm=security.OwnedWindows.Single();
        confirm.GetVisualDescendants().OfType<Button>().Single(b=>Equals(b.Content,"是")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(()=>Get<Controls.ReadOnlyTextView>(security,"TxtGrants").Text?.Contains("未执行")==true,"changed role target");
        if (guard.Executions!=0) throw new Exception("Changed target reached privilege writer.");
        security.Close();
    }
    private sealed class Answers : HttpMessageHandler
    {
        public bool Error; public int Count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Count++;
            return Task.FromResult(new HttpResponseMessage(Error ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
                { Content=new StringContent("{\"choices\":[{\"message\":{\"content\":\"SELECT 29;\"}}]}") });
        }
    }
    private sealed class AdminService : DefaultDbUserService, IDbUserService
    {
        public int Executions;
        Task<(bool Success,string? Error)> IDbUserService.ExecuteAsync(ConnectionItem connection,string sql,CancellationToken ct,string? database)
        { Executions++; return Task.FromResult<(bool,string?)>((false,"fixture")); }
    }
    private sealed class FixtureProfiles(params ConnectionItem[] profiles) : IDbConnectionService
    {
        public IReadOnlyList<ConnectionItem> GetConnections()=>profiles;
        public IReadOnlyList<ConnectionItem> GetConnections(string type)=>profiles;
        public ConnectionItem? GetConnectionById(string id)=>profiles.SingleOrDefault(c=>c.Id==id);
        public Task<IReadOnlyList<ConnectionItem>> GetConnectionsAsync(CancellationToken ct=default)=>Task.FromResult(GetConnections());
        public Task<ConnectionItem?> GetConnectionByIdAsync(string id,CancellationToken ct=default)=>Task.FromResult(GetConnectionById(id));
        public Task<IReadOnlyList<string>> TestConnectionAsync(ConnectionItem c,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<string?> SaveAsync(ConnectionItem c,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<bool> DeleteAsync(IEnumerable<string> ids,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<bool> IsNameExistedAsync(bool add,string? account,string name,string? id,CancellationToken ct=default)=>throw new NotSupportedException();
    }
}
