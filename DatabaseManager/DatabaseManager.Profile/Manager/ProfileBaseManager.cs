using DatabaseInterpreter.Core;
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
        private readonly static string dataFileName = "profiles.db3";
        internal static string ProfileFolder => "Profiles";
        internal static string ProfileDataFile { get; private set; }

        static ProfileBaseManager()
        {
           
        }

        public static void Init()
        {
            // 在独立线程池上下文运行异步初始化，避免调用方处于 UI 同步上下文时
            // （如版本迁移 KeepUserData 的 await 回贴）与阻塞等待互相死锁。
            Task.Run(() => InitAsync()).GetAwaiter().GetResult();
        }

        public static async Task InitAsync()
        {
            var assemblyFolder = AppContext.BaseDirectory;

            string folder = Path.Combine(assemblyFolder, ProfileFolder);

            if (!Directory.Exists(folder))
            {
                Directory.CreateDirectory(folder);
            }

            string dataFilePath = Path.Combine(folder, dataFileName);

            string templateFilePath = Path.Combine(assemblyFolder, "Config", "Template", "Data", dataFileName);

            if (!File.Exists(templateFilePath))
            {
                throw new FileNotFoundException($@"File ""{templateFilePath}"" is not found.", templateFilePath);
            }

            if (!File.Exists(dataFilePath))
            {
                try
                {
                    File.Copy(templateFilePath, dataFilePath);
                }
                catch (IOException) when (File.Exists(dataFilePath))
                {
                    // 并发启动或冒烟与正式入口同时初始化时，另一个实例可能已创建数据文件。
                    // 文件已存在即可继续，无需覆盖。
                }

                ProfileDataFile = dataFilePath;
            }
            else
            {
                string templateVersion = GetVersion(templateFilePath);
                string dataVersion = GetVersion(dataFilePath);

                if (!string.IsNullOrEmpty(templateVersion) && !string.IsNullOrEmpty(dataVersion) && templateVersion != dataVersion)
                {
                    string backupFileName = $"{Path.GetFileNameWithoutExtension(dataFilePath)}_{(DateTime.Now.ToString("yyyyMMddHH"))}{Path.GetExtension(dataFilePath)}";
                    string backupFilePath = Path.Combine(Path.GetDirectoryName(dataFilePath), backupFileName);

                    File.Copy(dataFilePath, backupFilePath, true);

                    File.Copy(templateFilePath, dataFilePath, true);

                    await ProfileDataManager.KeepUserData(backupFilePath, dataFilePath);
                }

                ProfileDataFile = dataFilePath;
            }
        }

        private static string GetVersion(string dataFilePath)
        {
            using (var connection = CreateDbConnection(dataFilePath))
            {
                connection.Open();

                string sql = "SELECT Version FROM VersionInfo";

                var cmd = connection.CreateCommand();

                cmd.CommandText = sql;

                return cmd.ExecuteScalar()?.ToString();
            }
        }

        private static ConnectionInfo GetConnectionInfo(string dataFilePath)
        {
            return new ConnectionInfo() { Database = dataFilePath };
        }

        protected static ConnectionInfo GetConnectionInfo()
        {
            return GetConnectionInfo(ProfileDataFile);
        }

        internal static DbInterpreter GetDbInterpreter(string dataFilePath = null)
        {
            if (dataFilePath == null)
            {
                dataFilePath = ProfileDataFile;
            }

            DbInterpreter dbInterpreter = DbInterpreterHelper.GetDbInterpreter(DatabaseType.Sqlite, GetConnectionInfo(dataFilePath), new DbInterpreterOption());

            return dbInterpreter;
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
