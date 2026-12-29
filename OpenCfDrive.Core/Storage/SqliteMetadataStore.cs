using System.Globalization;
using Microsoft.Data.Sqlite;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Control;

namespace OpenCfDrive.Core.Storage;

public sealed class SqliteMetadataStore
{
    private readonly string _dbPath;
    private readonly string _connectionString;

    internal static string ConnectionString(string path)
    {
        var options = new SqliteConnectionStringBuilder { DataSource = path };
        // Leave space for WAL, SHM and journal suffixes. Use the same VFS for pool release.
        if (OperatingSystem.IsWindows() && Path.IsPathFullyQualified(path) && path.Length >= 248)
        {
            options.Vfs = "win32-longpath";
            var full = Path.GetFullPath(path);
            if (!full.StartsWith(@"\\?\", StringComparison.Ordinal))
                options.DataSource = full.StartsWith(@"\\", StringComparison.Ordinal)
                    ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
        }
        return options.ToString();
    }

    // Strip a directory marker, then trim every non-slash character from the right.
    // SQLite rtrim takes a set of characters. This leaves exactly "parent/" or "".
    // Use built-ins so old clients can still write a database after the upgrade.
    private const string ParentSql = "rtrim(rtrim(RemotePath, '/'), replace(RemotePath, '/', ''))";

    /// <summary>Whether <see cref="Initialize"/> put the database in WAL mode (see there).</summary>
    private bool _wal;
    private long _revision;
    internal event Action<string, string>? FileWritten;
    internal long StructuralRevision => Interlocked.Read(ref _structural);
    internal long Revision => Interlocked.Read(ref _revision);
    private long _structural;
    private void Changed(bool structural = true)
    {
        if (structural) Interlocked.Increment(ref _structural);
        Interlocked.Increment(ref _revision);
    }

    public SqliteMetadataStore(string dbPath)
    {
        _dbPath = dbPath;
        _connectionString = ConnectionString(dbPath);
    }

    public string DbPath => _dbPath;

    /// <summary>
    /// The state database, for the service as it starts; a new drive gets a new
    /// one. If the folder is a drive already, its database has to be there, and
    /// it has to open. With an empty one instead, what was downloaded here would
    /// count as edited, and go over what the server has by now. And it has to be
    /// this remote's: with another's, everything that remote does not have would
    /// be deleted here, and deletes still to be sent would go to the wrong server.
    /// </summary>
    /// <param name="dbPath">Where it is.</param>
    /// <param name="isDrive">The folder is registered as a drive. (Windows says so of any folder inside one, too.)</param>
    /// <param name="remote">The remote the drive is to sync with (see <see cref="SyncStatePaths.NormalizeRemote"/>).</param>
    /// <exception cref="InvalidDataException">There is none, it does not open, or it is another remote's. The message is for the user.</exception>
    public static SqliteMetadataStore Open(string dbPath, bool isDrive, string remote)
    {
        const string WayOut = "choose a new, empty drive folder in Settings, outside OneDrive and other synced folders. What was downloaded or edited here stays in the old one.";
        if (isDrive && new FileInfo(dbPath) is not { Exists: true, Length: > 0 })
        {
            throw new InvalidDataException($"The drive's database is missing, so nothing is synced. To go on, {WayOut} (It was '{dbPath}'.)");
        }

        try
        {
            var store = new SqliteMetadataStore(dbPath);
            store.Initialize();
            var its = store.Remote;
            if (its is null)
            {
                store.Remote = remote;
            }
            else if (its != remote)
            {
                throw new InvalidDataException(
                    $"This drive folder belongs to {its}, not to {remote}, so nothing is synced. Choose {its} again in Settings, " +
                    $"or a new, empty drive folder for {remote}. (If {its} was only renamed in rclone's config, give it its old name back there.)");
            }

            return store;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SqliteException)
        {
            throw new InvalidDataException(
                $"The drive's database could not be opened, so nothing is synced. To try again, choose Restart syncing in the icon's menu. If that does not help, {WayOut} " +
                $"({ex.Message} '{dbPath}')",
                ex);
        }
    }

    /// <summary>The remote whose files this database is about, or null if it does not say (a new one).</summary>
    public string? Remote
    {
        get => GetConfig("RcloneFs") is { Length: > 0 } remote ? remote : null;
        set => SetConfig("RcloneFs", value ?? "");
    }

    /// <summary>Where the downloads that wait to be put in place are, next to the database (<see cref="CloudFiles.KeptVersions"/>).</summary>
    public static string DownloadsFolder(string dbPath) => dbPath + "-new";

    /// <summary>
    /// Deletes a state database, its SQLite side files, and the downloads
    /// waiting next to it. Its drive's service must not be running.
    /// </summary>
    public static void Delete(string dbPath)
    {
        // A disposed connection stays open in Microsoft.Data.Sqlite's pool and
        // keeps the file in use, so this process's own earlier reads would make
        // the delete fail as if another process held it.
        ReleasePool(dbPath);

        foreach (var path in new[] { dbPath, dbPath + "-journal", dbPath + "-wal", dbPath + "-shm" })
        {
            // A just-closed handle can still be released by Windows after pool
            // shutdown. Retry sharing violations only, never access failures.
            for (int attempt = 0; ; attempt++)
            {
                try { File.Delete(path); break; }
                catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020) && attempt < 4)
                {
                    Thread.Sleep(25 << attempt);
                    ReleasePool(dbPath);
                }
            }
        }

        if (Directory.Exists(DownloadsFolder(dbPath)))
        {
            Directory.Delete(DownloadsFolder(dbPath), recursive: true);
        }
    }

    /// <summary>Release only this drive's file handles when its session is closed.</summary>
    public static void ReleasePool(string dbPath)
    {
        using var connection = new SqliteConnection(ConnectionString(dbPath));
        SqliteConnection.ClearPool(connection);
    }

