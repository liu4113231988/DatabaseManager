using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using DatabaseManager.Avalonia.Views;
using DatabaseManager.AppCore.Services;

namespace DatabaseManager.Avalonia.Smoke;

internal static class ToolExportSmokeChecks
{
    public static async Task RunAsync(DashboardWindow dashboard, string path)
    {
        // Fail if the SaveAsync entry reads document contents on the dispatcher. This does not depend on
        // a timing threshold or the speed of CI hardware.
        var pdfPath = Path.Combine(Path.GetDirectoryName(path)!, "dictionary-large.pdf");
        await DataDictionaryService.SaveAsync(new DictionaryDocument("synthetic", new WorkerLines()), pdfPath, default);
        string pdf = await File.ReadAllTextAsync(pdfPath);
        if (!pdf.Contains("/Count 101 ") || !pdf.Contains(Convert.ToHexString(System.Text.Encoding.BigEndianUnicode.GetBytes("字段 4500"))))
            throw new Exception("The UI-initiated large PDF lost pages or its last field.");

        // Use the real window after two linked charts have rendered, including UI input between captures.
        await File.WriteAllTextAsync(path, "previous file");
        var cancel = dashboard.FindControl<Button>("CancelExportButton")!;
        var status = dashboard.FindControl<TextBlock>("DashboardStatus")!;
        bool captured = false;
        void OnProgress(object? sender, global::Avalonia.AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == TextBlock.TextProperty && status.Text?.Contains("1/2") == true)
            {
                captured = true;
                Dispatcher.UIThread.Post(() => cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)), DispatcherPriority.Normal);
            }
        }
        status.PropertyChanged += OnProgress;
        var export = dashboard.ExportPageAsync(path);
        if (export.IsCompleted || !cancel.IsEnabled) throw new Exception("Export did not yield to the window.");
        try { await export; throw new Exception("Cancel did not stop export."); }
        catch (OperationCanceledException) { }
        finally { status.PropertyChanged -= OnProgress; }
        if (!captured || await File.ReadAllTextAsync(path) != "previous file" || cancel.IsEnabled) throw new Exception("Cancellation replaced the previous output.");

        var filter = dashboard.FindControl<TextBox>("FilterValue")!;
        var previous = filter.Text;
        var changed = dashboard.ExportPageAsync(path);
        Dispatcher.UIThread.Post(() => filter.Text = "changed filter", DispatcherPriority.Normal);
        try { await changed; throw new Exception("A changing filter was exported as one snapshot."); }
        catch (InvalidOperationException e) when (e.Message.Contains("变化")) { }
        finally { filter.Text = previous; }
        if (await File.ReadAllTextAsync(path) != "previous file") throw new Exception("Stale export changed the previous output.");

        await dashboard.ExportPageAsync(path);
        var text = await File.ReadAllTextAsync(path);
        var parts = text.Split("data:image/png;base64,");
        if (parts.Length != 3 || !text.EndsWith("</main></html>")) throw new Exception("Expected two complete chart images.");
        foreach (var data in parts.Skip(1))
        {
            using var stream = new MemoryStream(Convert.FromBase64String(data[..data.IndexOf('"')]));
            using var decoded = new Bitmap(stream);
            if (decoded.PixelSize.Width < 10 || decoded.PixelSize.Height < 10) throw new Exception("Invalid embedded image.");
        }
    }

    private sealed class WorkerLines : IReadOnlyList<string>
    {
        public int Count => 4501;
        public string this[int i] => "字段 " + i;
        public IEnumerator<string> GetEnumerator()
        {
            if (Dispatcher.UIThread.CheckAccess()) throw new Exception("PDF generation blocked the UI dispatcher.");
            for (int i=0; i<Count; i++) yield return this[i];
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
