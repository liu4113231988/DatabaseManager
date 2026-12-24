using DatabaseInterpreter.Geometry;
using DatabaseInterpreter.Model;
using DatabaseInterpreter.Utility;
using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PgGeom = NetTopologySuite.Geometries;

namespace DatabaseInterpreter.Core
{
    public abstract class DbInterpreter
    {
        #region Field & Property       
        private IObserver<FeedbackInfo> observer;
        protected DbConnector dbConnector;

        public string ServerVersion => this.ConnectionInfo?.ServerVersion;
        public readonly DateTime MinDateTime = new DateTime(1970, 1, 1);
        public const string RowNumberColumnName = "_ROWNUMBER";
        public virtual string UnicodeLeadingFlag { get; } = "N";
        public virtual string STR_CONCAT_CHARS { get; }
        public virtual string ScriptsDelimiter => ";";
        public abstract string CommentString { get; }
        public bool ShowBuiltinDatabase => this.Option.IncludeBuiltinDatabases ?? Setting.ShowBuiltinDatabase;
        public DbObjectNameMode DbObjectNameMode => Setting.DbObjectNameMode;
        public int DataBatchSize => Setting.DataBatchSize;
        public bool NotCreateIfExists => Setting.NotCreateIfExists;
        public abstract string CommandParameterChar { get; }
        public abstract bool SupportQuotationChar { get; }
        public virtual char? QuotationLeftChar { get; } = default(char?);
        public virtual char? QuotationRightChar { get; } = default(char?);
        public virtual IndexType IndexType => IndexType.Normal;
        public abstract DatabaseObjectType SupportDbObjectType { get; }
        public abstract DatabaseType DatabaseType { get; }
        public abstract string DefaultDataType { get; }
        public abstract string DefaultSchema { get; }
        public abstract bool SupportBulkCopy { get; }
        public abstract bool SupportNchar { get; }
        public abstract bool SupportTruncateTable { get; }
        public abstract bool CanInsertIdentityByDefault { get; }
        public abstract string StringLengthFunctionName { get; }
        public abstract string StringCheckNullFunctionName { get; }
        public virtual List<string> BuiltinDatabases { get; } = new List<string>();
        public static DbInterpreterSetting Setting = new DbInterpreterSetting();
        public DbInterpreterOption Option { get; set; } = new DbInterpreterOption();
        public ConnectionInfo ConnectionInfo { get; protected set; }

        public delegate Task DataReadHandler(TableDataReadInfo tableDataReadInfo);
        public event DataReadHandler OnDataRead;

        #endregion

        #region Constructor     

        public DbInterpreter(ConnectionInfo connectionInfo, DbInterpreterOption option)
        {
            this.ConnectionInfo = connectionInfo;
            this.Option = option;
        }
        #endregion     

        #region Schema Informatioin
        #region Database
        public abstract Task<List<Database>> GetDatabasesAsync();
        #endregion

        #region Database Schema
        public abstract Task<List<DatabaseSchema>> GetDatabaseSchemasAsync();
        public abstract Task<List<DatabaseSchema>> GetDatabaseSchemasAsync(DbConnection dbConnection);
        #endregion

        #region User Defined Type     
        public abstract Task<List<UserDefinedTypeAttribute>> GetUserDefinedTypeAttributesAsync(SchemaInfoFilter filter = null);
        public abstract Task<List<UserDefinedTypeAttribute>> GetUserDefinedTypeAttributesAsync(DbConnection dbConnection, SchemaInfoFilter filter = null);

        public virtual async Task<List<UserDefinedType>> GetUserDefinedTypesAsync(SchemaInfoFilter filter = null)
        {
            List<UserDefinedTypeAttribute> attributes = await this.GetUserDefinedTypeAttributesAsync(filter);
            return SchemaInfoHelper.GetUserDefinedTypes(attributes);
        }
        public virtual async Task<List<UserDefinedType>> GetUserDefinedTypesAsync(DbConnection dbConnection, SchemaInfoFilter filter = null)
        {
            List<UserDefinedTypeAttribute> attributes = await this.GetUserDefinedTypeAttributesAsync(dbConnection, filter);
            return SchemaInfoHelper.GetUserDefinedTypes(attributes);
        }
        #endregion

        #region Sequence     
        public abstract Task<List<Sequence>> GetSequencesAsync(SchemaInfoFilter filter = null);
        public abstract Task<List<Sequence>> GetSequencesAsync(DbConnection dbConnection, SchemaInfoFilter filter = null);

        #endregion

        #region Function        
        public abstract Task<List<Function>> GetFunctionsAsync(SchemaInfoFilter filter = null);
        public abstract Task<List<Function>> GetFunctionsAsync(DbConnection dbConnection, SchemaInfoFilter filter = null);
        #endregion

        #region Table      
        public abstract Task<List<Table>> GetTablesAsync(SchemaInfoFilter filter = null);
        public abstract Task<List<Table>> GetTablesAsync(DbConnection dbConnection, SchemaInfoFilter filter = null);
        #endregion

        #region Table Column
        public abstract Task<List<TableColumn>> GetTableColumnsAsync(SchemaInfoFilter filter = null);
        public abstract Task<List<TableColumn>> GetTableColumnsAsync(DbConnection dbConnection, SchemaInfoFilter filter = null);
        #endregion

        #region Table Primary Key
        public abstract Task<List<TablePrimaryKeyItem>> GetTablePrimaryKeyItemsAsync(SchemaInfoFilter filter = null);
        public abstract Task<List<TablePrimaryKeyItem>> GetTablePrimaryKeyItemsAsync(DbConnection dbConnection, SchemaInfoFilter filter = null);

        public virtual async Task<List<TablePrimaryKey>> GetTablePrimaryKeysAsync(SchemaInfoFilter filter = null)
        {
            List<TablePrimaryKeyItem> primaryKeyItems = await this.GetTablePrimaryKeyItemsAsync(filter);
            return SchemaInfoHelper.GetTablePrimaryKeys(primaryKeyItems);
        }

        public virtual async Task<List<TablePrimaryKey>> GetTablePrimaryKeysAsync(DbConnection dbConnection, SchemaInfoFilter filter = null)
        {
            List<TablePrimaryKeyItem> primaryKeyItems = await this.GetTablePrimaryKeyItemsAsync(dbConnection, filter);
            return SchemaInfoHelper.GetTablePrimaryKeys(primaryKeyItems);
        }
        #endregion

        #region Table Foreign Key       
        public abstract Task<List<TableForeignKeyItem>> GetTableForeignKeyItemsAsync(SchemaInfoFilter filter = null, bool isFilterForReferenced = false);
        public abstract Task<List<TableForeignKeyItem>> GetTableForeignKeyItemsAsync(DbConnection dbConnection, SchemaInfoFilter filter = null, bool isFilterForReferenced = false);

        public virtual async Task<List<TableForeignKey>> GetTableForeignKeysAsync(SchemaInfoFilter filter = null, bool isFilterForReferenced = false)
        {
            List<TableForeignKeyItem> foreignKeyItems = await this.GetTableForeignKeyItemsAsync(filter, isFilterForReferenced);
            return SchemaInfoHelper.GetTableForeignKeys(foreignKeyItems);
        }

        public virtual async Task<List<TableForeignKey>> GetTableForeignKeysAsync(DbConnection dbConnection, SchemaInfoFilter filter = null, bool isFilterForReferenced = false)
        {
            List<TableForeignKeyItem> foreignKeyItems = await this.GetTableForeignKeyItemsAsync(dbConnection, filter, isFilterForReferenced);
            return SchemaInfoHelper.GetTableForeignKeys(foreignKeyItems);
        }
        #endregion

