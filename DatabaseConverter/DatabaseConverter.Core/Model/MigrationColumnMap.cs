using System;
using System.Collections.Generic;
using System.Linq;
using DatabaseInterpreter.Model;

namespace DatabaseConverter.Model
{
    // Conversion emits quoted identifiers. Do not substitute a similarly named table or column
    // belonging to a different schema, or conflate PostgreSQL "Code" and "code".
    public static class MigrationColumnMap
    {
        public static (string Schema, string Name) TableKey(DatabaseType engine, string schema, string name)
            => (engine == DatabaseType.Sqlite ? "" : schema ?? "", name);

        public static bool IsGenerated(TableColumn column)
            => column.IsComputed || (column.IsGeneratedAlways && !column.IsIdentity);

        public static List<TableColumn> ColumnsFor(SchemaInfo info, DatabaseType engine, Table table)
        {
            var key = TableKey(engine, table.Schema, table.Name);
            return info.TableColumns.Where(c => TableKey(engine, c.Schema, c.TableName) == key)
                .OrderBy(c => c.Order).ToList();
        }

        public static List<(TableColumn Source, TableColumn Target)> Pair(
            IEnumerable<TableColumn> source, IEnumerable<TableColumn> target, string targetName)
        {
            var columns = target.ToLookup(c => c.Name, StringComparer.Ordinal);
            var result = new List<(TableColumn Source, TableColumn Target)>();
            foreach (var column in source)
            {
                var matches = columns[column.Name];
                if (matches.Count() != 1)
                    throw new NotSupportedException($"Target column {targetName}.{column.Name} is {(matches.Any() ? "ambiguous" : "missing")}.");
                var destination = matches.Single();
                if (IsGenerated(destination) && !IsGenerated(column))
                    throw new NotSupportedException($"Target column {targetName}.{column.Name} is generated and cannot store the source values.");
                result.Add((column, destination));
            }
            return result;
        }
    }
}
