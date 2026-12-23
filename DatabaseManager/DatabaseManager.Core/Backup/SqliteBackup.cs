using DatabaseInterpreter.Model;
using DatabaseManager.Core.Model;
using Microsoft.Data.Sqlite;
using System;
using System.IO;
using System.IO.Compression;
using System.Threading;

namespace DatabaseManager.Core
{
    /// <summary>通过 SQLite 在线备份 API 创建一致的独立快照，不要求截断源 WAL。</summary>
    public class SqliteBackup : DbBackup
    {
        public SqliteBackup() { }
        public SqliteBackup(BackupSetting setting, ConnectionInfo connectionInfo) : base(setting, connectionInfo) { }
        public override string Backup() => Backup(CancellationToken.None);

        public string Backup(CancellationToken token)
        {
            var source = ConnectionInfo.Database?.Trim();
            if (string.IsNullOrEmpty(source) || source == ":memory:" || !File.Exists(source))
                throw new ArgumentException("SQLite 备份需要存在的数据库文件。");

            var folder = Path.GetFullPath(CheckSaveFolder());
            var id = $"{DateTime.Now:yyyyMMddHHmmss}-{Guid.NewGuid():N}";
            var name = $"{Path.GetFileNameWithoutExtension(source)}_{id}";
            var extension = Path.GetExtension(source);
            var entry = name + (string.IsNullOrEmpty(extension) ? ".db" : extension);
            var stage = Path.Combine(folder, "." + id + ".tmp");
            var archive = stage + ".zip";
            var zip = Setting.ZipFile;
            var output = Path.Combine(folder, zip ? name + ".zip" : entry);
            SqliteConnection Open(string path, SqliteOpenMode mode)
            {
                var info = new ConnectionInfo { Database = path, Password = ConnectionInfo.Password };
                var cs = new SqliteConnectionStringBuilder(new DatabaseInterpreter.Core.SqliteConnectionStringBuilder().BuildConntionString(info))
                    { Mode = mode, Pooling = false };
                var connection = new SqliteConnection(cs.ConnectionString);
                try { connection.Open(); return connection; }
                catch { connection.Dispose(); throw; }
            }

            try
            {
                token.ThrowIfCancellationRequested();
                using (var src = Open(source, SqliteOpenMode.ReadOnly))
                using (var dst = Open(stage, SqliteOpenMode.ReadWriteCreate))
                    src.BackupDatabase(dst);

                token.ThrowIfCancellationRequested();
                using (var verify = Open(stage, SqliteOpenMode.ReadWrite))
                using (var cmd = verify.CreateCommand())
                {
                    cmd.CommandText = "PRAGMA journal_mode=DELETE";
                    if (!string.Equals(cmd.ExecuteScalar()?.ToString(), "delete", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("SQLite 快照无法转换为独立文件。");
                    cmd.CommandText = "PRAGMA quick_check";
                    using var rows = cmd.ExecuteReader();
                    if (!rows.Read() || rows.GetString(0) != "ok" || rows.Read())
                        throw new InvalidDataException("SQLite 快照未通过完整性检查。");
                }
                if (zip)
                {
                    using var z = System.IO.Compression.ZipFile.Open(archive, ZipArchiveMode.Create);
                    z.CreateEntryFromFile(stage, entry, CompressionLevel.Optimal);
                }
                token.ThrowIfCancellationRequested();
                File.Move(zip ? archive : stage, output, overwrite: false);
                return output;
            }
            finally
            {
                foreach (var temp in new[] { stage, stage + "-journal", stage + "-shm", stage + "-wal", archive })
                    File.Delete(temp);
            }
        }
    }
}
