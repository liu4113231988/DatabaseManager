using DatabaseInterpreter.Model;
using DatabaseInterpreter.Utility;
using NetTopologySuite.Index.HPRtree;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DatabaseInterpreter.Core
{
    public class SqliteInterpreter : DbInterpreter
    {
        #region Field & Property      
        public override string CommentString => "--";
        public override string CommandParameterChar => "@";
        public override string UnicodeLeadingFlag => "";
        public override bool SupportQuotationChar => false;
        public override DatabaseType DatabaseType => DatabaseType.Sqlite;
        public override IndexType IndexType => IndexType.Primary | IndexType.Normal | IndexType.Unique;
        public override DatabaseObjectType SupportDbObjectType => DatabaseObjectType.Table | DatabaseObjectType.View;
        public override string DefaultDataType => "TEXT";
        public override string DefaultSchema => this.ConnectionInfo.Database;
        public override bool SupportBulkCopy => true;
        public override bool SupportNchar => false;
        public override bool SupportTruncateTable => false;
        public override bool CanInsertIdentityByDefault => true;
        public override string StringLengthFunctionName => "LENGTH";
        public override string StringCheckNullFunctionName => "IFNULL";
        public override string STR_CONCAT_CHARS => "||";
        #endregion

        #region Constructor
        public SqliteInterpreter(ConnectionInfo connectionInfo, DbInterpreterOption option) : base(connectionInfo, option)
        {
            this.dbConnector = this.GetDbConnector();
        }
        #endregion

        #region Schema Information

        #region Database & Schema
        public override async Task<List<Database>> GetDatabasesAsync()
        {
            // 打开连接不足以验证加密密钥，读取 schema 后才能报告连接成功。
            var builder = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(
                new SqliteConnectionStringBuilder().BuildConntionString(this.ConnectionInfo))
            {
                Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly,
                Pooling = false,
            };
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection(builder.ConnectionString);
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sqlite_schema";
            await command.ExecuteScalarAsync();
            return new List<Database> { new Database { Name = this.ConnectionInfo.Database } };
        }

        public override async Task<List<DatabaseSchema>> GetDatabaseSchemasAsync()
        {
            string database = this.ConnectionInfo.Database;

            List<DatabaseSchema> databaseSchemas = new List<DatabaseSchema>() { new DatabaseSchema() { Schema = database, Name = database } };

            return await Task.Run(() => { return databaseSchemas; });
        }

        public override Task<List<DatabaseSchema>> GetDatabaseSchemasAsync(DbConnection dbConnection)
        {
            return this.GetDatabaseSchemasAsync();
        }
        #endregion               

        #region Table
        public override Task<List<Table>> GetTablesAsync(SchemaInfoFilter filter = null)
        {
            return base.GetDbObjectsAsync(this.GetSqlForTables(filter), ReadTable);
        }

        public override Task<List<Table>> GetTablesAsync(DbConnection dbConnection, SchemaInfoFilter filter = null)
        {
            return base.GetDbObjectsAsync(dbConnection, this.GetSqlForTables(filter), ReadTable);
        }

        private string GetSqlForTables(SchemaInfoFilter filter = null)
        {
            return this.GetSqlForTableViews(DatabaseObjectType.Table, filter, includeDefinition: !this.IsObjectFectchSimpleMode());
        }

        private string GetSqlForTableViews(DatabaseObjectType dbObjectType, SchemaInfoFilter filter = null, bool includeDefinition = false)
        {
            SqlBuilder sb = new SqlBuilder();

            string type = dbObjectType.ToString().ToLower();
            string[] objectNames = null;
            bool isScriptDbObject = false;
            bool isSimpleMode = this.IsObjectFectchSimpleMode();

            if (dbObjectType == DatabaseObjectType.Table)
            {
                objectNames = filter?.TableNames;
            }
            else if (dbObjectType == DatabaseObjectType.View)
            {
                objectNames = filter?.ViewNames;
                isScriptDbObject = true;
            }

            string definition = (isScriptDbObject && !isSimpleMode) || includeDefinition ? "sql" : "NULL";

            sb.Append($@"SELECT name AS Name, {definition} AS Definition
                        FROM sqlite_schema WHERE type= '{type}' AND name not in('sqlite_sequence')");

            sb.Append(this.GetFilterNamesCondition(filter, objectNames, "name"));

            sb.Append("ORDER BY name");

            return sb.Content;
        }

        private static Table ReadTable(DbDataReader reader) => new Table
        {
            Name = reader.GetString(0),
            Definition = GetNullableString(reader, 1),
        };

        private static View ReadView(DbDataReader reader) => new View
        {
            Name = reader.GetString(0),
            Definition = GetNullableString(reader, 1),
        };

        private static TableTrigger ReadTrigger(DbDataReader reader) => new TableTrigger
        {
            Name = reader.GetString(0),
            TableName = reader.GetString(1),
            Definition = GetNullableString(reader, 2),
        };

        private static TableColumn ReadColumn(DbDataReader reader) => new TableColumn
        {
            Name = reader.GetString(0),
            TableName = reader.GetString(1),
            DataType = reader.GetString(2),
            Precision = reader.IsDBNull(3) ? null : reader.GetInt64(3),
            Scale = reader.IsDBNull(4) ? null : reader.GetInt64(4),
            IsIdentity = reader.GetBoolean(5),
            IsNullable = reader.GetBoolean(6),
            DefaultValue = GetNullableString(reader, 7),
            Order = reader.GetInt32(8),
        };

        private static string GetNullableString(DbDataReader reader, int ordinal)
            => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
        #endregion

        #region View
        public override Task<List<View>> GetViewsAsync(SchemaInfoFilter filter = null)
        {
            return base.GetDbObjectsAsync(this.GetSqlForViews(filter), ReadView);
        }

        public override Task<List<View>> GetViewsAsync(DbConnection dbConnection, SchemaInfoFilter filter = null)
        {
            return base.GetDbObjectsAsync(dbConnection, this.GetSqlForViews(filter), ReadView);
        }

        private string GetSqlForViews(SchemaInfoFilter filter = null)
        {
            return this.GetSqlForTableViews(DatabaseObjectType.View, filter);
        }
        #endregion

        #region Trigger
        public override Task<List<TableTrigger>> GetTableTriggersAsync(SchemaInfoFilter filter = null)
        {
            return base.GetDbObjectsAsync(this.GetSqlForTriggers(filter), ReadTrigger);
        }

        public override Task<List<TableTrigger>> GetTableTriggersAsync(DbConnection dbConnection, SchemaInfoFilter filter = null)
        {
            return base.GetDbObjectsAsync(dbConnection, this.GetSqlForTriggers(filter), ReadTrigger);
        }

        private string GetSqlForTriggers(SchemaInfoFilter filter = null)
        {
            return this.GetSqlForTableChildren(DatabaseObjectType.Trigger, filter);
        }

        private string GetSqlForTableChildren(DatabaseObjectType dbObjectType, SchemaInfoFilter filter = null)
        {
            SqlBuilder sb = new SqlBuilder();

            string type = dbObjectType.ToString().ToLower();
            bool isScriptDbObject = false;
            bool isSimpleMode = this.IsObjectFectchSimpleMode();

            string[] tableNames = filter?.TableNames;
            string[] childrenNames = null;


            if (dbObjectType == DatabaseObjectType.Trigger)
            {
                isScriptDbObject = true;
                childrenNames = filter?.TableTriggerNames;
            }
            else if (dbObjectType == DatabaseObjectType.Column)
            {
                childrenNames = filter?.TableTriggerNames;
            }

            string definition = isScriptDbObject ? (isSimpleMode ? ",NULL AS Definition" : ",sql AS Definition") : "";

            string unique = dbObjectType == DatabaseObjectType.Index ? ",CASE WHEN INSTR(sql, 'UNIQUE')>0 THEN 1 ELSE 0 END AS IsUnique" : "";

            sb.Append($@"SELECT name AS Name,tbl_name AS TableName{definition}{unique}                         
                        FROM sqlite_schema WHERE type= '{type}'");

            sb.Append(this.GetFilterNamesCondition(filter, tableNames, "tbl_name"));
            sb.Append(this.GetFilterNamesCondition(filter, childrenNames, "name"));

            if (dbObjectType == DatabaseObjectType.Index)
            {
                sb.Append("AND name not like 'sqlite_autoindex%'");
            }

            sb.Append("ORDER BY tbl_name,name");

            return sb.Content;
        }
        #endregion

        #region Column
        public override async Task<List<TableColumn>> GetTableColumnsAsync(SchemaInfoFilter filter = null)
        {
            using var connection = this.CreateConnection();
            return await this.GetTableColumnsAsync(connection, filter);
        }

        public override async Task<List<TableColumn>> GetTableColumnsAsync(DbConnection dbConnection, SchemaInfoFilter filter = null)
        {
            bool isForView = this.IsForViewColumnFilter(filter);

            if (filter?.TableNames == null)
            {
                if (filter == null)
                {
                    filter = new SchemaInfoFilter();
                }

                if(!isForView)
                {
                    filter.TableNames = await this.GetTableNamesAsync();
                }
                else
                {
                    filter.TableNames = await this.GetViewNamesAsync();
                }                
            }

            var columns = await base.GetDbObjectsAsync(dbConnection, this.GetSqlForTableColumns(filter), ReadColumn);

            #region Get generated column expression
            var tablesSql = this.GetSqlForTableViews(DatabaseObjectType.Table, filter, true);

            var tables = await this.GetDbObjectsAsync(dbConnection, tablesSql, ReadTable);

            foreach (var table in tables)
            {
                string tableName = table.Name;
                string definition = table.Definition;

                List<List<string>> columnDetails = this.GetTableColumnDetails(definition);

                var tableColumns = columns.Where(item => item.TableName == tableName);

                foreach (var tableColumn in tableColumns)
                {
                    foreach (var cd in columnDetails)
                    {
                        string name = cd.FirstOrDefault();

                        if (tableColumn.Name == name)
                        {
                            for (int i = 0; i < cd.Count; i++)
                            {
                                string item = cd[i];

                                if (item.ToUpper() == "GENERATED")
                                {
                                    tableColumn.IsGeneratedAlways = true;
                                    tableColumn.ComputeExp = cd.Skip(i + 1).Where(item => item.ToUpper() != "ALWAYS" && item.ToUpper() != "AS").FirstOrDefault();
                                    break;
                                }
                                else if(item.ToUpper() == "AS")
                                {
                                    tableColumn.ComputeExp = cd.Skip(i + 1).FirstOrDefault();
                                }
                            }

                            break;
                        }
                    }
                }
            }
            #endregion

            return columns;
        }

        private string GetSqlForTableColumns(SchemaInfoFilter filter = null)
        {
            if (filter?.TableNames is not { Length: > 0 }) return "";
            // A single catalog/PRAGMA join avoids SQLite's 500 compound SELECT limit.
            return $@"SELECT c.name AS Name,m.name AS TableName,
                      c.type AS DataType,
                      CASE WHEN INSTR(UPPER(c.type),'NUMERIC')>=1 AND INSTR(c.type,'(')>0 THEN CAST(TRIM(SUBSTR(c.type,INSTR(c.type,'(')+1,IIF(INSTR(c.type,',')==0,INSTR(c.type,')'),INSTR(c.type,','))-INSTR(c.type,'(')-1)) AS INTEGER) ELSE NULL END AS Precision,
                      CASE WHEN INSTR(UPPER(c.type),'NUMERIC')>=1 AND INSTR(c.type,',')>0 THEN CAST(TRIM(SUBSTR(c.type,INSTR(c.type,',')+1,INSTR(c.type,')')-INSTR(c.type,',')-1)) AS INTEGER) ELSE NULL END AS Scale,
                      CASE WHEN c.type='INTEGER' AND c.pk=1 AND m.sql LIKE '%AUTOINCREMENT%' THEN 1 ELSE 0 END AS IsIdentity,
                      CASE WHEN c.""notnull""=1 THEN 0 ELSE 1 END AS IsNullable,
                      c.dflt_value AS DefaultValue,c.cid AS ""Order""
                      FROM sqlite_master m JOIN PRAGMA_TABLE_XINFO(m.name) c
                      WHERE m.type IN ('table','view') {GetFilterNamesCondition(filter, filter.TableNames, "m.name")}
                      ORDER BY m.name,c.cid";
        }
        #endregion

        #region Primary Key
        public override async Task<List<TablePrimaryKeyItem>> GetTablePrimaryKeyItemsAsync(SchemaInfoFilter filter = null)
        {
            using var connection = this.CreateConnection();
            return await this.GetTablePrimaryKeyItemsAsync(connection, filter);
        }

        public override async Task<List<TablePrimaryKeyItem>> GetTablePrimaryKeyItemsAsync(DbConnection dbConnection, SchemaInfoFilter filter = null)
        {
            if (filter?.TableNames == null)
            {
                if (filter == null)
                {
                    filter = new SchemaInfoFilter();
                }

                filter.TableNames = (await this.GetTableNamesAsync());
            }

            var primaryKeyItems = await base.GetDbObjectsAsync(dbConnection, this.GetSqlForPrimaryKeys(filter), static reader => new TablePrimaryKeyItem
            {
                TableName = reader.GetString(0),
                ColumnName = reader.GetString(1),
            });

            await this.MakeupTableChildrenNames(dbConnection, primaryKeyItems, filter);

            return primaryKeyItems;
        }

        private string GetSqlForPrimaryKeys(SchemaInfoFilter filter = null)
        {
            SqlBuilder sb = new SqlBuilder();

            string[] tableNames = filter?.TableNames;

            if (tableNames != null)
            {
                for (int i = 0; i < tableNames.Length; i++)
                {
                    string tableName = tableNames[i];

                    if (i > 0)
                    {
                        sb.Append("UNION ALL");
                    }

                    sb.Append($@"SELECT {this.QuoteMetadataLiteral(tableName)} as TableName, name AS ColumnName
                        FROM PRAGMA_TABLE_XINFO({this.QuoteMetadataLiteral(tableName)})
                        WHERE pk>0");
                }
            }

            return sb.Content;
        }

        private async Task MakeupTableChildrenNames(DbConnection dbConnection, IEnumerable<TableColumnChild> columnChildren, SchemaInfoFilter filter = null)
        {
            if (columnChildren == null || columnChildren.Count() == 0)
            {
                return;
            }

            var tablesSql = this.GetSqlForTableViews(DatabaseObjectType.Table, filter, true);

            var tables = await this.GetDbObjectsAsync(dbConnection, tablesSql, ReadTable);

            foreach (var table in tables)
            {
                string tableName = table.Name;
                string definition = table.Definition;

                List<List<string>> columnDetails = this.GetTableColumnDetails(definition);

                foreach (TableColumnChild cc in columnChildren)
                {
                    if(cc.TableName != tableName)
                    {
                        continue;
                    }

                    string columnName = cc.ColumnName;

                    foreach (List<string> items in columnDetails)
                    {
                        DatabaseObjectType dbObjectType = DbObjectHelper.GetDatabaseObjectType(cc);

                        string name = this.ExtractNameFromColumnDefintion(items, dbObjectType);

                        if (!string.IsNullOrEmpty(name))
                        {
                            string flag = null;
                            int refIndex = items.IndexOf("REFERENCES");
                            bool isForeginKey = false;

                            if (dbObjectType == DatabaseObjectType.ForeignKey)
                            {
                                flag = "FOREIGN";
                                isForeginKey = true;
                            }
                            else if (dbObjectType == DatabaseObjectType.PrimaryKey)
                            {
                                flag = "PRIMARY";
                            }

                            if (flag != null && items.Any(item => item.ToUpper() == flag))
                            {
                                for (int i = 0; i < items.Count; i++)
                                {
                                    if(isForeginKey && i>=refIndex)
                                    {
                                        continue;
                                    }

                                    string item = items[i];

                                    if (item.StartsWith("(") && item.EndsWith(")"))
                                    {
                                        var columnNames = item.Trim('(', ')').Split(',').Select(item => item.Trim());

                                        if(columnNames.Any(item=>item.ToLower() == columnName.ToLower()))
                                        {
                                            cc.Name = name;
                                            break;
                                        }
                                    }
                                }                                
                            }
                        }
                    }
                }
            }
        }

        private async Task<List<DatabaseObject>> GetTableChildren(DatabaseObjectType dbObjectType, DbConnection dbConnection, SchemaInfoFilter filter = null)
        {
            List<DatabaseObject> databaseObjects = new List<DatabaseObject>();

            var tablesSql = this.GetSqlForTableViews(DatabaseObjectType.Table, filter, true);

            var tables = await this.GetDbObjectsAsync(dbConnection, tablesSql, ReadTable);

            string flag = "";

            if (dbObjectType == DatabaseObjectType.Index) //unique
            {
                flag = "UNIQUE";
            }
            else if (dbObjectType == DatabaseObjectType.Constraint) //check constraint
            {
                flag = "CHECK";
            }

            foreach (var table in tables)
            {
                string tableName = table.Name;
                string definition = table.Definition;

                List<List<string>> columns = this.GetTableColumnDetails(definition);

                IEnumerable<List<string>> matchedColumns = columns.Where(item => item.Any(t => t.Trim().ToUpper().StartsWith(flag)));

                foreach (List<string> columnItems in matchedColumns)
                {
                    bool isTableConstraint = columnItems.First().ToUpper().Trim() == "CONSTRAINT";

                    string objName = null;
                    List<string> columNames = new List<string>();

                    int index = this.FindIndexInList(columnItems, flag);

                    string name = this.ExtractNameFromColumnDefintion(columnItems, dbObjectType);

                    if (!string.IsNullOrEmpty(name))
                    {
                        objName = name;
                    }

                    if (isTableConstraint)
                    {
                        if (dbObjectType == DatabaseObjectType.Index)
                        {
                            columNames = this.ExtractColumnNamesFromTableConstraint(columnItems, index);
                        }
                    }
                    else
                    {
                        columNames.Add(columnItems.First());
                    }

                    if (dbObjectType == DatabaseObjectType.Index) //unique
                    {
                        for (int i = 0; i < columNames.Count; i++)
                        {
                            TableIndexItem tableIndexItem = new TableIndexItem()
                            {
                                Name = objName,
                                ColumnName = columNames[i],
                                TableName = table.Name,
                                Type = "Unique",
                                IsUnique = true,
                                Order = i + 1
                            };

                            databaseObjects.Add(tableIndexItem);
                        }
                    }
                    else if (dbObjectType == DatabaseObjectType.Constraint) //check constraint
                    {
                        string columnName = columNames.FirstOrDefault();

                        TableConstraint tableConstraint = new TableConstraint()
                        {
                            Name = objName,
                            ColumnName = columnName,
                            TableName = table.Name,
                            Definition = this.ExtractDefinitionFromTableConstraint(columnItems, index)
                        };

                        databaseObjects.Add(tableConstraint);
                    }
                }
            }

            return databaseObjects;
        }
        #endregion

        #region Foreign Key
        public override async Task<List<TableForeignKeyItem>> GetTableForeignKeyItemsAsync(SchemaInfoFilter filter = null, bool isFilterForReferenced = false)
        {
            using var connection = this.CreateConnection();
            return await this.GetTableForeignKeyItemsAsync(connection, filter, isFilterForReferenced);
        }

        public override async Task<List<TableForeignKeyItem>> GetTableForeignKeyItemsAsync(DbConnection dbConnection, SchemaInfoFilter filter = null, bool isFilterForReferenced = false)
        {
            if (filter?.TableNames == null)
            {
                if (filter == null)
                {
                    filter = new SchemaInfoFilter();
                }

                filter = new SchemaInfoFilter() { TableNames = await GetTableNamesAsync() };
            }

            var foreignKeyItems = await base.GetDbObjectsAsync(dbConnection, this.GetSqlForForeignKeys(filter, isFilterForReferenced), static reader => new TableForeignKeyItem
            {
                ReferencedTableName = reader.GetString(0),
                ReferencedColumnName = GetNullableString(reader, 1),
                TableName = reader.GetString(2),
                ColumnName = reader.GetString(3),
                UpdateCascade = reader.GetBoolean(4),
                DeleteCascade = reader.GetBoolean(5),
                UpdateAction = GetNullableString(reader, 6),
                DeleteAction = GetNullableString(reader, 7),
            });

            await this.MakeupTableChildrenNames(dbConnection, foreignKeyItems, isFilterForReferenced
                ? new SchemaInfoFilter { TableNames = foreignKeyItems.Select(x => x.TableName).Distinct().ToArray() } : filter);

            return foreignKeyItems;
        }

        private async Task<string[]> GetTableNamesAsync()
        {
            var tables = await this.GetTablesAsync();

            return tables.Select(item => item.Name).ToArray();
        }

        private async Task<string[]> GetViewNamesAsync()
        {
            var tables = await this.GetViewsAsync();

            return tables.Select(item => item.Name).ToArray();
        }

        private string GetSqlForForeignKeys(SchemaInfoFilter filter = null, bool isFilterForReferenced = false)
        {
            if (filter?.TableNames is not { Length: > 0 }) return "";
            return $@"SELECT f.""table"" AS ReferencedTableName,f.""to"" AS ReferencedColumnName,
                      m.name AS TableName,f.""from"" AS ColumnName,
                      CASE WHEN f.on_update='CASCADE' THEN 1 ELSE 0 END AS UpdateCascade,
                      CASE WHEN f.on_delete='CASCADE' THEN 1 ELSE 0 END AS DeleteCascade,
                      f.""on_update"" AS UpdateAction,
                      f.""on_delete"" AS DeleteAction
                      FROM sqlite_master m JOIN PRAGMA_foreign_key_list(m.name) f
                      WHERE m.type='table' {GetFilterNamesCondition(filter, filter.TableNames, isFilterForReferenced ? "f.\"table\"" : "m.name")}
                      ORDER BY m.name,f.id,f.seq";
        }
        #endregion

        #region Index
        public override async Task<List<TableIndexItem>> GetTableIndexItemsAsync(SchemaInfoFilter filter = null, bool includePrimaryKey = false)
        {
            using var connection = this.CreateConnection();
            return await this.GetTableIndexItemsAsync(connection, filter, includePrimaryKey);
        }

        public override async Task<List<TableIndexItem>> GetTableIndexItemsAsync(DbConnection dbConnection, SchemaInfoFilter filter = null, bool includePrimaryKey = false)
        {
            var indexes = await base.GetDbObjectsAsync(dbConnection, this.GetSqlForIndexes(filter), static reader => new TableIndex
            {
                Name = reader.GetString(0),
                TableName = reader.GetString(1),
                IsUnique = reader.GetBoolean(2),
            });

            indexes.ForEach(item =>
            {
                if (item.Type == null)
                {
                    if (item.IsUnique)
                    {
                        item.Type = "Unique";
                    }
                    else
                    {
                        item.Type = "Normal";
                    }
                }
            });

            List<TableIndexItem> items = new List<TableIndexItem>();

            var indexColumns = await base.GetDbObjectsAsync(dbConnection, this.GetSqlForIndexColumns(indexes), static reader => new TableIndexItem
            {
                Name = reader.GetString(0),
                ColumnName = GetNullableString(reader, 1),
            });

            foreach (var ic in indexColumns)
            {
                var index = indexes.FirstOrDefault(item => item.Name == ic.Name);

                if (index != null)
                {
                    ic.TableName = index.TableName;
                    ic.IsUnique = index.IsUnique;
                    ic.IsPrimary = index.IsPrimary;
                }
            }

            items.AddRange(indexColumns);

            var uniqueIndexes = await this.GetTableChildren(DatabaseObjectType.Index, dbConnection, filter);

            List<TableIndexItem> uniqueItems = new List<TableIndexItem>();

            foreach (var unique in uniqueIndexes)
            {
                if (!string.IsNullOrEmpty(unique.Name) && items.Any(item => item.TableName == (unique as TableIndexItem).TableName && item.Name == unique.Name))
                {
                    continue;
                }

                uniqueItems.Add(unique as TableIndexItem);
            }

            items.AddRange(uniqueItems);

            return items;
        }

        private string GetSqlForIndexes(SchemaInfoFilter filter = null)
        {
            return this.GetSqlForTableChildren(DatabaseObjectType.Index, filter);
        }

        private string GetSqlForIndexColumns(List<TableIndex> indexes)
        {
            SqlBuilder sb = new SqlBuilder();

            int i = 0;

            foreach (var item in indexes)
            {
                if (i > 0)
                {
                    sb.Append("UNION ALL");
                }

                sb.Append($"SELECT {this.QuoteMetadataLiteral(item.Name)} AS Name, name AS ColumnName FROM PRAGMA_INDEX_INFO({this.QuoteMetadataLiteral(item.Name)})");

                i++;
            }

            return sb.Content;
        }
        #endregion   

        #region Constraint
        public override async Task<List<TableConstraint>> GetTableConstraintsAsync(SchemaInfoFilter filter = null)
        {
            using var connection = this.CreateConnection();
            return await this.GetTableConstraintsAsync(connection, filter);
        }

        public override async Task<List<TableConstraint>> GetTableConstraintsAsync(DbConnection dbConnection, SchemaInfoFilter filter = null)
        {
            List<TableConstraint> constraints = new List<TableConstraint>();

            List<DatabaseObject> dbObjects = await this.GetTableChildren(DatabaseObjectType.Constraint, dbConnection, filter);

            foreach (var dbObject in dbObjects)
            {
                constraints.Add(dbObject as TableConstraint);
            }

            return constraints;
        }
        #endregion

        #region Sequence
        public override Task<List<Sequence>> GetSequencesAsync(SchemaInfoFilter filter = null)
        {
            return base.GetDbObjectsAsync<Sequence>("");
        }

        public override Task<List<Sequence>> GetSequencesAsync(DbConnection dbConnection, SchemaInfoFilter filter = null)
        {
            return base.GetDbObjectsAsync<Sequence>(dbConnection, "");
        }
        #endregion

        #region User Defined Type
        public override Task<List<UserDefinedTypeAttribute>> GetUserDefinedTypeAttributesAsync(SchemaInfoFilter filter = null)
        {
            return base.GetDbObjectsAsync<UserDefinedTypeAttribute>("");
        }

        public override Task<List<UserDefinedTypeAttribute>> GetUserDefinedTypeAttributesAsync(DbConnection dbConnection, SchemaInfoFilter filter = null)
        {
            return base.GetDbObjectsAsync<UserDefinedTypeAttribute>(dbConnection, "");
        }
        #endregion        

        #region Function
        public override Task<List<Function>> GetFunctionsAsync(SchemaInfoFilter filter = null)
        {
            return base.GetDbObjectsAsync<Function>("");
        }

        public override Task<List<Function>> GetFunctionsAsync(DbConnection dbConnection, SchemaInfoFilter filter = null)
        {
            return base.GetDbObjectsAsync<Function>(dbConnection, "");
        }
        #endregion

        #region Procedure
        public override Task<List<Procedure>> GetProceduresAsync(SchemaInfoFilter filter = null)
        {
            return base.GetDbObjectsAsync<Procedure>("");
        }

        public override Task<List<Procedure>> GetProceduresAsync(DbConnection dbConnection, SchemaInfoFilter filter = null)
        {
            return base.GetDbObjectsAsync<Procedure>(dbConnection, "");
        }
        #endregion     

        #region Routine Parameter
        public override Task<List<RoutineParameter>> GetFunctionParametersAsync(SchemaInfoFilter filter = null)
        {
            return base.GetDbObjectsAsync<RoutineParameter>("");
        }

        public override Task<List<RoutineParameter>> GetFunctionParametersAsync(DbConnection dbConnection, SchemaInfoFilter filter = null)
        {
            return base.GetDbObjectsAsync<RoutineParameter>(dbConnection, "");
        }

        public override Task<List<RoutineParameter>> GetProcedureParametersAsync(SchemaInfoFilter filter = null)
        {
            return base.GetDbObjectsAsync<RoutineParameter>("");
        }

        public override Task<List<RoutineParameter>> GetProcedureParametersAsync(DbConnection dbConnection, SchemaInfoFilter filter = null)
        {
            return base.GetDbObjectsAsync<RoutineParameter>(dbConnection, "");
        }
        #endregion

        #region Partition
        public override Task<List<Table>> GetPartitionedTables(SchemaInfoFilter filter)
        {
            return base.GetDbObjectsAsync<Table>("");
        }
        public override Task<List<Table>> GetPartitionedTables(DbConnection dbConnection, SchemaInfoFilter filter)
        {
            return base.GetDbObjectsAsync<Table>("");
        }
        #endregion

        #endregion

        #region Dependency
        #region View->Column Usage
        public override Task<List<ViewColumnUsage>> GetViewColumnUsages(SchemaInfoFilter filter)
        {
            return base.GetDbObjectUsagesAsync<ViewColumnUsage>("");
        }

        public override Task<List<ViewColumnUsage>> GetViewColumnUsages(DbConnection dbConnection, SchemaInfoFilter filter)
        {
            return base.GetDbObjectUsagesAsync<ViewColumnUsage>(dbConnection, "");
        }
        #endregion

        #region View->Table Usage
        public override Task<List<ViewTableUsage>> GetViewTableUsages(SchemaInfoFilter filter, bool isFilterForReferenced = false)
        {
            return base.GetDbObjectUsagesAsync<ViewTableUsage>("");
        }

        public override Task<List<ViewTableUsage>> GetViewTableUsages(DbConnection dbConnection, SchemaInfoFilter filter, bool isFilterForReferenced = false)
        {
            return base.GetDbObjectUsagesAsync<ViewTableUsage>(dbConnection, "");
        }
        #endregion

        #region Routine Script Usage
        public override Task<List<RoutineScriptUsage>> GetRoutineScriptUsages(SchemaInfoFilter filter, bool isFilterForReferenced = false, bool includeViewTableUsages = false)
        {
            return base.GetDbObjectUsagesAsync<RoutineScriptUsage>("");
        }

        public override Task<List<RoutineScriptUsage>> GetRoutineScriptUsages(DbConnection dbConnection, SchemaInfoFilter filter, bool isFilterForReferenced = false, bool includeViewTableUsages = false)
        {
            return base.GetDbObjectUsagesAsync<RoutineScriptUsage>(dbConnection, "");
        }
        #endregion
        #endregion

        #region BulkCopy
        // 以传统的 SQLite 变量上限控制分块；宽表仍可按单行写入。
        private const int MaxBulkCopyVariables = 999;

        public override async Task BulkCopyAsync(DbConnection connection, DataTable dataTable, BulkCopyInfo bulkCopyInfo)
        {
            ArgumentNullException.ThrowIfNull(connection);
            ArgumentNullException.ThrowIfNull(dataTable);
            ArgumentNullException.ThrowIfNull(bulkCopyInfo);

            if (dataTable.Rows.Count == 0)
            {
                return;
            }

            this.ExcludeComputedColumnsForBulkCopy(dataTable, bulkCopyInfo);

            List<string> columnNames = dataTable.Columns.Cast<DataColumn>().Select(item => item.ColumnName).ToList();

            if (columnNames.Count == 0)
            {
                return;
            }

            string tableName = QuoteSqliteIdentifier(bulkCopyInfo.DestinationTableName);
            string columnList = string.Join(", ", columnNames.Select(QuoteSqliteIdentifier));
            CancellationToken cancellationToken = bulkCopyInfo.CancellationToken;
            int rowsPerBatch = Math.Max(1, Math.Min(bulkCopyInfo.BatchSize ?? this.DataBatchSize, MaxBulkCopyVariables / columnNames.Count));
            int commandTimeout = bulkCopyInfo.Timeout ?? Setting.CommandTimeout;

            if (connection.State == ConnectionState.Closed)
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            }

            for (int offset = 0; offset < dataTable.Rows.Count; offset += rowsPerBatch)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int rowCount = Math.Min(rowsPerBatch, dataTable.Rows.Count - offset);

                using DbCommand command = connection.CreateCommand();
                command.Transaction = bulkCopyInfo.Transaction;
                command.CommandTimeout = commandTimeout;

                var builder = new StringBuilder();
                builder.Append("INSERT INTO ").Append(tableName).Append(" (").Append(columnList).Append(") VALUES ");

                int parameterIndex = 0;

                for (int rowIndex = 0; rowIndex < rowCount; rowIndex++)
                {
                    if (rowIndex > 0)
                    {
                        builder.Append(", ");
                    }

                    builder.Append('(');

                    for (int columnIndex = 0; columnIndex < columnNames.Count; columnIndex++)
                    {
                        if (columnIndex > 0)
                        {
                            builder.Append(", ");
                        }

                        string parameterName = "@p" + parameterIndex.ToString(CultureInfo.InvariantCulture);
                        builder.Append(parameterName);

                        DbParameter parameter = command.CreateParameter();
                        parameter.ParameterName = parameterName;
                        object value = dataTable.Rows[offset + rowIndex][columnIndex];
                        parameter.Value = value ?? DBNull.Value;
                        command.Parameters.Add(parameter);

                        parameterIndex++;
                    }

                    builder.Append(')');
                }

                command.CommandText = builder.ToString();
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        private static string QuoteSqliteIdentifier(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("SQLite 批量导入的目标表名不能为空。", nameof(name));
            }

            // SQLite 的 schema 是数据库文件路径，不能作为对象名前缀；这里只引用目标表名。
            return "\"" + name.Replace("\"", "\"\"") + "\"";
        }
        #endregion

        #region Common Method
        public override bool IsLowDbVersion(string serverVersion)
        {
            return this.IsLowDbVersion(serverVersion, "3");
        }        

        public override DbConnector GetDbConnector()
        {
            return new DbConnector(new SqliteProvider(), new SqliteConnectionStringBuilder(), this.ConnectionInfo);
        }

        private List<List<string>> GetTableColumnDetails(string definition)
        {
            List<List<string>> columnDetails = new List<List<string>>();

            int firstIndex = definition.IndexOf("(");
            int lastIndex = definition.LastIndexOf(")", definition.Length - 1);

            string innerContent = definition.Substring(firstIndex + 1, lastIndex - firstIndex - 1);

            int singleQuotationCharCount = 0;
            int leftParenthesisesCount = 0;
            int rightParenthesisesCount = 0;

            StringBuilder sb = new StringBuilder();

            #region Extract Columns
            List<string> columns = new List<string>();

            for (int i = 0; i < innerContent.Length; i++)
            {
                var c = innerContent[i];

                if (c == '\'')
                {
                    singleQuotationCharCount++;
                }
                else if (c == '(')
                {
                    leftParenthesisesCount++;
                }
                else if (c == ')')
                {
                    rightParenthesisesCount++;
                }
                else if (c == ',')
                {
                    if (singleQuotationCharCount % 2 == 0 && leftParenthesisesCount == rightParenthesisesCount)
                    {
                        columns.Add(sb.ToString());
                        sb.Clear();
                        continue;
                    }
                }

                sb.Append(c);
            }

            if (sb.Length > 0)
            {
                columns.Add(sb.ToString());
            }
            #endregion

            sb.Clear();

            #region Parse Columns
            foreach (string column in columns)
            {
                singleQuotationCharCount = 0;
                leftParenthesisesCount = 0;
                rightParenthesisesCount = 0;

                List<string> columnItems = new List<string>();

                foreach (var c in column)
                {
                    if (c == '\'')
                    {
                        singleQuotationCharCount++;
                    }
                    else if (c == '(')
                    {
                        leftParenthesisesCount++;
                    }
                    else if (c == ')')
                    {
                        rightParenthesisesCount++;
                    }
                    else if (c == ' ')
                    {
                        if (singleQuotationCharCount % 2 == 0 && leftParenthesisesCount == rightParenthesisesCount)
                        {
                            string item = sb.ToString().Trim();

                            if (item.Length > 0)
                            {
                                columnItems.Add(item);
                            }

                            sb.Clear();
                            continue;
                        }
                    }

                    sb.Append(c);
                }

                if (sb.Length > 0)
                {
                    columnItems.Add(sb.ToString().Trim());
                    sb.Clear();
                }

                columnDetails.Add(columnItems);
            }
            #endregion

            sb.Clear();

            return columnDetails;
        }

        private string ExtractNameFromColumnDefintion(List<string> columnItems, DatabaseObjectType dbObjectType)
        {
            IEnumerable<int> indexes = this.FindAllIndexesInList(columnItems, "CONSTRAINT");

            if (indexes.Count() > 0)
            {
                bool matched = false;
                int index = -1;

                if (dbObjectType == DatabaseObjectType.PrimaryKey && (index = this.FindIndexInList(columnItems, "PRIMARY")) > 0)
                {
                    matched = true;
                }
                else if (dbObjectType == DatabaseObjectType.ForeignKey && (index = this.FindIndexInList(columnItems, "REFERENCES")) > 0)
                {
                    matched = true;
                }
                else if (dbObjectType == DatabaseObjectType.Constraint && (index = this.FindIndexInList(columnItems, "CHECK")) > 0)
                {
                    matched = true;
                }
                else if (dbObjectType == DatabaseObjectType.Index && (index = this.FindIndexInList(columnItems, "UNIQUE")) > 0)
                {
                    matched = true;
                }

                if (matched)
                {
                    int closestConstraintIndex = indexes.Where(item => item < index).Max();

                    return this.UnquoteIdentifierToken(this.ExtractTableChildName(columnItems, closestConstraintIndex + 1));
                }
            }

            return string.Empty;
        }

        private List<string> ExtractColumnNamesFromTableConstraint(List<string> columnItems, int startIndex)
        {
            List<string> columNames = new List<string>();

            string item = columnItems[startIndex];

            if (item.Contains("("))
            {
                int index = item.IndexOf("(");

                columNames = item.Substring(index + 1).Trim().TrimEnd(')').Split(',').Select(item => item.Trim()).ToList();
            }
            else
            {
                item = columnItems.Skip(startIndex + 1).FirstOrDefault(item => item.Trim().StartsWith("("));

                columNames = item.Trim().Trim('(', ')').Split(',').Select(item => item.Trim()).ToList();
            }

            return columNames;
        }

        private string ExtractDefinitionFromTableConstraint(List<string> columnItems, int startIndex)
        {
            string item = columnItems[startIndex];

            if (item.Contains("("))
            {
                int index = item.IndexOf("(");

                return item.Substring(index + 1);
            }
            else
            {
                return columnItems.Skip(startIndex + 1).FirstOrDefault(item => item.Trim().Length > 0);
            }
        }

        private int FindIndexInList(List<string> list, string value)
        {
            for (int i = 0; i < list.Count; i++)
            {
                string item = list[i].Trim().ToUpper();

                if (item == value || item.StartsWith($"{value}("))
                {
                    return i;
                }
            }

            return -1;
        }

        private IEnumerable<int> FindAllIndexesInList(List<string> list, string value)
        {
            for (int i = 0; i < list.Count; i++)
            {
                string item = list[i].Trim().ToUpper();

                if (item == value || item.StartsWith($"{value}("))
                {
                    yield return i;
                }
            }
        }

        private string ExtractTableChildName(List<string> items, int startIndex)
        {
            var keywords = KeywordManager.GetKeywords(this.DatabaseType);

            return items.Skip(startIndex).FirstOrDefault(item => item.Length > 0 && !keywords.Contains(item));
        }

        private string UnquoteIdentifierToken(string token)
        {
            if (string.IsNullOrEmpty(token) || token.Length < 2)
                return token;
            char first = token[0];
            char close = first == '[' ? ']' : first;
            if (first is not ('"' or '`' or '[') || token[^1] != close)
                return token;
            string inner = token.Substring(1, token.Length - 2);
            return first == '[' ? inner.Replace("]]", "]", StringComparison.Ordinal)
                : inner.Replace(new string(close, 2), close.ToString(), StringComparison.Ordinal);
        }
        #endregion

        #region Parse Column & DataType
        public override string ParseColumn(Table table, TableColumn column)
        {
            string dataType = this.ParseDataType(column);
            string requiredClause = (column.IsRequired ? "NOT NULL" : "NULL");

            if (column.IsComputed)
            {
                string generatedAlways = column.IsGeneratedAlways ? "GENERATED ALWAYS " : "";

                return $"{this.GetQuotedString(column.Name)} {dataType} {generatedAlways}AS ({column.ComputeExp}) STORED {requiredClause}";
            }
            else
            {
                string identityClause = (this.Option.TableScriptsGenerateOption.GenerateIdentity && column.IsIdentity ? $"PRIMARY KEY AUTOINCREMENT" : "");
                string defaultValueClause = this.Option.TableScriptsGenerateOption.GenerateDefaultValue && !string.IsNullOrEmpty(column.DefaultValue) && !ValueHelper.IsSequenceNextVal(column.DefaultValue) ? (" DEFAULT " + StringHelper.GetParenthesisedString(this.GetColumnDefaultValue(column))) : "";
                string scriptComment = string.IsNullOrEmpty(column.ScriptComment) ? "" : $"/*{column.ScriptComment}*/";

                return $"{this.GetQuotedString(column.Name)} {dataType} {identityClause} {requiredClause} {defaultValueClause} {scriptComment}";
            }
        }

        public override string ParseDataType(TableColumn column)
        {
            string dataLength = this.GetColumnDataLength(column);

            if (!string.IsNullOrEmpty(dataLength))
            {
                dataLength = $"({dataLength})";
            }

            string dataType = $"{column.DataType}{dataLength}";

            return dataType.Trim();
        }

        public override string GetColumnDataLength(TableColumn column)
        {
            string dataType = column.DataType;

            DataTypeInfo dataTypeInfo = this.GetDataTypeInfo(dataType);

            DataTypeSpecification dataTypeSpec = this.GetDataTypeSpecification(dataTypeInfo.DataType);

            if (dataTypeSpec != null)
            {
                string args = dataTypeSpec.Args.ToLower().Trim();

                if (string.IsNullOrEmpty(args))
                {
                    return string.Empty;
                }
                else if (args == "precision,scale")
                {
                    if (dataTypeInfo.Args != null && !dataTypeInfo.Args.Contains(","))
                    {
                        return $"{column.Precision ?? 0},{column.Scale ?? 0}";
                    }
                    else if (column.Precision.HasValue && column.Scale.HasValue)
                    {
                        return $"{column.Precision},{column.Scale}";
                    }
                }
            }

            return string.Empty;
        }
        #endregion

        #region Sql Query Clause
        protected override string GetSqlForPagination(string tableName, string columnNames, string orderColumns, string whereClause, long pageNumber, int pageSize)
        {
            var startEndRowNumber = PaginationHelper.GetStartEndRowNumber(pageNumber, pageSize);

            string orderByColumns = (!string.IsNullOrEmpty(orderColumns) ? orderColumns : this.GetDefaultOrder());

            string orderBy = !string.IsNullOrEmpty(orderByColumns) ? $" ORDER BY {orderByColumns}" : "";

            SqlBuilder sb = new SqlBuilder();

            sb.Append($@"SELECT {columnNames}
							  FROM {tableName}
                             {whereClause} 
                             {orderBy}
                             LIMIT {pageSize} OFFSET {startEndRowNumber.StartRowNumber - 1}");

            return sb.Content;
        }
        #endregion
    }
}
