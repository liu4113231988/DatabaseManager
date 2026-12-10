using DatabaseInterpreter.Model;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace DatabaseInterpreter.Core;

public partial class SchemaInfoHelper
{
    private sealed record PreviewStamp(string Value);
    // Keep the baseline in process. It must not leak into exported schema files.
    private static readonly ConditionalWeakTable<SchemaInfo, PreviewStamp> PreviewStamps = new();

    public static string GetMigrationPreviewStamp(SchemaInfo plan) =>
        plan != null && PreviewStamps.TryGetValue(plan, out var stamp) ? stamp.Value : null;

    public static void BindMigrationPreviewStamp(SchemaInfo plan, string value)
    {
        if (value != null)
            PreviewStamps.GetValue(plan, _ => new PreviewStamp(value));
    }

    public static string GetMigrationShapeStamp(SchemaInfo schema)
    {
        // Canonicalize unordered catalog result lists without reordering columns
        // inside indexes or constraints, where ordering is part of their semantics.
        static List<T> Sort<T>(IEnumerable<T> entries) where T : DatabaseObject =>
            entries.OrderBy(o => o.Schema, StringComparer.Ordinal)
                .ThenBy(o => (o as TableChild)?.TableName, StringComparer.Ordinal)
                .ThenBy(o => o.Name, StringComparer.Ordinal)
                .ThenBy(o => (o as ScriptDbObject)?.IdentitySignature, StringComparer.Ordinal)
                .ThenBy(o => o.Order).ToList();
        var canonical = new SchemaInfo
        {
            Tables = Sort(schema.Tables),
            TableColumns = Sort(schema.TableColumns),
            TablePrimaryKeys = Sort(schema.TablePrimaryKeys),
            TableForeignKeys = Sort(schema.TableForeignKeys),
            TableIndexes = Sort(schema.TableIndexes),
            TableConstraints = Sort(schema.TableConstraints),
            Functions = Sort(schema.Functions),
            Views = Sort(schema.Views),
            Procedures = Sort(schema.Procedures),
            TableTriggers = Sort(schema.TableTriggers),
            UserDefinedTypes = Sort(schema.UserDefinedTypes),
            Sequences = Sort(schema.Sequences)
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(canonical, SchemaInfoJsonContext.Default.SchemaInfo)));
    }
}
