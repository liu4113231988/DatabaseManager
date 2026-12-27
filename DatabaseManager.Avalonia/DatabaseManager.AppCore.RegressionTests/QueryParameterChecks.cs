using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;

internal static class QueryParameterChecks
{
    public static void Run()
    {
        var tab = new QueryTabViewModel(new DefaultQueryService(new QueryExecutionChecks.Connections()))
        {
            ParametersEnabled = true,
        };
        const string sql = "SELECT @p, :q, 'keep @p', -- @p\n 42";

        string nulls = tab.ApplyParameters(sql);
        Check(nulls == "SELECT NULL, NULL, 'keep @p', -- @p\n 42",
            "New parameters must default to SQL NULL and leave literals/comments untouched:\n" + nulls);

        var p = tab.Parameters.Single(item => item.Name == "p");
        p.IsNull = false;
        Check(tab.ApplyParameters(sql).StartsWith("SELECT '', NULL,", StringComparison.Ordinal),
            "Unchecking NULL with an empty value must produce an empty string literal.");

        p.Value = "NULL";
        Check(!p.IsNull && tab.ApplyParameters(sql).StartsWith("SELECT 'NULL',", StringComparison.Ordinal),
            "Entering NULL text must produce the string literal 'NULL', not SQL NULL.");

        p.Value = "42";
        Check(tab.ApplyParameters(sql).StartsWith("SELECT 42,", StringComparison.Ordinal),
            "Numeric values must stay unquoted.");

        p.Value = "O'Neil";
        Check(tab.ApplyParameters(sql).StartsWith("SELECT 'O''Neil',", StringComparison.Ordinal),
            "Quotes in string values must be escaped.");

        var q = tab.Parameters.Single(item => item.Name == "q");
        q.Value = "text";
        Check(tab.ApplyParameters(sql).Contains(", 'text',", StringComparison.Ordinal),
            "Entering a value must automatically clear the NULL flag.");

        Console.WriteLine("Query parameter checks passed: explicit NULL, empty string and literal NULL text.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
