using System.Text.Json;
using KittyDrive.Sync.Google;
using KittyDrive.Sync.Host;
using KittyDrive.Sync.Safety;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Tests;

[Collection("Google Drive live")]
public sealed class GoogleLiveRenameRetryTests
{
    private const string Original = "École 中文.TXT";
    private const string Final = "école 中文.txt";
    private const string Middle = Original + ".opencfdrive-rename";

    // Allow the first PATCH to reach Google. Only the subsequent PATCH to
    // the final spelling is interrupted; no Drive response is substituted.
    private sealed class InterruptRename() : DelegatingHandler(GoogleLiveFolder.Transport())
    {
        public volatile bool Block = true;
        public readonly TaskCompletionSource Interrupted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Block && request.Method == HttpMethod.Patch &&
                request.RequestUri!.AbsolutePath.StartsWith("/drive/v3/files/", StringComparison.Ordinal))
            {
                using var data = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));
                if (data.RootElement.TryGetProperty("name", out var name) && name.GetString() == Final)
                {
                    Interrupted.TrySetResult();
                    throw new IOException("Second rename interrupted before transmission.");
                }
            }
            return await base.SendAsync(request, ct);
        }
    }

    private enum Scenario { Retry, Reopen, Occupied, Replaced }

    [SkippableFact]
    public Task RetryCaseOnlyRenameFromIntermediateName() => RenameAsync(Scenario.Retry);

    [SkippableFact]
    public Task ReopenAndFinishCaseOnlyRenameFromIntermediateName() => RenameAsync(Scenario.Reopen);

    [SkippableFact]
    public Task OccupiedIntermediateNameNeverBecomesTheRenameSource() => RenameAsync(Scenario.Occupied);

    [SkippableFact]
    public Task SameBytesAtFinalNameDoNotAcknowledgeADifferentObject() => RenameAsync(Scenario.Replaced);

    private static async Task RenameAsync(Scenario scenario)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = timeout.Token;
        var interruption = new InterruptRename();
        using var http = new HttpClient(interruption);
        var (login, folder, home, options) = await GoogleLiveFolder.CreateAsync("RenameRetry", ct, http);
        var root = options.Folder;
        var policy = new DrivePolicy([], options.DeleteThreshold);
        using var peer = new GoogleDrive(login, folder, policy, true);
        using var drive = new GoogleDrive(login, folder, policy, true);
        await File.WriteAllTextAsync(Path.Combine(root, Original), "unchanged", ct);
        using var plan = await Intake.InspectAsync(root, drive, policy, ct: ct);
        Assert.True(plan.CanAttach && Assert.Single(plan.Items).Kind == IntakeKind.Upload);
        var db = new SqliteMetadataStore(options.StateFile);
        var cf = new CloudPlaceholderService();
        var session = await DriveSession.StartAsync(options, drive, plan, ct: ct);
        try
        {
            async Task SettleAsync()
            {
                for (int pass = 0; pass < 8; pass++)
                {
                    await session.CheckNowAsync(ct);
                    Assert.Null(session.CheckError);
                    Assert.False(db.GetByRemotePath(Middle) != null && db.GetPendingChanges().Count == 0,
                        "A rename was acknowledged with the file still at the intermediate name.");
                    if (session.CanDetach) return;
                    await Task.Delay(500, ct);
                }
                Assert.Fail($"Rename did not settle: {session.Engine.Activity}, steps={db.GetPendingChanges().Count}.");
            }

            await SettleAsync();
            var id = db.ObjectAt(Original);
            Assert.NotNull(id);
            var failed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Engine.ProblemReported += message =>
            {
                if (message.StartsWith("Rename propagation failed", StringComparison.Ordinal))
                    failed.TrySetResult(session.DisplayActivity.Failing > 0);
            };
            const string rename = $"Rename-Item -LiteralPath '{Original}' -NewName '{Final}'";
            if (scenario == Scenario.Occupied)
            {
                interruption.Block = false;
                var unrelated = Path.Combine(home, Middle);
                await File.WriteAllTextAsync(unrelated, "someone else's file", ct);
                await peer.UploadFileAsync(peer.RemoteKey, "", unrelated, ct);
                var prior = await peer.StatAsync("", Middle, new(), ct);
                Assert.NotNull(prior);
                await KittyIntegrationTests.InExplorerAsync(root, rename);
                await failed.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);
                await session.CheckNowAsync(ct);
                var untouched = await peer.ListDirectoryAsync("", "", new(), ct);
                Assert.True(untouched.Count == 2 && untouched.Any(f => f.Name == Original && f.ObjectId == id) &&
                    untouched.Any(f => f.Name == Middle && f.ObjectId == prior.ObjectId && f.Hash == prior.Hash));
                return;
            }
            await KittyIntegrationTests.InExplorerAsync(root, rename);
            await interruption.Interrupted.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);
            using var beforeRetry = CancellationTokenSource.CreateLinkedTokenSource(ct);
            beforeRetry.CancelAfter(UploadRetries.First - TimeSpan.FromSeconds(2));
            Assert.True(await failed.Task.WaitAsync(beforeRetry.Token), "Rename failed without a visible error.");
            // A normal scheduled pass must leave the error visible during
            // backoff. CheckNowAsync below is the explicit retry.
            await session.Engine.ScheduledSyncAsync().WaitAsync(beforeRetry.Token);
            var visibleDuringBackoff = session.DisplayActivity.Failing > 0;
            Assert.False(session.CanDetach);
            Assert.Equal(PendingChangeKind.Rename, Assert.Single(db.GetPendingChanges()).Kind);
            var intermediate = Assert.Single(await peer.ListDirectoryAsync("", "", new(), beforeRetry.Token));
            Assert.True(intermediate.Name == Middle && intermediate.ObjectId == id);
            var local = Path.Combine(root, Final);
            Assert.Equal(local, db.GetByRemotePath(Middle)?.LocalPath);

            if (scenario is Scenario.Reopen or Scenario.Replaced)
            {
                await session.DisposeAsync();
                interruption.Block = false;
                if (scenario == Scenario.Replaced)
                {
                    // Another client moves our original elsewhere and puts
                    // identical bytes under the requested final spelling.
                    await peer.MoveFileAsync("", Middle, "retained.txt", ct);
                    var copy = Path.Combine(home, Final);
                    await File.WriteAllTextAsync(copy, "unchanged", ct);
                    File.SetLastWriteTimeUtc(copy, intermediate.ModifiedTime!.Value.UtcDateTime);
                    await peer.UploadFileAsync(peer.RemoteKey, "", copy, ct);
                    var replacement = await peer.StatAsync("", Final, new(), ct);
                    Assert.True(replacement != null && replacement.ObjectId != id && replacement.Hash == intermediate.Hash);
                }
                session = await DriveSession.StartAsync(options, new GoogleDrive(login, folder, policy, true), ct: ct);
            }
            else interruption.Block = false;

            if (scenario == Scenario.Replaced)
            {
                await session.CheckNowAsync(ct);
                Assert.False(session.CanDetach);
                Assert.Equal(PendingChangeKind.Rename, Assert.Single(db.GetPendingChanges()).Kind);
                Assert.True(db.ObjectAt(Middle) == id && db.GetByRemotePath(Middle)?.LocalPath == local);
                var both = await peer.ListDirectoryAsync("", "", new(), ct);
                Assert.True(both.Count == 2 && both.Any(f => f.Name == "retained.txt" && f.ObjectId == id) &&
                    both.Any(f => f.Name == Final && f.ObjectId != id && f.Hash == intermediate.Hash));
                return;
            }

            await SettleAsync();
            var renamed = Assert.Single(await peer.ListDirectoryAsync("", "", new(), ct));
            Assert.Equal(Final, renamed.Name);
            Assert.True(renamed.ObjectId == id && db.ObjectAt(Final) == id);
            Assert.Null(db.GetByRemotePath(Middle));
            Assert.Empty(db.GetPendingChanges());
            Assert.Equal(Final, db.GetByLocalPath(local)?.RemotePath);
            Assert.Equal(Final, cf.ServerPathOf(local));
            Assert.Equal(local, Assert.Single(Directory.GetFileSystemEntries(root)));
            Assert.Equal("unchanged", await File.ReadAllTextAsync(local, ct));
            Assert.True(visibleDuringBackoff, "Scheduling a later pass cleared the error before the rename was retried.");
            Assert.Equal(0, session.DisplayActivity.Failing);
        }
        finally
        {
            await session.DisposeAsync();
            OtherProviders.Check(root, true);
            DrivePolicy.Unregister(root);
            Assert.False(DrivePolicy.Registered(root) || SyncRootRegistrar.IsSyncRoot(root));
        }
    }
}
