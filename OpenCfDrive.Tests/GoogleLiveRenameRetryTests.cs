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
    private const string Redirected = "other.txt";
    private const string Second = "Ångström.TXT";
    private const string SecondFinal = "ångström.txt";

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
                if (data.RootElement.TryGetProperty("name", out var name) && name.GetString() is Final or SecondFinal)
                {
                    Interrupted.TrySetResult();
                    throw new IOException("Second rename interrupted before transmission.");
                }
            }
            return await base.SendAsync(request, ct);
        }
    }

    private enum Scenario { Retry, Reopen, Occupied, Replaced, RenameBack, RenameAgain, TwoPending }

    [SkippableFact]
    public Task RetryCaseOnlyRenameFromIntermediateName() => RenameAsync(Scenario.Retry);

    [SkippableFact]
    public Task ReopenAndFinishCaseOnlyRenameFromIntermediateName() => RenameAsync(Scenario.Reopen);

    [SkippableFact]
    public Task RenameBackDuringBackoffRestoresOriginalObject() => RenameAsync(Scenario.RenameBack);

    [SkippableFact]
    public Task RenameAgainDuringBackoffRetiresPreviousRetry() => RenameAsync(Scenario.RenameAgain);

    [SkippableFact]
    public Task FinishingOneRenamePreservesAnotherPendingRetry() => RenameAsync(Scenario.TwoPending);

    [SkippableFact]
    public Task OccupiedIntermediateNameNeverBecomesTheRenameSource() => RenameAsync(Scenario.Occupied);

    [SkippableFact]
    public Task SameBytesAtFinalNameDoNotAcknowledgeADifferentObject() => RenameAsync(Scenario.Replaced);

    private static async Task WaitForEchoAsync(CloudSyncEngine engine, CancellationToken ct)
    {
        // Marking the restored placeholder in sync can queue a final watcher
        // write. Wait for its normal debounce and pass, not for errors or
        // retry records to disappear: those are checked independently.
        var quiet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed()
        {
            if (engine.DisplayActivity is { QueuedWrites: false, Busy: false }) quiet.TrySetResult();
        }
        engine.ActivityChanged += Changed;
        try
        {
            Changed();
            await quiet.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
        }
        finally { engine.ActivityChanged -= Changed; }
    }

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
        string[] names = scenario == Scenario.TwoPending ? [Original, Second] : [Original];
        foreach (var name in names) await File.WriteAllTextAsync(Path.Combine(root, name), "unchanged", ct);
        using var plan = await Intake.InspectAsync(root, drive, policy, ct: ct);
        Assert.True(plan.CanAttach && plan.Items.Count == names.Length && plan.Count(IntakeKind.Upload) == names.Length);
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
            const string rename = $"Rename-Item -LiteralPath '{Original}' -NewName '{Final}'";
            if (scenario == Scenario.TwoPending)
            {
                var secondId = db.ObjectAt(Second);
                Assert.NotNull(secondId);
                var bothFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                session.Engine.ProblemReported += message =>
                {
                    if (message.StartsWith("Rename propagation failed", StringComparison.Ordinal) && session.DisplayActivity.Failing == 2)
                        bothFailed.TrySetResult();
                };
                await KittyIntegrationTests.InExplorerAsync(root, $"{rename}; Rename-Item -LiteralPath '{Second}' -NewName '{SecondFinal}'");
                await bothFailed.Task.WaitAsync(ct);
                Assert.Equal(2, db.GetPendingChanges().Count);

                // Keep refusing the second spelling even if its timer fires
                // before the first file has finished moving to its third name.
                await KittyIntegrationTests.InExplorerAsync(root, $"Rename-Item -LiteralPath '{Final}' -NewName '{Redirected}'");
                await session.Engine.ScheduledSyncAsync().WaitAsync(ct);
                Assert.True(db.ObjectAt(Redirected) == id);
                Assert.Equal(Path.Combine(root, SecondFinal), Assert.Single(db.GetPendingChanges()).NewLocalPath);
                var remainingFailure = Assert.Single(session.Engine.NotSynced());
                Assert.Equal(SecondFinal, remainingFailure.Path, ignoreCase: true);
                Assert.NotNull(remainingFailure.RetryAt);
                Assert.False(session.CanDetach);

                interruption.Block = false;
                await SettleAsync();
                var items = await peer.ListDirectoryAsync("", "", new(), ct);
                Assert.Equal(2, items.Count);
                Assert.Contains(items, f => f.Name == Redirected && f.ObjectId == id);
                Assert.Contains(items, f => f.Name == SecondFinal && f.ObjectId == secondId);
                Assert.Empty(db.GetPendingChanges());
                Assert.Empty(session.Engine.NotSynced());
                Assert.True(session.CanDetach);
                return;
            }
            var failed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Engine.ProblemReported += message =>
            {
                if (message.StartsWith("Rename propagation failed", StringComparison.Ordinal))
                    failed.TrySetResult(session.DisplayActivity.Failing > 0);
            };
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
            // backoff. CheckNowAsync would instead make all retries due.
            await session.Engine.ScheduledSyncAsync().WaitAsync(beforeRetry.Token);
            var visibleDuringBackoff = session.DisplayActivity.Failing > 0;
            Assert.False(session.CanDetach);
            Assert.Equal(PendingChangeKind.Rename, Assert.Single(db.GetPendingChanges()).Kind);
            var intermediate = Assert.Single(await peer.ListDirectoryAsync("", "", new(), beforeRetry.Token));
            Assert.True(intermediate.Name == Middle && intermediate.ObjectId == id);
            var local = Path.Combine(root, Final);
            Assert.Equal(local, db.GetByRemotePath(Middle)?.LocalPath);

            var expected = Final;
            if (scenario is Scenario.RenameBack or Scenario.RenameAgain)
            {
                var retryAt = Assert.Single(session.Engine.NotSynced()).RetryAt;
                Assert.NotNull(retryAt);
                expected = scenario == Scenario.RenameBack ? Original : Redirected;
                local = Path.Combine(root, expected);
                await KittyIntegrationTests.InExplorerAsync(root, $"Rename-Item -LiteralPath '{Final}' -NewName '{expected}'");
                Assert.True(DateTimeOffset.UtcNow < retryAt.Value, "The second rename missed the first backoff.");
                interruption.Block = false;

                // Let the shell event and ordinary scheduled passes drive the
                // retry. A request to sync manually would mask a stale timer.
                await session.Engine.ScheduledSyncAsync().WaitAsync(ct);
                var remaining = retryAt.Value - DateTimeOffset.UtcNow;
                if (!session.CanDetach && remaining > TimeSpan.Zero) await Task.Delay(remaining, ct);
                await session.Engine.ScheduledSyncAsync().WaitAsync(ct);
                Assert.Null(session.CheckError);
            }
            else if (scenario is Scenario.Reopen or Scenario.Replaced)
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

            if (scenario is not (Scenario.RenameBack or Scenario.RenameAgain)) await SettleAsync();
            var renamed = Assert.Single(await peer.ListDirectoryAsync("", "", new(), ct));
            Assert.Equal(expected, renamed.Name);
            Assert.True(renamed.ObjectId == id && db.ObjectAt(expected) == id);
            Assert.Null(db.GetByRemotePath(Middle));
            Assert.Null(db.ObjectAt(Middle));
            Assert.Empty(db.GetPendingChanges());
            Assert.Equal(expected, db.GetByLocalPath(local)?.RemotePath);
            Assert.Equal(expected, cf.ServerPathOf(local));
            Assert.Equal(local, Assert.Single(Directory.GetFileSystemEntries(root)));
            Assert.Equal("unchanged", await File.ReadAllTextAsync(local, ct));
            if (scenario is Scenario.RenameBack or Scenario.RenameAgain) await WaitForEchoAsync(session.Engine, ct);
            Assert.True(visibleDuringBackoff, "Scheduling a later pass cleared the error before the rename was retried.");
            if (session.DisplayActivity.Failing != 0)
            {
                var failure = session.Engine.NotSynced().FirstOrDefault();
                Assert.Fail($"Failure after rename: rename={failure?.Problem.StartsWith("Renaming it", StringComparison.Ordinal)}, " +
                    $"retry={failure?.RetryAt != null}, queued={session.Engine.QueuedFiles().Count()}, " +
                    $"pending={session.Engine.HasPendingLocalWork}, activity={session.DisplayActivity}.");
            }
            Assert.Empty(session.Engine.NotSynced());
            Assert.False(session.Engine.HasPendingLocalWork, "Completed rename left pending work after its journal was cleared.");
            Assert.True(session.CanDetach, $"Cannot pause cleanly after rename: {session.Engine.Activity}.");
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
