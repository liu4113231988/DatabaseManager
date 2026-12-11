using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.IO;

namespace DatabaseManager.Profile.Manager
{
    internal static class ProfileDataManager
    {
        private const string FileName = "profiles.db3";
        private const string CurrentVersion = "1.1";

        internal static string Initialize(string assemblyFolder)
        {
            string folder = Path.Combine(assemblyFolder, ProfileBaseManager.ProfileFolder);
            string path = Path.Combine(folder, FileName);
            string template = Path.Combine(assemblyFolder, "Config", "Template", "Data", FileName);

            Directory.CreateDirectory(folder);
            using (var connection = Open(template, SqliteOpenMode.ReadOnly))
            {
                if (ReadVersion(connection) != CurrentVersion || !IsCurrent(connection))
                {
                    throw new InvalidDataException("不支持此版本的本地配置模板。");
                }
            }

            if (!File.Exists(path))
            {
                InitializeNewFile(template, path);
            }

            using (var connection = Open(path, SqliteOpenMode.ReadOnly))
            {
                if (ReadVersion(connection) == CurrentVersion && IsCurrent(connection))
                {
                    return path;
                }
            }

            Upgrade(path);
            return path;
        }

        private static void InitializeNewFile(string template, string path)
        {
            string staging = path + $".{Guid.NewGuid():N}.tmp";
            try
            {
                using (var input = File.OpenRead(template))
                using (var output = CreatePrivateFile(staging))
                {
                    input.CopyTo(output);
                    output.Flush(flushToDisk: true);
                }

                try
                {
                    File.Move(staging, path);
                }
                catch (IOException) when (File.Exists(path))
                {
                    // 其他进程已安装配置库，不覆盖；调用方会验证其版本和结构。
                }
            }
            finally
            {
                File.Delete(staging);
            }
        }

        private static void Upgrade(string path)
        {
            using var connection = Open(path, SqliteOpenMode.ReadWrite);
            using (var durability = Command(connection, null, "PRAGMA synchronous=FULL"))
            {
                durability.ExecuteNonQuery();
            }

            // 在读取迁移状态前获取 SQLite 写锁。先前版本的实例也不能在备份和提交之间写入。
            using var transaction = connection.BeginTransaction(deferred: false);
            string version = ReadVersion(connection, transaction);
            if (version == CurrentVersion && IsCurrent(connection, transaction))
            {
                return;
            }

            if (version != "1.0" && version != CurrentVersion)
            {
                throw new InvalidDataException($"不支持升级此本地配置库版本（{version}）。原文件未修改。");
            }

            var visibility = Columns(connection, transaction, "DatabaseVisibility");
            if (!visibility.Contains("Visible") || visibility.Contains("Hidden"))
            {
                throw new InvalidDataException("本地配置库的可见性字段不符合已知旧版结构。原文件未修改。");
            }

            string backup = path + $".before-upgrade-{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}.bak";
            try
            {
                Backup(path, backup);
            }
            catch (Exception ex)
            {
                throw new IOException("本地配置库备份失败。原文件未修改。", ex);
            }

            try
            {
                // 这些是仓库历史中的 1.0 → 1.1 变更。部分早期 1.1 仍使用 Visible。
                foreach (string table in new[] { "Account", "Connection", "FileConnection" })
                {
                    var columns = Columns(connection, transaction, table);
                    if (columns.Count == 0)
                    {
                        throw new InvalidDataException($"缺少本地配置表 {table}。");
                    }

                    if (!columns.Contains("Priority"))
                    {
                        string required = table == "FileConnection" ? "" : " NOT NULL";
                        using var addPriority = Command(connection, transaction,
                            $"""ALTER TABLE "{table}" ADD COLUMN Priority INTEGER{required} DEFAULT (0)""");
                        addPriority.ExecuteNonQuery();
                    }
                }

                using (var validate = Command(connection, transaction,
                    "SELECT 1 FROM DatabaseVisibility WHERE Visible IS NULL OR Visible NOT IN (0, 1) LIMIT 1"))
                {
                    if (validate.ExecuteScalar() != null)
                    {
                        throw new InvalidDataException("旧版数据库可见性不是有效的布尔值。");
                    }
                }

                using (var convert = Command(connection, transaction, """
                    ALTER TABLE DatabaseVisibility RENAME COLUMN Visible TO Hidden;
                    UPDATE DatabaseVisibility SET Hidden = 1 - Hidden;
                    UPDATE VersionInfo SET Version = '1.1';
                    """))
                {
                    convert.ExecuteNonQuery();
                }

                transaction.Commit();
            }
            catch (Exception ex)
            {
                throw new InvalidDataException($"本地配置库升级未完成。升级前备份：{backup}", ex);
            }
        }

        private static void Backup(string path, string backup)
        {
            using (CreatePrivateFile(backup)) { }
            try
            {
                // 使用 SQLite 快照，不直接复制数据库文件；包含 WAL 中已提交的设置。
                using var source = Open(path, SqliteOpenMode.ReadOnly);
                using var destination = Open(backup, SqliteOpenMode.ReadWrite);
                source.BackupDatabase(destination);
            }
            catch
            {
                File.Delete(backup);
                throw;
            }
        }

        private static FileStream CreatePrivateFile(string path)
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            return new FileStream(path, options);
        }

        private static SqliteConnection Open(string path, SqliteOpenMode mode)
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = mode,
                Pooling = false,
                DefaultTimeout = 5,
            }.ToString());

            try
            {
                connection.Open();
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction transaction, string sql)
        {
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            return command;
        }

        private static string ReadVersion(SqliteConnection connection, SqliteTransaction transaction = null)
        {
            using var command = Command(connection, transaction, "SELECT Version FROM VersionInfo LIMIT 2");
            using var reader = command.ExecuteReader();
            string version = reader.Read() && !reader.IsDBNull(0) ? reader.GetString(0) : null;
            if (string.IsNullOrWhiteSpace(version) || reader.Read())
            {
                throw new InvalidDataException("本地配置库版本信息缺失或不唯一。");
            }

            return version;
        }

        private static bool IsCurrent(SqliteConnection connection, SqliteTransaction transaction = null)
        {
            var visibility = Columns(connection, transaction, "DatabaseVisibility");
            return visibility.Contains("Hidden") && !visibility.Contains("Visible")
                && Columns(connection, transaction, "Account").Contains("Priority")
                && Columns(connection, transaction, "Connection").Contains("Priority")
                && Columns(connection, transaction, "FileConnection").Contains("Priority");
        }

        private static HashSet<string> Columns(SqliteConnection connection, SqliteTransaction transaction, string table)
        {
            using var command = Command(connection, transaction, "SELECT name FROM pragma_table_info($table)");
            command.Parameters.AddWithValue("$table", table);
            using var reader = command.ExecuteReader();
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read())
            {
                columns.Add(reader.GetString(0));
            }

            return columns;
        }
    }
}