        #region Table Index
        public abstract Task<List<TableIndexItem>> GetTableIndexItemsAsync(SchemaInfoFilter filter = null, bool includePrimaryKey = false);
        public abstract Task<List<TableIndexItem>> GetTableIndexItemsAsync(DbConnection dbConnection, SchemaInfoFilter filter = null, bool includePrimaryKey = false);

        public virtual async Task<List<TableIndex>> GetTableIndexesAsync(SchemaInfoFilter filter = null, bool includePrimaryKey = false)
        {
            List<TableIndexItem> indexItems = await this.GetTableIndexItemsAsync(filter, includePrimaryKey);
            return SchemaInfoHelper.GetTableIndexes(indexItems);
        }

        public virtual async Task<List<TableIndex>> GetTableIndexesAsync(DbConnection dbConnection, SchemaInfoFilter filter = null, bool includePrimaryKey = false)
        {
            List<TableIndexItem> indexItems = await this.GetTableIndexItemsAsync(dbConnection, filter, includePrimaryKey);
            return SchemaInfoHelper.GetTableIndexes(indexItems);
        }
        #endregion

        #region Table Trigger        
        public abstract Task<List<TableTrigger>> GetTableTriggersAsync(SchemaInfoFilter filter = null);
        public abstract Task<List<TableTrigger>> GetTableTriggersAsync(DbConnection dbConnection, SchemaInfoFilter filter = null);
        #endregion

        #region Table Constraint
        public abstract Task<List<TableConstraint>> GetTableConstraintsAsync(SchemaInfoFilter filter = null);
        public abstract Task<List<TableConstraint>> GetTableConstraintsAsync(DbConnection dbConnection, SchemaInfoFilter filter = null);

        #endregion

        #region View        
        public abstract Task<List<View>> GetViewsAsync(SchemaInfoFilter filter = null);
        public abstract Task<List<View>> GetViewsAsync(DbConnection dbConnection, SchemaInfoFilter filter = null);
        #endregion     

        #region Procedure        
        public abstract Task<List<Procedure>> GetProceduresAsync(SchemaInfoFilter filter = null);
        public abstract Task<List<Procedure>> GetProceduresAsync(DbConnection dbConnection, SchemaInfoFilter filter = null);
        #endregion

        #region Routine Parameter        
        public abstract Task<List<RoutineParameter>> GetFunctionParametersAsync(SchemaInfoFilter filter = null);
        public abstract Task<List<RoutineParameter>> GetFunctionParametersAsync(DbConnection dbConnection, SchemaInfoFilter filter = null);

        public abstract Task<List<RoutineParameter>> GetProcedureParametersAsync(SchemaInfoFilter filter = null);
        public abstract Task<List<RoutineParameter>> GetProcedureParametersAsync(DbConnection dbConnection, SchemaInfoFilter filter = null);
        #endregion

        #region SchemaInfo
        protected Task<List<T>> GetDbObjectsAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] T>(string sql) where T : DatabaseObject, new()
            => this.GetDbObjectsAsync<T>(sql, null);

