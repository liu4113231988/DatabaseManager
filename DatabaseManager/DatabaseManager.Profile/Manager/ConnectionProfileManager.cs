using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseManager.Profile.Model;
using DatabaseManager.Profile.Security;
using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Channels;
using System.Threading.Tasks;
using static System.Runtime.InteropServices.JavaScript.JSType;

namespace DatabaseManager.Profile.Manager
{
    public class ConnectionProfileManager : ProfileBaseManager
    {

        public static async Task<IEnumerable<ConnectionProfileInfo>> GetProfiles(string databaseType)
        {
            return await GetProfiles(new ProfileFilter() { DatabaseType = databaseType });
        }

        public static async Task<IEnumerable<ConnectionProfileInfo>> GetProfilesByAccountId(string accountId)
        {
            return await GetProfiles(new ProfileFilter() { AccountId = accountId });
        }

        public static async Task<ConnectionProfileInfo> GetProfileById(string id)
        {
            if(string.IsNullOrEmpty(id))
            {
                return null;
            }

            return (await GetProfiles(new ProfileFilter() { Id = id }))?.FirstOrDefault();
        }

        private static async Task<IEnumerable<ConnectionProfileInfo>> GetProfiles(ProfileFilter filter)
        {
            IEnumerable<ConnectionProfileInfo> profiles = Enumerable.Empty<ConnectionProfileInfo>();

            if (ExistsProfileDataFile())
            {
                using (var connection = CreateDbConnection())
                {
                    await connection.OpenAsync();

                    SqlBuilder sb = new SqlBuilder();

                    sb.Append($@"SELECT c.Id,c.AccountId, DatabaseType,Server,ServerVersion,Port,IntegratedSecurity,UserId,Password,IsDba,UseSsl,
                                c.Name,c.Database,c.Visible,c.Priority
                                FROM Connection c 
                                JOIN Account a ON a.Id=c.AccountId
                                WHERE 1=1");


                    string dbType = filter?.DatabaseType;
                    string accountId = filter?.AccountId;
                    string id = filter?.Id;
                    string name = filter?.Name;

                    Dictionary<string, object> para = new Dictionary<string, object>();

                    if (!string.IsNullOrEmpty(dbType))
                    {
                        sb.Append("AND a.DatabaseType=@DbType");

                        para.Add("@DbType", filter.DatabaseType);
                    }

                    if (!string.IsNullOrEmpty(accountId))
                    {
                        sb.Append("AND AccountId=@AccountId");

                        para.Add("@AccountId", accountId);
                    }

                    if (!string.IsNullOrEmpty(id))
                    {
                        sb.Append("AND c.Id=@Id");

                        para.Add("@Id", id);
                    }

                    if (!string.IsNullOrEmpty(name))
                    {
                        sb.Append("AND c.Name=@Name");

                        para.Add("@Name", name);
                    }

                    sb.Append(Environment.NewLine + "ORDER BY a.Priority,c.Priority");

                    profiles = await ReadProfilesAsync(connection, sb.Content, static reader => new ConnectionProfileInfo
                    {
                        Id = ReadProfileString(reader, 0),
                        AccountId = ReadProfileString(reader, 1),
                        DatabaseType = ReadProfileString(reader, 2),
                        Server = ReadProfileString(reader, 3),
                        ServerVersion = ReadProfileString(reader, 4),
                        Port = ReadProfileString(reader, 5),
                        IntegratedSecurity = !reader.IsDBNull(6) && reader.GetBoolean(6),
                        UserId = ReadProfileString(reader, 7),
                        Password = ReadProfileString(reader, 8),
                        IsDba = !reader.IsDBNull(9) && reader.GetBoolean(9),
                        UseSsl = !reader.IsDBNull(10) && reader.GetBoolean(10),
                        Name = ReadProfileString(reader, 11),
                        Database = ReadProfileString(reader, 12),
                        Visible = reader.IsDBNull(13) || reader.GetBoolean(13),
                        Priority = reader.IsDBNull(14) ? 0 : reader.GetInt32(14),
                    }, para);

                    if (profiles != null)
                    {
                        foreach (var profile in profiles)
                        {
                            if (!string.IsNullOrEmpty(profile.Password))
                            {
                                profile.Password = await UnprotectSecretAsync(connection, "Account", "Password", profile.AccountId, profile.Password);
                            }
                        }
                    }
                }
            }

            return profiles;
        }     

        public static ConnectionInfo GetConnectionInfoByProfileInfo(ConnectionProfileInfo profile)
        {
            if (profile != null)
            {
                ConnectionInfo connectionInfo = new ConnectionInfo()
                {
                    Server = profile.Server,
                    IntegratedSecurity = profile.IntegratedSecurity,
                    Port = profile.Port,
                    UserId = profile.UserId,
                    Password = profile.Password,
                    IsDba = profile.IsDba,
                    UseSsl = profile.UseSsl,
                    Database = profile.Database,
                    ServerVersion = profile.ServerVersion
                };

                return connectionInfo;
            }

            return null;
        }

        public static async Task<bool> IsNameExisted(bool isAdd, string accountId,  string name, string id)
        {
            if (ExistsProfileDataFile())
            {
                using (var connection = CreateDbConnection())
                {
                    await connection.OpenAsync();
                    string sql = "SELECT 1 FROM Connection WHERE LOWER(Name)=LOWER(@Name) AND AccountId=@AccountId";

                    if(!isAdd)
                    {
                        sql += " AND Id<>@Id";
                    }

                    Dictionary<string, object> para = new Dictionary<string, object>();

                    para.Add("@AccountId", accountId);
                    if (!isAdd) para.Add("@Id", id);
                    para.Add("@Name", name);

                    int result = await ReadProfileIntAsync(connection, sql, para);

                    return result > 0;
                }
            }

            return false;
        }

        public static async Task<string> Save(ConnectionProfileInfo info, bool rememberPassword)
        {
            if (!ExistsProfileDataFile())
            {
                return null;
            }

            using var connection = CreateDbConnection();
            await connection.OpenAsync();
            using var transaction = connection.BeginTransaction(deferred: false);

            bool editing = !string.IsNullOrEmpty(info.Id);
            string profileId = editing ? info.Id : Guid.NewGuid().ToString();
            string accountId = info.AccountId;

            string password = rememberPassword && !info.IntegratedSecurity && !string.IsNullOrEmpty(info.Password)
                ? info.Password : null;

            if (editing)
            {
                // 把账号读取、共享判断和更新放在同一个 SQLite 写事务里。
                using var lookup = CreateProfileCommand(connection, """
                    SELECT a.Id,a.DatabaseType,a.Server,a.ServerVersion,a.Port,a.IntegratedSecurity,
                           a.UserId,a.Password,a.IsDba,a.UseSsl,
                           EXISTS(SELECT 1 FROM Connection other WHERE other.AccountId=a.Id AND other.Id<>c.Id)
                    FROM Connection c JOIN Account a ON a.Id=c.AccountId WHERE c.Id=@Id
                    """, new Dictionary<string, object> { ["@Id"] = profileId });
                lookup.Transaction = transaction;

                bool same;
                bool shared;
                using (var row = await lookup.ExecuteReaderAsync())
                {
                    if (!await row.ReadAsync())
                    {
                        // 编辑已被删除的记录时不应意外新建。
                        return null;
                    }

                    accountId = row.GetString(0);
                    shared = row.GetBoolean(10);
                    string oldSecret = ReadProfileString(row, 7);

                    bool SameText(int column, string value) =>
                        string.Equals(ReadProfileString(row, column) ?? "", value ?? "", StringComparison.Ordinal);
                    bool SameFlag(int column, bool value) =>
                        (!row.IsDBNull(column) && row.GetBoolean(column)) == value;

                    same = SameText(1, info.DatabaseType) && SameText(2, info.Server)
                        && SameText(3, info.ServerVersion) && SameText(4, info.Port)
                        && SameFlag(5, info.IntegratedSecurity) && SameText(6, info.UserId)
                        && SameFlag(8, info.IsDba) && SameFlag(9, info.UseSsl)
                        && (password == null
                            ? string.IsNullOrEmpty(oldSecret)
                            : !string.IsNullOrEmpty(oldSecret) && CredentialProtector.Default.Unprotect(oldSecret) == password);
                }

                if (!same)
                {
                    if (shared)
                    {
                        // 连接窗口只编辑此连接，不修改其他连接共用的账号。
                        accountId = Guid.NewGuid().ToString();
                    }

                    if (!await SaveConnectionAccountAsync(connection, transaction, info, accountId, password, insert: shared))
                    {
                        return null;
                    }
                }
            }
            else if (string.IsNullOrEmpty(accountId))
            {
                accountId = Guid.NewGuid().ToString();
                if (!await SaveConnectionAccountAsync(connection, transaction, info, accountId, password, insert: true))
                {
                    return null;
                }
            }
            else
            {
                using var lookup = CreateProfileCommand(connection, "SELECT 1 FROM Account WHERE Id=@Id",
                    new Dictionary<string, object> { ["@Id"] = accountId });
                lookup.Transaction = transaction;
                if (await lookup.ExecuteScalarAsync() == null)
                {
                    return null;
                }
            }

            using var save = CreateProfileCommand(connection, editing
                ? """UPDATE Connection SET AccountId=@AccountId, Name=@Name, "Database"=@Database WHERE Id=@Id"""
                : """
                    INSERT INTO Connection(Id,AccountId,Name,"Database",Priority)
                    SELECT @Id,@AccountId,@Name,@Database,COALESCE(MAX(Priority),0)+1
                    FROM Connection WHERE AccountId=@AccountId
                    """, new Dictionary<string, object>
                    {
                        ["@Id"] = profileId,
                        ["@AccountId"] = accountId,
                        ["@Name"] = info.Name,
                        ["@Database"] = info.Database,
                    });
            save.Transaction = transaction;
            if (await save.ExecuteNonQueryAsync() != 1)
            {
                return null;
            }

            await transaction.CommitAsync();
            info.AccountId = accountId;
            return profileId;
        }

        private static async Task<bool> SaveConnectionAccountAsync(SqliteConnection connection, SqliteTransaction transaction,
            ConnectionProfileInfo info, string accountId, string password, bool insert)
        {
            using var command = CreateProfileCommand(connection, insert
                ? """
                    INSERT INTO Account(Id,DatabaseType,Server,ServerVersion,Port,IntegratedSecurity,UserId,Password,IsDba,UseSsl,Priority)
                    SELECT @Id,@DbType,@Server,@Version,@Port,@Integrated,@User,@Password,@Dba,@Ssl,COALESCE(MAX(Priority),0)+1
                    FROM Account WHERE DatabaseType=@DbType
                    """
                : """
                    UPDATE Account SET DatabaseType=@DbType,Server=@Server,ServerVersion=@Version,Port=@Port,
                        IntegratedSecurity=@Integrated,UserId=@User,Password=@Password,IsDba=@Dba,UseSsl=@Ssl WHERE Id=@Id
                    """, new Dictionary<string, object>
                    {
                        ["@Id"] = accountId,
                        ["@DbType"] = info.DatabaseType,
                        ["@Server"] = info.Server ?? string.Empty,
                        ["@Version"] = GetParameterValue(info.ServerVersion),
                        ["@Port"] = GetParameterValue(info.Port),
                        ["@Integrated"] = info.IntegratedSecurity ? 1 : 0,
                        ["@User"] = GetParameterValue(info.UserId),
                        ["@Password"] = password == null ? DBNull.Value : CredentialProtector.Default.Protect(password),
                        ["@Dba"] = info.IsDba ? 1 : 0,
                        ["@Ssl"] = info.UseSsl ? 1 : 0,
                    });
            command.Transaction = transaction;
            return await command.ExecuteNonQueryAsync() == 1;
        }

        public static async Task<bool> Delete(IEnumerable<string> ids)
        {
            if (!ValidateIds(ids))
            {
                return false;
            }

            if (ExistsProfileDataFile())
            {
                using (var connection = CreateDbConnection())
                {
                    await connection.OpenAsync();

                    var trans = await connection.BeginTransactionAsync();

                    string strIds = string.Join(",", ids.Select(item => $"'{item}'"));

                    string sql = $@"DELETE FROM Connection
                                    WHERE Id IN({strIds})";

                    var cmd = connection.CreateCommand();
                    cmd.CommandText = sql;

                    int result = await cmd.ExecuteNonQueryAsync();

                    if (result > 0)
                    {
                        await trans.CommitAsync();

                        return true;
                    }
                }
            }

            return false;
        }
    }
}
