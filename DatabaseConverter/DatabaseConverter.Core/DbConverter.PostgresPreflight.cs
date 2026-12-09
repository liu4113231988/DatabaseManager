using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DatabaseConverter.Core
{
    public partial class DbConverter
    {
        private static async Task<string> RequirePostgresTargetDatabaseAsync(DbConnection connection, string expected,
            CancellationToken cancellationToken)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT pg_catalog.current_database()";
            var actual = (string)await command.ExecuteScalarAsync(cancellationToken);
            if (!string.Equals(expected?.Trim(), actual, StringComparison.Ordinal))
                throw new NotSupportedException($"PostgreSQL opened database '{actual}', but the selected target is '{expected}'. No changes were made.");
            return actual;
        }

        private static async Task<List<((string Schema, string Name) Key, string Kind)>> ReadPostgresTargetRelationsAsync(
            DbConnection connection, (string Schema, string Name)[] targets, CancellationToken cancellationToken)
        {
            using var command = connection.CreateCommand();
            command.CommandText = @"
                SELECT n.nspname::text, c.relname::text, c.relkind::text
                FROM unnest(CAST(@schemas AS text[]), CAST(@names AS text[])) AS planned(schema_name, object_name)
                JOIN pg_catalog.pg_namespace n ON n.nspname::text COLLATE ""C"" = planned.schema_name COLLATE ""C""
                JOIN pg_catalog.pg_class c ON c.relnamespace = n.oid
                    AND c.relname::text COLLATE ""C"" = planned.object_name COLLATE ""C""
                ORDER BY n.nspname, c.relname";
            foreach (var (name, values) in new[]
            {
                ("schemas", targets.Select(t => t.Schema).ToArray()),
                ("names", targets.Select(t => t.Name).ToArray())
            })
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                parameter.Value = values;
                command.Parameters.Add(parameter);
            }

            var result = new List<((string Schema, string Name) Key, string Kind)>();
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                result.Add(((reader.GetString(0), reader.GetString(1)), reader.GetString(2)));
            return result;
        }

        private static string DescribePostgresRelation(string kind) => kind switch
        {
            "v" => "a view",
            "m" => "a materialized view",
            "f" => "a foreign table",
            "S" => "a sequence",
            "i" or "I" => "an index",
            "c" => "a composite type",
            _ => $"a PostgreSQL relation (relkind={kind})"
        };
    }
}
