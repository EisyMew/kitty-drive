using OpenCfDrive.Core.Models;
using System.Security.Cryptography;
using System.Text;

namespace KittyDrive.Sync.Safety;

public sealed partial class DrivePolicy
{
    internal RecoveryStore? Recovery { get; init; }
    private readonly Dictionary<string, DateTime> recentlyWritten = new(Names);

    private void CheckLocal(string path)
    {
        if (mounted == null || !Intake.Under(path, mounted) || LocalProtected(Path.GetRelativePath(mounted, path)))
            throw new DriveException("Protected");
    }

    public void Preserve(string path, bool deleting)
    {
        if (Recovery == null) return;
        CheckLocal(path);
        Recovery.SaveFile(path, deleting ? CopyKind.Deleted : CopyKind.Replaced);
    }

    public void SaveRevision(string path) => SaveLocal(path, CopyKind.Revision);
    public async ValueTask<IDisposable?> PrepareRevisionAsync(string path, CancellationToken ct)
    {
        if (Server is Google.GoogleDrive or Host.LabBackend && Recovery != null)
        {
            CheckLocal(path);
            return await Recovery.PrepareRevisionAsync(path, ct).ConfigureAwait(false);
        }
        SaveRevision(path);
        return null;
    }

    internal void SaveLocal(string path, CopyKind kind)
    {
        if (Recovery == null) return;
        CheckLocal(path);
        Recovery.SaveFile(path, kind);
    }

    public long ConcurrentEditLimit => Server is Google.GoogleDrive ? Google.GoogleDrive.MultipartLimit : 0;

    // Called under gate. A partial plan can reserve a normal write, but must
    // never create, supersede or consume a user review for a larger group.
    private bool NeedsWriteReview(string[] paths, DateTime now)
    {
        foreach (var p in recentlyWritten.Where(x => now - x.Value > TimeSpan.FromMinutes(1)).Select(x => x.Key).ToArray())
            recentlyWritten.Remove(p);
        return paths.Length > 0 && (pending.Values.Any(x => x.Overwrites) ||
            paths.Length + recentlyWritten.Keys.Except(paths, Names).Count() >= 32);
    }

    public bool TryReserveConcurrentEdit(string path)
    {
        if (ConcurrentEditLimit == 0) return false;
        lock (gate)
        {
            var now = clock.GetUtcNow().UtcDateTime;
            if (pending.Count != 0 || approved.Count != 0 || NeedsWriteReview([path], now)) return false;
            recentlyWritten[path] = now;
            return true;
        }
    }

    // Count distinct replacements, never first uploads. An already held batch cannot
    // escape review by waiting a minute or by changing only part of the batch.
    public bool CanSendBatch(IReadOnlyList<string> deletes, IReadOnlyList<(string From, string To)> moves,
        IEnumerable<string> overwrites)
    {
        const string scope = "writes";
        var now = clock.GetUtcNow().UtcDateTime;
        var paths = overwrites.Distinct(Names).ToArray();
        bool hold;
        lock (gate) hold = NeedsWriteReview(paths, now);
        string? key = null;
        bool unreadable = false;
        if (hold)
        {
            Array.Sort(paths, Names);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (string path in paths)
            {
                var stamp = LocalFileVersion.ReviewStamp(path);
                unreadable |= stamp == null;
                hash.AppendData(Encoding.UTF8.GetBytes($"{path}\0{stamp?.Version.FileId}:{stamp?.Version.Length}:{stamp?.Version.WriteUtc.Ticks}:{stamp?.ChangeTime}\0"));
            }
            key = "writes-" + Convert.ToHexString(hash.GetHashAndReset());
        }
        lock (gate)
        {
            RemoveStale(true, scope, key);
            if (key != null && (unreadable || !approved.ContainsKey(key)))
            {
                if (!pending.ContainsKey(key))
                    SetPending(new(key, true, paths.Select(p => mounted == null ? p : Path.GetRelativePath(mounted, p)).ToArray(),
                        scope, Protected: unreadable, Overwrites: true));
                return false;
            }
            if (!CanSendChanges(deletes, moves)) return false;
            if (key != null)
            {
                RemovePending(key);
                approved.Remove(key);
            }
            else foreach (var path in paths) recentlyWritten[path] = now;
            return true;
        }
    }
}
