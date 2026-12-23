namespace DatabaseManager.AppCore.Services;

/// <summary>Write next to the chosen output and publish only after the writer closes successfully.</summary>
public static class WorkbenchFileOutput
{
    public static async Task PublishAsync(string path, Func<string, CancellationToken, Task> write, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var destination = Path.GetFullPath(path);
        var temp = Path.Combine(Path.GetDirectoryName(destination)!, $".dbm-{Guid.NewGuid():N}.tmp");
        try
        {
            await write(temp, ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, destination, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
