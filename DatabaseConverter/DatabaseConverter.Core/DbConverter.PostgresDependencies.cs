using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RelationKey = (string Schema, string Name);

namespace DatabaseConverter.Core
{
    public partial class DbConverter
    {
        private record RelationDependency(RelationKey Owner, RelationKey Required, string Kind, string Context);

        // Catalog queries only. Changing the in-memory order is safe and keeps the
        // preview and execution in the same dependency order.
        public static async Task<IReadOnlyList<string>> CheckPostgresMigrationDependenciesAsync(
            DbInterpreter source, DbInterpreter target, SchemaInfo plan, CancellationToken cancellationToken)
        {
            if (target.DatabaseType != DatabaseType.Postgres)
                return Array.Empty<string>();
            using var connection = target.CreateConnection();
            return await CheckPostgresMigrationDependenciesCoreAsync(source, target, connection, plan, cancellationToken);
        }

        private static async Task<IReadOnlyList<string>> CheckPostgresMigrationDependenciesCoreAsync(
            DbInterpreter source, DbInterpreter target, DbConnection targetConnection, SchemaInfo plan,
            CancellationToken cancellationToken)
        {
            RelationKey Key(DatabaseObject item) => (item.Schema ?? target.DefaultSchema, item.Name);
            string Show(RelationKey key) => $"{Quote(key.Schema)}.{Quote(key.Name)}";
            static string Quote(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
            var dependencies = new List<RelationDependency>();

            if (target.Option.TableScriptsGenerateOption.GenerateForeignKey)
            {
                var selectedTables = plan.Tables.Select(Key).ToHashSet();
                dependencies.AddRange(plan.TableForeignKeys.Where(f => selectedTables.Contains((f.Schema ?? target.DefaultSchema, f.TableName)))
                    .Select(f => new RelationDependency((f.Schema ?? target.DefaultSchema, f.TableName),
                        (f.ReferencedSchema ?? target.DefaultSchema, f.ReferencedTableName), "table", $"foreign key {Quote(f.Name ?? "")}")));
            }

            var selectedViews = plan.Views.Select(Key).ToHashSet();
            if (source.DatabaseType == DatabaseType.Postgres && selectedViews.Count > 0)
            {
                // Same-engine view definitions retain their original schema references.
                // Track direct catalog relations, not guessed identifiers from SQL text.
                using var sourceConnection = source.CreateConnection();
                await sourceConnection.OpenAsync(cancellationToken);
                using var command = sourceConnection.CreateCommand();
                command.CommandText = @"
                    SELECT DISTINCT n.nspname::text, v.relname::text, rn.nspname::text, ref.relname::text, ref.relkind::text
                    FROM unnest(CAST(@schemas AS text[]), CAST(@names AS text[])) AS planned(schema_name, object_name)
                    JOIN pg_catalog.pg_namespace n ON n.nspname::text COLLATE ""C"" = planned.schema_name COLLATE ""C""
                    JOIN pg_catalog.pg_class v ON v.relnamespace = n.oid
                      AND v.relname::text COLLATE ""C"" = planned.object_name COLLATE ""C"" AND v.relkind = 'v'
                    JOIN pg_catalog.pg_rewrite rw ON rw.ev_class = v.oid AND rw.rulename = '_RETURN'
                    JOIN pg_catalog.pg_depend d ON d.classid = 'pg_catalog.pg_rewrite'::regclass AND d.objid = rw.oid
                      AND d.refclassid = 'pg_catalog.pg_class'::regclass AND d.refobjid <> v.oid
                    JOIN pg_catalog.pg_class ref ON ref.oid = d.refobjid AND ref.relkind IN ('r','p','v','m','f','S')
                    JOIN pg_catalog.pg_namespace rn ON rn.oid = ref.relnamespace";
                AddNames(command, selectedViews);
                using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    string kind = reader.GetString(4);
                    dependencies.Add(new((reader.GetString(0), reader.GetString(1)),
                        (reader.GetString(2), reader.GetString(3)), kind == "S" ? "sequence" : "relation", "view"));
                }
            }

            if (dependencies.Count == 0)
                return Array.Empty<string>();

            if (targetConnection.State != ConnectionState.Open)
                await targetConnection.OpenAsync(cancellationToken);
            var database = await RequirePostgresTargetDatabaseAsync(targetConnection,
                target.ConnectionInfo.Database, cancellationToken);
            var selected = plan.Tables.Select(t => (Key(t), "r")).Concat(plan.Views.Select(v => (Key(v), "v")))
                .Concat(plan.Sequences.Select(s => (Key(s), "S"))).ToLookup(x => x.Item1, x => x.Item2);
            var actual = (await ReadPostgresTargetRelationsAsync(targetConnection,
                dependencies.Select(d => d.Required).Concat(dependencies.Select(d => d.Owner)).Distinct().ToArray(), cancellationToken))
                .ToDictionary(x => x.Key, x => x.Kind);
            var skippedOwners = DbInterpreter.Setting.NotCreateIfExists
                ? dependencies.Where(d => actual.TryGetValue(d.Owner, out var kind) &&
                    (d.Context == "view" ? kind == "v" : kind is "r" or "p")).Select(d => d.Owner).ToHashSet()
                : new HashSet<RelationKey>();

            static bool Supports(string actualKind, string wanted) => wanted switch
            {
                "table" => actualKind is "r" or "p",
                "sequence" => actualKind == "S",
                _ => actualKind is "r" or "p" or "v" or "m" or "f",
            };
            var issues = dependencies.Where(d => !skippedOwners.Contains(d.Owner) &&
                !selected[d.Required].Any(k => Supports(k, d.Kind)) &&
                !(actual.TryGetValue(d.Required, out var kind) && Supports(kind, d.Kind)))
                .Select(d => $"Target database '{database}': {Show(d.Owner)} ({d.Context}) requires {Show(d.Required)}; select the dependency or prepare a compatible target object before migrating.")
                .Distinct().OrderBy(s => s, StringComparer.Ordinal).ToList();

            if (issues.Count == 0 && selectedViews.Count > 1)
            {
                var edges = dependencies.Where(d => d.Context == "view" && !skippedOwners.Contains(d.Owner) &&
                    selectedViews.Contains(d.Owner) && selectedViews.Contains(d.Required) && !skippedOwners.Contains(d.Required)).Distinct().ToArray();
                var remaining = edges.GroupBy(d => d.Owner).ToDictionary(g => g.Key, g => g.Count());
                var dependants = edges.ToLookup(d => d.Required, d => d.Owner);
                var viewsByKey = plan.Views.GroupBy(Key).ToDictionary(g => g.Key, g => g.ToArray());
                var queue = new Queue<RelationKey>(plan.Views.Select(Key).Distinct().Where(k => !remaining.ContainsKey(k)));
                var ordered = new List<View>(plan.Views.Count);
                while (queue.TryDequeue(out var key))
                {
                    ordered.AddRange(viewsByKey[key]);
                    foreach (var dependant in dependants[key])
                        if (--remaining[dependant] == 0) queue.Enqueue(dependant);
                }
                if (ordered.Count != plan.Views.Count)
                    issues.Add("The selected PostgreSQL views have a dependency cycle; no safe creation order was found.");
                else
                    plan.Views = ordered;
            }
            return issues;
        }

        private static void AddNames(DbCommand command, IEnumerable<RelationKey> keys)
        {
            var items = keys.ToArray();
            foreach (var (name, values) in new[]
            {
                ("schemas", items.Select(t => t.Schema).ToArray()),
                ("names", items.Select(t => t.Name).ToArray())
            })
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                parameter.Value = values;
                command.Parameters.Add(parameter);
            }
        }
    }
}
