using DatabaseInterpreter.Model;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace DatabaseInterpreter.Core
{
    public class PostgresScriptGenerator : DbScriptGenerator
    {
        public string NotCreateIfExistsClause { get { return this.dbInterpreter.NotCreateIfExists ? "IF NOT EXISTS" : ""; } }

        public PostgresScriptGenerator(DbInterpreter dbInterpreter) : base(dbInterpreter) { }

        #region Schema Script 

        public override ScriptBuilder GenerateSchemaScripts(SchemaInfo schemaInfo, bool overwrite = true)
        {
            ScriptBuilder sb = new ScriptBuilder();

            #region User Defined Type

            foreach (var userDefinedType in schemaInfo.UserDefinedTypes)
            {
                this.FeedbackInfo(OperationState.Begin, userDefinedType);

                sb.AppendLine(this.CreateUserDefinedType(userDefinedType));

                this.FeedbackInfo(OperationState.End, userDefinedType);
            }

            #endregion           

            #region Function           
            sb.AppendRange(this.GenerateScriptDbObjectScripts<Function>(schemaInfo.Functions));
            #endregion

            #region Sequence          
            foreach (Sequence sequence in schemaInfo.Sequences)
            {
                this.FeedbackInfo(OperationState.Begin, sequence);

                sb.AppendLine(this.CreateSequence(sequence));

                this.FeedbackInfo(OperationState.End, sequence);
            }
            #endregion

            #region Table
            foreach (Table table in schemaInfo.Tables)
            {
                this.FeedbackInfo(OperationState.Begin, table);

                IEnumerable<TableColumn> columns = schemaInfo.TableColumns.Where(item => item.Schema == table.Schema && item.TableName == table.Name).OrderBy(item => item.Order);
                TablePrimaryKey primaryKey = schemaInfo.TablePrimaryKeys.FirstOrDefault(item => item.Schema == table.Schema && item.TableName == table.Name);
                IEnumerable<TableForeignKey> foreignKeys = schemaInfo.TableForeignKeys.Where(item => item.Schema == table.Schema && item.TableName == table.Name);
                IEnumerable<TableIndex> indexes = schemaInfo.TableIndexes.Where(item => item.Schema == table.Schema && item.TableName == table.Name).OrderBy(item => item.Order);
                IEnumerable<TableConstraint> constraints = schemaInfo.TableConstraints.Where(item => item.Schema == table.Schema && item.TableName == table.Name);

                foreach (TableIndex index in indexes)
                {
                    var indexName = index.Name;

                    if (schemaInfo.Tables.Any(item => item.Schema == table.Schema && item.Name == indexName))
                    {
                        string columnNames = string.Join("_", index.Columns.Select(item => item.ColumnName));

                        index.Name = $"IX_{index.TableName}_{columnNames}";
                    }
                }

                this.AppendTableScripts(sb, table, columns, primaryKey, foreignKeys, indexes, constraints);

                this.FeedbackInfo(OperationState.End, table);
            }
            #endregion          

            #region View           
            sb.AppendRange(this.GenerateScriptDbObjectScripts<View>(schemaInfo.Views));
            #endregion

            #region Trigger           
            sb.AppendRange(this.GenerateScriptDbObjectScripts<TableTrigger>(schemaInfo.TableTriggers));
            #endregion

            #region Procedure           
            sb.AppendRange(this.GenerateScriptDbObjectScripts<Procedure>(schemaInfo.Procedures));
            #endregion

            if (this.option.ScriptOutputMode.HasFlag(GenerateScriptOutputMode.WriteToFile))
            {
                this.AppendScriptsToFile(sb.ToString(), GenerateScriptMode.Schema, overwrite);
            }

            return sb;
        }
        #endregion

        #region Data Script        

        public override async Task<string> GenerateDataScriptsAsync(SchemaInfo schemaInfo)
        {
            return await base.GenerateDataScriptsAsync(schemaInfo);
        }

        protected override bool NeedInsertParameter(TableColumn column, object value)
        {
            if (value != null)
            {
                string dataType = column.DataType.ToLower();
                if (dataType == "bytea" || dataType == "bit" || dataType == "bit varying")
                {
                    return true;
                }
            }
            return false;
        }
        #endregion

        #region Alter Table
        public override Script RenameTable(Table table, string newName)
        {
            return new AlterDbObjectScript<Table>($"ALTER TABLE {this.GetQuotedDbObjectNameWithSchema(table)} RENAME TO {this.GetQuotedString(newName)};");
        }

        public override Script SetTableComment(Table table, bool isNew = true)
        {
            return new AlterDbObjectScript<Table>($"COMMENT ON TABLE {this.GetQuotedFullTableName(table)} IS '{this.dbInterpreter.ReplaceSplitChar(this.TransferSingleQuotationString(table.Comment))}'" + this.scriptsDelimiter);
        }

        public override Script AddTableColumn(Table table, TableColumn column)
        {
            return new CreateDbObjectScript<TableColumn>($"ALTER TABLE {this.GetQuotedFullTableName(table)} ADD {this.dbInterpreter.ParseColumn(table, column)};");
        }

        public override Script RenameTableColumn(Table table, TableColumn column, string newName)
        {
            return new AlterDbObjectScript<TableColumn>($"ALTER TABLE {this.GetQuotedFullTableName(table)} RENAME {this.GetQuotedString(column.Name)} TO {this.GetQuotedString(newName)};");
        }

        public override Script AlterTableColumn(Table table, TableColumn newColumn, TableColumn oldColumn)
        {
            if (!string.IsNullOrEmpty(newColumn.ComputeExp))
            {
                string rebuild = this.DropTableColumn(oldColumn).Content;
                rebuild += $"{Environment.NewLine}{this.AddTableColumn(table, newColumn).Content}";
                return new AlterDbObjectScript<TableColumn>(rebuild);
            }

            string newDataType = this.dbInterpreter.ParseDataType(newColumn);
            string oldDataType = this.dbInterpreter.ParseDataType(oldColumn);
            string tableName = this.GetQuotedFullTableName(table);
            string columnName = this.GetQuotedString(newColumn.Name);
            string prefix = $"ALTER TABLE {tableName} ALTER COLUMN {columnName}";
            var statements = new List<string>();

            // 类型转换可能受旧默认值影响，先删除；完成类型变更后再设置新值。
            if (newDataType != oldDataType && !string.IsNullOrEmpty(oldColumn.DefaultValue))
                statements.Add($"{prefix} DROP DEFAULT");

            if (newDataType != oldDataType)
                statements.Add($"{prefix} TYPE {newDataType}");

            if (newColumn.IsNullable && !oldColumn.IsNullable)
                statements.Add($"{prefix} DROP NOT NULL");

            if (!newColumn.IsNullable && oldColumn.IsNullable)
                statements.Add($"{prefix} SET NOT NULL");

            bool defaultChanged = oldColumn.DefaultValue != newColumn.DefaultValue;
            bool restoreDroppedDefault = newDataType != oldDataType && !string.IsNullOrEmpty(oldColumn.DefaultValue)
                && oldColumn.DefaultValue == newColumn.DefaultValue;
            if (defaultChanged || restoreDroppedDefault)
            {
                if (string.IsNullOrEmpty(newColumn.DefaultValue))
                    statements.Add($"{prefix} DROP DEFAULT");
                else
                    statements.Add($"{prefix} SET DEFAULT {newColumn.DefaultValue}");
            }

            return new AlterDbObjectScript<TableColumn>(string.Join(Environment.NewLine, statements.Select(sql => sql + ";")));
        }

        public override Script SetTableColumnComment(Table table, TableColumn column, bool isNew = true)
        {
            return new AlterDbObjectScript<TableColumn>($"COMMENT ON COLUMN {this.GetQuotedFullTableChildName(column)} IS '{this.dbInterpreter.ReplaceSplitChar(this.TransferSingleQuotationString(column.Comment))}'" + this.scriptsDelimiter);
        }

        public override Script DropTableColumn(TableColumn column)
        {
            return new DropDbObjectScript<TableColumn>($"ALTER TABLE {this.GetQuotedFullTableName(column)} DROP COLUMN {this.GetQuotedString(column.Name)};");
        }

        public override Script AddPrimaryKey(TablePrimaryKey primaryKey)
        {
            string pkName = string.IsNullOrEmpty(primaryKey.Name) ? this.GetQuotedString($"PK_{primaryKey.TableName}") : this.GetQuotedString(primaryKey.Name);

            string sql =
$@"
ALTER TABLE {this.GetQuotedFullTableName(primaryKey)} ADD CONSTRAINT {pkName} PRIMARY KEY 
(
{string.Join(Environment.NewLine, primaryKey.Columns.Select(item => $"{this.GetQuotedString(item.ColumnName)},")).TrimEnd(',')}
);";

            return new Script(sql);
        }

        public override Script DropPrimaryKey(TablePrimaryKey primaryKey)
        {
            return new DropDbObjectScript<TablePrimaryKey>(this.GetDropConstraintSql(primaryKey));
        }

        public override Script AddForeignKey(TableForeignKey foreignKey)
        {
            string columnNames = string.Join(",", foreignKey.Columns.Select(item => $"{this.GetQuotedString(item.ColumnName)}"));
            string referenceColumnName = string.Join(",", foreignKey.Columns.Select(item => $"{this.GetQuotedString(item.ReferencedColumnName)}"));

            string fkName = string.IsNullOrEmpty(foreignKey.Name) ? this.GetQuotedString(this.GetTableObjectDefaultName(foreignKey)) : this.GetQuotedString(foreignKey.Name);

            StringBuilder sb = new StringBuilder();

            sb.AppendLine(
$@"
ALTER TABLE {this.GetQuotedFullTableName(foreignKey)} ADD CONSTRAINT {fkName} FOREIGN KEY ({columnNames})
REFERENCES {this.GetQuotedDbObjectNameWithSchema(foreignKey.ReferencedSchema, foreignKey.ReferencedTableName)}({referenceColumnName})");

            string updateAction = NormalizeReferentialAction(foreignKey.UpdateAction, foreignKey.UpdateCascade);
            string deleteAction = NormalizeReferentialAction(foreignKey.DeleteAction, foreignKey.DeleteCascade);

            if (updateAction != "NO ACTION")
            {
                sb.AppendLine($"ON UPDATE {updateAction}");
            }

            if (deleteAction != "NO ACTION")
            {
                sb.AppendLine($"ON DELETE {deleteAction}");
            }

            sb.Append(this.scriptsDelimiter);

            return new CreateDbObjectScript<TableForeignKey>(sb.ToString());
        }

        public override Script DropForeignKey(TableForeignKey foreignKey)
        {
            return new DropDbObjectScript<TableForeignKey>(this.GetDropConstraintSql(foreignKey));
        }

        private string GetDropConstraintSql(TableChild tableChild)
        {
            return $"ALTER TABLE {this.GetQuotedFullTableName(tableChild)} DROP CONSTRAINT {this.GetQuotedString(tableChild.Name)};";
        }

        public override Script AddIndex(TableIndex index)
        {
            var keyColumns = (index.Columns ?? new List<IndexColumn>()).Where(c => !c.IsInclude).ToList();
            var includedColumns = (index.Columns ?? new List<IndexColumn>()).Where(c => c.IsInclude).ToList();

            string columnNames = string.Join(",", keyColumns.Select(item => $"{this.GetQuotedString(item.ColumnName)}{(item.IsDesc ? " DESC" : "")}"));
            string includeClause = includedColumns.Count > 0
                ? $" INCLUDE ({string.Join(",", includedColumns.Select(item => this.GetQuotedString(item.ColumnName)))})"
                : "";

            string indexName = index.Name;

            string type = index.Type;
            IndexType indexType = IndexType.None;

            foreach (var name in Enum.GetNames(typeof(IndexType)))
            {
                if (name.ToUpper() == type?.ToUpper())
                {
                    indexType = (IndexType)Enum.Parse(typeof(IndexType), name);
                    break;
                }
            }

            if (indexType == IndexType.None || ((indexType | this.dbInterpreter.IndexType) != this.dbInterpreter.IndexType))
            {
                indexType = IndexType.BTree;
            }

            bool isUnique = type == IndexType.Unique.ToString();

            if (string.IsNullOrEmpty(indexName))
            {
                indexName = ((index.IsUnique || isUnique) ? "UX" : "IX") + "_" + index.TableName + "_" + string.Join("_", index.Columns.Select(item => item.ColumnName));
            }

            string sql = "";

            Action addNormOrUnique = () =>
            {
                if (isUnique)
                {
                    //use unique constraint, it can be used for foreign key reference.
                    sql = $"ALTER TABLE {this.GetQuotedFullTableName(index)} ADD CONSTRAINT {this.GetQuotedString(indexName)} UNIQUE ({columnNames});";
                }
                else
                {
                    sql = $"CREATE INDEX {this.GetQuotedString(indexName)} ON {this.GetQuotedFullTableName(index)}({columnNames}){includeClause};";
                }
            };

            if (indexType == IndexType.Unique)
            {
                addNormOrUnique();
            }
            else if (type != IndexType.Unique.ToString())
            {
                if ((indexType | this.dbInterpreter.IndexType) == this.dbInterpreter.IndexType)
                {
                    sql = $"CREATE INDEX {this.GetQuotedString(indexName)} ON {this.GetQuotedFullTableName(index)} USING {indexType.ToString().ToUpper()}({columnNames}){includeClause};";
                }
                else
                {
                    addNormOrUnique();
                }
            }

            return new CreateDbObjectScript<TableIndex>(sql);
        }

        public override Script DropIndex(TableIndex index)
        {
            if (index.Type == IndexType.Unique.ToString())
            {
                return new CreateDbObjectScript<TableIndex>($"ALTER TABLE IF EXISTS {this.GetQuotedFullTableName(index)} DROP CONSTRAINT  {this.GetQuotedString(index.Name)};");
            }
            else
            {
                return new DropDbObjectScript<TableIndex>($"DROP INDEX {this.GetQuotedString(index.Name)};");
            }
        }

        public override Script AddCheckConstraint(TableConstraint constraint)
        {
            string ckName = string.IsNullOrEmpty(constraint.Name) ? this.GetQuotedString($"CK_{constraint.Name}") : this.GetQuotedString(constraint.Name);

            return new CreateDbObjectScript<TableConstraint>($"ALTER TABLE IF EXISTS {this.GetQuotedFullTableName(constraint)} ADD CONSTRAINT {ckName} CHECK {constraint.Definition};");
        }

        public override Script DropCheckConstraint(TableConstraint constraint)
        {
            return new DropDbObjectScript<TableConstraint>(this.GetDropConstraintSql(constraint));
        }

        public override Script SetIdentityEnabled(TableColumn column, bool enabled)
        {
            return new Script($"ALTER TABLE {this.GetQuotedFullTableName(column)} ALTER COLUMN {this.GetQuotedString(column.Name)} {(enabled ? "ADD" : "DROP")} IDENTITY IF EXISTS");
        }

        public Script RebuildIndex(TableIndex index)
        {
            return new AlterDbObjectScript<TableIndex>($"REINDEX INDEX {this.GetQuotedDbObjectNameWithSchema(index)};");
        }

        public Script CreateTablePartition(PartitionSummary partitionSummary)
        {
            if (!string.IsNullOrWhiteSpace(partitionSummary.Expression))
            {
                return new Script($"PARTITION BY {partitionSummary.Expression};");
            }

            string type = partitionSummary.Type;

            string strType = "";

            if (type == "r")
            {
                strType = "RANGE";
            }
            else if (type == "l")
            {
                strType = "LIST";
            }
            else if (type == "h")
            {
                strType = "HASH";
            }

            string columns = string.Join(",", partitionSummary.Columns.Select(item => $"{(this.GetQuotedString(item.Name))}"));

            return new Script($"PARTITION BY {strType} ({columns});");
        }

        public Script CreateInheritedTable(PartitionInfo partitionInfo)
        {
            string script =
$@"CREATE TABLE {this.GetQuotedDbObjectNameWithSchema(partitionInfo.TableSchema, partitionInfo.TableName)} PARTITION OF {this.GetQuotedDbObjectNameWithSchema(partitionInfo.ParentTableSchema, partitionInfo.ParentTableName)}
{partitionInfo.Bound};";

            return new Script(script);
        }
        #endregion

        #region Database Operation
        public override Script CreateSchema(DatabaseSchema schema)
        {
            string script = $"CREATE SCHEMA IF NOT EXISTS {this.GetQuotedString(schema.Name)};";

            return new CreateDbObjectScript<DatabaseSchema>(script);
        }

        public override Script CreateUserDefinedType(UserDefinedType userDefinedType)
        {
            string dataTypes = string.Join(",", userDefinedType.Attributes.Select(item => $"{this.GetQuotedString(item.Name)} {this.dbInterpreter.ParseDataType(new TableColumn() { MaxLength = item.MaxLength, DataType = item.DataType, Precision = item.Precision, Scale = item.Scale })}"));

            string script = $"CREATE TYPE {this.GetQuotedString(userDefinedType.Name)} AS ({dataTypes})" + this.dbInterpreter.ScriptsDelimiter;

            return new CreateDbObjectScript<UserDefinedType>(script);
        }

        public override Script CreateSequence(Sequence sequence)
        {
            string script =
$@"CREATE SEQUENCE IF NOT EXISTS {this.GetQuotedDbObjectNameWithSchema(sequence)}
START {sequence.StartValue}
INCREMENT {sequence.Increment}
MINVALUE {(long)sequence.MinValue}
MAXVALUE {(long)sequence.MaxValue}
{(sequence.Cycled ? "CYCLE" : "")}
{(sequence.CacheSize > 0 ? $"CACHE {sequence.CacheSize}" : "")}
{(sequence.OwnedByTable == null ? "" : $"OWNED BY {this.GetQuotedString(sequence.OwnedByTable)}.{this.GetQuotedString(sequence.OwnedByColumn)}")};";

            return new CreateDbObjectScript<Sequence>(script);
        }
        public override ScriptBuilder CreateTable(Table table, IEnumerable<TableColumn> columns,
         TablePrimaryKey primaryKey,
         IEnumerable<TableForeignKey> foreignKeys,
         IEnumerable<TableIndex> indexes,
         IEnumerable<TableConstraint> constraints)
        {
            bool isLowDbVersion = this.dbInterpreter.IsLowDbVersion();

            ScriptBuilder sb = new ScriptBuilder();

            string tableName = table.Name;
            string quotedTableName = this.GetQuotedFullTableName(table);
            bool isInheritedPartitionTable = table.ExtraInfo?.IsInheritedPartition == true;
            PartitionSummary partitionSummary = table.ExtraInfo?.PartitionSummary;
            PartitionInfo partitionInfo = table.ExtraInfo?.PartitionInfo;

            #region Create Table

            string option = this.GetCreateTableOption();

            StringBuilder sbCreateTable = new StringBuilder();

            string tableScript = "";

            if (!isInheritedPartitionTable)
            {
                tableScript = $@"
CREATE TABLE {this.NotCreateIfExistsClause} {quotedTableName}(
{string.Join("," + Environment.NewLine, columns.Select(item => this.dbInterpreter.ParseColumn(table, item))).TrimEnd(',')}
){((isLowDbVersion || partitionSummary != null || partitionInfo != null) ? "" : option)}";
            }
            else
            {
                tableScript = this.CreateInheritedTable(partitionInfo).Content;
            }

            sbCreateTable.AppendLine(tableScript);

            if (!isInheritedPartitionTable && partitionSummary != null)
            {
                sbCreateTable.AppendLine(this.CreateTablePartition(partitionSummary).Content.TrimEnd(';', ' '));
            }

            sb.AppendLine(new CreateDbObjectScript<Table>(sbCreateTable.ToString().TrimEnd('\r', '\n', ';') + ";"));

            #endregion

            sb.AppendLine();

            #region Comment
            if (this.option.TableScriptsGenerateOption.GenerateComment)
            {
                if (!string.IsNullOrEmpty(table.Comment))
                {
                    sb.AppendLine(this.SetTableComment(table));
                }

                foreach (TableColumn column in columns.Where(item => !string.IsNullOrEmpty(item.Comment)))
                {
                    sb.AppendLine(this.SetTableColumnComment(table, column, true));
                }
            }
            #endregion

            #region Primary Key
            if (this.option.TableScriptsGenerateOption.GeneratePrimaryKey && primaryKey != null)
            {
                sb.AppendLine(this.AddPrimaryKey(primaryKey));
            }
            #endregion

            #region Foreign Key
            if (this.option.TableScriptsGenerateOption.GenerateForeignKey && foreignKeys != null)
            {
                foreach (TableForeignKey foreignKey in foreignKeys)
                {
                    sb.AppendLine(this.AddForeignKey(foreignKey));
                }
            }
            #endregion

            #region Index
            if (this.option.TableScriptsGenerateOption.GenerateIndex && indexes != null)
            {
                List<string> indexColumns = new List<string>();

                foreach (TableIndex index in indexes)
                {
                    string columnNames = string.Join(",", index.Columns.OrderBy(item => item.ColumnName).Select(item => item.ColumnName));

                    //Avoid duplicated indexes for one index.
                    if (indexColumns.Contains(columnNames))
                    {
                        continue;
                    }

                    sb.AppendLine(this.AddIndex(index));

                    if (!indexColumns.Contains(columnNames))
                    {
                        indexColumns.Add(columnNames);
                    }
                }
            }
            #endregion

            #region Constraint
            if (this.option.TableScriptsGenerateOption.GenerateConstraint && constraints != null)
            {
                foreach (TableConstraint constraint in constraints)
                {
                    sb.AppendLine(this.AddCheckConstraint(constraint));
                }
            }
            #endregion

            return sb;
        }
        public override Script DropUserDefinedType(UserDefinedType userDefinedType)
        {
            return new DropDbObjectScript<UserDefinedType>(this.GetDropSql(nameof(DatabaseObjectType.Type), userDefinedType));
        }

        public override Script DropSequence(Sequence sequence)
        {
            return new DropDbObjectScript<Sequence>(this.GetDropSql(nameof(DatabaseObjectType.Sequence), sequence));
        }

        public override Script DropTable(Table table)
        {
            return new DropDbObjectScript<Table>(this.GetDropSql(nameof(DatabaseObjectType.Table), table));
        }

        public override Script DropView(View view)
        {
            return new DropDbObjectScript<View>(this.GetDropSql(nameof(DatabaseObjectType.View), view));
        }

        public override Script DropTrigger(TableTrigger trigger)
        {
            return new DropDbObjectScript<View>(this.GetDropSql(nameof(DatabaseObjectType.Trigger), trigger));
        }

        public override Script DropFunction(Function function)
        {
            return new DropDbObjectScript<Function>(this.GetDropSql(nameof(DatabaseObjectType.Function), function));
        }

        public override Script DropProcedure(Procedure procedure)
        {
            return new DropDbObjectScript<Procedure>(this.GetDropSql(nameof(DatabaseObjectType.Procedure), procedure));
        }

        private string GetDropSql(string typeName, DatabaseObject dbObject)
        {
            if (this.dbInterpreter.Option.RestrictSchemaSyncDrops)
            {
                string name = this.GetQuotedDbObjectNameWithSchema(dbObject);
                if (dbObject is TableTrigger trigger)
                {
                    if (string.IsNullOrEmpty(trigger.TableName)) throw new NotSupportedException("缺少触发器所属表。");
                    name = this.GetQuotedString(trigger.Name) + " ON " + this.GetQuotedDbObjectNameWithSchema(trigger.Schema, trigger.TableName);
                }
                if (dbObject is Function or Procedure)
                {
                    var signature = ((ScriptDbObject)dbObject).IdentitySignature;
                    if (signature == null) throw new NotSupportedException("缺少例程签名，无法安全定位要删除的重载。");
                    name += "(" + signature + ")";
                }
                return $"DROP {typeName.ToUpperInvariant()} IF EXISTS {name} RESTRICT;";
            }
            string cascadeOption = (typeName == nameof(Table) || typeName == nameof(View) || typeName == nameof(Function)
                || typeName == nameof(Procedure)) ? " CASCADE" : "";

            return $"DROP {typeName.ToUpper()} IF EXISTS {this.GetQuotedDbObjectNameWithSchema(dbObject)}{cascadeOption};";
        }

        public override IEnumerable<Script> SetConstrainsEnabled(bool enabled)
        {
            List<string> sqls = new List<string>() { this.GetSqlForEnableTrigger(enabled) };
            List<string> cmds = new List<string>();

            using (DbConnection dbConnection = this.dbInterpreter.CreateConnection())
            {
                foreach (string sql in sqls)
                {
                    IDataReader reader = this.dbInterpreter.GetDataReader(dbConnection, sql);

                    while (reader.Read())
                    {
                        string cmd = reader[0].ToString();
                        cmds.Add(cmd);
                    }
                }

                foreach (string cmd in cmds)
                {
                    yield return new Script(cmd);
                }
            }

            yield return new Script(this.GetSqlForEnableConstraints(enabled));
        }

        private string GetSqlForEnableConstraints(bool enabled)
        {
            return $"SET session_replication_role = {(enabled ? "default" : "replica")};";
        }

        private string GetSqlForEnableTrigger(bool enabled)
        {
            return $@"SELECT CONCAT('ALTER TABLE ',event_object_schema,'.""',event_object_table,'"" {(enabled ? "ENABLE" : "DISABLE")} TRIGGER ALL;')
                      FROM information_schema.triggers
                      WHERE UPPER(trigger_catalog)= UPPER('{this.dbInterpreter.ConnectionInfo.Database}')";
        }
        #endregion
    }
}
