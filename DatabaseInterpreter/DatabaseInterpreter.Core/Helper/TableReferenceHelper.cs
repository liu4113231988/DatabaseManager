using DatabaseInterpreter.Model;
using DatabaseInterpreter.Utility;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace DatabaseInterpreter.Core
{
    public class TableReferenceHelper
    {
        public static async Task<List<Table>> ResortTables(IEnumerable<Table> tables, List<TableForeignKey> tableForeignKeys, DbInterpreter dbInterpreter = null)
        {
            List<TableForeignKey> clonedTableForeignKeys = null;

            if (dbInterpreter != null)
            {
                DatabaseType databaseType = dbInterpreter.DatabaseType;

                #region Handle partition tables for Postgres 
                if (databaseType is DatabaseType.Postgres or DatabaseType.KingbaseES)
                {
                    clonedTableForeignKeys = tableForeignKeys.Select(item => item.DeepClone()).ToList();

                    SchemaInfoFilter filter = null;

                    var partitionInfos = await (dbInterpreter as PostgresInterpreter).GetPartitionInfos(filter, true);

                    //simulate table foreign key by table reference
                    foreach (var patitionInfo in partitionInfos)
                    {
                        string tableSchema = patitionInfo.TableSchema;
                        string tableName = patitionInfo.TableName;
                        string parentTableSchema = patitionInfo.ParentTableSchema;
                        string parentTableName = patitionInfo.ParentTableName;

                        if (!clonedTableForeignKeys.Any(item => item.Schema == tableSchema && item.TableName == tableName && item.ReferencedSchema == parentTableSchema && item.ReferencedTableName == parentTableName))
                        {
                            TableForeignKey tableForeignKey = new TableForeignKey()
                            {
                                Name = Guid.NewGuid().ToString(),
                                Schema = tableSchema,
                                TableName = tableName,
                                ReferencedSchema = parentTableSchema,
                                ReferencedTableName = parentTableName
                            };

                            clonedTableForeignKeys.Add(tableForeignKey);
                        }
                    }
                } 
                #endregion
            }

            if (clonedTableForeignKeys == null)
            {
                clonedTableForeignKeys = tableForeignKeys;
            }

            List<Table> sortedTables = new List<Table>();

            var topReferencedTableInfos = GetTopReferencedTableInfos(clonedTableForeignKeys);

            var topReferencedTables = tables.Where(item => topReferencedTableInfos.Any(t => t.Schema == item.Schema && t.TableName == item.Name));

            sortedTables.AddRange(topReferencedTables.OrderBy(item => item.Name));

            var sortedTableInfos = sortedTables.Select(item => (item.Schema, item.Name));

            List<(string, string)> childTableInfos = new List<(string, string)>();

            foreach (var info in topReferencedTableInfos)
            {
                childTableInfos.AddRange(GetForeignTables(info.Schema, info.TableName, clonedTableForeignKeys, sortedTableInfos.Concat(childTableInfos)));
            }

            List<(string Schema, string TableName)> sortedChildTableInfos = GetSortedTableInfos(childTableInfos, clonedTableForeignKeys);

            sortedChildTableInfos = sortedChildTableInfos.Distinct().ToList();

            foreach (var sortedChildTableInfo in sortedChildTableInfos)
            {
                Table table = tables.FirstOrDefault(item => item.Schema == sortedChildTableInfo.Schema && item.Name == sortedChildTableInfo.TableName);

                if (table != null)
                {
                    sortedTables.Add(table);
                }
            }

            IEnumerable<(string Schema, string TableName)> selfReferencedTableInfos = clonedTableForeignKeys.Where(item => item.TableName == item.ReferencedTableName && item.Schema == item.ReferencedSchema)
                                                                                      .Select(item => (item.Schema, item.TableName));

            var selfReferencedTables = tables.Where(item => selfReferencedTableInfos.Any(t => t.Schema == item.Schema && t.TableName == item.Name) && !sortedTables.Contains(item)).OrderBy(item => item.Name);

            sortedTables.AddRange(selfReferencedTables);

            var hasNoRelationToForeignKeyTables = tables.Where(item => !clonedTableForeignKeys.Any(fk =>
                                                   (fk.ReferencedTableName == item.Name && fk.ReferencedSchema == item.Schema) ||
                                                   (fk.TableName == item.Name && fk.Schema == item.Schema))
                                                 );

            sortedTables.AddRange(hasNoRelationToForeignKeyTables.OrderBy(item => item.Name));

            // 循环引用的表不会落入上面的任一顺序分支，这里补齐到末尾，避免转换时静默漏表。
            foreach (var table in tables.Where(item => !sortedTables.Contains(item)).OrderBy(item => item.Name))
            {
                sortedTables.Add(table);
            }

            int i = 1;

            foreach (var table in sortedTables)
            {
                table.Order = i;

                i++;
            }

            return sortedTables;
        }

        public static IEnumerable<(string Schema, string TableName)> GetTopReferencedTableInfos(IEnumerable<TableForeignKey> tableForeignKeys)
        {
            IEnumerable<(string, string)> foreignTableInfos = tableForeignKeys.Select(item => (item.Schema, item.TableName));

            IEnumerable<(string, string)> topReferencedTableInfos = tableForeignKeys.Where(item =>
                (!foreignTableInfos.Contains((item.ReferencedSchema, item.ReferencedTableName)))
                ||
                ((item.Schema == item.ReferencedSchema && item.TableName == item.ReferencedTableName)
                  && tableForeignKeys.Any(t => t.Name != item.Name && item.TableName == t.ReferencedTableName && item.Schema == t.ReferencedSchema)
                  && !tableForeignKeys.Any(t => t.Name != item.Name && item.ReferencedTableName == t.TableName && item.ReferencedSchema == t.Schema)
                ))
               .Select(item => (item.ReferencedSchema, item.ReferencedTableName)).Distinct();

            return topReferencedTableInfos;
        }

        private static List<(string Schema, string TableName)> GetSortedTableInfos(List<(string, string)> tableInfos, List<TableForeignKey> tableForeignKeys)
        {
            List<(string, string)> sortedTableInfos = tableInfos.Distinct().ToList();

            // 外键存在环时，按引用关系重排无法收敛：原递归实现会在两种顺序间反复递归直到栈溢出。
            // 改为循环重排，同一顺序再次出现即停止，并限制最大轮数，保证一定能返回。
            HashSet<string> checkedStates = new HashSet<string>();
            int maxPasses = sortedTableInfos.Count + 5;

            for (int pass = 0; pass < maxPasses && sortedTableInfos.Count > 1; pass++)
            {
                string state = string.Join("|", sortedTableInfos.Select(item => $"{item.Item1}.{item.Item2}"));

                if (!checkedStates.Add(state))
                {
                    break;
                }

                List<(string, string)> reorderedTableInfos = new List<(string, string)>();
                bool needSort = false;

                for (int i = 0; i <= sortedTableInfos.Count - 1; i++)
                {
                    (string Schema, string TableName) tableInfo = sortedTableInfos[i];

                    IEnumerable<TableForeignKey> foreignKeys = tableForeignKeys.Where(item => item.TableName == tableInfo.TableName && item.Schema == tableInfo.Schema && !(item.TableName == item.ReferencedTableName && item.Schema == item.ReferencedSchema));

                    if (foreignKeys.Any())
                    {
                        foreach (TableForeignKey foreignKey in foreignKeys)
                        {
                            int referencedTableIndex = sortedTableInfos.IndexOf((foreignKey.ReferencedSchema, foreignKey.ReferencedTableName));

                            if (referencedTableIndex >= 0 && referencedTableIndex > i)
                            {
                                needSort = true;

                                var referencedTableInfo = (foreignKey.ReferencedSchema, foreignKey.ReferencedTableName);

                                if (!reorderedTableInfos.Contains(referencedTableInfo))
                                {
                                    reorderedTableInfos.Add(referencedTableInfo);
                                }
                            }
                        }
                    }

                    reorderedTableInfos.Add(tableInfo);
                }

                if (!needSort)
                {
                    return sortedTableInfos;
                }

                sortedTableInfos = reorderedTableInfos.Distinct().ToList();
            }

            return sortedTableInfos;
        }

        /// <summary>
        /// 获取指定表的子表（通过外键引用该表的表）。使用队列迭代遍历引用链，
        /// 并用 visited 截止环路，避免外键互相引用时无限递归导致栈溢出。
        /// </summary>
        private static List<(string Schema, string TableName)> GetForeignTables(string schema, string tableName, List<TableForeignKey> tableForeignKeys, IEnumerable<(string, string)> sortedTableInfos)
        {
            List<(string, string)> tableInfos = new List<(string, string)>();

            Queue<(string Schema, string TableName)> pending = new Queue<(string Schema, string TableName)>();
            HashSet<(string, string)> visited = new HashSet<(string, string)> { (schema, tableName) };

            pending.Enqueue((schema, tableName));

            while (pending.Count > 0)
            {
                (string Schema, string TableName) current = pending.Dequeue();

                List<(string, string)> foreignTableInfos = tableForeignKeys
                    .Where(item => item.ReferencedTableName == current.TableName
                                && !(item.TableName == current.TableName && item.Schema == current.Schema)
                                && !sortedTableInfos.Contains((item.Schema, item.TableName))
                                && !visited.Contains((item.Schema, item.TableName)))
                    .Select(item => (item.Schema, item.TableName))
                    .Distinct()
                    .ToList();

                foreach (var foreignTableInfo in foreignTableInfos)
                {
                    visited.Add(foreignTableInfo);
                    tableInfos.Add(foreignTableInfo);

                    pending.Enqueue(foreignTableInfo);
                }
            }

            return tableInfos;
        }

        public static bool IsSelfReference(string tableName, List<TableForeignKey> tableForeignKeys)
        {
            return tableForeignKeys.Any(item => item.TableName == tableName && item.TableName == item.ReferencedTableName);
        }
    }
}
