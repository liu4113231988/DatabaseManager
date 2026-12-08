using DatabaseConverter.Model;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DatabaseConverter.Core
{
    // Keep original objects separate from renamed/translated clones. Object references
    // distinguish same-name objects in different schemas and overloaded routines.
    internal sealed class ConversionFailureContext
    {
        private readonly DbInterpreter source;
        private readonly SchemaInfo sourceSchema;
        private readonly Dictionary<DatabaseObject, DatabaseObject> sourceByTarget = new();

        internal ConversionFailureContext(DbInterpreter source, SchemaInfo sourceSchema)
        {
            this.source = source;
            this.sourceSchema = sourceSchema;
        }

        internal void TrackClone(SchemaInfo before, SchemaInfo after, bool fromSource)
        {
            void Track<T>(List<T> originals, List<T> clones) where T : DatabaseObject
            {
                for (int i = 0; i < originals.Count; i++)
                {
                    if (fromSource)
                        this.sourceByTarget[clones[i]] = originals[i];
                    else if (this.sourceByTarget.TryGetValue(originals[i], out var original))
                        this.sourceByTarget[clones[i]] = original;
                }
            }

            Track(before.Tables, after.Tables);
            Track(before.Views, after.Views);
            Track(before.Functions, after.Functions);
            Track(before.Procedures, after.Procedures);
            Track(before.TableTriggers, after.TableTriggers);
        }

        internal void TrackSuppliedSchema(SchemaInfo targetSchema, DatabaseType targetType,
            IReadOnlyList<SchemaMappingInfo> schemas, Dictionary<string, string> tableNames)
        {
            void Track<T>(List<T> originals, List<T> targets, Func<T, string> mappedName) where T : DatabaseObject
            {
                var byIdentity = originals.ToLookup(item => MigrationColumnMap.TableKey(targetType,
                    SchemaInfoHelper.GetMappedSchema(item.Schema, schemas) ?? item.Schema, mappedName(item)));
                foreach (var target in targets)
                {
                    var matches = byIdentity[MigrationColumnMap.TableKey(targetType, target.Schema, target.Name)].Take(2).ToArray();
                    // A separately supplied target schema has no source reference for
                    // overloads. Never guess which original routine should be logged.
                    if (matches.Length == 1)
                        this.sourceByTarget[target] = matches[0];
                }
            }

            Track(this.sourceSchema.Tables, targetSchema.Tables, t => SchemaInfoHelper.GetMappedTableName(t.Name, tableNames));
            Track(this.sourceSchema.Views, targetSchema.Views, v => v.Name);
            Track(this.sourceSchema.Functions, targetSchema.Functions, f => f.Name);
            Track(this.sourceSchema.Procedures, targetSchema.Procedures, p => p.Name);
            Track(this.sourceSchema.TableTriggers, targetSchema.TableTriggers, t => t.Name);
        }

        internal DatabaseObject FindSource(DatabaseObject target) =>
            target != null && this.sourceByTarget.TryGetValue(target, out var original) ? original : null;

        internal Table FindSource(TableColumn target, SchemaInfo targetSchema)
        {
            var table = targetSchema.Tables.FirstOrDefault(t => t.Schema == target.Schema && t.Name == target.TableName);
            return this.FindSource(table) as Table;
        }

        internal Table FindOriginal(Table table) =>
            this.sourceSchema.Tables.FirstOrDefault(o => o.Schema == table.Schema && o.Name == table.Name);

        internal string Format(DatabaseObject original, string originalDefinition = null)
        {
            if (original == null)
                return null;

            string type = original switch
            {
                Table => "表 (Table)",
                View => "视图 (View)",
                Procedure => "存储过程 (Procedure)",
                Function => "函数 (Function)",
                TableTrigger => "触发器 (Trigger)",
                _ => original.GetType().Name,
            };
            string name = string.IsNullOrWhiteSpace(original.Name) ? "未知" : this.source.GetQuotedDbObjectNameWithSchema(original.Schema, original.Name);
            string definition = originalDefinition ?? (original is ScriptDbObject script ? script.Definition : (original as Table)?.Definition);
            string label = "源对象原始 DDL";
            if (original is Table table && string.IsNullOrWhiteSpace(definition))
            {
                definition = this.ReconstructTable(table);
                if (!string.IsNullOrWhiteSpace(definition))
                    label = "源对象 DDL（按源库元数据重建，非原始文本）";
            }

            return $"源对象：{type} {name}{Environment.NewLine}{label}：{Environment.NewLine}"
                + (string.IsNullOrWhiteSpace(definition) ? "不可用（源库未返回定义、无权限或元数据不足）。" : definition);
        }

        private string ReconstructTable(Table table)
        {
            bool BelongsToTable(TableChild child) => child.Schema == table.Schema && child.TableName == table.Name;
            var columns = this.sourceSchema?.TableColumns.Where(BelongsToTable).OrderBy(c => c.Order).ToArray();
            if (columns == null || columns.Length == 0)
                return null;

            // Only build the failed table, without querying the database or writing to disk.
            try
            {
                var generator = DbScriptGeneratorHelper.GetDbScriptGenerator(this.source);
                var builder = generator?.CreateTable(table, columns,
                    this.sourceSchema.TablePrimaryKeys.FirstOrDefault(BelongsToTable),
                    this.sourceSchema.TableForeignKeys.Where(BelongsToTable).ToArray(),
                    this.sourceSchema.TableIndexes.Where(BelongsToTable).ToArray(),
                    this.sourceSchema.TableConstraints.Where(BelongsToTable).ToArray());
                if (builder == null)
                    return null;

                builder.FormatScript = false;
                return builder.ToString();
            }
            catch (Exception)
            {
                // Diagnostics must never replace the actual conversion failure.
                return null;
            }
        }
    }

    internal sealed class ColumnConversionException : NotSupportedException
    {
        internal TableColumn Column { get; }

        internal ColumnConversionException(TableColumn column, Exception cause)
            : base($"{column.Schema}.{column.TableName}.{column.Name}: {cause.Message}", cause)
        {
            this.Column = column;
        }
    }
}
