using KittyDrive.Sync.Safety;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;

namespace KittyDrive.Sync.Host;

public sealed class SafetyReport
{
    public int Roots, Checked, Match, Different, MissingLocal, MissingRemote, Online, Unknown, Untracked, UnreadableFolders;
    public List<(string Reason, string Path)> Examples { get; } = [];
    internal void Issue(string path, string reason = "AuditUnknown")
    {
        if (Examples.Count < 50) Examples.Add((reason, path));
    }
}

public sealed partial class Workspace
{
    public RecoveryStore Recovery => new(Path.Combine(Home, "Recovery"));

    internal static int ProtectQueue(DriveSession live, CancellationToken ct)
    {
        int count = 0;
        foreach (var path in live.Engine.QueuedFiles())
        {
            ct.ThrowIfCancellationRequested();
            if (live.Policy.LocalProtected(Path.GetRelativePath(live.Options.Folder, path)) || RecoveryStore.OnlineOnly(path)) continue;
            live.Policy.SaveLocal(path, CopyKind.Unsent);
            count++;
        }
        return count;
    }

    public int ProtectQueued(CancellationToken ct) => Companions.Select(f => f.Session).Prepend(Session)
        .OfType<DriveSession>().Sum(s => ProtectQueue(s, ct));

    // Use a separate remote reader. Observations must never change the upload preconditions.
    public async Task<SafetyReport> InspectFilesAsync(CancellationToken ct)
    {
        if (Profile is not { } profile || Session is not { } live) throw new DriveException("StartFirst");
        var report = new SafetyReport();
        using (var remote = Backend(profile))
            await InspectRootAsync(live, remote, report, ct).ConfigureAwait(false);
        foreach (var folder in Companions)
        {
            if (folder.Session is not { } extra) continue;
            using var remote = new LabBackend(folder.Simulator, new DrivePolicy([], 1));
            await InspectRootAsync(extra, remote, report, ct).ConfigureAwait(false);
        }
        return report;
    }

    internal static async Task InspectRootAsync(DriveSession live, IKittyBackend remote, SafetyReport report, CancellationToken ct)
    {
        var db = new SqliteMetadataStore(live.Options.StateFile);
        report.Roots++;
        InspectLocalIndex(live.Options.Folder, live.Policy, db, report, ct);
        int errors = 0;
        foreach (var (name, path) in db.ReadPaths(true, ct))
        {
            ct.ThrowIfCancellationRequested();
            report.Checked++;
            if (errors >= 5) { report.Unknown++; continue; }
            try
            {
                if (!Intake.Under(path, live.Options.Folder) || live.Policy.LocalProtected(Path.GetRelativePath(live.Options.Folder, path)))
                {
                    report.Unknown++;
                    continue;
                }
                try
                {
                    if (RecoveryStore.OnlineOnly(path)) { report.Online++; continue; }
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    report.MissingLocal++;
                    report.Issue(path, "AuditLocal");
                    continue;
                }
                var peer = await remote.StatAsync(remote.RemoteKey, name, new ListingOptions("sha256"), ct).ConfigureAwait(false);
                errors = 0;
                if (peer == null) { report.MissingRemote++; report.Issue(path, "AuditRemote"); continue; }
                if (RecoveryStore.OnlineOnly(path)) { report.Online++; continue; }
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var before = OpenCfDrive.Core.Models.LocalFileVersion.ReviewStamp(path);
                var sum = "sha256:" + Convert.ToHexString(await DriveBackend.HashStreamAsync(stream, ct).ConfigureAwait(false));
                bool? same = FileVersions.SameHash(sum, peer.Hash);
                if (before == null || before != OpenCfDrive.Core.Models.LocalFileVersion.ReviewStamp(path) ||
                    before.Value.Version != OpenCfDrive.Core.Models.LocalFileVersion.Of(stream.SafeFileHandle) || same == null)
                    report.Unknown++;
                else if (same.Value && peer.Size == stream.Length) { report.Match++; continue; }
                else { report.Different++; report.Issue(path, "AuditDifferent"); continue; }
                report.Issue(path);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException or TimeoutException)
            {
                report.Unknown++;
                report.Issue(path);
                errors++;
            }
        }
    }

    // Compare directory by directory: don't retain every tracked path or read
    // untracked content. A new local file may simply be waiting for discovery.
    internal static void InspectLocalIndex(string root, DrivePolicy policy, SqliteMetadataStore db,
        SafetyReport report, CancellationToken ct)
    {
        var folders = new Stack<(string Path, string Key)>();
        folders.Push((root, ""));
        while (folders.TryPop(out var folder))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (policy.LocalProtected(Path.GetRelativePath(root, folder.Path)) ||
                    CloudPlaceholderService.IsLink(folder.Path) || DrivePolicy.Vault(folder.Path)) continue;
                var tracked = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in db.ReadChildren(folder.Key, ct))
                    tracked[row.LocalPath] = row.RemotePath;
                foreach (var entry in new DirectoryInfo(folder.Path).EnumerateFileSystemInfos())
                {
                    ct.ThrowIfCancellationRequested();
                    var path = entry.FullName;
                    var relative = Path.GetRelativePath(root, path);
                    if (policy.Excluded(relative) || (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                        CloudPlaceholderService.IsLink(path))) continue;
                    if (entry is DirectoryInfo)
                    {
                        folders.Push((path, tracked.GetValueOrDefault(path) ?? DrivePolicy.Normalize(relative)));
                    }
                    else if (!tracked.ContainsKey(path))
                    {
                        report.Untracked++;
                        report.Issue(path, "AuditUntracked");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                report.UnreadableFolders++;
                report.Issue(folder.Path, "AuditFolder");
            }
        }
    }
}
