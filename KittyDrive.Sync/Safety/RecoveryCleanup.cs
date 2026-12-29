using Microsoft.Data.Sqlite;
using OpenCfDrive.Core.Models;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace KittyDrive.Sync.Safety;

public sealed record RecoveryUsage(long TotalCopies, long StoredBytes);
public sealed record RecoveryCleanupResult(int RemovedCopies, long ReclaimedBytes, int PendingFiles);

internal sealed record CleanupBlob(string Digest, long Size, bool Pending, bool Missing);

public sealed class RecoveryCleanupPlan
{
    public long TotalCopies { get; }
    public long StoredBytes { get; }
    public long EligibleCopies { get; }
    public IReadOnlyList<SavedCopy> Candidates { get; }
    public long ReclaimableBytes { get; }
    public int PendingFiles { get; }
    public IReadOnlyList<string> SkippedPaths { get; }
    public long SkippedPathCount { get; }
    public int SkippedPendingFiles { get; }
    internal HashSet<string> Excluded { get; }
    internal string Database { get; }
    internal DateTime BeforeUtc { get; }
    internal long LastId { get; }
    internal SavedCopy[] Latest { get; }
    internal CleanupBlob[] Blobs { get; }

    internal RecoveryCleanupPlan(string database, DateTime beforeUtc, long total = 0, long stored = 0,
        long eligible = 0, long lastId = 0, SavedCopy[]? candidates = null, SavedCopy[]? latest = null,
        CleanupBlob[]? blobs = null, HashSet<string>? excluded = null, string[]? skipped = null,
        long skippedPathCount = 0, int skippedPendingFiles = 0)
    {
        Database = database;
        BeforeUtc = beforeUtc;
        TotalCopies = total;
        StoredBytes = stored;
        EligibleCopies = eligible;
        LastId = lastId;
        Candidates = Array.AsReadOnly(candidates ?? []);
        Latest = latest ?? [];
        Blobs = blobs ?? [];
        ReclaimableBytes = Blobs.Where(b => !b.Missing).Sum(b => b.Size);
        PendingFiles = Blobs.Count(b => b.Pending);
        Excluded = excluded ?? [];
        SkippedPaths = Array.AsReadOnly(skipped ?? []);
        SkippedPathCount = skippedPathCount;
        SkippedPendingFiles = skippedPendingFiles;
    }

    internal bool Matches(RecoveryCleanupPlan other) =>
        LastId == other.LastId && TotalCopies == other.TotalCopies && StoredBytes == other.StoredBytes &&
        EligibleCopies == other.EligibleCopies && Candidates.SequenceEqual(other.Candidates) &&
        Latest.SequenceEqual(other.Latest) && Blobs.SequenceEqual(other.Blobs) &&
        SkippedPathCount == other.SkippedPathCount && SkippedPaths.SequenceEqual(other.SkippedPaths) &&
        SkippedPendingFiles == other.SkippedPendingFiles;
}

public sealed partial class RecoveryStore
{
    private const int CleanupBatch = 100;

    // Old catalogues need no migration to display statistics. A pending row
    // never authorizes deletion of a blob newly referenced by any copy kind.
    private static string Contents(SqliteTransaction tx)
    {
        using var cmd = Command(tx, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='PendingCleanup'");
        string pending = cmd.ExecuteScalar() == null ? "" :
            "UNION ALL SELECT Digest, Size, NULL FROM PendingCleanup";
        return $"""
            SELECT Digest, MAX(Size) AS Bytes, COUNT(Id) AS Refs, MAX(Id)
            FROM (SELECT Digest, Size, Id FROM Copies {pending})
            GROUP BY Digest COLLATE NOCASE
            """;
    }

    private static SqliteCommand Command(SqliteTransaction tx, string sql)
    {
        var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        return cmd;
    }

    // For periodic reminders only: use catalogue lengths, without opening
    // every blob. A manual preview measures the files themselves.
    public RecoveryUsage GetUsage(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(Database)) return new(0, 0);
        return ReadCatalogue(db =>
        {
            using var tx = db.BeginTransaction(deferred: true);
            using var cmd = Command(tx, $"SELECT COALESCE(SUM(Refs),0), COALESCE(SUM(Bytes),0) FROM ({Contents(tx)})");
            using var rows = cmd.ExecuteReader();
            rows.Read();
            ct.ThrowIfCancellationRequested();
            return new RecoveryUsage(rows.GetInt64(0), rows.GetInt64(1));
        });
    }

