using DatabaseInterpreter.Model;
using DatabaseManager.Profile.Model;
using DatabaseManager.Profile.Security;
using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace DatabaseManager.Profile.Manager
{
    public class ProfileBaseManager
    {
        internal static string ProfileFolder => "Profiles";
        internal static string ProfileDataFile { get; private set; }

        public static void Init()
        {
            InitAsync().GetAwaiter().GetResult();
        }

        public static Task InitAsync()
        {
            // SQLite 初始化是同步 I/O，不占用界面线程；保留可等待的启动异常。
            return Task.Run(() => ProfileDataFile = ProfileDataManager.Initialize(AppContext.BaseDirectory));
        }

        private static ConnectionInfo GetConnectionInfo(string dataFilePath)
        {
            return new ConnectionInfo() { Database = dataFilePath };
        }

        protected static ConnectionInfo GetConnectionInfo()
        {
            return GetConnectionInfo(ProfileDataFile);
        }

        internal static SqliteConnection CreateDbConnection(string dataFilePath = null)
        {
            // 本地配置库只用 SQLite，避免启动时经通用工厂加载其他数据库驱动。
            var builder = new DatabaseInterpreter.Core.SqliteConnectionStringBuilder();
            return new SqliteConnection(builder.BuildConntionString(GetConnectionInfo(dataFilePath ?? ProfileDataFile)));
        }

        protected static SqliteCommand CreateProfileCommand(SqliteConnection connection, string sql, IReadOnlyDictionary<string, object> parameters = null)
        {
            var command = connection.CreateCommand();
            command.CommandText = sql;
            if (parameters != null)
            {
                foreach (var parameter in parameters)
                {
                    command.Parameters.AddWithValue(parameter.Key, parameter.Value ?? DBNull.Value);
                }
            }

            return command;
        }

        protected static async Task<List<T>> ReadProfilesAsync<T>(SqliteConnection connection, string sql,
            Func<SqliteDataReader, T> map, IReadOnlyDictionary<string, object> parameters = null)
        {
            using var command = CreateProfileCommand(connection, sql, parameters);
            using var reader = await command.ExecuteReaderAsync();
            var rows = new List<T>();
            while (await reader.ReadAsync())
            {
                rows.Add(map(reader));
            }

            return rows;
        }

        protected static async Task<int> ReadProfileIntAsync(SqliteConnection connection, string sql, IReadOnlyDictionary<string, object> parameters)
        {
            using var command = CreateProfileCommand(connection, sql, parameters);
            var value = await command.ExecuteScalarAsync();
            return value is DBNull ? 0 : Convert.ToInt32(value);
        }

        protected static string ReadProfileString(SqliteDataReader reader, int ordinal)
            => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

        protected static object GetParameterValue(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return DBNull.Value;
            }

            return value;
        }

        protected static async Task<string> UnprotectSecretAsync(
            SqliteConnection connection,
            string table,
            string column,
            object id,
            string protectedValue)
        {
            string plainText = CredentialProtector.Default.Unprotect(protectedValue, out bool needsMigration);
            if (!needsMigration)
            {
                return plainText;
            }

            bool allowed = (table, column) switch
            {
                ("Account", "Password") => true,
                ("FileConnection", "Password") => true,
                ("PersonalSetting", "LockPassword") => true,
                _ => false,
            };
            if (!allowed)
            {
                throw new ArgumentException("Unsupported credential storage location.");
            }

            string migratedValue = CredentialProtector.Default.Protect(plainText);
            using var command = CreateProfileCommand(connection, $"UPDATE {table} SET {column}=@Value WHERE Id=@Id");
            command.Parameters.AddWithValue("@Value", migratedValue);
            command.Parameters.AddWithValue("@Id", id);
            await command.ExecuteNonQueryAsync();
            return plainText;
        }

        protected static bool ExistsProfileDataFile()
        {
            return File.Exists(ProfileDataFile);
        }

        protected static bool ValidateIds(IEnumerable<string> ids)
        {
            if (ids == null)
            {
                return true;
            }

            if (ids.Any(item => !Guid.TryParse(item, out _)))
            {
                throw new ArgumentException("Invalid id exists.");
            }

            return true;
        }

        public static async Task<int> UpdatePriorities(ProfileType profileType, Dictionary<string, int> dictPriorites)
        {
            if (dictPriorites == null)
            {
                return 0;
            }

            if (ExistsProfileDataFile())
            {
                using (var connection = CreateDbConnection())
                {
                    await connection.OpenAsync();

                    var trans = await connection.BeginTransactionAsync();

                    int affectedRows = 0;

                    foreach (var kvp in dictPriorites)
                    {
                        string sql = $"UPDATE {profileType.ToString()} SET Priority={kvp.Value} WHERE Id=@Id";

                        Dictionary<string, object> para = new Dictionary<string, object>();
                        para.Add("@Id", kvp.Key);

                        using var command = CreateProfileCommand(connection, sql, para);
                        affectedRows += await command.ExecuteNonQueryAsync();
                    }

                    await trans.CommitAsync();

                    return affectedRows;
                }
            }

            return 0;
        }
    }
}