    public void Initialize()
    {
        var dir = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        using var connection = Open();

        // Kept as Nextcloud's desktop client keeps its journal: in WAL mode,
        // where a commit needs no flush of its own (synchronous=NORMAL, which
        // WAL keeps safe from corruption: a crash can lose only the last
        // commits). The answer is the mode it is in now: where SQLite cannot
        // switch (another process has the database open), every commit is
        // still flushed, SQLite's default, and it is tried again at the next
        // start.
        using (var journal = connection.CreateCommand())
        {
            journal.CommandText = "PRAGMA journal_mode=WAL;";
            _wal = string.Equals(journal.ExecuteScalar() as string, "wal", StringComparison.OrdinalIgnoreCase);
        }

        using var command = connection.CreateCommand();
        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS Files (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                RemotePath TEXT NOT NULL UNIQUE,
                LocalPath TEXT NOT NULL,
                FileIdentity TEXT NOT NULL DEFAULT '',
                FileId INTEGER NOT NULL DEFAULT 0,
                IsPlaceholder INTEGER NOT NULL DEFAULT 0,
                IsHydrated INTEGER NOT NULL DEFAULT 0,
                InSync INTEGER NOT NULL DEFAULT 0,
                IsDirectory INTEGER NOT NULL DEFAULT 0,
                Size INTEGER NOT NULL DEFAULT 0,
                ModifiedUtc TEXT,
                LocalSize INTEGER,
                LocalWriteUtc INTEGER,
                Hash TEXT,
                Listed INTEGER NOT NULL DEFAULT 0,
                CreatedUtc TEXT NOT NULL DEFAULT (datetime('now'))
            );
        ";
        command.ExecuteNonQuery();

        // The columns v0.1.0, the first release, did not have yet.
        EnsureColumn(connection, "Hash", "TEXT");
        EnsureColumn(connection, "Listed", "INTEGER NOT NULL DEFAULT 0");

        using var indexes = connection.CreateCommand();
        indexes.CommandText = @"
            -- Earlier versions made these; no query needs them (RemotePath has
            -- the index of its UNIQUE).
            DROP INDEX IF EXISTS idx_files_remote_path;
            DROP INDEX IF EXISTS idx_files_local_path;
            DROP INDEX IF EXISTS idx_files_file_identity;
            DROP INDEX IF EXISTS idx_files_file_id;
            CREATE INDEX IF NOT EXISTS idx_synced_file_id ON Files(FileId) WHERE FileId <> 0 AND IsDirectory = 0;
            -- Local paths are looked up ignoring case, as Windows names them: this
            -- index serves that (one that minds case cannot), else each lookup
            -- reads every row, and a scan of the drive takes minutes.
            CREATE INDEX IF NOT EXISTS idx_files_local_path_nocase ON Files(LocalPath COLLATE NOCASE);
            CREATE INDEX IF NOT EXISTS idx_files_parent ON Files(" + ParentSql + @");
            CREATE INDEX IF NOT EXISTS idx_files_directories ON Files(Id) WHERE IsDirectory = 1;
            -- Only the few conflict copies, so that looking for them at every
            -- sync run reads those alone (see GetConflictCopies).
            CREATE INDEX IF NOT EXISTS idx_files_conflict_copies ON Files(LocalPath) WHERE " + IsConflictCopy + @";
        ";
        indexes.ExecuteNonQuery();

        // Config table for engine settings (no machine env needed)
        using var configTable = connection.CreateCommand();
        configTable.CommandText = @"
            CREATE TABLE IF NOT EXISTS Config (
                Key TEXT PRIMARY KEY,
                Value TEXT NOT NULL DEFAULT ''
            );
        ";
        configTable.ExecuteNonQuery();

        // Validate legacy rows once. New rows use AUTOINCREMENT. A rename
        // can change an older row, so move the checkpoint back in that same
        // transaction (including writes by older versions of the client).
        using (var migration = connection.BeginTransaction())
        using (var validate = connection.CreateCommand())
        {
            var names = new ServerNames.SequentialCheck();
            connection.CreateFunction("usable", (string path) => names.Accept(path));
            validate.Transaction = migration;
            validate.CommandText = @"
                CREATE TRIGGER IF NOT EXISTS validate_renamed_path AFTER UPDATE OF RemotePath ON Files
                WHEN OLD.RemotePath <> NEW.RemotePath
                BEGIN
                    UPDATE Config SET Value=NEW.Id-1
                    WHERE Key='PathsValidatedV1' AND CAST(Value AS INTEGER)>=NEW.Id;
                END;
                DELETE FROM Files WHERE Id > COALESCE(
                    (SELECT CAST(Value AS INTEGER) FROM Config WHERE Key='PathsValidatedV1'), 0)
                    AND NOT usable(RemotePath);
                INSERT INTO Config(Key,Value) VALUES ('PathsValidatedV1', (SELECT IFNULL(MAX(Id),0) FROM Files))
                ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value WHERE Value<>excluded.Value;";
            validate.ExecuteNonQuery();
            migration.Commit();
        }

        // Deletes and renames the user made that could not reach the server
        // (offline), in the order they were made. Kept across restarts, like
        // Nextcloud's journal, until they are sent.
        using var pendingTable = connection.CreateCommand();
        pendingTable.CommandText = @"
            CREATE TABLE IF NOT EXISTS PendingChanges (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Kind TEXT NOT NULL,
                RemotePath TEXT NOT NULL,
                LocalPath TEXT NOT NULL,
                NewLocalPath TEXT,
                FileId INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS IX_PendingChanges_Lookup
                ON PendingChanges (Kind, RemotePath, IFNULL(NewLocalPath, ''));
        ";
        pendingTable.ExecuteNonQuery();
        EnsureColumn(connection, "FileId", "INTEGER NOT NULL DEFAULT 0", table: "PendingChanges");

        // The files lately sent and downloaded, for the app's list of them.
        using var transfersTable = connection.CreateCommand();
        transfersTable.CommandText = @"
            CREATE TABLE IF NOT EXISTS Transfers (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Kind TEXT NOT NULL,
                Path TEXT NOT NULL,
                Size INTEGER NOT NULL,
                State TEXT NOT NULL,
                Time TEXT NOT NULL,
                Problem TEXT
            );
        ";
        transfersTable.ExecuteNonQuery();
    }

    /// <summary>
    /// A conflict copy, or something in a folder that is one: the same words
    /// in the index and in the query, or SQLite does not use the index.
    /// </summary>
    private const string IsConflictCopy = $"instr(RemotePath, '{ConflictCopies.Marker}') > 0";

    /// <summary>The local paths of the conflict copies among the tracked files and folders.</summary>
    public IReadOnlyList<string> GetConflictCopies()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT LocalPath FROM Files WHERE {IsConflictCopy};";
        using var reader = command.ExecuteReader();
        var results = new List<string>();
        while (reader.Read())
        {
            var localPath = reader.GetString(0);
            if (ConflictCopies.IsConflictCopy(Path.GetFileName(localPath)))
            {
                results.Add(localPath);
            }
        }

        return results;
    }