    public RecoveryCleanupPlan PreviewCleanup(DateTime beforeUtc, CancellationToken ct = default,
        IReadOnlyCollection<string>? excludedDigests = null)
    {
        if (beforeUtc.Kind != DateTimeKind.Utc) throw new ArgumentException("UTC required", nameof(beforeUtc));
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(Database)) return new(Database, beforeUtc);
        var excluded = new HashSet<string>(excludedDigests ?? [], StringComparer.OrdinalIgnoreCase);
        return ReadCatalogue(db => Plan(db, beforeUtc, ct, excluded));
    }

    private RecoveryCleanupPlan Plan(SqliteConnection db, DateTime beforeUtc, CancellationToken ct, HashSet<string> excluded)
    {
        // Directory enumeration already supplies file lengths on Windows.
        // Do not hold a SQLite read lock while walking a large recovery area.
        Dictionary<string, long> sizes = new(StringComparer.OrdinalIgnoreCase);
        foreach (var file in new DirectoryInfo(root).EnumerateFiles("*.bin"))
        {
            ct.ThrowIfCancellationRequested();
            if (file.Name.Length == 68 && !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                sizes.Add(file.Name[..64], file.Length);
        }
        using var tx = db.BeginTransaction(deferred: true);
        List<SavedCopy> candidates = [];
        Dictionary<string, SavedCopy> latest = new(StringComparer.Ordinal);
        // Exclusions belong to a new preview only. Never trim an approved batch.
        const string affected = """
            SELECT DISTINCT Original FROM Copies WHERE Kind=$revision
            AND Digest COLLATE NOCASE IN (SELECT value FROM json_each($excluded))
            """;
        string exclusions = System.Text.Json.JsonSerializer.Serialize(excluded);
        List<string> skipped = [];
        long skippedCount = 0;
        int skippedPending = 0;
        if (excluded.Count != 0)
        {
            using var blocked = Command(tx, $"SELECT Original, COUNT(*) OVER() FROM ({affected}) ORDER BY Original LIMIT $limit");
            blocked.Parameters.AddWithValue("$revision", (int)CopyKind.Revision);
            blocked.Parameters.AddWithValue("$excluded", exclusions);
            blocked.Parameters.AddWithValue("$limit", CleanupBatch);
            using var paths = blocked.ExecuteReader();
            while (paths.Read())
            {
                skipped.Add(paths.GetString(0));
                skippedCount = paths.GetInt64(1);
            }
        }
        long eligible = 0;
        // Keep the last committed revision, even if the clock has gone back.
        using (var cmd = Command(tx, $"""
            SELECT c.Id,c.Original,c.Utc,c.Size,c.Digest,n.Id,n.Utc,n.Size,n.Digest,COUNT(*) OVER()
            FROM Copies c JOIN Copies n ON n.Id = (
                SELECT MAX(Id) FROM Copies WHERE Original=c.Original AND Kind=$revision)
            WHERE c.Kind=$revision AND c.Utc < $cut AND c.Id < n.Id
            {(excluded.Count == 0 ? "" : $"AND c.Original NOT IN ({affected})")}
            ORDER BY c.Id LIMIT $limit
            """))
        {
            cmd.Parameters.AddWithValue("$revision", (int)CopyKind.Revision);
            if (excluded.Count != 0) cmd.Parameters.AddWithValue("$excluded", exclusions);
            cmd.Parameters.AddWithValue("$cut", beforeUtc.Ticks);
            cmd.Parameters.AddWithValue("$limit", CleanupBatch);
            using var rows = cmd.ExecuteReader();
            while (rows.Read())
            {
                ct.ThrowIfCancellationRequested();
                string path = rows.GetString(1);
                candidates.Add(new(rows.GetInt64(0), path, CopyKind.Revision,
                    new DateTime(rows.GetInt64(2), DateTimeKind.Utc), rows.GetInt64(3), rows.GetString(4)));
                latest[path] = new(rows.GetInt64(5), path, CopyKind.Revision,
                    new DateTime(rows.GetInt64(6), DateTimeKind.Utc), rows.GetInt64(7), rows.GetString(8));
                eligible = rows.GetInt64(9);
            }
        }

        var removing = candidates.CountBy(c => c.Digest, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(StringComparer.OrdinalIgnoreCase);
        List<CleanupBlob> blobs = [];
        long total = 0, stored = 0, lastId = 0;
        using (var cmd = Command(tx, Contents(tx)))
        using (var rows = cmd.ExecuteReader())
        {
            while (rows.Read())
            {
                ct.ThrowIfCancellationRequested();
                string digest = rows.GetString(0);
                long references = rows.GetInt64(2);
                total = checked(total + references);
                if (references > 0) lastId = Math.Max(lastId, rows.GetInt64(3));
                bool missing = !sizes.TryGetValue(digest, out long length);
                stored = checked(stored + length);
                if (references == 0 && excluded.Contains(digest)) skippedPending++;
                else if (references == removing.GetValueOrDefault(digest))
                    blobs.Add(new(digest, length, references == 0, missing));
            }
        }
        return new(Database, beforeUtc, total, stored, eligible, lastId, candidates.ToArray(),
            latest.Values.ToArray(), blobs.OrderBy(b => b.Digest, StringComparer.Ordinal).ToArray(),
            excluded, skipped.ToArray(), skippedCount, skippedPending);
    }

    private static readonly object FailedDigest = new();
    public static string? BlockedDigest(Exception ex) => ex.Data[FailedDigest] as string;

    private static DriveException Damaged(string digest)
    {
        var error = new DriveException("RecoveryCorrupt");
        error.Data[FailedDigest] = digest;
        return error;
    }

    private FileStream Pin(string digest, long size, CancellationToken ct)
    {
        FileStream file;
        try { file = File.OpenRead(Blob(digest)); }
        catch (FileNotFoundException) { throw Damaged(digest); }
        try
        {
            if (file.Length != size || Convert.ToHexString(SHA256.HashDataAsync(file, ct).AsTask()
                .GetAwaiter().GetResult()) != digest) throw Damaged(digest);
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    // Do not block a concurrent save for the duration of a large hash.
    // Upgrade only after all hashes match, under the publisher's digest lock.
    private FileStream ForRelease(string digest, FileStream verified)
    {
        string path = Blob(digest);
        var stamp = LocalFileVersion.ReviewStamp(path) ?? throw new DriveException("RecoveryChanged");
        verified.Dispose();
        const uint readDelete = 0x80010000;
        const FileOptions openReparsePoint = (FileOptions)0x200000;
        var handle = CreateFileW(path, readDelete, FileShare.None,
            0, FileMode.Open, openReparsePoint | FileOptions.SequentialScan, 0);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error == 2) throw Damaged(digest);
            throw new IOException("Recovery file is unavailable", new System.ComponentModel.Win32Exception(error));
        }
        try
        {
            if (!LocalFileVersion.ReadBasic(handle, out var info) ||
                ((FileAttributes)info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
                throw new DriveException("Protected");
            if (LocalFileVersion.Of(handle) != stamp.Version || info.Changed != stamp.ChangeTime)
                throw new DriveException("RecoveryChanged");
            return new FileStream(handle, FileAccess.Read);
        }
        catch { handle.Dispose(); throw; }
    }

    private static long DataVersion(SqliteConnection db, SqliteTransaction? tx = null)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "PRAGMA data_version";
        return (long)cmd.ExecuteScalar()!;
    }

    public RecoveryCleanupResult ApplyCleanup(RecoveryCleanupPlan plan, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (plan.Database != Database || !File.Exists(Database)) throw new DriveException("RecoveryChanged");
        if (plan.Candidates.Count == 0 && plan.PendingFiles == 0) return new(0, 0, 0);
        Dictionary<string, FileStream> pinned = new(StringComparer.OrdinalIgnoreCase);
        List<Mutex> locks = [];
        try
        {
            using var db = Open();
            long version = DataVersion(db);
            if (!plan.Matches(Plan(db, plan.BeforeUtc, ct, plan.Excluded))) throw new DriveException("RecoveryChanged");
            // Do expensive verification outside the database write lock. Do not
            // discard usable older versions behind a damaged latest version.
            foreach (var item in plan.Latest)
            {
                if (!pinned.ContainsKey(item.Digest))
                    pinned.Add(item.Digest, Pin(item.Digest, item.Size, ct));
                if (pinned[item.Digest].Length != item.Size) throw Damaged(item.Digest);
            }
            foreach (var blob in plan.Blobs)
                if (!(blob.Pending && blob.Missing))
                    pinned.Add(blob.Digest, Pin(blob.Digest, blob.Size, ct));

            db.DefaultTimeout = 5;
            foreach (var blob in plan.Blobs)
            {
                ct.ThrowIfCancellationRequested();
                locks.Add(LockBlob(blob.Digest, TimeSpan.Zero));
                if (!blob.Missing) pinned[blob.Digest] = ForRelease(blob.Digest, pinned[blob.Digest]);
            }
            using (var tx = db.BeginTransaction())
            {
                // The same SQLite connection is kept throughout. BEGIN IMMEDIATE
                // prevents a competing commit after the final version check.
                if (DataVersion(db, tx) != version) throw new DriveException("RecoveryChanged");
                using var prepare = Command(tx, """
                    CREATE TABLE IF NOT EXISTS PendingCleanup(Digest TEXT PRIMARY KEY COLLATE NOCASE, Size INTEGER NOT NULL);
                    DELETE FROM PendingCleanup WHERE Digest IN (SELECT Digest FROM Copies);
                    """);
                prepare.ExecuteNonQuery();
                using var remove = Command(tx, "DELETE FROM Copies WHERE Id=$id AND Kind=$revision");
                remove.Parameters.AddWithValue("$revision", (int)CopyKind.Revision);
                var id = remove.Parameters.Add("$id", SqliteType.Integer);
                foreach (var item in plan.Candidates)
                {
                    id.Value = item.Id;
                    if (remove.ExecuteNonQuery() != 1) throw new DriveException("RecoveryChanged");
                }
                using var queue = Command(tx, "INSERT INTO PendingCleanup VALUES($digest,$size)");
                foreach (var blob in plan.Blobs.Where(b => !b.Pending))
                {
                    queue.Parameters.Clear();
                    queue.Parameters.AddWithValue("$digest", blob.Digest);
                    queue.Parameters.AddWithValue("$size", blob.Size);
                    queue.ExecuteNonQuery();
                }
                using var referenced = Command(tx, """
                    SELECT 1 FROM Copies c JOIN PendingCleanup p ON p.Digest = c.Digest LIMIT 1
                    """);
                if (referenced.ExecuteScalar() != null) throw new DriveException("RecoveryChanged");
                ct.ThrowIfCancellationRequested();
                tx.Commit();
            }
            // Cancellation stops at commit. An interruption now leaves durable
            // work for a later explicit confirmation, never a broken live row.
            return Release(db, plan, pinned);
        }
        catch (SqliteException ex) { throw new IOException("Recovery catalogue", ex); }
        finally
        {
            foreach (var file in pinned.Values) file.Dispose();
            foreach (var gate in locks) { gate.ReleaseMutex(); gate.Dispose(); }
        }
    }

    private static RecoveryCleanupResult Release(SqliteConnection db, RecoveryCleanupPlan plan,
        Dictionary<string, FileStream> pinned)
    {
        long released = 0;
        List<string> done = [];
        foreach (var blob in plan.Blobs)
        {
            if (!blob.Missing)
            {
                try { SetDelete(pinned[blob.Digest].SafeFileHandle, true); }
                catch (IOException) { continue; }
                pinned[blob.Digest].Dispose();
                released += blob.Size;
            }
            done.Add(blob.Digest);
        }
        int pending = plan.Blobs.Length;
        if (done.Count != 0)
        {
            try
            {
                using var tx = db.BeginTransaction();
                using var clear = Command(tx, "DELETE FROM PendingCleanup WHERE Digest=$digest");
                var digest = clear.Parameters.Add("$digest", SqliteType.Text);
                foreach (var item in done)
                {
                    digest.Value = item;
                    clear.ExecuteNonQuery();
                }
                tx.Commit();
                pending -= done.Count;
            }
            catch (SqliteException) { /* Keep the durable pending markers for retry. */ }
        }
        return new(plan.Candidates.Count, released, pending);
    }
}
