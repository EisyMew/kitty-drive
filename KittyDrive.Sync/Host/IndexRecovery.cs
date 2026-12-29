using System.Security.Cryptography;
using System.Text.Json;
using KittyDrive.Sync.Safety;
using Microsoft.Data.Sqlite;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Storage;

namespace KittyDrive.Sync.Host;

// The session holds its existing exclusive .lock throughout. That file is
// never written. Only a matching, atomically published ticket enables recovery.
internal static class IndexRecovery
{
    private sealed record Ticket(string Id, string Root, long FolderId, long FileId,
        string Remote, string Rules, int Threshold, string Digest);

    private static string RootOf(SessionOptions options) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.Folder));

    private static void CheckFile(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                !LocalFileVersion.IsSingleLinkMetadata(path)) throw new DriveException("IndexUnavailable");
        }
        catch (FileNotFoundException) { } // Missing main file may be restored, never created by inspection.
    }

    internal static void BeforeOpen(SessionOptions options, string remoteKey, bool existing,
        CancellationToken ct)
    {
        // Open() runs schema migrations and can create tables. Never let that
        // make a missing or damaged index look like a new, empty one.
        try
        {
            CheckFile(options.StateFile);
            CheckFile(options.StateFile + ".snapshot.json");
            if (existing)
            {
                bool healthy;
                try { healthy = Healthy(options.StateFile, options, remoteKey, ct); }
                catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == 776) // SQLITE_READONLY_ROLLBACK
                {
                    // Only startup may let SQLite undo an interrupted DELETE-mode transaction.
                    // Invalidate the previous generation before SQLite can modify the main file.
                    ct.ThrowIfCancellationRequested();
                    CheckFile(options.StateFile + "-journal");
                    File.Delete(options.StateFile + ".snapshot.json");
                    healthy = Healthy(options.StateFile, options, remoteKey, ct, SqliteOpenMode.ReadWrite);
                }
                if (!healthy) throw new InvalidDataException("Kitty Drive index is missing or damaged.");
            }
            ct.ThrowIfCancellationRequested();
            File.Delete(options.StateFile + ".snapshot.json");
        }
        catch (Exception ex) when (ex is SqliteException or UnauthorizedAccessException ||
            ex is IOException and not DriveException)
        {
            throw new DriveException("IndexBusy", ex);
        }
    }

    private static bool Healthy(string path, SessionOptions options, string remoteKey, CancellationToken ct,
        SqliteOpenMode mode = SqliteOpenMode.ReadOnly)
    {
        ct.ThrowIfCancellationRequested();
        if (new FileInfo(path) is not { Exists: true, Length: >= 100 }) return false;
        var builder = new SqliteConnectionStringBuilder(SqliteMetadataStore.ConnectionString(path))
        {
            Mode = mode, Pooling = false, DefaultTimeout = 1
        };
        try
        {
            using var connection = new SqliteConnection(builder.ConnectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA quick_check(1)";
            if (command.ExecuteScalar() as string != "ok") return false;
            ct.ThrowIfCancellationRequested();
            command.CommandText = """
                SELECT COUNT(*) FROM sqlite_schema WHERE type='table'
                AND name IN ('Files','Config','PendingChanges','Transfers')
                """;
            if ((long)command.ExecuteScalar()! != 4) return false;
            command.CommandText = "SELECT Value FROM Config WHERE Key=$key";
            var key = command.Parameters.Add("$key", SqliteType.Text);
            string? Read(string name)
            {
                key.Value = name;
                return command.ExecuteScalar() as string;
            }
            // A readable index for another connection is not a damaged one.
            if (Read("RcloneFs") != remoteKey) throw new InvalidDataException("Different sync destination.");
            if (Read("KittyRules") != options.RuleKey || Read("KittyReady") != "yes")
                throw new DriveException("OldState");
            return true;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26) { return false; } // CORRUPT / NOTADB
    }

    private static bool HasJournal(string db)
    {
        // FileInfo.Exists also returns false on access errors. An unreadable
        // journal is not proof that the main file is a complete checkpoint.
        static bool Nonempty(string path)
        {
            try { return new FileInfo(path).Length > 0; }
            catch (FileNotFoundException) { return false; }
        }
        return Nonempty(db + "-wal") || Nonempty(db + "-journal");
    }

    // Called after the scheduler and changes feed have stopped and all pooled
    // connections have closed. SQLite's last close checkpoints the WAL. If
    // another process is still using it or a checkpoint failed, skip this save.
    internal static void Save(SessionOptions options, string remoteKey)
    {
        var db = options.StateFile;
        var snapshot = db + ".snapshot";
        string temp = snapshot + "." + Guid.NewGuid().ToString("N");
        try
        {
            string root = RootOf(options);
            if (LocalFileVersion.At(root) is not { FileId: not 0 } folder) return;
            CheckFile(db);
            CheckFile(snapshot);
            // A file encrypted individually, outside an EFS directory, must
            // not gain a plaintext sibling through automatic snapshotting.
            if (File.GetAttributes(db).HasFlag(FileAttributes.Encrypted) &&
                !File.GetAttributes(Path.GetDirectoryName(db)!).HasFlag(FileAttributes.Encrypted)) return;
            using var source = File.Open(db, FileMode.Open, FileAccess.Read, FileShare.None);
            if (HasJournal(db) || LocalFileVersion.Of(source.SafeFileHandle) is not { FileId: not 0 } file) return;
            RecoveryStore.RequireSpace(db, file.Length + 65536);
            string digest = RecoveryStore.Copy(source, temp, default);
            File.Move(temp, snapshot, overwrite: true);
            // The digest binds a recovery copy to this particular close. Defer
            // SQLite verification of the copy until recovery is actually needed.
            var ticket = new Ticket(Guid.NewGuid().ToString("N"), root, folder.FileId, file.FileId,
                remoteKey, options.RuleKey, options.DeleteThreshold, digest);
            using (var receipt = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(receipt, ticket);
                receipt.Flush(true);
            }
            File.Move(temp, snapshot + ".json");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static Task<string?> ProbeAsync(SessionOptions options, string remoteKey, CancellationToken ct = default)
        => Task.Run(() =>
        {
            try { return Check(options, remoteKey, null, ct, null); }
            catch (Exception e) when (e is DriveException or FileNotFoundException or DirectoryNotFoundException
                or InvalidDataException or JsonException) { return null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException)
            {
                throw new DriveException("IndexBusy", e);
            }
        }, ct);

    internal static Task<string> RestoreAsync(SessionOptions options, string remoteKey, string ticket,
        CancellationToken ct = default, Action? beforeReplace = null) => Task.Run(() =>
    {
        try
        {
            if (string.IsNullOrEmpty(ticket)) throw new DriveException("IndexUnavailable");
            return Check(options, remoteKey, ticket, ct, beforeReplace);
        }
        catch (Exception e) when (e is DriveException or InvalidDataException or JsonException or FileNotFoundException
            or DirectoryNotFoundException)
        {
            throw new DriveException("IndexUnavailable", e);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException)
        {
            throw new DriveException("IndexBusy", e);
        }
    }, ct);

    private static string Check(SessionOptions options, string remoteKey, string? confirmed, CancellationToken ct,
        Action? beforeReplace)
    {
        string db = options.StateFile;
        string root = RootOf(options);
        var snapshot = db + ".snapshot";
        if (OtherProviders.Overlaps(root, options.DataDirectory) ||
            CloudPlaceholderService.IsLink(Path.GetDirectoryName(db)!)) throw new DriveException("IndexUnavailable");
        using var lease = File.Open(db + ".lock", FileMode.Open, FileAccess.Read, FileShare.None);
        CheckFile(db);
        CheckFile(snapshot);
        CheckFile(snapshot + ".json");
        using var receipt = File.OpenRead(db + ".snapshot.json");
        if (JsonSerializer.Deserialize<Ticket>(receipt) is not { } ticket ||
            !Guid.TryParseExact(ticket.Id, "N", out _) || (confirmed != null && confirmed != ticket.Id) ||
            !string.Equals(ticket.Root, root, StringComparison.OrdinalIgnoreCase) ||
            ticket.Remote != remoteKey || ticket.Rules != options.RuleKey || ticket.Threshold != options.DeleteThreshold ||
            LocalFileVersion.At(root)?.FileId != ticket.FolderId)
            throw new DriveException("IndexUnavailable");

        SqliteMetadataStore.ReleasePool(db);
        if (HasJournal(db) || HasJournal(snapshot)) throw new DriveException("IndexUnavailable");
        using var primary = OpenPrimary(db);
        if (primary != null && (LocalFileVersion.Of(primary.SafeFileHandle)?.FileId != ticket.FileId ||
            Healthy(db, options, remoteKey, ct))) throw new DriveException("IndexUnavailable");
        using var saved = File.OpenRead(snapshot);
        if (Convert.ToHexString(SHA256.HashData(saved)) != ticket.Digest ||
            !Healthy(snapshot, options, remoteKey, ct) || NewerGeneration(primary, saved))
            throw new DriveException("IndexUnavailable");

        string archive = db + ".damaged-" + Guid.NewGuid().ToString("N");
        ShellRoots.Serialize(() =>
        {
            ct.ThrowIfCancellationRequested();
            OtherProviders.Check(root, true);
            if (!DrivePolicy.Registered(root) || !SyncRootRegistrar.IsSyncRoot(root) ||
                LocalFileVersion.At(root)?.FileId != ticket.FolderId || HasJournal(db) || HasJournal(snapshot))
                throw new DriveException("IndexUnavailable");
            if (confirmed == null) return;
            Directory.CreateDirectory(archive);
            if (primary == null) File.WriteAllText(Path.Combine(archive, "missing.txt"), Path.GetFileName(db));
            var original = primary == null ? null : LocalFileVersion.ReviewStamp(db);
            var backup = LocalFileVersion.ReviewStamp(snapshot);
            if ((primary != null && original == null) || backup == null) throw new DriveException("IndexUnavailable");
            // Do not leave stale WAL metadata alongside a different database.
            // Hot journals were rejected above. No cancellation after this point.
            foreach (string sidecar in new[] { db + "-wal", db + "-shm", db + "-journal" })
                if (File.Exists(sidecar)) File.Move(sidecar, Path.Combine(archive, Path.GetFileName(sidecar)));
            void CheckCurrent()
            {
                if (LocalFileVersion.ReviewStamp(db) != original || LocalFileVersion.ReviewStamp(snapshot) != backup ||
                    HasJournal(db) || HasJournal(snapshot)) throw new DriveException("IndexUnavailable");
            }
            // Persist the stopped state under the same lease, keeping both
            // files locked against edits and renames during the callback.
            CheckCurrent();
            beforeReplace?.Invoke();
            primary?.Dispose();
            saved.Dispose();
            CheckCurrent();
            if (primary == null) File.Move(snapshot, db);
            else File.Replace(snapshot, db, Path.Combine(archive, Path.GetFileName(db)));
        });
        return confirmed == null ? ticket.Id : archive;
    }

    private static FileStream? OpenPrimary(string db)
    {
        try { return File.OpenRead(db); }
        catch (FileNotFoundException) { return null; }
    }

    // WAL commits need not change SQLite's header counter. If the header
    // survives but the file has changed size, its generation is ambiguous.
    private static bool NewerGeneration(FileStream? primary, FileStream saved)
    {
        if (primary == null || primary.Length < 100) return false;
        Span<byte> header = stackalloc byte[100];
        primary.ReadExactly(header);
        if (!header.StartsWith("SQLite format 3\0"u8)) return false;
        if (primary.Length != saved.Length) return true;
        Span<byte> original = stackalloc byte[100];
        saved.Position = 0;
        saved.ReadExactly(original);
        return !header[24..28].SequenceEqual(original[24..28]);
    }
}
