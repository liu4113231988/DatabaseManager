using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace DatabaseManager.AppCore.Models;

internal sealed record TableDesignBaseline(string ConnectionName, string Endpoint, string DatabaseName,
    string? Schema, string TableName, string? ObjectIdentity, string Shape);

/// <summary>Fingerprints the metadata relevant to generated ALTER statements without retaining mutable UI objects.</summary>
internal static class TableDesignFingerprint
{
    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static string Capture(TableDesignInfo design)
    {
        var text = new StringBuilder();
        void Add(params object?[] values)
        {
            foreach (var value in values)
            {
                if (value is null)
                    text.Append("-1:");
                else
                {
                    var part = Convert.ToString(value, CultureInfo.InvariantCulture)!;
                    text.Append(part.Length).Append(':').Append(part);
                }
            }
        }

        void AddNames(IEnumerable<string> names)
        {
            var list = names.ToList();
            Add(list.Count);
            foreach (var name in list) Add(name);
        }

        Add(design.DatabaseName, design.Schema ?? "", design.Name, design.IsNew, design.Comment,
            design.IdentitySeed, design.IdentityIncrement, design.Columns.Count);
        foreach (var c in design.Columns)
            Add(c.Name, c.OriginalName, c.DataType, c.MaxLength, c.Precision, c.Scale, c.IsNullable,
                c.IsIdentity, c.DefaultValue, c.ComputeExp, c.IsComputedPersisted, c.CharacterSet,
                c.Collation, c.IdentitySeed, c.IdentityIncrement, c.Comment, c.Order,
                c.DefaultConstraintName, c.ColumnExtra, c.NativeColumnType, c.OriginalCharacterSet, c.OriginalCollation, c.GeneratedAlways);

        Add(design.PrimaryKey is not null);
        if (design.PrimaryKey is { } key)
        {
            Add(key.Name, key.Clustered);
            AddNames(key.Columns);
        }

        Add(design.Indexes.Count);
        foreach (var i in design.Indexes.OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            Add(i.Name, i.IsUnique, i.IndexType);
            AddNames(i.Columns);
            AddNames(i.DescendingColumns.OrderBy(x => x, StringComparer.Ordinal));
            AddNames(i.IncludedColumns);
        }

        Add(design.ForeignKeys.Count);
        foreach (var f in design.ForeignKeys.OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            Add(f.Name, f.ReferencedSchema, f.ReferencedTableName, f.UpdateAction, f.DeleteAction, f.Columns.Count);
            foreach (var mapping in f.Columns)
                Add(mapping.ColumnName, mapping.ReferencedColumnName);
        }

        Add(design.Constraints.Count);
        foreach (var c in design.Constraints.OrderBy(x => x.Name, StringComparer.Ordinal))
            Add(c.Name, c.Definition);

        return Hash(text.ToString());
    }
}
