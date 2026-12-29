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
        internal string? Parent;
        internal int Listings;
        internal int Lookups;
        internal bool LoseMultipart;
        internal string? SaveOnLoss;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (DriveTransport.IsUpload(request.RequestUri) && request.Method != HttpMethod.Put)
                Interlocked.Increment(ref Uploads);
            if (Parent != null && request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/drive/v3/files" &&
                System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["q"] is { } query &&
                query.StartsWith($"'{Parent}' in parents ", StringComparison.Ordinal))
            {
                if (query.Contains(" and name = '", StringComparison.Ordinal)) Interlocked.Increment(ref Lookups);
                else Interlocked.Increment(ref Listings);
            }
            var response = await base.SendAsync(request, ct);
            if (LoseMultipart && response.IsSuccessStatusCode && DriveTransport.IsUpload(request.RequestUri) &&
                request.Method == HttpMethod.Post && request.Content is MultipartContent)
            {
                LoseMultipart = false;
                response.Dispose();
                if (SaveOnLoss is { } path)
                {
                    await File.WriteAllTextAsync(path, "second save", ct);
                    // No online check this time. The next call must resolve
                    // the first save using the evidence kept across attempts.
                    throw new HttpRequestException("Lost the first upload receipt.");
                }
                throw new EndOfStreamException("Lost the multipart receipt after commit.");
            }
            if (request.Method == HttpMethod.Put && response.IsSuccessStatusCode &&
                request.Content?.Headers.ContentRange is { From: GoogleDrive.ChunkSize, To: GoogleDrive.ChunkSize } &&
                Committed.TrySetResult())
            {
                if (SaveOnLoss is { } path)
                {
                    response.Dispose();
                    var stamp = File.GetLastWriteTimeUtc(path);
                    using (var save = File.OpenWrite(path))
                    {
                        save.Position = GoogleDrive.ChunkSize;
                        save.WriteByte(1);
                    }
                    File.SetLastWriteTimeUtc(path, stamp);
                    throw new TimeoutException("Lost the final chunk receipt.");
                }
                using (response) await Task.Delay(Timeout.Infinite, ct);
            }
            return response;
        }
    }

    [SkippableFact]
    public Task EditAfterReopeningCommittedUploadWithLostReceipt() => ReopenAsync(beforeListing: false);

    [SkippableFact]
    public Task EditBeforeFirstListingAfterReopeningCommittedUpload() => ReopenAsync(beforeListing: true);

    // Reconnect the real Cloud Files root, but run the local steps directly.
    // A full scheduler pass could repair a missing ID by listing the parent.
    private static CloudSyncEngine Reconnect(GoogleDrive drive, SqliteMetadataStore db, SessionOptions options)
    {
        drive.Bind(db);
        drive.Recovery = new RecoveryStore(Path.Combine(options.DataDirectory, "Recovery"));
        var policy = new DrivePolicy([], options.DeleteThreshold)
            { ExpectedRegistration = true, Server = drive, Recovery = drive.Recovery };
        return new CloudSyncEngine(options.Folder, drive.RemoteKey, null, options.StateFile,
            driveName: options.Label, backend: drive, policy: policy);
    }

    private static async Task ReopenAsync(bool beforeListing)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = timeout.Token;
        var wire = new HoldReceipt();
        using var http = new HttpClient(wire);
        var (login, folder, home, options) = await GoogleLiveFolder.CreateAsync("Upload", ct, http);
        wire.Parent = folder;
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
            var listings = wire.Listings;
            await using var engine = beforeListing ? Reconnect(resumed, db, options) : null;
            if (engine != null)
            {
                var connected = await engine.InitializeAsync(ct);
                Assert.True(connected.Connected && connected.Registered);
                Assert.Null(db.ObjectAt(name));
                Assert.False(await engine.UploadAsync(file, ct));
                Assert.True(db.GetByRemotePath(name) is { InSync: true } row && row.Hash == remote.Hash);
                Assert.Equal(1, wire.Uploads);
                var bound = db.ObjectAt(name) == remote.ObjectId;
                await File.WriteAllTextAsync(file, "x", ct);
                var failure = await Record.ExceptionAsync(async () => Assert.True(await engine.UploadAsync(file, ct)));
                Assert.Equal(listings, wire.Listings);
                Assert.True(bound, "AlreadyMade missed the object ID. Next edit: " +
                    ((failure as DriveException)?.Code ?? failure?.GetType().Name ?? "sent"));
                Assert.Null(failure);
            }
            else
            {
                await using var session = await DriveSession.StartAsync(options, resumed, ct: ct);
                await SettleAsync(session, ct);
                Assert.True(db.GetByRemotePath(name) is { InSync: true } row && row.Hash == remote.Hash);
                Assert.Equal(1, wire.Uploads);
                await File.WriteAllTextAsync(file, "x", ct);
                await SettleAsync(session, ct);
            }
            Assert.Empty(db.ConfigKeysWithPrefix("KittyUpload:"));
            Assert.Equal(2, wire.Uploads);
            var updated = Assert.Single(await reader.ListDirectoryAsync("", "", new(), ct));
            Assert.True(updated.ObjectId == remote.ObjectId && updated.Name == name && updated.Size == 1 &&
                db.ObjectAt(name) == remote.ObjectId && db.GetByRemotePath(name)?.Hash == updated.Hash);
            await using var content = await reader.OpenRangeAsync(name, 0, 1, ct);
            var value = new byte[1];
            await content.ReadExactlyAsync(value, ct);
            Assert.Equal((byte)'x', value[0]);

            if (engine != null)
            {
                // An online recheck after a lost receipt reports Made, not
                // AlreadyMade. Neither path gets a receipt from UploadAsync.
                const string other = "online.bin";
                var local = Path.Combine(root, other);
                await File.WriteAllTextAsync(local, "a", ct);
                listings = wire.Listings;
                wire.LoseMultipart = true;
                Assert.True(await engine.UploadAsync(local, ct));
                Assert.False(wire.LoseMultipart);
                Assert.Equal(3, wire.Uploads);
                using var peer = new GoogleDrive(login, folder, policy, true);
                var original = await peer.StatAsync("", other, new(), ct);
                Assert.True(original is { ObjectId: not null, Hash: not null } &&
                    db.ObjectAt(other) == original.ObjectId && db.GetByRemotePath(other) is { InSync: true } saved &&
                    saved.Hash == original.Hash);

                // A different object now holds the exact bytes of our next
                // local edit. Matching content must not transfer ownership.
                await peer.MoveFileAsync("", other, "moved.bin", ct);
                var replacement = Path.Combine(home, other);
                await File.WriteAllTextAsync(replacement, "b", ct);
                await peer.UploadFileAsync("", "", replacement, ct);
                var changed = await peer.StatAsync("", other, new(), ct);
                Assert.True(changed is { ObjectId: not null, Hash: not null } &&
                    changed.ObjectId != original.ObjectId && changed.Hash != original.Hash);
                await File.WriteAllTextAsync(local, "b", ct);
                var denied = await Assert.ThrowsAsync<DriveException>(() => engine.UploadAsync(local, ct));
                Assert.Equal("MovedElsewhere", denied.Code);
                Assert.Equal(4, wire.Uploads);
                Assert.Equal(listings, wire.Listings);
                Assert.Equal(original.ObjectId, db.ObjectAt(other));
                Assert.Equal(original.Hash, db.GetByRemotePath(other)?.Hash);
            }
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
    public Task SaveDuringLostReceiptDoesNotStrandEarlierUpload() => SaveDuringLossAsync(restoreStamp: false);

    [SkippableFact]
    public Task SaveWithRestoredStampDuringLostReceiptStaysPending() => SaveDuringLossAsync(restoreStamp: true);

    private static async Task SaveDuringLossAsync(bool restoreStamp)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = timeout.Token;
        var wire = new HoldReceipt();
        using var http = new HttpClient(wire);
        var (login, folder, _, options) = await GoogleLiveFolder.CreateAsync("UploadSave", ct, http);
        wire.Parent = folder;
        var root = options.Folder;
        var policy = new DrivePolicy([], options.DeleteThreshold);
        using var drive = new GoogleDrive(login, folder, policy, true);
        using var plan = await Intake.InspectAsync(root, drive, policy, ct: ct);
        Assert.True(plan.CanAttach && plan.Items.Count == 0);
        var first = await DriveSession.StartAsync(options, drive, plan, ct: ct);
        try
        {
            await using (first) await SettleAsync(first, ct);
            using var resumed = new GoogleDrive(login, folder, policy, true);
            var db = new SqliteMetadataStore(options.StateFile);
            await using var engine = Reconnect(resumed, db, options);
            var connected = await engine.InitializeAsync(ct);
            Assert.True(connected.Registered && connected.Connected);
            const string name = "saved.bin";
            var file = Path.Combine(root, name);
            // Satisfy Windows' initial FETCH_PLACEHOLDERS while the root is
            // empty, before measuring the no-parent-listing interval.
            Assert.DoesNotContain(file, Directory.EnumerateFileSystemEntries(root));
            if (restoreStamp) await File.WriteAllBytesAsync(file, new byte[GoogleDrive.ChunkSize + 1], ct);
            else await File.WriteAllTextAsync(file, "first save", ct);
            var firstSave = LocalFileVersion.At(file)!.Value;
            var listings = wire.Listings;
            wire.SaveOnLoss = file;
            if (restoreStamp)
            {
                await Assert.ThrowsAsync<TimeoutException>(() => engine.UploadAsync(file, ct));
                Assert.Equal(firstSave, LocalFileVersion.At(file));
                Assert.Single(db.ConfigKeysWithPrefix("KittyUpload:"));
            }
            else
            {
                wire.LoseMultipart = true;
                await Assert.ThrowsAsync<HttpRequestException>(() => engine.UploadAsync(file, ct));
                Assert.False(wire.LoseMultipart);
                Assert.Equal("second save", await File.ReadAllTextAsync(file, ct));
            }
            Assert.Equal(listings, wire.Listings);
            using var peer = new GoogleDrive(login, folder, policy, true);
            var lookups = wire.Lookups;
            var original = await peer.StatAsync("", name, new(), ct);
            Assert.True(wire.Lookups > lookups);
            Assert.Equal(listings, wire.Listings);
            Assert.True(original is { ObjectId: not null, Hash: not null } && original.Size == firstSave.Length);
            Assert.Null(db.ObjectAt(name));

            // The old bytes no longer exist at the local path. Confirm only
            // their commit, then send the still-pending second save.
            await engine.UploadAsync(file, ct);
            Assert.Equal(1, wire.Uploads);
            Assert.Equal(listings, wire.Listings);
            Assert.Equal(original.ObjectId, db.ObjectAt(name));
            Assert.True(db.GetByRemotePath(name) is { InSync: false } pending && pending.Hash == original.Hash);
            Assert.Empty(db.ConfigKeysWithPrefix("KittyUpload:"));
            Assert.True(await engine.UploadAsync(file, ct));
            Assert.Equal(2, wire.Uploads);
            Assert.Equal(listings, wire.Listings);
            var updated = Assert.Single(await peer.ListDirectoryAsync("", "", new(), ct));
            Assert.True(wire.Listings > listings);
            Assert.True(updated.ObjectId == original.ObjectId && updated.Hash != original.Hash &&
                db.GetByRemotePath(name) is { InSync: true } row && row.Hash == updated.Hash);
            if (restoreStamp)
            {
                Assert.Equal(firstSave.Length, updated.Size);
                await using var reader = await peer.OpenRangeAsync(name, GoogleDrive.ChunkSize, 1, ct);
                var last = new byte[1];
                await reader.ReadExactlyAsync(last, ct);
                Assert.Equal((byte)1, last[0]);
            }
            else
            {
                using var reader = new StreamReader(await peer.OpenRangeAsync(name, 0, -1, ct));
                Assert.Equal("second save", await reader.ReadToEndAsync(ct));
            }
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
