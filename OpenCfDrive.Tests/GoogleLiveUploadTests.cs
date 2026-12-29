using KittyDrive.Sync;
using KittyDrive.Sync.Google;
using KittyDrive.Sync.Host;
using KittyDrive.Sync.Safety;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Tests;

[Collection("Google Drive live")]
public sealed class GoogleLiveUploadTests
{
    // Let Google accept both chunks. Stop only this session while its final
    // response is in flight, before the client can consume the receipt.
    private sealed class HoldReceipt() : DelegatingHandler(GoogleLiveFolder.Transport())
    {
        internal readonly TaskCompletionSource Committed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Uploads;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (DriveTransport.IsUpload(request.RequestUri) && request.Method != HttpMethod.Put)
                Interlocked.Increment(ref Uploads);
            var response = await base.SendAsync(request, ct);
            if (request.Method == HttpMethod.Put && response.IsSuccessStatusCode &&
                request.Content?.Headers.ContentRange is { From: GoogleDrive.ChunkSize, To: GoogleDrive.ChunkSize } &&
                Committed.TrySetResult())
            {
                using (response) await Task.Delay(Timeout.Infinite, ct);
            }
            return response;
        }
    }

    [SkippableFact]
    public async Task EditAfterReopeningCommittedUploadWithLostReceipt()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = timeout.Token;
        var wire = new HoldReceipt();
        using var http = new HttpClient(wire);
        var (login, folder, home, options) = await GoogleLiveFolder.CreateAsync("Upload", ct, http);
        const string name = "receipt.bin";
        var root = options.Folder;
        var file = Path.Combine(root, name);
        var policy = new DrivePolicy([], options.DeleteThreshold);
        using var drive = new GoogleDrive(login, folder, policy, true);
        await File.WriteAllBytesAsync(file, new byte[GoogleDrive.ChunkSize + 1], ct);
        using var plan = await Intake.InspectAsync(root, drive, policy, ct: ct);
        Assert.True(plan.CanAttach && Assert.Single(plan.Items).Kind == IntakeKind.Upload);
        var db = new SqliteMetadataStore(options.StateFile);
        var first = await DriveSession.StartAsync(options, drive, plan, ct: ct);
        try
        {
            await using (first) await wire.Committed.Task.WaitAsync(ct);
            Assert.Single(db.ConfigKeysWithPrefix("KittyUpload:"));

            // Seeing the new revision without applying it must not authorize an
            // overwrite, even if a stat just returned its exact object ID.
            using var reader = new GoogleDrive(login, folder, policy, true);
            reader.Bind(db);
            var remote = await reader.StatAsync("", name, new(), ct);
            Assert.True(remote is { ObjectId: not null, Hash: not null, Size: GoogleDrive.ChunkSize + 1 });
            var edit = Path.Combine(home, name);
            await File.WriteAllTextAsync(edit, "x", ct);
            var error = await Assert.ThrowsAsync<DriveException>(() => reader.UploadFileAsync("", "", edit, ct));
            Assert.Equal("Changed", error.Code);
            Assert.Single(db.ConfigKeysWithPrefix("KittyUpload:"));
            SqliteMetadataStore.ReleasePool(options.StateFile);

            using var resumed = new GoogleDrive(login, folder, policy, true);
            await using var session = await DriveSession.StartAsync(options, resumed, ct: ct);
            await SettleAsync(session, ct);
            Assert.True(db.GetByRemotePath(name) is { InSync: true } row && row.Hash == remote.Hash);
            Assert.Equal(1, wire.Uploads);
            await File.WriteAllTextAsync(file, "x", ct);
            await SettleAsync(session, ct);
            Assert.Empty(db.ConfigKeysWithPrefix("KittyUpload:"));
            Assert.Equal(2, wire.Uploads);
            var updated = Assert.Single(await reader.ListDirectoryAsync("", "", new(), ct));
            Assert.True(updated.ObjectId == remote.ObjectId && updated.Name == name && updated.Size == 1 &&
                db.ObjectAt(name) == remote.ObjectId && db.GetByRemotePath(name)?.Hash == updated.Hash);
            await using var content = await reader.OpenRangeAsync(name, 0, 1, ct);
            var value = new byte[1];
            await content.ReadExactlyAsync(value, ct);
            Assert.Equal((byte)'x', value[0]);
        }
        finally
        {
            SqliteMetadataStore.ReleasePool(options.StateFile);
            OtherProviders.Check(root, true);
            DrivePolicy.Unregister(root);
        }
        Assert.False(DrivePolicy.Registered(root) || SyncRootRegistrar.IsSyncRoot(root));
    }

    [SkippableFact]
    public async Task StaleUploadCannotAuthorizeUnappliedEditOrReplacement()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = timeout.Token;
        var wire = new HoldReceipt();
        using var http = new HttpClient(wire);
        var (login, folder, home, options) = await GoogleLiveFolder.CreateAsync("UploadGuard", ct, http);
        const string name = "guard.bin";
        var root = options.Folder;
        var file = Path.Combine(root, name);
        var policy = new DrivePolicy([], options.DeleteThreshold);
        using var drive = new GoogleDrive(login, folder, policy, true);
        using var peer = new GoogleDrive(login, folder, policy, true);
        await File.WriteAllTextAsync(file, "a", ct);
        using var plan = await Intake.InspectAsync(root, drive, policy, ct: ct);
        Assert.True(plan.CanAttach && Assert.Single(plan.Items).Kind == IntakeKind.Upload);
        var db = new SqliteMetadataStore(options.StateFile);
        var live = await DriveSession.StartAsync(options, drive, plan, ct: ct);
        try
        {
            await SettleAsync(live, ct);
            var before = Assert.Single(await peer.ListDirectoryAsync("", "", new(), ct));
            Assert.True(before.ObjectId != null && before.ObjectId == db.ObjectAt(name));
            await File.WriteAllBytesAsync(file, new byte[GoogleDrive.ChunkSize + 1], ct);
            await wire.Committed.Task.WaitAsync(ct);
            await live.DisposeAsync();
            Assert.Single(db.ConfigKeysWithPrefix("KittyUpload:"));

            // An edit on the same object can have exactly the last accepted
            // size and modification time, but different content.
            var large = await peer.StatAsync("", name, new(), ct);
            Assert.True(large is { Hash: not null, Size: GoogleDrive.ChunkSize + 1 } && large.ObjectId == before.ObjectId);
            var change = Path.Combine(home, name);
            async Task PutAsync(string text, CloudItem? expected)
            {
                await File.WriteAllTextAsync(change, text, ct);
                File.SetLastWriteTimeUtc(change, before.ModifiedTime!.Value.UtcDateTime);
                // Drive can advance the version as it finishes processing the
                // large upload. Only the independent writer may refresh its
                // baseline, and only before it has sent any write request.
                var writes = wire.Uploads;
                for (int attempt = 0; ; attempt++)
                {
                    var fresh = await peer.StatAsync("", name, new(), ct);
                    Assert.True(expected == null ? fresh == null :
                        fresh != null && fresh.ObjectId == expected.ObjectId && fresh.Size == expected.Size &&
                        fresh.Hash == expected.Hash && fresh.ModifiedTime == expected.ModifiedTime);
                    try
                    {
                        await peer.UploadFileAsync("", "", change, ct);
                        return;
                    }
                    catch (DriveException e) when (e.Code == "Changed" && expected != null && attempt == 0 && wire.Uploads == writes) { }
                }
            }
            using var reader = new GoogleDrive(login, folder, policy, true);
            reader.Bind(db);
            await PutAsync("b", large);
            var changed = await reader.StatAsync("", name, new(), ct);
            Assert.True(changed != null && changed.ObjectId == before.ObjectId && changed.Size == before.Size &&
                changed.ModifiedTime == before.ModifiedTime && changed.Hash != before.Hash);
            await File.WriteAllTextAsync(change, "x", ct);
            var denied = await Assert.ThrowsAsync<DriveException>(() => reader.UploadFileAsync("", "", change, ct));
            Assert.Equal("Changed", denied.Code);

            // Restore even the original content, but under a different ID.
            await peer.MoveFileAsync("", name, "moved.bin", ct);
            await PutAsync("a", null);
            var replacement = await reader.StatAsync("", name, new(), ct);
            Assert.True(replacement != null && replacement.ObjectId != before.ObjectId && replacement.Hash == before.Hash);
            await File.WriteAllTextAsync(change, "x", ct);
            var moved = await Assert.ThrowsAsync<DriveException>(() => reader.UploadFileAsync("", "", change, ct));
            Assert.Equal("MovedElsewhere", moved.Code);
            Assert.Single(db.ConfigKeysWithPrefix("KittyUpload:"));
            var files = await peer.ListDirectoryAsync("", "", new(), ct);
            Assert.True(files.Count == 2 &&
                files.Any(x => x.ObjectId == before.ObjectId && x.Name == "moved.bin" && x.Hash == changed.Hash) &&
                files.Any(x => x.ObjectId == replacement.ObjectId && x.Name == name && x.Hash == before.Hash));
        }
        finally
        {
            await live.DisposeAsync();
            SqliteMetadataStore.ReleasePool(options.StateFile);
            OtherProviders.Check(root, true);
            DrivePolicy.Unregister(root);
        }
        Assert.False(DrivePolicy.Registered(root) || SyncRootRegistrar.IsSyncRoot(root));
    }

    private static async Task SettleAsync(DriveSession session, CancellationToken ct)
    {
        while (true)
        {
            await session.CheckNowAsync(ct);
            Assert.Null(session.CheckError);
            Assert.Equal(0, session.Engine.Activity.Failing);
            if (session.CanDetach) return;
            await Task.Delay(500, ct);
        }
    }
}
