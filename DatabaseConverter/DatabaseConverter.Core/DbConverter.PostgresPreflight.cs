using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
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
        /// <summary>
        /// Check the live PostgreSQL catalog for create-name collisions in the already translated
        /// target schema, without creating schemas, executing DDL, or changing session settings.
        /// This does not validate routine signatures, child objects, or dependencies.
        /// </summary>
        public static async Task<IReadOnlyList<string>> PreviewPostgresTargetConflictsAsync(
            DbInterpreter targetInterpreter, SchemaInfo translatedSchema, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(targetInterpreter);
            ArgumentNullException.ThrowIfNull(translatedSchema);
            cancellationToken.ThrowIfCancellationRequested();
            if (targetInterpreter.DatabaseType != DatabaseType.Postgres)
                throw new ArgumentException("A PostgreSQL target interpreter is required.", nameof(targetInterpreter));

            var plan = translatedSchema.Tables.Select(t => (Key: (Schema: t.Schema ?? "", Name: t.Name), Kind: "table"))
                .Concat(translatedSchema.Views.Select(v => (Key: (Schema: v.Schema ?? "", Name: v.Name), Kind: "view")))
                .Concat(translatedSchema.Sequences.Select(s => (Key: (Schema: s.Schema ?? "", Name: s.Name), Kind: "sequence")))
                .ToLookup(o => o.Key, o => o.Kind);
            if (plan.Count == 0)
                return Array.Empty<string>();

            var skipExisting = DbInterpreter.Setting.NotCreateIfExists;
            using var connection = targetInterpreter.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            var database = await RequirePostgresTargetDatabaseAsync(connection,
                targetInterpreter.ConnectionInfo.Database, cancellationToken);
            var relations = await ReadPostgresTargetRelationsAsync(connection, plan.Select(g => g.Key).ToArray(), cancellationToken);
            string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
            string DisplayName((string Schema, string Name) key) =>
                string.IsNullOrEmpty(key.Schema) ? Quote(key.Name) : Quote(key.Schema) + "." + Quote(key.Name);

            var diagnostics = new List<string>();
            foreach (var entry in plan.Where(g => g.Count() > 1))
                diagnostics.Add($"Multiple selected objects map to {DisplayName(entry.Key)} in database '{database}' ({string.Join(", ", entry)}).");

            foreach (var relation in relations)
            {
                var kinds = plan[relation.Key];
                bool MatchesKind(string planned) => (planned, relation.Kind) is
                    ("table", "r" or "p") or ("view", "v") or ("sequence", "S");
                if (skipExisting && kinds.All(MatchesKind))
                    continue;
                diagnostics.Add($"Target object {DisplayName(relation.Key)} already exists as {DescribePostgresRelation(relation.Kind)} in database '{database}'.");
            }
            return diagnostics;
        }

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
            "r" => "a table",
            "p" => "a partitioned table",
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