    private static void EnsureColumn(SqliteConnection connection, string name, string definition, string table = "Files")
    {
        using var check = connection.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM pragma_table_info(@table) WHERE name = @name;";
        check.Parameters.AddWithValue("@table", table);
        check.Parameters.AddWithValue("@name", name);
        var exists = Convert.ToInt64(check.ExecuteScalar() ?? 0L) > 0;
        if (exists)
        {
            return;
        }

        using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {name} {definition};";
        alter.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        if (_wal)
        {
            // Per connection, so on each one.
            using var synchronous = connection.CreateCommand();
            synchronous.CommandText = "PRAGMA synchronous=NORMAL;";
            synchronous.ExecuteNonQuery();
        }

        return connection;
    }

    /// <param name="size">The server's size.</param>
    /// <param name="modifiedUtc">The server's modification time.</param>
    /// <param name="localSize">
    /// The local file's size when it was last in sync, with
    /// <paramref name="localWriteUtc"/> its write time; null when it has the
    /// server's (as a placeholder made from the listing does).
    /// </param>
    /// <param name="hash">The server's content hash ("type:value"), null when unknown.</param>
    public void UpsertFile(
        string remotePath,
        string localPath,
        string fileIdentity,
        long fileId,
        bool isPlaceholder,
        bool isDirectory,
        long size,
        DateTimeOffset? modifiedUtc,
        bool inSync = false,
        long? localSize = null,
        DateTime? localWriteUtc = null,
        string? hash = null) =>
        UpsertFiles([new FileRow(remotePath, localPath, fileIdentity, fileId, isPlaceholder, isDirectory, size, modifiedUtc, inSync, localSize, localWriteUtc, hash)]);

    /// <summary>
    /// <see cref="UpsertFile"/> for many rows, in one transaction: one commit
    /// for all of them. A folder's listing writes a row per new item, and
    /// 10,000 commits of one row each took 32 s.
    /// </summary>
    public void UpsertFiles(IReadOnlyCollection<FileRow> rows) => UpsertFiles(rows, markDirectoriesListed: false);

    // Intake has already inspected every adopted folder. Save its populated
    // flag with its row instead of committing once more for each directory.
    internal void UpsertFiles(IReadOnlyCollection<FileRow> rows, bool markDirectoriesListed)
    {
        if (rows.Count == 0)
        {
            return;
        }

        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = @"
            INSERT INTO Files(RemotePath, LocalPath, FileIdentity, FileId, IsPlaceholder, IsDirectory, Size, ModifiedUtc, InSync, LocalSize, LocalWriteUtc, Hash, Listed)
            VALUES (@remotePath, @localPath, @fileIdentity, @fileId, @isPlaceholder, @isDirectory, @size, @modifiedUtc, @inSync, @localSize, @localWriteUtc, @hash, @listed)
            ON CONFLICT(RemotePath) DO UPDATE SET
                LocalPath = excluded.LocalPath,
                FileIdentity = excluded.FileIdentity,
                FileId = excluded.FileId,
                IsPlaceholder = excluded.IsPlaceholder,
                IsDirectory = excluded.IsDirectory,
                Size = excluded.Size,
                ModifiedUtc = excluded.ModifiedUtc,
                InSync = excluded.InSync,
                LocalSize = excluded.LocalSize,
                LocalWriteUtc = excluded.LocalWriteUtc,
                Listed = MAX(Files.Listed, excluded.Listed),
                Hash = excluded.Hash;
        ";
        var listed = command.Parameters.Add("@listed", SqliteType.Integer);
        var hash = command.Parameters.Add("@hash", SqliteType.Text);
        var remotePath = command.Parameters.Add("@remotePath", SqliteType.Text);
        var localPath = command.Parameters.Add("@localPath", SqliteType.Text);
        var fileIdentity = command.Parameters.Add("@fileIdentity", SqliteType.Text);
        var fileId = command.Parameters.Add("@fileId", SqliteType.Integer);
        var isPlaceholder = command.Parameters.Add("@isPlaceholder", SqliteType.Integer);
        var isDirectory = command.Parameters.Add("@isDirectory", SqliteType.Integer);
        var size = command.Parameters.Add("@size", SqliteType.Integer);
        var modifiedUtc = command.Parameters.Add("@modifiedUtc", SqliteType.Text);
        var inSync = command.Parameters.Add("@inSync", SqliteType.Integer);
        var localSize = command.Parameters.Add("@localSize", SqliteType.Integer);
        var localWriteUtc = command.Parameters.Add("@localWriteUtc", SqliteType.Integer);

        foreach (var row in rows)
        {
            listed.Value = markDirectoriesListed && row.IsDirectory ? 1 : 0;
            hash.Value = row.Hash ?? (object)DBNull.Value;
            remotePath.Value = row.RemotePath;
            localPath.Value = row.LocalPath;
            fileIdentity.Value = row.FileIdentity;
            fileId.Value = row.FileId;
            isPlaceholder.Value = row.IsPlaceholder ? 1 : 0;
            isDirectory.Value = row.IsDirectory ? 1 : 0;
            size.Value = row.Size;
            modifiedUtc.Value = row.ModifiedUtc?.UtcDateTime.ToString("O") ?? (object)DBNull.Value;
            inSync.Value = row.InSync ? 1 : 0;
            localSize.Value = row.LocalSize ?? (object)DBNull.Value;
            localWriteUtc.Value = row.LocalWriteUtc?.ToUniversalTime().Ticks ?? (object)DBNull.Value;
            command.ExecuteNonQuery();
        }

        transaction.Commit();
        Changed(structural: false);
        if (FileWritten is { } notify)
            foreach (var row in rows)
                if (!row.IsDirectory) notify(row.LocalPath, row.RemotePath);
    }

    internal FileRecord? UniqueFileById(long id)
    {
        if (id == 0) return null;
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT * FROM Files WHERE FileId = $id AND FileId <> 0 AND IsDirectory = 0 LIMIT 2";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var row = FileRecord.FromReader(reader);
        return reader.Read() ? null : row;
    }

