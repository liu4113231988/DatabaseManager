using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;

namespace DatabaseManager.AppCore.Services;

internal sealed class ConvertSourceScopeChangedException(string message) : InvalidOperationException(message);

internal static class ConvertObjectScope
{
    internal static IEnumerable<ConvertObjectKey> Enumerate(SchemaInfo schema) =>
        schema.Tables.Select(o => ConvertObjectKey.From(DatabaseObjectType.Table, o))
            .Concat(schema.Views.Select(o => ConvertObjectKey.From(DatabaseObjectType.View, o)))
            .Concat(schema.Procedures.Select(o => ConvertObjectKey.From(DatabaseObjectType.Procedure, o)))
            .Concat(schema.Functions.Select(o => ConvertObjectKey.From(DatabaseObjectType.Function, o)))
            .Concat(schema.TableTriggers.Select(o => ConvertObjectKey.From(DatabaseObjectType.Trigger, o)))
            .Concat(schema.Sequences.Select(o => ConvertObjectKey.From(DatabaseObjectType.Sequence, o)))
            .Concat(schema.UserDefinedTypes.Select(o => ConvertObjectKey.From(DatabaseObjectType.Type, o)));

    internal static DatabaseObjectType GetTypes(ConvertObjectSelection selection, bool dataOnly)
    {
        var types = selection.Types & (dataOnly ? DatabaseObjectType.Table : ConvertObjectSelection.Supported);
        if (selection.Objects != null)
            types &= selection.Objects.Aggregate(DatabaseObjectType.None, (mask, key) => mask | key.Kind);
        if (types == DatabaseObjectType.None)
            throw new InvalidOperationException(dataOnly ? "仅数据模式至少需要勾选一张表。" : "请至少勾选一个转换对象或对象类型。");
        return types;
    }

    internal static bool IsUserObject(DatabaseType dbType, string schema) =>
        dbType is not (DatabaseType.Postgres or DatabaseType.KingbaseES) ||
        (schema is not ("pg_catalog" or "information_schema" or "pg_toast") &&
         !schema.StartsWith("pg_temp_", StringComparison.Ordinal) &&
         !schema.StartsWith("pg_toast_temp_", StringComparison.Ordinal));

    internal static bool IsInSchema(string? expected, string? actual) =>
        expected is null || string.Equals(expected, actual ?? string.Empty, StringComparison.Ordinal);

    internal static void Apply(SchemaInfo schema, DatabaseType dbType, DatabaseObjectType types,
        IReadOnlySet<ConvertObjectKey>? requested, string? sourceSchema = null)
    {
        if (requested != null)
        {
            var expected = requested.Where(o => types.HasFlag(o.Kind)).ToHashSet();
            var found = Enumerate(schema).Where(o => IsUserObject(dbType, o.Schema) && IsInSchema(sourceSchema, o.Schema) && expected.Contains(o)).GroupBy(o => o).ToDictionary(g => g.Key, g => g.Count());
            var mismatches = expected.Where(o => !found.TryGetValue(o, out var count) || count != 1)
                .Select(o => o.DisplayName).Take(5).ToArray();
            if (mismatches.Length != 0)
                throw new ConvertSourceScopeChangedException("源对象已变更或标识不唯一，请重新加载源对象：" + string.Join("、", mismatches));
        }

        void Filter<T>(List<T> values, DatabaseObjectType kind) where T : DatabaseObject =>
            values.RemoveAll(o => !types.HasFlag(kind) || !IsUserObject(dbType, o.Schema ?? "") || !IsInSchema(sourceSchema, o.Schema) ||
                (requested != null && !requested.Contains(ConvertObjectKey.From(kind, o))));

        Filter(schema.Tables, DatabaseObjectType.Table);
        Filter(schema.Views, DatabaseObjectType.View);
        Filter(schema.Procedures, DatabaseObjectType.Procedure);
        Filter(schema.Functions, DatabaseObjectType.Function);
        Filter(schema.TableTriggers, DatabaseObjectType.Trigger);
        Filter(schema.Sequences, DatabaseObjectType.Sequence);
        Filter(schema.UserDefinedTypes, DatabaseObjectType.Type);

        var tables = schema.Tables.Select(t => (t.Schema ?? "", t.Name)).ToHashSet();
        bool Unselected(TableChild child) => !tables.Contains((child.Schema ?? "", child.TableName));
        schema.TableColumns.RemoveAll(Unselected);
        schema.TablePrimaryKeys.RemoveAll(Unselected);
        schema.TableForeignKeys.RemoveAll(Unselected);
        schema.TableIndexes.RemoveAll(Unselected);
        schema.TableConstraints.RemoveAll(Unselected);
    }
}
