using KittyDrive.Sync.Safety;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;

namespace KittyDrive.Sync.Host;

public sealed class SafetyReport
{
    public int Roots, Checked, Match, Different, MissingLocal, MissingRemote, Online, Unknown;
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
}
