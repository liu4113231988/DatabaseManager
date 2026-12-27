using System.Collections;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;

internal static class P2NullSemanticsChecks
{
    public static void Run()
    {
        var sample = new TableSample(
            new[] { "a", "b" },
            new IReadOnlyList<string?>[] { new string?[] { null, "" }, new string?[] { "x", null } },
            false);
        var sampled = sample.ToResult();
        Check(sampled.NullCellsByRow is { Count: 2 }
            && sampled.NullCellsByRow[0]?[0] == true && sampled.NullCellsByRow[0]?[1] != true
            && sampled.NullCellsByRow[1]?[0] != true && sampled.NullCellsByRow[1]?[1] == true,
            "TableSample.ToResult must preserve per-cell NULL flags.");
        Check(sampled.Rows[0][0].Length == 0 && sampled.Rows[1][1].Length == 0,
            "NULL cells must be represented as empty display strings with NULL flags.");

        var inner = new QueryResult { Columns = new[] { "n" }, Rows = new IReadOnlyList<string>[] { new[] { "7" } } };
        var source = new QueryResult
        {
            Columns = new[] { "a", "n" },
            Rows = new IReadOnlyList<string>[] { new[] { "", "2" } },
            NullCellsByRow = new BitArray?[] { new BitArray(new[] { true, false }) },
            ResultSets = new[] { inner },
            ElapsedMilliseconds = 42,
            RowCount = 1,
        };

        var masked = DataMasker.Apply(source, new[] { new MaskRule { Column = "a", Kind = "全部" } });
        Check(masked.NullCellsByRow?[0]?[0] == true && masked.NullCellsByRow?[0]?[1] != true,
            "DataMasker.Apply must preserve NULL flags.");
        Check(ReferenceEquals(masked.ResultSets, source.ResultSets) && masked.ElapsedMilliseconds == 42,
            "DataMasker.Apply must preserve multi-result-set and timing metadata.");
        Check(masked.Rows[0][0].Length == 0 && masked.Rows[0][1] == "2",
            "Masking must not turn NULL into masked text or alter unmasked columns.");

        var transformed = DashboardTransform.Apply(source, new[] { new CalculatedField { Name = "double", Expression = "[n] * 2" } });
        Check(transformed.NullCellsByRow is { Count: 1 }
            && transformed.NullCellsByRow[0]?.Length == 3
            && transformed.NullCellsByRow[0]?[0] == true
            && transformed.NullCellsByRow[0]?[1] != true
            && transformed.NullCellsByRow[0]?[2] != true,
            "DashboardTransform.Apply must maintain NULL flags for source columns and mark calculated columns non-NULL.");
        Check(transformed.Rows[0][2] == "4" && transformed.ElapsedMilliseconds == 42,
            "DashboardTransform.Apply must keep calculated values and timing metadata.");

        Console.WriteLine("P2 NULL semantics checks passed: sampling, masking and dashboard transforms.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
