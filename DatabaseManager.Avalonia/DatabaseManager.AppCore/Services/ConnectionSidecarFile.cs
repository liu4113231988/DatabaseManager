namespace DatabaseManager.AppCore.Services;

internal static class ConnectionSidecarFile
{
    internal static void Write(string path, string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var staging = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(staging, json);
            File.Move(staging, path, overwrite: true);
        }
        finally
        {
            File.Delete(staging);
        }
    }
}

/// <summary>The base connection was committed, but not all of its settings could be saved.</summary>
public sealed class PartialConnectionSaveException : IOException
{
    internal PartialConnectionSaveException(string setting, Exception inner)
        : base($"基本连接已保存，但{setting}未保存。可在当前窗口重试，或重新打开连接核对设置。", inner)
    {
    }
}