    public FileRecord? GetByRemotePath(string remotePath)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM Files WHERE RemotePath = @remotePath LIMIT 1;";
        command.Parameters.AddWithValue("@remotePath", remotePath);
        using var reader = command.ExecuteReader();
        return reader.Read() ? FileRecord.FromReader(reader) : null;
    }

    /// <summary>
    /// The item at a local path, in whatever case (Windows ignores it): the
    /// one of exactly this name first, as a server can have two.
    /// </summary>
    public FileRecord? GetByLocalPath(string localPath)
    {
        using var lookup = OpenLocalLookup();
        return lookup.Find(localPath);
    }

    // Keep the prepared statement, not a long-lived read transaction.
    internal LocalLookup OpenLocalLookup() => new(Open());

    internal sealed class LocalLookup : IDisposable
    {
        private readonly SqliteConnection connection;
        private readonly SqliteCommand command;
        private readonly SqliteParameter path;

        internal LocalLookup(SqliteConnection db)
        {
            connection = db;
            command = db.CreateCommand();
            command.CommandText = "SELECT * FROM Files WHERE LocalPath = @localPath COLLATE NOCASE ORDER BY LocalPath = @localPath COLLATE BINARY DESC LIMIT 1;";
            path = command.Parameters.Add("@localPath", SqliteType.Text);
        }

        public FileRecord? Find(string localPath)
        {
            path.Value = localPath;
            using var reader = command.ExecuteReader();
            return reader.Read() ? FileRecord.FromReader(reader) : null;
        }

        public void Dispose()
        {
            command.Dispose();
            connection.Dispose();
        }
    }

    public void MarkHydrated(string remotePath)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Files SET IsHydrated = 1 WHERE RemotePath = @remotePath;";
        command.Parameters.AddWithValue("@remotePath", remotePath);
        command.ExecuteNonQuery();
    }

    public void MarkDehydrated(string remotePath)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Files SET IsHydrated = 0 WHERE RemotePath = @remotePath;";
        command.Parameters.AddWithValue("@remotePath", remotePath);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// A folder was listed from the server. Kept with its row (moved with it
    /// by a rename, gone with it): a folder listed before, empty ones
    /// included, is answered from disk when it cannot be listed now.
    /// </summary>
    /// <param name="directory">Its server path ('/' separated, with or without the trailing '/').</param>
    public void MarkListed(string directory)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Files SET Listed = 1 WHERE RemotePath = @remotePath AND IsDirectory = 1 AND Listed = 0;";
        command.Parameters.AddWithValue("@remotePath", directory.TrimEnd('/') + "/");
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// The folder is made anew here, with nothing in it: Windows has it listed
    /// when it is opened, whatever was listed under its name before.
    /// </summary>
    public void MarkNotListed(string directory)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Files SET Listed = 0 WHERE RemotePath = @remotePath AND Listed = 1;";
        command.Parameters.AddWithValue("@remotePath", directory.TrimEnd('/') + "/");
        command.ExecuteNonQuery();
    }

    /// <summary>Whether <see cref="MarkListed"/> was done for this folder.</summary>
    public bool WasListed(string directory)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM Files WHERE RemotePath = @remotePath AND IsDirectory = 1 AND Listed = 1;";
        command.Parameters.AddWithValue("@remotePath", directory.TrimEnd('/') + "/");
        return command.ExecuteScalar() is not null;
    }

    /// <summary>
    /// Records the server's current metadata for a file, which the local copy
    /// now has too. <paramref name="dehydrated"/> is true when the local copy
    /// was dropped because the server content changed.
    /// </summary>
    public void UpdateRemoteMetadata(string remotePath, long size, DateTimeOffset? modifiedUtc, bool dehydrated, string? hash = null)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"
            UPDATE Files
               SET Size = @size,
                   ModifiedUtc = @modifiedUtc,
                   Hash = @hash,
                   LocalSize = NULL,
                   LocalWriteUtc = NULL,
                   InSync = 1,
                   IsHydrated = CASE WHEN @dehydrated = 1 THEN 0 ELSE IsHydrated END
             WHERE RemotePath = @remotePath;";
        command.Parameters.AddWithValue("@remotePath", remotePath);
        command.Parameters.AddWithValue("@size", size);
        command.Parameters.AddWithValue("@modifiedUtc", modifiedUtc?.UtcDateTime.ToString("O") ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@hash", hash ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@dehydrated", dehydrated ? 1 : 0);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Records the file's own size and write time when it was last in sync,
    /// when they are not the server's (a download restarted as a version the
    /// server gave no time for keeps the file's own time).
    /// </summary>
    /// <param name="localSize">Null, with <paramref name="localWriteUtc"/>, for the server's (as a placeholder made from a listing has).</param>
    public void RecordLocalVersion(string remotePath, long? localSize, DateTime? localWriteUtc)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"
            UPDATE Files
               SET LocalSize = @localSize,
                   LocalWriteUtc = @localWriteUtc
             WHERE RemotePath = @remotePath;";
        command.Parameters.AddWithValue("@remotePath", remotePath);
        command.Parameters.AddWithValue("@localSize", localSize ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@localWriteUtc", localWriteUtc?.ToUniversalTime().Ticks ?? (object)DBNull.Value);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Puts back the versions a row had (the server's and the file's own),
    /// as read before they were changed for something that then failed.
    /// </summary>
    public void RestoreVersions(FileRecord before)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"
            UPDATE Files
               SET Size = @size,
                   ModifiedUtc = @modifiedUtc,
                   Hash = @hash,
                   LocalSize = @localSize,
                   LocalWriteUtc = @localWriteUtc,
                   InSync = @inSync
             WHERE RemotePath = @remotePath;";
        command.Parameters.AddWithValue("@remotePath", before.RemotePath);
        command.Parameters.AddWithValue("@size", before.Size);
        command.Parameters.AddWithValue("@modifiedUtc", before.ModifiedUtc ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@hash", before.Hash ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@localSize", before.LocalSize ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@localWriteUtc", before.LocalWriteUtc?.ToUniversalTime().Ticks ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@inSync", before.InSync ? 1 : 0);
        command.ExecuteNonQuery();
    }

    /// <summary>Records the server's hash of a file this client knew without one.</summary>
    public void SetHash(string remotePath, string hash)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Files SET Hash = @hash WHERE RemotePath = @remotePath;";
        command.Parameters.AddWithValue("@remotePath", remotePath);
        command.Parameters.AddWithValue("@hash", hash);
        command.ExecuteNonQuery();
    }

    /// <summary>Records which item on this PC it is.</summary>
    public void SetFileId(string remotePath, long fileId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Files SET FileId = @fileId WHERE RemotePath = @remotePath;";
        command.Parameters.AddWithValue("@remotePath", remotePath);
        command.Parameters.AddWithValue("@fileId", fileId);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// The rows below a directory whose file ids are known. Found by the
    /// index: asked for each folder deleted, and each file deleted that was
    /// not sent yet.
    /// </summary>
    public IReadOnlyList<FileRecord> GetWithFileIdIn(string directoryRemotePath)
    {
        var directory = directoryRemotePath.TrimEnd('/');
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM Files WHERE RemotePath > @from AND RemotePath < @to AND FileId <> 0;";
        command.Parameters.AddWithValue("@from", directory + "/");
        command.Parameters.AddWithValue("@to", directory + "0"); // the character after '/'
        using var reader = command.ExecuteReader();
        var results = new List<FileRecord>();
        while (reader.Read())
        {
            results.Add(FileRecord.FromReader(reader));
        }

        return results;
    }

    /// <summary>Forgets every hash: the remote now keeps another kind (it was reconfigured).</summary>
    public void ClearHashes()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Files SET Hash = NULL WHERE Hash IS NOT NULL;";
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Tracked items directly inside a sync-root-relative directory ('/'
    /// separated, empty for the root). Directory rows end in '/'.
    /// </summary>
    public IReadOnlyList<FileRecord> GetChildren(string relativeDirectory) => ReadChildren(relativeDirectory).ToList();

    internal IEnumerable<FileRecord> ReadChildren(string relativeDirectory, CancellationToken ct = default)
    {
        var prefix = relativeDirectory.Length == 0 ? string.Empty : relativeDirectory.TrimEnd('/') + "/";
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM Files WHERE {ParentSql} = @prefix AND RemotePath <> @prefix ORDER BY Id;";
        command.Parameters.AddWithValue("@prefix", prefix);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            yield return FileRecord.FromReader(reader);
        }
    }

    // A short-lived, exact-case shortcut for startup discovery. A missing,
    // ambiguous or different tuple always falls back to the live lookup.
    internal Dictionary<string, (long Size, long WriteTime)> ReadChildStamps(
        string relativeDirectory, CancellationToken ct, int limit = 65536)
    {
        var stamps = new Dictionary<string, (long, long)>(StringComparer.Ordinal);
        foreach (var row in ReadChildren(relativeDirectory, ct).Take(limit))
        {
            if (row.IsDirectory) continue;
            var stamp = row.SyncedLocalState is { } synced
                ? (synced.Size, synced.WriteUtc.ToFileTimeUtc()) : (-1L, 0L);
            if (!stamps.TryAdd(row.LocalPath, stamp))
                stamps[row.LocalPath] = (-1L, 0L);
        }
        return stamps;
    }

    // One read snapshot: never tell Explorer a folder is complete after checking
    // only the first page. The caller can stop at the first missing item.
    internal bool AllChildrenPresent(string relativeDirectory, Func<string, bool> present, out bool any)
    {
        var prefix = relativeDirectory.Length == 0 ? string.Empty : relativeDirectory.TrimEnd('/') + "/";
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT LocalPath FROM Files WHERE {ParentSql} = @prefix AND RemotePath <> @prefix;";
        command.Parameters.AddWithValue("@prefix", prefix);
        using var reader = command.ExecuteReader();
        any = false;
        while (reader.Read())
        {
            any = true;
            if (!present(reader.GetString(0))) return false;
        }
        return true;
    }

    internal IEnumerable<(string RemotePath, string LocalPath)> ReadPaths(bool filesOnly, CancellationToken ct = default)
        => ScanPaths(filesOnly, parentsOnly: false, ct);

    internal IEnumerable<(string Parent, string LocalPath)> ReadFileParents(CancellationToken ct)
        => ScanPaths(filesOnly: true, parentsOnly: true, ct);

    // Drop the read lock before touching the filesystem. Bound the walk by the
    // starting high water mark so continuous uploads cannot extend it forever.
    private IEnumerable<(string, string)> ScanPaths(bool filesOnly, bool parentsOnly, CancellationToken ct)
    {
        const int batch = 1024;
        long last = 0;
        long high;
        bool utf8 = false;
        byte[] previous = [];
        string parent = "";
        using (var db = Open())
        using (var max = db.CreateCommand())
        {
            if (parentsOnly)
            {
                max.CommandText = "PRAGMA encoding;";
                utf8 = max.ExecuteScalar() is "UTF-8";
            }
            max.CommandText = "SELECT IFNULL(MAX(Id),0) FROM Files;";
            high = (long)max.ExecuteScalar()!;
        }
        var page = new List<(string, string)>(batch);
        while (last < high)
        {
            ct.ThrowIfCancellationRequested();
            page.Clear();
            using (var db = Open())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT Id,RemotePath,LocalPath FROM Files WHERE Id>@last AND Id<=@high " +
                    (filesOnly ? "AND IsDirectory=0 " : "") + "ORDER BY Id LIMIT @limit;";
                cmd.Parameters.AddWithValue("@last", last);
                cmd.Parameters.AddWithValue("@high", high);
                cmd.Parameters.AddWithValue("@limit", batch);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    last = reader.GetInt64(0);
                    string remote = !parentsOnly ? reader.GetString(1) :
                        utf8 ? ReadParent(reader, ref previous, ref parent) : FolderPollSchedule.ParentOf(reader.GetString(1));
                    page.Add((remote, reader.GetString(2)));
                }
            }
            foreach (var row in page)
            {
                ct.ThrowIfCancellationRequested();
                yield return row;
            }
            if (page.Count < batch) yield break;
        }
    }

    // The scheduling pass needs the remote parent, never the file name.
    // Use the current SQLite row only here. Copy the prefix when it changes,
    // before reading another column or advancing the reader. No native memory
    // escapes the row, and a different local path cannot affect the result.
    private static string ReadParent(SqliteDataReader reader, ref byte[] previous, ref string parent)
    {
        var path = SQLitePCL.raw.sqlite3_column_blob(reader.Handle, 1).TrimEnd((byte)'/');
        int slash = path.LastIndexOf((byte)'/');
        if (slash <= 0) return string.Empty;
        var prefix = path[..slash];
        if (!prefix.SequenceEqual(previous))
        {
            previous = prefix.ToArray();
            parent = System.Text.Encoding.UTF8.GetString(prefix);
        }
        return parent;
    }

    private static SqliteCommand TreeQuery(SqliteConnection connection, string directory, string projection)
    {
        var cmd = connection.CreateCommand();
        // With BINARY ordering '0' follows '/'. No LIKE escaping or prefix collisions.
        cmd.CommandText = projection + " WHERE RemotePath >= @start AND RemotePath < @end;";
        cmd.Parameters.AddWithValue("@start", directory.TrimEnd('/') + "/");
        cmd.Parameters.AddWithValue("@end", directory.TrimEnd('/') + "0");
        return cmd;
    }

    internal bool HasTree(string directory)
    {
        using var connection = Open();
        using var cmd = TreeQuery(connection, directory, "SELECT 1 FROM Files");
        return cmd.ExecuteScalar() != null;
    }

    /// <summary>Rows at or below a directory (the directory row ends in '/').</summary>
    public IReadOnlyList<FileRecord> GetTree(string directoryRemotePath)
    {
        using var connection = Open();
        using var command = TreeQuery(connection, directoryRemotePath, "SELECT * FROM Files");
        using var reader = command.ExecuteReader();
        var results = new List<FileRecord>();
        while (reader.Read())
        {
            results.Add(FileRecord.FromReader(reader));
        }

        return results;
    }

    /// <summary>
    /// Re-keys a directory and everything below it after a rename/move: remote
    /// paths, identities (which equal the remote paths) and local paths. A
    /// local path is made from the new remote path below the folder, not from
    /// the local path the row had: that may already point elsewhere (a folder
    /// moved aside under a conflict name, then moved on the server).
    /// </summary>
    public int RenameTree(string oldDirectory, string newDirectory, string newLocalDirectory)
    {
        var oldPrefix = oldDirectory.TrimEnd('/') + "/";
        var newPrefix = newDirectory.TrimEnd('/') + "/";
        var newLocal = Path.TrimEndingDirectorySeparator(newLocalDirectory);

        // Rows left at the new name describe what the server no longer has
        // there: it had nothing when the folder was moved over it. Only
        // while there is something to move: a move recorded already keeps
        // its rows.
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = @"
            DELETE FROM Files
             WHERE RemotePath >= @newPrefix AND RemotePath < @newEnd
               AND substr(RemotePath, 1, length(@oldPrefix)) <> @oldPrefix
               AND EXISTS (SELECT 1 FROM Files WHERE RemotePath >= @oldPrefix AND RemotePath < @oldEnd);
            UPDATE Files
               SET RemotePath = @newPrefix || substr(RemotePath, length(@oldPrefix) + 1),
                   FileIdentity = @newPrefix || substr(FileIdentity, length(@oldPrefix) + 1),
                   LocalPath = CASE
                       WHEN length(RemotePath) = length(@oldPrefix) THEN @newLocal
                       ELSE @newLocal || @separator || replace(rtrim(substr(RemotePath, length(@oldPrefix) + 1), '/'), '/', @separator)
                   END
             WHERE RemotePath >= @oldPrefix AND RemotePath < @oldEnd;";
        command.Parameters.AddWithValue("@oldEnd", oldDirectory.TrimEnd('/') + "0");
        command.Parameters.AddWithValue("@newEnd", newDirectory.TrimEnd('/') + "0");
        command.Parameters.AddWithValue("@oldPrefix", oldPrefix);
        command.Parameters.AddWithValue("@newPrefix", newPrefix);
        command.Parameters.AddWithValue("@newLocal", newLocal);
        command.Parameters.AddWithValue("@separator", Path.DirectorySeparatorChar.ToString());
        var renamed = command.ExecuteNonQuery();
        transaction.Commit();
        Changed();
        return renamed;
    }

    /// <summary>Removes a directory row and every row below it.</summary>
    public int DeleteTree(string directoryRemotePath)
    {
        using var connection = Open();
        using var command = TreeQuery(connection, directoryRemotePath, "DELETE FROM Files");
        var deleted = command.ExecuteNonQuery();
        if (deleted > 0) Changed();
        return deleted;
    }

    /// <summary>Removes a tracked item after it was deleted locally and remotely.</summary>
    public bool DeleteByRemotePath(string remotePath)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Files WHERE RemotePath = @remotePath;";
        command.Parameters.AddWithValue("@remotePath", remotePath);
        var deleted = command.ExecuteNonQuery() > 0;
        if (deleted) Changed();
        return deleted;
    }

    /// <summary>
    /// Re-keys a tracked item after a local rename/move. A row left at the
    /// new name describes what the server no longer has there (it had
    /// nothing when the item was moved over it), and goes; unless there is
    /// nothing to move (a move recorded already keeps its row).
    /// </summary>
    public bool RenameRemotePath(string oldRemotePath, string newRemotePath, string newLocalPath, string newFileIdentity)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = @"
            DELETE FROM Files
             WHERE RemotePath = @newRemotePath AND @newRemotePath <> @oldRemotePath
               AND EXISTS (SELECT 1 FROM Files WHERE RemotePath = @oldRemotePath);
            UPDATE Files
               SET RemotePath = @newRemotePath,
                   LocalPath = @newLocalPath,
                   FileIdentity = @newFileIdentity
             WHERE RemotePath = @oldRemotePath;";
        command.Parameters.AddWithValue("@oldRemotePath", oldRemotePath);
        command.Parameters.AddWithValue("@newRemotePath", newRemotePath);
        command.Parameters.AddWithValue("@newLocalPath", newLocalPath);
        command.Parameters.AddWithValue("@newFileIdentity", newFileIdentity);
        command.ExecuteNonQuery();
        transaction.Commit();
        Changed();
        return GetByRemotePath(newRemotePath) is not null;
    }

    /// <summary>How many files and folders the drive tracks.</summary>
    public int Count()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Files;";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    /// <summary>The tracked folders (their rows end in '/').</summary>
    public IReadOnlyList<FileRecord> GetDirectories()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM Files WHERE IsDirectory = 1 ORDER BY Id;";
        using var reader = command.ExecuteReader();
        var results = new List<FileRecord>();
        while (reader.Read())
        {
            results.Add(FileRecord.FromReader(reader));
        }

        return results;
    }

    public IReadOnlyList<FileRecord> GetAll()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM Files ORDER BY Id;";
        using var reader = command.ExecuteReader();
        var results = new List<FileRecord>();
        while (reader.Read())
        {
            results.Add(FileRecord.FromReader(reader));
        }

        return results;
    }

    // Remote object IDs survive changes to names, timestamps and file contents.
    // Keep the index scoped to this drive's database and batch directory writes.
    public void InitializeObjectIndex()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS RemoteObjects(Path TEXT PRIMARY KEY, ObjectId TEXT NOT NULL) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS RemoteIds ON RemoteObjects(ObjectId);
            """;
        cmd.ExecuteNonQuery();
    }

    public void RememberObjects(IEnumerable<(string Path, string Id)> rows, string? movedFrom = null, string? treeTarget = null)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        if (movedFrom != null)
        {
            cmd.CommandText = "DELETE FROM RemoteObjects WHERE Path=$old";
            cmd.Parameters.AddWithValue("$old", movedFrom);
            if (treeTarget != null)
            {
                // Binary comparison: every path under old/ precedes old0.
                cmd.CommandText += treeTarget.Length == 0
                    ? "; DELETE FROM RemoteObjects WHERE Path >= $old || '/' AND Path < $old || '0'"
                    : "; UPDATE RemoteObjects SET Path=$dest || substr(Path,length($old)+1) WHERE Path >= $old || '/' AND Path < $old || '0'";
                if (treeTarget.Length > 0) cmd.Parameters.AddWithValue("$dest", treeTarget);
            }
            cmd.ExecuteNonQuery();
            cmd.Parameters.Clear();
        }
        cmd.CommandText = "INSERT OR IGNORE INTO RemoteObjects(Path,ObjectId) VALUES($path,$id)";
        var path = cmd.Parameters.Add("$path", SqliteType.Text);
        var id = cmd.Parameters.Add("$id", SqliteType.Text);
        foreach (var row in rows)
        {
            path.Value = row.Path;
            id.Value = row.Id;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public string? ObjectAt(string path)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT ObjectId FROM RemoteObjects WHERE Path=$path";
        cmd.Parameters.AddWithValue("$path", path);
        return cmd.ExecuteScalar() as string;
    }

    public string? PathForObject(string id)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Path FROM RemoteObjects WHERE ObjectId=$id LIMIT 1";
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() as string;
    }

    public bool KnowsObject(string id)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM RemoteObjects WHERE ObjectId=$id LIMIT 1";
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() != null;
    }

    public void RemoveConfig(string key)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Config WHERE Key=$key";
        command.Parameters.AddWithValue("$key", key);
        command.ExecuteNonQuery();
    }

    internal HashSet<string> ConfigKeysWithPrefix(string prefix)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Key FROM Config WHERE substr(Key,1,length(@prefix)) = @prefix";
        command.Parameters.AddWithValue("@prefix", prefix);
        using var rows = command.ExecuteReader();
        var result = new HashSet<string>(StringComparer.Ordinal);
        while (rows.Read()) result.Add(rows.GetString(0));
        return result;
    }

    internal void RemoveConfigKey(string key)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Config WHERE Key = @key";
        command.Parameters.AddWithValue("@key", key);
        command.ExecuteNonQuery();
    }

    public void SetConfig(string key, string value)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR REPLACE INTO Config (Key, Value) VALUES (@key, @value);";
        command.Parameters.AddWithValue("@key", key);
        command.Parameters.AddWithValue("@value", value);
        command.ExecuteNonQuery();
    }

    public string GetConfig(string key, string defaultValue = "")
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Value FROM Config WHERE Key = @key;";
        command.Parameters.AddWithValue("@key", key);
        var scalar = command.ExecuteScalar();
        return scalar is null ? defaultValue : (string)scalar;
    }

    /// <summary>
    /// Keeps a delete or rename for the server until it can be sent. The same
    /// change of the same item is kept once, but one with a file id is kept
    /// anew each time, after what was kept meanwhile: a folder deleted again,
    /// or another one of the same name.
    /// </summary>
    /// <param name="remotePath">The item's server path (folders end in '/').</param>
    /// <param name="localPath">Where it was; for a rename, <paramref name="newLocalPath"/> is where it is now.</param>
    /// <returns>The change's id, the one kept before when it is not kept anew.</returns>
    public long AddPendingChange(PendingChangeKind kind, string remotePath, string localPath, string? newLocalPath = null, long fileId = 0)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"
            INSERT INTO PendingChanges(Kind, RemotePath, LocalPath, NewLocalPath, FileId)
            SELECT @kind, @remotePath, @localPath, @newLocalPath, @fileId
             WHERE @fileId <> 0 OR NOT EXISTS (
                SELECT 1 FROM PendingChanges
                 WHERE Kind = @kind AND RemotePath = @remotePath AND IFNULL(NewLocalPath, '') = IFNULL(@newLocalPath, ''));
            SELECT MAX(Id) FROM PendingChanges
             WHERE Kind = @kind AND RemotePath = @remotePath AND IFNULL(NewLocalPath, '') = IFNULL(@newLocalPath, '');";
        command.Parameters.AddWithValue("@kind", kind.ToString());
        command.Parameters.AddWithValue("@remotePath", remotePath);
        command.Parameters.AddWithValue("@localPath", localPath);
        command.Parameters.AddWithValue("@newLocalPath", newLocalPath ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@fileId", fileId);
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>The changes waiting for the server, oldest first.</summary>
    public IReadOnlyList<PendingChange> GetPendingChanges()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, Kind, RemotePath, LocalPath, NewLocalPath, FileId FROM PendingChanges ORDER BY Id;";
        using var reader = command.ExecuteReader();
        var results = new List<PendingChange>();
        while (reader.Read())
        {
            results.Add(new PendingChange(
                reader.GetInt64(0),
                Enum.Parse<PendingChangeKind>(reader.GetString(1)),
                reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt64(5)));
        }

        return results;
    }

    /// <summary>Keeps a transfer that ended, in place of an earlier one of the same file, and the last <paramref name="keep"/>.</summary>
    public void AddTransfer(Transfer transfer, int keep) => AddTransfers([transfer], keep);

    internal void AddTransfers(IReadOnlyList<Transfer> transfers, int keep)
    {
        if (transfers.Count == 0) return;
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = @"
            DELETE FROM Transfers WHERE Kind = @kind AND Path = @path COLLATE NOCASE;
            INSERT INTO Transfers(Kind, Path, Size, State, Time, Problem) VALUES (@kind, @path, @size, @state, @time, @problem);";
        var kind = command.Parameters.Add("@kind", SqliteType.Text);
        var path = command.Parameters.Add("@path", SqliteType.Text);
        var size = command.Parameters.Add("@size", SqliteType.Integer);
        var state = command.Parameters.Add("@state", SqliteType.Text);
        var time = command.Parameters.Add("@time", SqliteType.Text);
        var problem = command.Parameters.Add("@problem", SqliteType.Text);
        foreach (var transfer in transfers)
        {
            kind.Value = transfer.Kind.ToString();
            path.Value = transfer.Path;
            size.Value = transfer.Size;
            state.Value = transfer.State.ToString();
            time.Value = transfer.Time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
            problem.Value = transfer.Problem ?? (object)DBNull.Value;
            command.ExecuteNonQuery();
        }
        command.Parameters.Clear();
        command.CommandText = "DELETE FROM Transfers WHERE Id NOT IN (SELECT Id FROM Transfers ORDER BY Id DESC LIMIT @keep);";
        command.Parameters.AddWithValue("@keep", keep);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    /// <summary>No longer keeps a transfer.</summary>
    public void RemoveTransfer(Transfer transfer)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Transfers WHERE Kind = @kind AND Path = @path COLLATE NOCASE;";
        command.Parameters.AddWithValue("@kind", transfer.Kind.ToString());
        command.Parameters.AddWithValue("@path", transfer.Path);
        command.ExecuteNonQuery();
    }

    /// <summary>The transfers kept, newest first.</summary>
    public IReadOnlyList<Transfer> GetTransfers()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, Kind, Path, Size, State, Time, Problem FROM Transfers ORDER BY Id DESC;";
        using var reader = command.ExecuteReader();
        var results = new List<Transfer>();
        while (reader.Read())
        {
            if (Enum.TryParse<TransferKind>(reader.GetString(1), out var kind) && Enum.TryParse<TransferState>(reader.GetString(4), out var state) &&
                DateTimeOffset.TryParse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
            {
                var size = reader.GetInt64(3);
                results.Add(new Transfer(
                    reader.GetInt64(0), kind, reader.GetString(2), size, state, time,
                    Bytes: state == TransferState.Done ? size : null,
                    Problem: reader.IsDBNull(6) ? null : reader.GetString(6)));
            }
        }

        return results;
    }

    public void RemovePendingChange(long id) => RemovePendingChanges([id]);

    internal void RemovePendingChanges(IEnumerable<long> ids)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM PendingChanges WHERE Id = @id;";
        var key = command.Parameters.Add("@id", SqliteType.Integer);
        foreach (var id in ids)
        {
            key.Value = id;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }
}

public enum PendingChangeKind
{
    Delete,
    Rename,
}

/// <summary>One row for <see cref="SqliteMetadataStore.UpsertFiles"/>: what <see cref="SqliteMetadataStore.UpsertFile"/> takes.</summary>
public sealed record FileRow(
    string RemotePath,
    string LocalPath,
    string FileIdentity,
    long FileId,
    bool IsPlaceholder,
    bool IsDirectory,
    long Size,
    DateTimeOffset? ModifiedUtc,
    bool InSync = false,
    long? LocalSize = null,
    DateTime? LocalWriteUtc = null,
    string? Hash = null);

/// <summary>A delete or rename the user made that has not reached the server yet.</summary>
/// <param name="FileId">The item's, 0 when unknown (also of what an older version kept).</param>
public sealed record PendingChange(long Id, PendingChangeKind Kind, string RemotePath, string LocalPath, string? NewLocalPath, long FileId = 0);

public sealed class FileRecord
{
    public long Id { get; init; }
    public string RemotePath { get; init; } = string.Empty;
    public string LocalPath { get; init; } = string.Empty;
    public string FileIdentity { get; init; } = string.Empty;
    public long FileId { get; init; }
    public bool IsPlaceholder { get; init; }
    public bool InSync { get; init; }
    public bool IsDirectory { get; init; }
    public long Size { get; init; }
    public string? ModifiedUtc { get; init; }
    public long? LocalSize { get; init; }
    public DateTime? LocalWriteUtc { get; init; }

    /// <summary>The server's content hash when last seen ("type:value"), null when the remote keeps none.</summary>
    public string? Hash { get; init; }

    /// <summary>
    /// The local file's size and write time when it was last in sync: the
    /// server's unless an upload recorded the file's own (servers usually
    /// stamp their own time), null when the server's time is unknown.
    /// </summary>
    public (long Size, DateTime WriteUtc)? SyncedLocalState =>
        LocalSize is { } size && LocalWriteUtc is { } written
            ? (size, written)
            : DateTime.TryParse(ModifiedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var modified)
                ? (Size, modified.ToUniversalTime())
                : null;

    internal static FileRecord FromReader(Microsoft.Data.Sqlite.SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(reader.GetOrdinal("Id")),
        RemotePath = reader.GetString(reader.GetOrdinal("RemotePath")),
        LocalPath = reader.GetString(reader.GetOrdinal("LocalPath")),
        FileIdentity = reader.GetString(reader.GetOrdinal("FileIdentity")),
        FileId = reader.GetInt64(reader.GetOrdinal("FileId")),
        IsPlaceholder = reader.GetInt64(reader.GetOrdinal("IsPlaceholder")) != 0,
        InSync = reader.GetInt64(reader.GetOrdinal("InSync")) != 0,
        IsDirectory = reader.GetInt64(reader.GetOrdinal("IsDirectory")) != 0,
        Size = reader.GetInt64(reader.GetOrdinal("Size")),
        ModifiedUtc = reader.IsDBNull(reader.GetOrdinal("ModifiedUtc")) ? null : reader.GetString(reader.GetOrdinal("ModifiedUtc")),
        LocalSize = reader.IsDBNull(reader.GetOrdinal("LocalSize")) ? null : reader.GetInt64(reader.GetOrdinal("LocalSize")),
        LocalWriteUtc = reader.IsDBNull(reader.GetOrdinal("LocalWriteUtc"))
            ? null
            : new DateTime(reader.GetInt64(reader.GetOrdinal("LocalWriteUtc")), DateTimeKind.Utc),
        Hash = reader.IsDBNull(reader.GetOrdinal("Hash")) ? null : reader.GetString(reader.GetOrdinal("Hash")),
    };
}
