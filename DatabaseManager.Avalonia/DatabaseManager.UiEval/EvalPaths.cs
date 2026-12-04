using System;
using System.IO;

namespace DatabaseManager.UiEval;

internal static class EvalPaths
{
    /// <summary>读取 --name value 形式的命令行参数值。</summary>
    public static string? ArgValue(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    /// <summary>产物目录：优先 --out-dir，其次仓库根 artifacts/ui-eval。</summary>
    public static string OutputDirectory()
    {
        string? configured = ArgValue(Program.Args, "--out-dir");
        string dir = !string.IsNullOrWhiteSpace(configured)
            ? configured
            : Path.Combine(FindRepositoryRoot() ?? AppContext.BaseDirectory, "artifacts", "ui-eval");

        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string? FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Directory.Packages.props")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }
}
