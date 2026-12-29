using Microsoft.Data.Sqlite;
using OpenCfDrive.Core.CloudFiles;
using System.Security.Cryptography;

namespace KittyDrive.Sync.Safety;

public enum CopyKind { Deleted, Replaced, Unsent, Revision }
public sealed record SavedCopy(long Id, string Original, CopyKind Kind, DateTime Utc, long Size, string Digest);

// The catalogue is outside all mounts and survives disconnect. Publish data before metadata.
// The original path is display-only. Never restore to a path supplied by the catalogue.
public sealed partial class RecoveryStore(string directory)
{
    private readonly string root = Path.GetFullPath(directory);
    private static readonly CloudPlaceholderService Cloud = new();
    private string Database => Path.Combine(root, "history.db");

    private static void CheckDirectory(string path)
    {
        for (var d = new DirectoryInfo(path); d != null; d = d.Parent)
            if (d.Attributes.HasFlag(FileAttributes.ReparsePoint) || DrivePolicy.Vault(d.FullName) ||
                DrivePolicy.IsTemporary(d.Name)) throw new DriveException("Protected");
    }

    private SqliteConnection Open(SqliteOpenMode mode = SqliteOpenMode.ReadWriteCreate)
    {
        if (mode == SqliteOpenMode.ReadWriteCreate) Directory.CreateDirectory(root);
        CheckDirectory(root);
        if (CloudPlaceholderService.IsLink(Database)) throw new DriveException("Protected");
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Database, Pooling = false,
            Mode = mode
        }.ToString());
        try
        {
            db.Open();
            if (mode != SqliteOpenMode.ReadWriteCreate) return db;
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS Copies(
                    Id INTEGER PRIMARY KEY, Original TEXT NOT NULL, Kind INTEGER NOT NULL,
                    Utc INTEGER NOT NULL, Size INTEGER NOT NULL, Digest TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS ByFile ON Copies(Original, Kind, Id);
                CREATE INDEX IF NOT EXISTS ByKind ON Copies(Kind, Id);
                """;
            cmd.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    // A hot rollback journal requires SQLite to undo an interrupted transaction
    // before even a SELECT is allowed. Never create or migrate a database here.
    private T ReadCatalogue<T>(Func<SqliteConnection, T> read)
    {
        try
        {
            using var db = Open(SqliteOpenMode.ReadOnly);
            return read(db);
        }
        catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == 776) // SQLITE_READONLY_ROLLBACK
        {
            using var db = Open(SqliteOpenMode.ReadWrite);
            return read(db);
        }
    }

    internal static bool OnlineOnly(string path) =>
        (File.GetAttributes(path) & OtherProviders.Recall) != 0 || Cloud.QueryState(path, false).Partial;

    internal void SaveFile(string path, CopyKind kind)
    {
        if (CloudPlaceholderService.IsLink(path)) throw new DriveException("Protected");
        if (OnlineOnly(path)) return;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        Save(path, file, kind);
    }

    private string Blob(string digest)
    {
        if (digest.Length != 64 || !digest.All(char.IsAsciiHexDigit)) throw new InvalidDataException();
        string path = Path.Combine(root, digest + ".bin");
        if (CloudPlaceholderService.IsLink(path)) throw new DriveException("Protected");
        return path;
    }

    internal static string Copy(Stream input, string path, CancellationToken ct)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        if (input is FileStream source) BackgroundIo.LowerPriority(source);
        BackgroundIo.LowerPriority(output);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(256 * 1024);
        try
        {
            int n;
            while ((n = input.Read(buffer)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                output.Write(buffer, 0, n);
                hash.AppendData(buffer, 0, n);
            }
            if (output.Length != input.Length) throw new IOException("Short copy");
            output.Flush(true);
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, true); }
    }

    private void CheckInput(string path, FileStream file)
    {
        if (Intake.Under(path, root) ||
            OpenCfDrive.Core.Models.LocalFileVersion.ReadBasic(file.SafeFileHandle, out var info) &&
            ((FileAttributes)info.Attributes).HasFlag(FileAttributes.Encrypted)) throw new DriveException("Protected");
    }

    internal void Save(string path, FileStream file, CopyKind kind)
    {
        CheckInput(path, file);
        SaveChecked(path, file, kind);
    }

    internal void SaveChecked(string path, Stream file, CopyKind kind)
    {
        string temp = Path.Combine(root, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            using var db = Open();
            RequireSpace(root, file.Length);
            file.Position = 0;
            var digest = Copy(file, temp, default);
            using var published = Publish(temp, digest);
            Record(db, path, kind, file.Length, digest);
        }
        catch (SqliteException ex) { throw new IOException("Recovery catalogue", ex); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal static void RequireSpace(string root, long bytes)
    {
        if (new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace - bytes < 256L * 1024 * 1024)
            throw new DriveException("RecoveryFull");
    }

    private static Mutex LockBlob(string digest, TimeSpan wait)
    {
        var gate = new Mutex(false, @"Global\KittyDrive.Recovery." + digest,
            new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false });
        try
        {
            if (!gate.WaitOne(wait)) throw new IOException("Recovery blob is busy");
        }
        catch (AbandonedMutexException) { /* Recheck the actual bytes below. */ }
        catch { gate.Dispose(); throw; }
        return gate;
    }

    // Keep the published blob read-locked until its catalogue entry is durable.
    // Concurrent sessions share the same recovery directory, so verify and
    // repair a collision under a per-digest gate, not under a catalogue lock.
    private FileStream Publish(string temp, string digest)
    {
        using var gate = LockBlob(digest, TimeSpan.FromSeconds(30));
        try
        {
            // File.Replace can temporarily remove the old name while moving
            // it to quarantine. Even the first existence check must be gated.
            var target = Blob(digest);
            if (!File.Exists(target)) File.Move(temp, target);
            else
            {
                using (var existing = File.OpenRead(target))
                    if (Convert.ToHexString(SHA256.HashData(existing)) == digest)
                        return File.OpenRead(target);

                // A read or sharing failure is not proof of corruption. Repair
                // only from a complete, independently verified staged copy.
                using (var staged = File.OpenRead(temp))
                    if (Convert.ToHexString(SHA256.HashData(staged)) != digest)
                        throw new DriveException("RecoveryCorrupt");
                File.Replace(temp, target, target + "." + Guid.NewGuid().ToString("N") + ".corrupt");
            }
            return File.OpenRead(Blob(digest));
        }
        finally { gate.ReleaseMutex(); }
    }

    private static void Record(SqliteConnection db, string path, CopyKind kind, long size, string digest)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Copies(Original,Kind,Utc,Size,Digest)
            SELECT $path,$kind,$utc,$size,$digest WHERE ($digest,$size) IS NOT
            (SELECT Digest,Size FROM Copies WHERE Original=$path AND Kind=$kind ORDER BY Id DESC LIMIT 1)
            """;
        cmd.Parameters.AddWithValue("$path", path);
        cmd.Parameters.AddWithValue("$kind", (int)kind);
        cmd.Parameters.AddWithValue("$utc", DateTime.UtcNow.Ticks);
        cmd.Parameters.AddWithValue("$size", size);
        cmd.Parameters.AddWithValue("$digest", digest);
        cmd.ExecuteNonQuery();
    }

    public List<SavedCopy> List(long before = long.MaxValue, CopyKind? kind = null, string filter = "")
    {
        List<SavedCopy> result = [];
        if (!File.Exists(Database)) return result;
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT * FROM Copies WHERE Id<$before " + (kind == null ? "" : "AND Kind=$kind ") +
            "AND instr(lower(Original),lower($filter))>0 ORDER BY Id DESC LIMIT 51";
        cmd.Parameters.AddWithValue("$before", before);
        cmd.Parameters.AddWithValue("$filter", filter);
        if (kind != null) cmd.Parameters.AddWithValue("$kind", (int)kind);
        using var rows = cmd.ExecuteReader();
        while (rows.Read()) result.Add(new(rows.GetInt64(0), rows.GetString(1), (CopyKind)rows.GetInt32(2),
            new DateTime(rows.GetInt64(3), DateTimeKind.Utc), rows.GetInt64(4), rows.GetString(5)));
        return result;
    }

    public string Restore(SavedCopy copy, string destination, CancellationToken ct = default)
    {
        destination = Path.GetFullPath(destination);
        CheckDirectory(root);
        CheckDirectory(destination);
        OtherProviders.Check(destination, false);
        if (Intake.Under(destination, root)) throw new DriveException("Protected");
        string name = Path.GetFileName(copy.Original);
        if (!DrivePolicy.SafeComponent(name)) throw new DriveException("BadPath");
        string temp = Path.Combine(destination, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            using var file = File.OpenRead(Blob(copy.Digest));
            if (file.Length != copy.Size || Copy(file, temp, ct) != copy.Digest) throw new DriveException("RecoveryCorrupt");
            ct.ThrowIfCancellationRequested();
            string target = Path.Combine(destination, name);
            if (File.Exists(target) || Directory.Exists(target))
            {
                string alternate = $"{Path.GetFileNameWithoutExtension(name)} (restored-{copy.Id}){Path.GetExtension(name)}";
                target = Path.Combine(destination, alternate.Length <= 255 ? alternate : $"restored-{copy.Id}.bin");
            }
            File.Move(temp, target);
            return target;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
