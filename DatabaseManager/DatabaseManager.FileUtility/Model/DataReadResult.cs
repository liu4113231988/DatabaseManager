using System.Collections.Generic;
using System.Linq;

namespace DatabaseManager.FileUtility.Model
{
    public class DataReadResult
    {
        public string[]? HeaderColumns { get; set; }

        public Dictionary<int, Dictionary<int, object?>> Data { get;  set; } = new Dictionary<int, Dictionary<int, object?>>();

        /// <summary>Column names in source ordinal order, with synthetic names when the file has no header.</summary>
        public string[] GetColumnNames() => HeaderColumns ?? PositionalColumnNames(
            Data.Values.SelectMany(row => row.Keys).DefaultIfEmpty(-1).Max() + 1);

        public static string[] PositionalColumnNames(int width)
            => Enumerable.Range(1, width).Select(index => $"column{index}").ToArray();
    }
}
