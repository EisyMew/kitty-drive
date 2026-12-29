using System.Text.Json;
using KittyDrive.Sync.Google;
using KittyDrive.Sync.Host;
using KittyDrive.Sync.Safety;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Control;

namespace OpenCfDrive.Tests;

[Collection("Google Drive live")]
public sealed class GoogleLiveActivityTests
{
    [SkippableFact]
    public async Task StartupAndQueuedWritesAreNotIdle()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = timeout.Token;
        var lab = await GoogleLiveFolder.CreateAsync("Activity", ct);
        var root = lab.Options.Folder;
        var policy = new DrivePolicy([], lab.Options.DeleteThreshold);
        using var drive = new GoogleDrive(lab.Login, lab.Folder, policy, true);
        using var plan = await Intake.InspectAsync(root, drive, policy, ct: ct);
        Assert.True(plan.CanAttach);
        Assert.Empty(plan.Items);

        // Hold the real scan just before it releases the first sync run.
        // With an empty queue, only Looking prevents an immediate detach.
        var scanned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var proceed = new ManualResetEventSlim();
        void Log(string line)
        {
            if (!line.StartsWith("Startup discovery took ", StringComparison.Ordinal)) return;
            scanned.TrySetResult();
            proceed.Wait(ct);
        }

        var session = await DriveSession.StartAsync(lab.Options, drive, plan, Log, ct);
        try
        {
            var engine = session.Engine;
            await scanned.Task.WaitAsync(ct);
            Assert.True(engine.Activity.Looking);
            Assert.False(engine.HasPendingLocalWork);
            bool detachedEarly = session.CanDetach;
            proceed.Set();

            await session.CheckNowAsync(ct);
            Assert.Null(session.CheckError);
            Assert.True(session.CanDetach);
            Assert.False(DashboardStatus.IsSyncing(session.DisplayActivity));

            var path = Path.Combine(root, "pending.txt");
            await File.WriteAllTextAsync(path, "draft", ct);
            while (!engine.QueuedFiles().Contains(path)) await Task.Delay(10, ct);
            await File.AppendAllTextAsync(path, " saved", ct);
            var current = engine.Activity;
            var display = session.DisplayActivity;
            Assert.False(current.Busy || display.Busy || current.Looking || display.Looking);
            Assert.False(session.CanDetach);
            bool queued = DashboardStatus.IsSyncing(current);
            bool shown = DashboardStatus.IsSyncing(display);

            // Let the real scheduler finish, including subsequent watcher echoes.
            while (!session.CanDetach) await Task.Delay(100, ct);
            Assert.False(DashboardStatus.IsSyncing(session.DisplayActivity));
            using var peer = new GoogleDrive(lab.Login, lab.Folder, policy, true);
            var file = Assert.Single(await peer.ListDirectoryAsync("", "", new(), ct));
            Assert.Equal("pending.txt", file.Name);
            using var reader = new StreamReader(await peer.OpenRangeAsync(file.Name, 0, -1, ct));
            Assert.Equal("draft saved", await reader.ReadToEndAsync(ct));

            Assert.True(!detachedEarly && queued && shown,
                $"CanDetach during startup: {detachedEarly}; queued write syncing: engine={queued}, display={shown}.");
        }
        finally
        {
            proceed.Set();
            await session.DisposeAsync();
            OtherProviders.Check(root, true);
            DrivePolicy.Unregister(root);
        }
        Assert.False(DrivePolicy.Registered(root) || SyncRootRegistrar.IsSyncRoot(root));
    }

    // Change only our test file, after Google has committed the first upload
    // and before the engine has seen its receipt. Return the real response.
    private sealed class SaveOnReceipt() : DelegatingHandler(GoogleLiveFolder.Transport())
    {
        public string? Path;
        public string? FirstId;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode || request.Method != HttpMethod.Post ||
                !DriveTransport.IsUpload(request.RequestUri) || request.Content is not MultipartContent ||
                Interlocked.Exchange(ref Path, null) is not { } path) return response;
            try
            {
                using var receipt = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
                await File.WriteAllTextAsync(path, "second save", ct);
                Volatile.Write(ref FirstId, receipt.RootElement.Required("id"));
                return response;
            }
            catch { response.Dispose(); throw; }
        }
    }

    [SkippableFact]
    public async Task ANewSaveBetweenGoogleCommitAndReceiptRemainsPending()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = timeout.Token;
        var edit = new SaveOnReceipt();
        using var http = new HttpClient(edit);
        var lab = await GoogleLiveFolder.CreateAsync("ActivityRetry", ct, http);
        var root = lab.Options.Folder;
        var policy = new DrivePolicy([], lab.Options.DeleteThreshold);
        using var drive = new GoogleDrive(lab.Login, lab.Folder, policy, true);
        using var plan = await Intake.InspectAsync(root, drive, policy, ct: ct);
        Assert.True(plan.CanAttach);
        Assert.Empty(plan.Items);
        var session = await DriveSession.StartAsync(lab.Options, drive, plan, ct: ct);
        try
        {
            await session.CheckNowAsync(ct);
            Assert.True(session.CanDetach);
            // Sample the transition to zero active sends synchronously. A
            // UI poll could see the next run instead and hide a false Ready.
            var gap = new TaskCompletionSource<SyncActivity>(TaskCreationOptions.RunContinuationsAsynchronously);
            var engine = session.Engine;
            engine.ActivityChanged += () =>
            {
                if (Volatile.Read(ref edit.FirstId) != null && engine.DisplayActivity is { Sending: 0 } activity)
                    gap.TrySetResult(activity);
            };
            var path = Path.Combine(root, "receipt.txt");
            edit.Path = path;
            await File.WriteAllTextAsync(path, "first save", ct);
            var between = await gap.Task.WaitAsync(ct);
            Assert.False(between.Busy || between.Looking || between.Unsent || between.Waiting + between.HeldOpen +
                between.Failing + between.Conflicts > 0);

            while (!session.CanDetach) await Task.Delay(100, ct);
            Assert.False(DashboardStatus.IsSyncing(session.DisplayActivity));
            using var peer = new GoogleDrive(lab.Login, lab.Folder, policy, true);
            var file = Assert.Single(await peer.ListDirectoryAsync("", "", new(), ct));
            Assert.True(file.Name == "receipt.txt" && file.ObjectId == edit.FirstId);
            using var reader = new StreamReader(await peer.OpenRangeAsync(file.Name, 0, -1, ct));
            Assert.Equal("second save", await reader.ReadToEndAsync(ct));
            Assert.True(DashboardStatus.IsSyncing(between), "Reported Ready after the first receipt with another save queued.");
        }
        finally
        {
            await session.DisposeAsync();
            OtherProviders.Check(root, true);
            DrivePolicy.Unregister(root);
        }
        Assert.False(DrivePolicy.Registered(root) || SyncRootRegistrar.IsSyncRoot(root));
    }
}