        protected async Task<List<T>> GetDbObjectsAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] T>(string sql, Func<DbDataReader, T> map) where T : DatabaseObject, new()
        {
            if (!string.IsNullOrEmpty(sql))
            {
                using (DbConnection dbConnection = this.CreateConnection())
                {
                    return await this.GetDbObjectsAsync(dbConnection, sql, map);
                }
            }

            return new List<T>();
        }

        protected Task<List<T>> GetDbObjectsAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] T>(DbConnection dbConnection, string sql) where T : DatabaseObject, new()
            => this.GetDbObjectsAsync<T>(dbConnection, sql, null);

        protected async Task<List<T>> GetDbObjectsAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] T>(DbConnection dbConnection, string sql, Func<DbDataReader, T> map) where T : DatabaseObject, new()
        {
            List<T> objects = new List<T>();

            if (!string.IsNullOrEmpty(sql))
            {
                try
                {
                    await this.OpenConnectionAsync(dbConnection);

                    objects = map is null
                        ? await DbRowMapper.ReadObjectsAsync<T>(dbConnection, sql, cancellationToken: this.Option.MetadataCancellationToken, commandTimeoutSeconds: this.Option.MetadataCommandTimeoutSeconds)
                        : await ReadMappedObjectsAsync(dbConnection, sql, map);

                    bool isAllOrdersIsZero = !objects.Any(item => item.Order != 0);

                    if (isAllOrdersIsZero)
                    {
                        int i = 1;

                        objects.ForEach(item =>
                        {
                            item.Order = i++;
                        });
                    }
                }
                catch (Exception ex)
                {
                    this.FeedbackError(ExceptionHelper.GetExceptionDetails(ex));

                    if (this.Option.ThrowExceptionWhenErrorOccurs)
                    {
                        throw;
                    }
                }
            }

            this.FeedbackInfo($"Got {objects.Count} {StringHelper.GetFriendlyTypeName(typeof(T).Name).ToLower()}(s).");

            return objects;
        }

        private async Task<List<T>> ReadMappedObjectsAsync<T>(DbConnection connection, string sql, Func<DbDataReader, T> map)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            if (this.Option.MetadataCommandTimeoutSeconds.HasValue) command.CommandTimeout = this.Option.MetadataCommandTimeoutSeconds.Value;
            using var reader = await command.ExecuteReaderAsync(this.Option.MetadataCancellationToken);
            var objects = new List<T>();
            while (await reader.ReadAsync(this.Option.MetadataCancellationToken))
            {
                objects.Add(map(reader));
            }

            return objects;
        }

        public virtual async Task<SchemaInfo> GetSchemaInfoAsync(SchemaInfoFilter filter = null)
        {
            bool noFilter = false;

            if (filter == null)
            {
                noFilter = true;
                filter = new SchemaInfoFilter();               
            }

            this.FeedbackInfo("Getting schema info...");

            DatabaseObjectType dbObjectType = filter.DatabaseObjectType;

            SchemaInfo schemaInfo = new SchemaInfo();

            using (DbConnection connection = this.CreateConnection())
            {
                if (noFilter || this.NeedFetchObjects(DatabaseObjectType.Type, filter.UserDefinedTypeNames, filter))
                {
                    schemaInfo.UserDefinedTypes = await this.GetUserDefinedTypesAsync(connection, filter);
                }

                if (noFilter || this.NeedFetchObjects(DatabaseObjectType.Sequence, filter.SequenceNames, filter))
                {
                    schemaInfo.Sequences = await this.GetSequencesAsync(connection, filter);
                }

                if (noFilter || this.NeedFetchObjects(DatabaseObjectType.Function, filter.FunctionNames, filter))
                {
                    schemaInfo.Functions = await this.GetFunctionsAsync(connection, filter);
                }

                if (noFilter || this.NeedFetchObjects(DatabaseObjectType.Table, filter.TableNames, filter))
                {
                    schemaInfo.Tables = await this.GetTablesAsync(connection, filter);
                }

                if (noFilter || this.NeedFetchObjects(DatabaseObjectType.View, filter.ViewNames, filter))
                {
                    schemaInfo.Views = await this.GetViewsAsync(connection, filter);
                }

                if (noFilter || this.NeedFetchObjects(DatabaseObjectType.Procedure, filter.ProcedureNames, filter))
                {
                    schemaInfo.Procedures = await this.GetProceduresAsync(connection, filter);
                }

                if (noFilter || this.NeedFetchTableObjects(DatabaseObjectType.Column, filter, null))
                {
                    schemaInfo.TableColumns = await this.GetTableColumnsAsync(connection, filter);
                }

                if (noFilter || this.NeedFetchTableObjects(DatabaseObjectType.PrimaryKey, filter, null))
                {
                    schemaInfo.TablePrimaryKeys = await this.GetTablePrimaryKeysAsync(connection, filter);
                }

                if (noFilter || (this.Option.SortObjectsByReference && schemaInfo.Tables.Count > 1) || this.NeedFetchTableObjects(DatabaseObjectType.ForeignKey, filter, null))
                {
                    schemaInfo.TableForeignKeys = await this.GetTableForeignKeysAsync(connection, filter);
                }

                if (noFilter || this.NeedFetchTableObjects(DatabaseObjectType.Index, filter, null))
                {
                    schemaInfo.TableIndexes = await this.GetTableIndexesAsync(connection, filter, this.Option.IncludePrimaryKeyWhenGetTableIndex);
                }

                if (noFilter || this.NeedFetchTableObjects(DatabaseObjectType.Constraint, filter, null))
                {
                    schemaInfo.TableConstraints = await this.GetTableConstraintsAsync(connection, filter);
                }

                if (noFilter || this.NeedFetchTableObjects(DatabaseObjectType.Trigger, filter, filter.TableTriggerNames))
                {
                    schemaInfo.TableTriggers = await this.GetTableTriggersAsync(connection, filter);
                }
            }

            if (this.Option.SortObjectsByReference)
            {
                if (schemaInfo.Tables.Count > 1)
                {
                    schemaInfo.Tables = await TableReferenceHelper.ResortTables(schemaInfo.Tables, schemaInfo.TableForeignKeys, this);
                }

                DbObjectHelper.Resort(schemaInfo.Views);
                DbObjectHelper.Resort(schemaInfo.Functions);
                DbObjectHelper.Resort(schemaInfo.Procedures);
            }

            this.FeedbackInfo("End get schema info.");

            return schemaInfo;
        }

        private bool NeedFetchTableObjects(DatabaseObjectType currentObjectType, SchemaInfoFilter filter, string[] childrenNames)
        {
            var filterNames = (filter.TableNames ?? Enumerable.Empty<string>()).Union(childrenNames ?? Enumerable.Empty<string>());

            return this.Option.GetTableAllObjects || this.NeedFetchObjects(currentObjectType, filterNames, filter);
        }

        private bool NeedFetchObjects(DatabaseObjectType currentObjectType, IEnumerable<string> names, SchemaInfoFilter filter)
        {
            bool hasName = names != null && names.Any();

            if (filter.Strict)
            {
                return hasName && filter.DatabaseObjectType.HasFlag(currentObjectType);
            }
            else
            {
                return hasName || filter.DatabaseObjectType.HasFlag(currentObjectType);
            }
        }
        #endregion

        #region Partition
        public abstract Task<List<Table>> GetPartitionedTables(SchemaInfoFilter filter);
        public abstract Task<List<Table>> GetPartitionedTables(DbConnection dbConnection, SchemaInfoFilter filter);

        public virtual async Task<bool> IsPartitionedTable(Table table)
        {
            return await this.IsPartitionedTable(this.CreateConnection(), table);
        }

        public virtual async Task<bool> IsPartitionedTable(DbConnection dbConnection, Table table)
        {
            SchemaInfoFilter filter = new SchemaInfoFilter() { Schema = table.Schema, TableNames = [table.Name] };

            var tables = await this.GetPartitionedTables(dbConnection, filter);

            return tables.Count > 0;
        }
        #endregion
        #endregion

        #region Dependency
        public abstract Task<List<ViewTableUsage>> GetViewTableUsages(SchemaInfoFilter filter, bool isFilterForReferenced = false);
        public abstract Task<List<ViewTableUsage>> GetViewTableUsages(DbConnection dbConnection, SchemaInfoFilter filter, bool isFilterForReferenced = false);
        public abstract Task<List<ViewColumnUsage>> GetViewColumnUsages(SchemaInfoFilter filter);
        public abstract Task<List<ViewColumnUsage>> GetViewColumnUsages(DbConnection dbConnection, SchemaInfoFilter filter);
        public abstract Task<List<RoutineScriptUsage>> GetRoutineScriptUsages(SchemaInfoFilter filter, bool isFilterForReferenced = false, bool includeViewTableUsages = false);
        public abstract Task<List<RoutineScriptUsage>> GetRoutineScriptUsages(DbConnection dbConnection, SchemaInfoFilter filter, bool isFilterForReferenced = false, bool includeViewTableUsages = false);

        protected async Task<List<T>> GetDbObjectUsagesAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] T>(string sql) where T : DbObjectUsage, new()
        {
            if (!string.IsNullOrEmpty(sql))
            {
                using (DbConnection dbConnection = this.CreateConnection())
                {
                    return await this.GetDbObjectUsagesAsync<T>(dbConnection, sql);
                }
            }

            return new List<T>();
        }

        protected async Task<List<T>> GetDbObjectUsagesAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] T>(DbConnection dbConnection, string sql) where T : DbObjectUsage, new()
        {
            List<T> objects = new List<T>();

            if (!string.IsNullOrEmpty(sql))
            {
                try
                {
                    await this.OpenConnectionAsync(dbConnection);

                    objects = await DbRowMapper.ReadObjectsAsync<T>(dbConnection, sql);
                }
                catch (Exception ex)
                {
                    this.FeedbackError(ExceptionHelper.GetExceptionDetails(ex));

                    if (this.Option.ThrowExceptionWhenErrorOccurs)
                    {
                        throw;
                    }
                }
            }

            this.FeedbackInfo($"Got {objects.Count} {StringHelper.GetFriendlyTypeName(typeof(T).Name).ToLower()}(s).");

            return objects;
        }
        #endregion

        #region Database Operation

        public abstract DbConnector GetDbConnector();

        public DbConnection CreateConnection()
        {
            DbConnection dbConnection = this.dbConnector.CreateConnection();

            if (this.Option.RequireInfoMessage)
            {
                this.SubscribeInfoMessage(dbConnection);
            }

            string serverVersion = this.ServerVersion;
            bool needCheckServerVersion = this.ConnectionInfo?.NeedCheckServerVersion == true;

            if (needCheckServerVersion && string.IsNullOrEmpty(serverVersion) && this.ConnectionInfo != null)
            {
                try
                {
                    dbConnection.Open();

                    this.ConnectionInfo.ServerVersion = dbConnection.ServerVersion;

                    dbConnection.Close();
                }
                catch (Exception)
                {

                }
            }

            return dbConnection;
        }

        public async Task OpenConnectionAsync(DbConnection connection)
        {
            if (connection.State == ConnectionState.Closed)
            {
                try
                {
                    await connection.OpenAsync(this.Option.MetadataCancellationToken);
                }
                catch (SqlException ex) when (this.Option.AllowSqlServerDefaultDatabaseFallback && ex.Number == 4060 && connection is SqlConnection)
                {
                    var sqlConnection = (SqlConnection)connection;
                    var builder = new SqlConnectionStringBuilder(sqlConnection.ConnectionString)
                    {
                        InitialCatalog = string.Empty
                    };
                    sqlConnection.ConnectionString = builder.ConnectionString;
                    await sqlConnection.OpenAsync(this.Option.MetadataCancellationToken);
                }
            }
        }

        private void OpenConnection(DbConnection connection)
        {
            if (connection.State == ConnectionState.Closed)
            {
                try
                {
                    connection.Open();
                }
                catch (SqlException ex) when (this.Option.AllowSqlServerDefaultDatabaseFallback && ex.Number == 4060 && connection is SqlConnection)
                {
                    var sqlConnection = (SqlConnection)connection;
                    sqlConnection.ConnectionString = new SqlConnectionStringBuilder(sqlConnection.ConnectionString)
                    {
                        InitialCatalog = string.Empty
                    }.ConnectionString;
                    sqlConnection.Open();
                }
            }
        }

        public Task<ExecuteResult> ExecuteNonQueryAsync(string sql)
        {
            return this.InternalExecuteNonQuery(this.CreateConnection(), new CommandInfo() { CommandText = sql });
        }

        public Task<ExecuteResult> ExecuteNonQueryAsync(CommandInfo commandInfo)
        {
            return this.InternalExecuteNonQuery(this.CreateConnection(), commandInfo, true);
        }

        public Task<ExecuteResult> ExecuteNonQueryAsync(DbConnection dbConnection, string sql, bool disposeConnection = false)
        {
            return this.InternalExecuteNonQuery(dbConnection, new CommandInfo() { CommandText = sql }, disposeConnection);
        }

        public Task<ExecuteResult> ExecuteNonQueryAsync(DbConnection dbConnection, CommandInfo commandInfo)
        {
            return this.InternalExecuteNonQuery(dbConnection, commandInfo, false);
        }

        protected async Task<ExecuteResult> InternalExecuteNonQuery(DbConnection dbConnection, CommandInfo commandInfo, bool disposeConnection = true)
        {
            int numberOfRowsAffected = 0;
            bool hasError = false;
            string message = null;
            bool transactionRollbacked = false;

            using DbCommand command = dbConnection.CreateCommand();
            command.CommandType = commandInfo.CommandType;
            command.CommandText = commandInfo.CommandText;
            command.CommandTimeout = commandInfo.CommandTimeoutSeconds ?? Setting.CommandTimeout;

            if (this.Option.RequireInfoMessage)
            {
                this.SubscribeInfoMessage(command);
            }

            if (commandInfo.Transaction != null)
            {
                command.Transaction = commandInfo.Transaction;
            }

            if (commandInfo.Parameters != null)
            {
                foreach (var kp in commandInfo.Parameters)
                {
                    DbParameter dbParameter = command.CreateParameter();
                    dbParameter.ParameterName = kp.Key;
                    dbParameter.Value = kp.Value;

                    command.Parameters.Add(dbParameter);
                }
            }

            Action<Exception> handleError = (ex) =>
            {
                hasError = true;

                if (!commandInfo.ContinueWhenErrorOccurs)
                {
                    if (dbConnection.State == ConnectionState.Open && command.Transaction != null)
                    {
                        command.Transaction.Rollback();
                        transactionRollbacked = true;
                    }
                }

                message = ExceptionHelper.GetExceptionDetails(ex);

                bool hasThrownException = false;

                if (this.Option.ThrowExceptionWhenErrorOccurs && !commandInfo.ContinueWhenErrorOccurs)
                {
                    hasThrownException = true;
                    throw new DbCommandException(ex) { HasRollbackedTransaction = transactionRollbacked };
                }

                if (!hasThrownException)
                {
                    this.FeedbackError(message, commandInfo.ContinueWhenErrorOccurs);
                }
            };

            Func<Task> exec = async () =>
            {
                bool isClosed = dbConnection.State == ConnectionState.Closed;

                try
                {
                    if (isClosed)
                    {
                        await dbConnection.OpenAsync(commandInfo.CancellationToken).ConfigureAwait(false);
                    }

                    numberOfRowsAffected = await command.ExecuteNonQueryAsync(commandInfo.CancellationToken).ConfigureAwait(false);
                }
                catch (AggregateException ae)
                {
                    bool found = false;

                    foreach (var iex in ae.InnerExceptions)
                    {
                        if (iex is OperationCanceledException)
                        {
                            found = true;
                            this.Feedback(FeedbackInfoType.Info, "Operation has been cancelled.");
                            break;
                        }

                        if (found)
                        {
                            break;
                        }
                    }

                    handleError(ae);
                }
                catch (Exception ex)
                {
                    handleError(ex);
                }
                finally
                {
                    if (disposeConnection && isClosed && dbConnection != null && dbConnection.State != ConnectionState.Closed)
                    {
                        dbConnection.Close();
                    }
                }
            };

            if (disposeConnection)
            {
                using (dbConnection)
                {
                    await exec();
                }
            }
            else
            {
                await exec();
            }

            return new ExecuteResult() { NumberOfRowsAffected = numberOfRowsAffected, HasError = hasError, Message = message, TransactionRollbacked = transactionRollbacked };
        }

        public abstract Task BulkCopyAsync(DbConnection connection, DataTable dataTable, BulkCopyInfo bulkCopyInfo);

        public virtual Task<long> GetTableRecordCountAsync(DbConnection connection, Table table, string whereClause = "")
        {
            return this.GetRecordCount(table as DatabaseObject, connection, whereClause);
        }

        private Task<long> GetRecordCount(DatabaseObject dbObject, DbConnection connection, string whereClause = "")
        {
            string where = string.IsNullOrEmpty(whereClause) ? "" : $" {whereClause}";

            string sql = $"SELECT COUNT(1) FROM {this.GetQuotedDbObjectNameWithSchema(dbObject)}{where}";

            return this.GetTableRecordCountAsync(connection, sql);
        }

        protected async Task<long> GetTableRecordCountAsync(DbConnection connection, string sql)
        {
            object value = await DbRowMapper.ReadScalarAsync(connection, sql, this.OpenConnectionAsync);

            return value is null ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }

        public object GetScalar(string sql)
        {
            return this.GetScalar(this.CreateConnection(), sql);
        }

        public object GetScalar(DbConnection dbConnection, string sql)
        {
            using (DbCommand command = DbRowMapper.CreateCommand(dbConnection, sql, null))
            {
                this.Option.MetadataCancellationToken.ThrowIfCancellationRequested();
                if(this.Option.MetadataCommandTimeoutSeconds.HasValue)command.CommandTimeout=this.Option.MetadataCommandTimeoutSeconds.Value;
                this.OpenConnection(dbConnection);
                this.Option.MetadataCancellationToken.ThrowIfCancellationRequested();
                return ReadScalarValue(command.ExecuteReader());
            }
        }

        public async Task<object> GetScalarAsync(string sql)
        {
            return await this.GetScalarAsync(this.CreateConnection(), sql);
        }

        public async Task<object> GetScalarAsync(DbConnection dbConnection, string sql)
        {
            return await DbRowMapper.ReadScalarAsync(dbConnection, sql, this.OpenConnectionAsync);
        }

        public async Task<DbDataReader> GetDataReaderAsync(string sql)
        {
            return await this.GetDataReaderAsync(this.CreateConnection(), sql);
        }

        public async Task<DbDataReader> GetDataReaderAsync(DbConnection dbConnection, string sql)
        {
            DbCommand command = DbRowMapper.CreateCommand(dbConnection, sql, null);

            await this.OpenConnectionAsync(dbConnection);

            return await command.ExecuteReaderAsync();
        }

        public IDataReader GetDataReader(DbConnection dbConnection, string sql)
        {
            DbCommand command = DbRowMapper.CreateCommand(dbConnection, sql, null);

            this.OpenConnection(dbConnection);

            return command.ExecuteReader();
        }

        private static object ReadScalarValue(IDataReader reader)
        {
            using (reader)
            {
                if (!reader.Read())
                {
                    return null;
                }

                object value = reader.FieldCount == 0 ? null : reader.GetValue(0);

                return value is DBNull ? null : value;
            }
        }

        public Task<DataTable> GetDataTableAsync(
            DbConnection dbConnection, string sql, CancellationToken cancellationToken,
            bool ignoreSchema = false, int? commandTimeoutSeconds = null, bool preserveIdentifierCase = false) =>
            GetDataTableCoreAsync(dbConnection, sql, cancellationToken, commandTimeoutSeconds, preserveIdentifierCase, null);

        private async Task<DataTable> GetDataTableCoreAsync(
            DbConnection dbConnection, string sql, CancellationToken cancellationToken,
            int? commandTimeoutSeconds, bool preserveIdentifierCase, DbTransaction transaction)
        {
            if (this.DatabaseType == DatabaseType.Oracle)
            {
                GeometryUtility.Hook();
            }

            if (dbConnection.State != ConnectionState.Open)
            {
                await dbConnection.OpenAsync(cancellationToken);
            }

            using var cmd = dbConnection.CreateCommand();

            cmd.CommandText = sql;
            cmd.Transaction = transaction;
            cmd.CommandTimeout = commandTimeoutSeconds ?? Setting.CommandTimeout;

            // 必须显式释放 reader/command，否则 Npgsql 等驱动会认为同一连接上仍有命令在执行。
            using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken);

            DataTable table = new DataTable();
            table.CaseSensitive = true;          

            DataSet dataSet = new DataSet();
            dataSet.EnforceConstraints = false;            

            dataSet.Tables.Add(table);

            // Explicit reader mapping avoids DataTable.Load's reflection-based expression columns under Native AOT.
            // The table has no constraints, so the ignoreSchema merge behavior is preserved.
            DataTableHelper.LoadFromReader(table, reader, preserveIdentifierCase);

            return table;
        }

        public async Task<DataTable> GetDataTableAsync(DbConnection dbConnection, string sql, bool ignoreSchema = false)
        {
            return await this.GetDataTableAsync(dbConnection, sql, CancellationToken.None, ignoreSchema);
        }

        public async Task<DataTable> GetPagedDataTableAsync(DbConnection connection, Table table, List<TableColumn> columns, string orderColumns, int pageSize, long pageNumber, string whereClause = "")
        {
            return await this.GetPagedDataTableAsync(connection, table, columns, orderColumns, pageSize, pageNumber, CancellationToken.None, whereClause);
        }

        public Task<DataTable> GetPagedDataTableAsync(DbConnection connection, Table table, List<TableColumn> columns, string orderColumns, int pageSize, long pageNumber, CancellationToken cancellationToken, string whereClause = "") =>
            GetPagedDataTableCoreAsync(connection, table, columns, orderColumns, pageSize, pageNumber, cancellationToken, whereClause, null);

        private async Task<DataTable> GetPagedDataTableCoreAsync(DbConnection connection, Table table, List<TableColumn> columns, string orderColumns, int pageSize, long pageNumber, CancellationToken cancellationToken, string whereClause, DbTransaction transaction)
        {
            var (quotedTableName, columnNames) = await GetDataProjectionAsync(connection, table, columns);
            if (columnNames.Count == 0) return new DataTable();

            string pagedSql = this.GetSqlForPagination(quotedTableName, string.Join(",", columnNames), orderColumns, whereClause, pageNumber, pageSize);
            DataTable dt = await this.GetDataTableCoreAsync(connection, pagedSql, cancellationToken, null, preserveIdentifierCase: true, transaction);
            if (dt.Columns.Cast<DataColumn>().Any(item => item.ColumnName == RowNumberColumnName)
                && !columns.Any(item => item.Name == RowNumberColumnName))
            {
                dt.Columns.Remove(RowNumberColumnName);
            }

            ApplyColumnMetadata(dt, columns);
            return dt;
        }

        private async Task<(string TableName, List<string> ColumnNames)> GetDataProjectionAsync(DbConnection connection, Table table, List<TableColumn> columns)
        {
            string quotedTableName = this.GetQuotedDbObjectNameWithSchema(table as DatabaseObject);

            List<string> columnNames = new List<string>();

            foreach (var column in columns)
            {
                if (this.Option.ExcludeGeometryForData && DataTypeHelper.IsGeometryType(column.DataType))
                {
                    continue;
                }

                if (this.Option.ExcludeIdentityForData && column.IsIdentity)
                {
                    continue;
                }

                string columnName = this.GetQuotedString(column.Name);
                string dataType = column.DataType.ToLower();

                #region MySql
                if (this.DatabaseType == DatabaseType.MySql)
                {
                    // Convert float to decimal, avoid scientific notation
                    if (dataType.Contains("float"))
                    {
                        DataTypeInfo dataTypeInfo = DataTypeHelper.GetDataTypeInfo(column.DataType);

                        if (!string.IsNullOrEmpty(dataTypeInfo.Args))
                        {
                            string strPrecision = dataTypeInfo.Args.Split(',')[0].Trim();
                            int precision;

                            DataTypeSpecification dataTypeSpec = this.GetDataTypeSpecification("decimal");

                            if (dataTypeSpec != null)
                            {
                                ArgumentRange? precisionRange = DataTypeManager.GetArgumentRange(dataTypeSpec, "precision");

                                if (precisionRange.HasValue)
                                {
                                    if (int.TryParse(strPrecision, out precision) && precision > 0 && precision <= precisionRange.Value.Max)
                                    {
                                        columnName = $"CONVERT({columnName},DECIMAL({dataTypeInfo.Args})) AS {columnName}";
                                    }
                                }
                            }
                        }
                    }
                    else if (dataType == "geometry")
                    {
                        if (this.Option.ShowTextForGeometry)
                        {
                            columnName = $"ST_ASTEXT({columnName}) AS {columnName}";
                        }
                    }
                }
                #endregion

                #region Oralce
                else if (this.DatabaseType == DatabaseType.Oracle)
                {
                    if (dataType == "st_geometry" && column.DataTypeSchema == "SDE")
                    {
                        columnName = $"SDE.ST_ASTEXT({columnName}) AS {columnName}";
                    }
                }
                #endregion

                #region User defined type
                if (column.IsUserDefined)
                {
                    if (this.DatabaseType is DatabaseType.Postgres or DatabaseType.KingbaseES)
                    {
                        if (!DataTypeHelper.IsGeometryType(column.DataType))
                        {
                            columnName = $@"{columnName}::CHARACTER VARYING AS {columnName}";
                        }
                    }
                    else if (this.DatabaseType == DatabaseType.Oracle)
                    {
                        if (!this.IsLowDbVersion())
                        {
                            columnName = $@"JSON_OBJECT({columnName}) AS {columnName}"; //JSON_OBJECT -> v12.2
                        }
                        else
                        {
                            quotedTableName += " t";

                            OracleInterpreter oracleInterpreter = this as OracleInterpreter;

                            var attributes = await oracleInterpreter.GetUserDefinedTypeAttributesAsync(connection, new SchemaInfoFilter() { UserDefinedTypeNames = new string[] { column.DataType } });

                            StringBuilder sb = new StringBuilder();
                            sb.Append("('('||");

                            int count = 0;

                            foreach (var atrribute in attributes)
                            {
                                if (count > 0)
                                {
                                    sb.Append("||','||");
                                }

                                string attrName = this.GetQuotedString(atrribute.Name);

                                if (!DataTypeHelper.IsCharType(atrribute.DataType))
                                {
                                    sb.Append($"TO_CHAR(t.{columnName}.{attrName})");
                                }
                                else
                                {
                                    sb.Append($"t.{columnName}.{attrName}");
                                }

                                count++;
                            }

                            sb.Append($"||')') AS {columnName}");

                            columnName = sb.ToString();
                        }
                    }
                }
                #endregion

                columnNames.Add(columnName);
            }

            return (quotedTableName, columnNames);
        }

        private static void ApplyColumnMetadata(DataTable table, List<TableColumn> columns)
        {
            foreach (DataColumn col in table.Columns)
            {
                TableColumn tc = columns.FirstOrDefault(item => item.Name == col.ColumnName);
                if (tc != null)
                    col.ExtendedProperties.Add(nameof(DataTypeInfo), new DataTypeInfo() { DataType = tc.DataType });
            }
        }

        internal bool HasDataReadHandler => this.OnDataRead != null;

        internal async Task<long> ReadMigrationRowCountAsync(DbConnection connection, Table table, DbTransaction transaction, CancellationToken cancellationToken, string whereClause = "")
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandTimeout = Setting.CommandTimeout;
            string countFunction = this.DatabaseType == DatabaseType.SqlServer ? "COUNT_BIG" : "COUNT";
            command.CommandText = $"SELECT {countFunction}(1) FROM {GetQuotedDbObjectNameWithSchema(table)} {whereClause}";
            return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        }

        internal async Task<long> StreamMigrationRowsAsync(DbConnection connection, Table table, List<TableColumn> columns,
            string orderColumns, long total, DbTransaction transaction, CancellationToken cancellationToken)
        {
            var onDataRead = this.OnDataRead ?? throw new InvalidOperationException("No migration consumer is attached.");
            var (quotedTableName, projection) = await GetDataProjectionAsync(connection, table, columns);
            if (projection.Count == 0)
                throw new InvalidOperationException($"No readable columns were found for {quotedTableName}.");
            if (this.DatabaseType == DatabaseType.Oracle)
                GeometryUtility.Hook();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandTimeout = Setting.CommandTimeout;
            command.CommandText = $"SELECT {string.Join(",", projection)} FROM {quotedTableName}"
                + (string.IsNullOrWhiteSpace(orderColumns) ? "" : $" ORDER BY {orderColumns}");

            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            using var schema = new DataTable { CaseSensitive = true };
            DataTableHelper.DefineReaderColumns(schema, reader, preserveIdentifierCase: true);
            ApplyColumnMetadata(schema, columns);
            var values = new object[reader.FieldCount];
            long copied = 0;
            var batchSize = Math.Max(1, this.DataBatchSize);
            while (true)
            {
                using DataTable batch = schema.Clone();
                while (batch.Rows.Count < batchSize && await reader.ReadAsync(cancellationToken))
                    DataTableHelper.AddReaderRow(batch, reader, values);
                if (batch.Rows.Count == 0) break;
                cancellationToken.ThrowIfCancellationRequested();
                if (batch.Rows.Count > total - copied)
                    throw new InvalidOperationException($"Source table {quotedTableName} produced more rows than its initial count of {total}.");
                await onDataRead(new TableDataReadInfo
                {
                    Table = table, Columns = columns, TotalCount = total, DataTable = batch
                });
                copied += batch.Rows.Count;
                if (batch.Rows.Count < batchSize) break;
            }

            return copied;
        }

        public async Task<(long, DataTable)> GetPagedDataTableAsync(Table table, string orderColumns, int pageSize, long pageNumber, string whereClause = "", bool isForView = false, List<TableColumn> columns = null)
        {
            return await this.GetPagedDataTableAsync(this.CreateConnection(), table, orderColumns, pageSize, pageNumber, CancellationToken.None, whereClause, isForView, columns);
        }

        public async Task<(long, DataTable)> GetPagedDataTableAsync(Table table, string orderColumns, int pageSize, long pageNumber, CancellationToken cancellationToken, string whereClause = "", bool isForView = false, List<TableColumn> columns = null)
        {
            return await this.GetPagedDataTableAsync(this.CreateConnection(), table, orderColumns, pageSize, pageNumber, cancellationToken, whereClause, isForView, columns);
        }

        public async Task<(long, DataTable)> GetPagedDataTableAsync(DbConnection connection, Table table, string orderColumns, int pageSize, long pageNumber, string whereClause = "", bool isForView = false, List<TableColumn> columns = null)
        {
            return await this.GetPagedDataTableAsync(connection, table, orderColumns, pageSize, pageNumber, CancellationToken.None, whereClause, isForView, columns);
        }

        public async Task<(long, DataTable)> GetPagedDataTableAsync(DbConnection connection, Table table, string orderColumns, int pageSize, long pageNumber, CancellationToken cancellationToken, string whereClause = "", bool isForView = false, List<TableColumn> columns = null)
        {
            long total = await this.GetTableRecordCountAsync(connection, table, whereClause);

            SchemaInfoFilter filter = new SchemaInfoFilter() { Schema = table.Schema };

            if (isForView)
            {
                filter.ColumnType = ColumnType.ViewColumn;
            }

            filter.TableNames = new string[] { table.Name };

            if (columns == null || columns.Count == 0)
            {
                columns = await this.GetTableColumnsAsync(connection, filter);
            }

            DataTable dt = await this.GetPagedDataTableAsync(connection, table, columns, orderColumns, pageSize, pageNumber, cancellationToken, whereClause);

            return (total, dt);
        }

        public Task<Dictionary<long, List<Dictionary<string, object>>>> GetPagedDataListAsync(DbConnection connection, Table table, List<TableColumn> columns, string primaryKeyColumns, long total, long batchCount, int pageSize, string whereClause = "") =>
            GetPagedDataListAsync(connection, table, columns, primaryKeyColumns, total, batchCount, pageSize, whereClause, CancellationToken.None, null);

        internal async Task<Dictionary<long, List<Dictionary<string, object>>>> GetPagedDataListAsync(DbConnection connection, Table table, List<TableColumn> columns, string primaryKeyColumns, long total, long batchCount, int pageSize, string whereClause, CancellationToken cancellationToken, DbTransaction transaction)
        {
            var dictPagedData = new Dictionary<long, List<Dictionary<string, object>>>();

            long pageCount = PaginationHelper.GetPageCount(batchCount, pageSize);

            for (long pageNumber = 1; pageNumber <= pageCount; pageNumber++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DataTable dataTable = await this.GetPagedDataTableCoreAsync(connection, table, columns, primaryKeyColumns, pageSize, pageNumber, cancellationToken, whereClause, transaction);

                List<Dictionary<string, object>> rows = this.ConvertDataTableToDictionaryList(dataTable, columns);

                dictPagedData.Add(pageNumber, rows);

                if (this.OnDataRead != null)
                {
                    await this.OnDataRead(new TableDataReadInfo()
                    {
                        Table = table,
                        Columns = columns,
                        TotalCount = total,
                        DataTable = dataTable
                    });
                }
            }

            return dictPagedData;
        }

        public List<Dictionary<string, object>> ConvertDataTableToDictionaryList(DataTable dataTable, List<TableColumn> columns)
        {
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();

            foreach (DataRow row in dataTable.Rows)
            {
                var dicField = new Dictionary<string, object>();

                for (var i = 0; i < dataTable.Columns.Count; i++)
                {
                    DataColumn column = dataTable.Columns[i];
                    string columnName = column.ColumnName;

                    if (columnName == DbInterpreter.RowNumberColumnName && !columns.Any(item => item.Name == columnName))
                    {
                        continue;
                    }

                    TableColumn tableColumn = columns.FirstOrDefault(item => item.Name == columnName);

                    object value = row[i];

                    if (ValueHelper.IsBytes(value))
                    {
                        if (this.Option.TreatBytesAsNullForReading)
                        {
                            if (!(((Byte[])value).Length == 16) && this.DatabaseType == DatabaseType.Oracle)
                            {
                                value = null;

                                if (dataTable.Columns[i].ReadOnly)
                                {
                                    dataTable.Columns[i].ReadOnly = false;
                                }

                                row[i] = null;
                            }
                        }
                    }
                    else if (value is PgGeom.Geometry pg && tableColumn?.DataType == "geography")
                    {
                        pg.UserData = new PostgresGeometryCustomInfo() { IsGeography = true };
                    }

                    dicField.Add(columnName, value);
                }

                rows.Add(dicField);
            }

            return rows;
        }
        #endregion

        #region Sql Query Clause
        public virtual string GetDefaultOrder() { return string.Empty; }
        public virtual string GetLimitStatement(int limitStart, int limitCount) { return string.Empty; }

        protected abstract string GetSqlForPagination(string tableName, string columnNames, string orderColumns, string whereClause, long pageNumber, int pageSize);
        #endregion

        #region Common Method 
        public abstract bool IsLowDbVersion(string serverVersion);    
        protected virtual void SubscribeInfoMessage(DbConnection dbConnection) { }
        protected virtual void SubscribeInfoMessage(DbCommand dbCommand) { }
        public string GetQuotedDbObjectNameWithSchema(DatabaseObject obj)
        {
            if (this.Option.QuoteAndQualifyExportIdentifiers
                || this.DatabaseType is DatabaseType.SqlServer or DatabaseType.Postgres or DatabaseType.KingbaseES
                || (obj is Table && this.DatabaseType is (DatabaseType.MySql or DatabaseType.Oracle)))
            {
                if (!string.IsNullOrEmpty(obj.Schema))
                {
                    return $"{this.GetString(obj.Schema, true)}.{this.GetString(obj.Name, true)}";
                }
                else
                {
                    return this.GetString(obj.Name, true);
                }
            }

            return $"{this.GetString(obj.Name, true)}";
        }

        public string GetQuotedDbObjectNameWithSchema(string schema, string dbObjName)
        {
            if (string.IsNullOrEmpty(schema))
            {
                return this.GetQuotedString(dbObjName);
            }
            else
            {
                return $"{this.GetQuotedString(schema)}.{this.GetQuotedString(dbObjName)}";
            }
        }

        public string GetString(string str, bool useQuotedString = false)
        {
            return useQuotedString ? this.GetQuotedString(str) : str;
        }

        public string GetQuotedString(string str)
        {
            if (str != null && this.Option.QuoteAndQualifyExportIdentifiers)
            {
                // SQLite accepts standard quoted identifiers even though legacy code leaves them bare.
                string startQuote = this.DatabaseType == DatabaseType.Sqlite ? "\"" : this.QuotationLeftChar.ToString();
                string endQuote = this.DatabaseType == DatabaseType.Sqlite ? "\"" : this.QuotationRightChar.ToString();
                if (string.IsNullOrEmpty(startQuote) || string.IsNullOrEmpty(endQuote))
                    throw new NotSupportedException("当前数据库不支持安全限定 SQL 导出的对象名。");
                return $"{startQuote}{str.Replace(endQuote, endQuote + endQuote)}{endQuote}";
            }
            if (str != null && this.SupportQuotationChar && (this.DbObjectNameMode == DbObjectNameMode.WithQuotation || str.Contains(" ")))
            {
                return $"{this.QuotationLeftChar}{str}{this.QuotationRightChar}";
            }
            else
            {
                return str;
            }
        }

        public string GetQuotedColumnNames(IEnumerable<TableColumn> columns)
        {
            return string.Join(",", columns.OrderBy(item => item.Order).Select(item => this.GetQuotedString(item.Name)));
        }

        protected bool IsObjectFectchSimpleMode()
        {
            return this.Option.ObjectFetchMode == DatabaseObjectFetchMode.Simple;
        }

        public string ReplaceSplitChar(string value)
        {
            return value?.Replace(this.ScriptsDelimiter, ",");
        }

        public bool IsLowDbVersion()
        {
            string serverVersion = this.ServerVersion;

            if (!string.IsNullOrEmpty(serverVersion))
            {
                return this.IsLowDbVersion(serverVersion);
            }

            return false;
        }

        protected string GetDbVersion()
        {
            if (!string.IsNullOrEmpty(this.ServerVersion))
            {
                return this.ServerVersion;
            }

            // 缓存到 ConnectionInfo.ServerVersion：同一解释器实例内的后续版本判断
            // （如 PG 序列 SQL、MySQL 计算列兼容判断）不再重复开连接取版本。
            using var connection = this.CreateConnection();
            string version = this.GetDbVersion(connection);

            if (this.ConnectionInfo != null && !string.IsNullOrEmpty(version))
            {
                this.ConnectionInfo.ServerVersion = version;
            }

            return version;
        }

        protected bool ValidateConnection(DbConnection connection)
        {
            if (connection == null)
            {
                return false;
            }

            if (string.IsNullOrEmpty(connection.DataSource) && string.IsNullOrEmpty(connection.Database))
            {
                return false;
            }

            return true;
        }

        protected string GetDbVersion(DbConnection connection)
        {
            bool needClose = false;

            if (connection == null)
            {
                connection = this.CreateConnection();
                needClose = true;
            }
            else
            {
                if (!this.ValidateConnection(connection))
                {
                    return null;
                }
            }

            if (connection.State != ConnectionState.Open)
            {
                connection.Open();
            }

            string serverVersion = connection.ServerVersion;

            if (needClose)
            {
                connection.Close();
            }

            return serverVersion;
        }

        public bool IsLowDbVersion(DbConnection connection)
        {
            string serverVersion = this.ServerVersion;

            if (string.IsNullOrEmpty(serverVersion))
            {
                try
                {
                    serverVersion = this.GetDbVersion(connection);
                }
                catch (Exception)
                {
                    return false;
                }
            }

            return this.IsLowDbVersion(serverVersion);
        }

        public bool IsLowDbVersion(string version, string versionToCompare)
        {
            if (version != null && versionToCompare != null)
            {
                string[] versionItems = version.Split('.');
                string[] versionItemsToCompare = versionToCompare.Split('.');

                int length = Math.Max(versionItems.Length, versionItemsToCompare.Length);

                for (int i = 0; i < length; i++)
                {
                    string item = i < versionItems.Length ? versionItems[i] : "0";
                    string itemToCompare = i < versionItemsToCompare.Length ? versionItemsToCompare[i] : "0";

                    if (!string.IsNullOrEmpty(item) && !string.IsNullOrEmpty(itemToCompare)
                        && int.TryParse(item, out _) && int.TryParse(itemToCompare, out _))
                    {
                        int vItem = int.Parse(item);
                        int vItemToCompare = int.Parse(itemToCompare);

                        if (vItem > vItemToCompare)
                        {
                            return false;
                        }
                        else if (vItem < vItemToCompare)
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        protected SqlBuilder CreateSqlBuilder()
        {
            return new SqlBuilder();
        }

        protected string GetFilterSchemaCondition(SchemaInfoFilter filter, string columnName)
        {
            if (filter != null && !string.IsNullOrEmpty(filter.Schema))
            {
                return $"AND {columnName}={QuoteMetadataLiteral(filter.Schema)}";
            }

            return string.Empty;
        }

        protected string GetFilterNamesCondition(SchemaInfoFilter filter, string[] names, string columnName)
        {
            if (filter != null && names != null && names.Any())
            {
                string strNames = string.Join(",", names.Select(QuoteMetadataLiteral));

                return $"AND {columnName} IN ({strNames})";
            }

            return string.Empty;
        }

        protected string QuoteMetadataLiteral(string value)
        {
            value ??= "";
            var escaped = value.Replace("'", "''");
            // MySQL SQL modes disagree on backslash escapes; a UTF-8 hex literal has no such ambiguity.
            if (DatabaseType == DatabaseType.MySql)
                return $"CONVERT(X'{Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(value))}' USING utf8mb4)";
            if (DatabaseType is DatabaseType.Postgres or DatabaseType.KingbaseES)
                return "E'" + escaped.Replace("\\", "\\\\") + "'";
            return (DatabaseType == DatabaseType.SqlServer ? "N'" : "'") + escaped + "'";
        }

        protected string GetExcludeBuiltinDbNamesCondition(string columnName, bool isFirstCondition = true)
        {
            if (!this.ShowBuiltinDatabase)
            {
                string strBuiltinDatabase = this.BuiltinDatabases.Count > 0 ? string.Join(",", this.BuiltinDatabases.Select(item => $"'{item}'")) : "";
                return string.IsNullOrEmpty(strBuiltinDatabase) ? "" : $"{(isFirstCondition ? "WHERE" : "AND")} {columnName} NOT IN({strBuiltinDatabase})";
            }

            return string.Empty;
        }

        public DataTypeInfo GetDataTypeInfo(string dataType)
        {
            if (!((this.DatabaseType is DatabaseType.Postgres or DatabaseType.KingbaseES) && dataType == "\"char\""))
            {
                if (this.QuotationLeftChar.HasValue)
                {
                    dataType = dataType.Trim(this.QuotationLeftChar.Value, this.QuotationRightChar.Value).Trim();
                }
            }

            return DataTypeHelper.GetDataTypeInfo(dataType);
        }

        protected bool IsForViewColumnFilter(SchemaInfoFilter filter)
        {
            return filter != null && filter.ColumnType == ColumnType.ViewColumn;
        }

        protected void ExcludeComputedColumnsForBulkCopy(DataTable dataTable, BulkCopyInfo bulkCopyInfo)
        {
            if (bulkCopyInfo.Columns != null)
            {
                IEnumerable<DataColumn> dataColumns = dataTable.Columns.OfType<DataColumn>();

                var computedColumnNames = bulkCopyInfo.Columns.Where(item => item.IsComputed).Select(item => item.Name);

                foreach (string colName in computedColumnNames)
                {
                    if (dataColumns.Any(item => item.ColumnName == colName))
                    {
                        dataTable.Columns.Remove(colName);
                    }
                }
            }
        }
        #endregion

        #region Parse Column & DataType 
        public abstract string ParseColumn(Table table, TableColumn column);
        public abstract string ParseDataType(TableColumn column);
        public virtual string GetColumnDataLength(TableColumn column) { return string.Empty; }

        public virtual string GetColumnDefaultValue(TableColumn column)
        {
            if (column.UseRawDefaultExpression)
                return column.DefaultValue?.Trim();
            bool isChar = DataTypeHelper.IsCharType(column.DataType, this.DatabaseType);

            if (isChar && column.DefaultValue != null)
            {
                string trimedValue = column.DefaultValue.Trim('(', ')').Trim().ToUpper();

                if (!trimedValue.StartsWith('\'') && !trimedValue.StartsWith("N'"))
                {
                    return $"'{column.DefaultValue}'";
                }
            }

            return column.DefaultValue?.Trim();
        }

        protected virtual string GetColumnComputeExpression(TableColumn column)
        {
            string computeExpression = column.ComputeExp.Trim();

            if (computeExpression.StartsWith("(") && computeExpression.EndsWith(")"))
            {
                return computeExpression;
            }
            else
            {
                return $"({computeExpression})";
            }
        }

        public DataTypeSpecification GetDataTypeSpecification(string dataType)
        {
            return DataTypeManager.GetDataTypeSpecification(this.DatabaseType, dataType);
        }

        public virtual bool IsNoLengthDataType(string dataType)
        {
            IEnumerable<DataTypeSpecification> dataTypeSpecs = DataTypeManager.GetDataTypeSpecifications(this.DatabaseType);

            return dataTypeSpecs.Any(item => item.Name.ToUpper() == dataType.ToUpper() && string.IsNullOrEmpty(item.Args));
        }

        public string GetDataTypePrecisionScale(TableColumn column, string dataType)
        {
            DataTypeSpecification dataTypeSpecification = this.GetDataTypeSpecification(dataType);

            if (dataTypeSpecification != null)
            {
                long precision = column.Precision.HasValue ? column.Precision.Value : 0;
                long scale = column.Scale.HasValue ? column.Scale.Value : 0;

                if (dataTypeSpecification.Args.Contains(","))
                {
                    if (precision > 0)
                    {
                        return $"{precision},{scale}";
                    }
                }
                else if (dataTypeSpecification.Args == "scale")
                {
                    ArgumentRange? range = DataTypeManager.GetArgumentRange(dataTypeSpecification, "scale");

                    if (range.HasValue)
                    {
                        if (scale > range.Value.Max)
                        {
                            scale = range.Value.Max;
                        }
                    }

                    return $"{scale}";
                }
            }

            return string.Empty;
        }
        #endregion

        #region Feedback
        public void Subscribe(IObserver<FeedbackInfo> observer)
        {
            this.observer = observer;
        }

        public void Feedback(FeedbackInfoType infoType, string message, bool skipError = false, bool isReportProgress = false, string objectName = null)
        {
            FeedbackInfo info = new FeedbackInfo()
            {
                Owner = this,
                InfoType = infoType,
                Message = StringHelper.ToSingleEmptyLine(message),
                IgnoreError = skipError,
                IsReportProgress = isReportProgress,
                ObjectName = objectName
            };

            if (this.observer != null)
            {
                FeedbackHelper.Feedback(this.observer, info);
            }
        }

        public void FeedbackInfo(string message)
        {
            this.Feedback(FeedbackInfoType.Info, message);
        }

        public void FeedbackProgress(string message, string objectName)
        {
            this.Feedback(FeedbackInfoType.Info, message, false, true, objectName);
        }

        public void FeedbackError(string message, bool skipError = false)
        {
            if (!skipError)
            {
                this.Feedback(FeedbackInfoType.Error, message, skipError);
            }
        }

        public void FeedbackInfo(OperationState state, DatabaseObject dbObject)
        {
            string message = $"{state.ToString()}{(state == OperationState.Begin ? " to" : "")} generate script for {StringHelper.GetFriendlyTypeName(dbObject.GetType().Name).ToLower()} \"{dbObject.Name}\".";
            this.Feedback(FeedbackInfoType.Info, message);
        }
        #endregion
    }
}
