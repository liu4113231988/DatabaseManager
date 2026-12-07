using System.Collections.Generic;

namespace SqlAnalyser.Model
{
    public class ViewScript : CommonScript
    {
        public List<string> ColumnNames { get; } = new List<string>();
        public string ColumnList => ColumnNames.Count == 0 ? "" : "(" + string.Join(", ", ColumnNames) + ")";
        public string UnsupportedOptions { get; set; }
    }
}
