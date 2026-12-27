using DatabaseManager.AppCore.Services;

internal static class ScriptSplitChecks
{
    public static void Run()
    {
        var semicolonSql = "INSERT INTO t VALUES ('a;b', \"c;d\", [e;f], `g;h`); -- ; comment\n"
            + "SELECT 1; /* ; */";
        var parts = DefaultTableDesignService.SplitScript(semicolonSql, ";");
        Check(parts.Count == 2
            && parts[0].Contains("'a;b'", StringComparison.Ordinal)
            && parts[0].Contains("\"c;d\"", StringComparison.Ordinal)
            && parts[0].Contains("[e;f]", StringComparison.Ordinal)
            && parts[0].Contains("`g;h`", StringComparison.Ordinal)
            && parts[1].Contains("-- ; comment", StringComparison.Ordinal)
            && parts[1].Contains("SELECT 1", StringComparison.Ordinal)
            && !parts.Any(p => p.TrimStart().StartsWith("/*", StringComparison.Ordinal)),
            "Semicolon splitting must ignore delimiters inside literals, quoted identifiers and comments.");

        string nl = Environment.NewLine;
        string go = "GO" + nl;
        var sqlServerScript = $"ALTER TABLE [dbo].[t]{nl}ADD [x] INT NULL;{nl}{go}SELECT 1;{nl}{go}";
        var goParts = DefaultTableDesignService.SplitScript(sqlServerScript, go);
        Check(goParts.Count == 2
            && goParts[0].Contains("ALTER TABLE [dbo].[t]", StringComparison.Ordinal)
            && goParts[0].Contains("ADD [x] INT NULL;", StringComparison.Ordinal)
            && goParts[1] == "SELECT 1;",
            "GO splitting must keep multi-line statements intact instead of splitting on every newline.");

        Console.WriteLine("Script split checks passed: lexical semicolon and GO delimiters.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
