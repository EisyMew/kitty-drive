using KittyDrive.Sync;
using KittyDrive.Sync.Host;
using OpenCfDrive.Core.Control;
using KittyDrive.Sync.Safety;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Tests;

[CollectionDefinition("Kitty shared disk", DisableParallelization = true)]
public sealed class SharedDiskCollection;

[Collection("Kitty shared disk")]
public sealed class KittyResponsivenessTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(8);

    [Fact]
    public async Task DisplayDoesNotWaitForDiskAndForgetsAStalePreview()
    {
        using var stop = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var cache = new ProblemPreviewCache(ct =>
        {
            int call = Interlocked.Increment(ref calls);
            started.TrySetResult();
            if (!release.Wait(Limit, ct)) throw new TimeoutException();
            return new([new ConflictItem($"file{call}")], []);
        }, stop.Token);
        var errors = new SyncActivity(Conflicts: 20000);
        Assert.Equal(ProblemPreview.Empty, cache.Read(SyncActivity.None));
        try
        {
            Assert.True(cache.Read(errors).Loading);
            await started.Task.WaitAsync(Limit);
            for (int i = 0; i < 10000; i++) Assert.True(cache.Read(errors).Loading);
            Assert.Equal(1, calls);
            Assert.Equal(ProblemPreview.Empty, cache.Read(SyncActivity.None));
            Assert.False(cache.Pending.IsCompleted);
        }
        finally { release.Set(); }
        await cache.Pending.WaitAsync(Limit);
        Assert.True(cache.Read(errors).Loading);
        await cache.Pending.WaitAsync(Limit);
        Assert.Equal("file2", Assert.Single(cache.Read(errors).Conflicts).Path);
        Assert.Equal(2, calls);
        stop.Cancel();
        Assert.Equal(ProblemPreview.Empty, cache.Read(SyncActivity.None));
        Assert.True(cache.Read(errors).Loading);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ClosingCancelsProblemInspectionWithoutPublishingAllClear()
    {
        using var stop = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cache = new ProblemPreviewCache(ct =>
        {
            started.TrySetResult();
            ct.WaitHandle.WaitOne(Limit);
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException();
        }, stop.Token);
        var errors = new SyncActivity(Failing: 50000);
        Assert.True(cache.Read(errors).Loading);
        await started.Task.WaitAsync(Limit);
        stop.Cancel();
        await cache.Pending.WaitAsync(Limit);
        Assert.True(cache.Read(errors).Loading);
    }

    [Fact]
    public async Task ReviewDoesNotBlockDisplayOrAllowPrematureHandoff()
    {
        var policy = new DrivePolicy(threshold: 1);
        Assert.True(policy.CanHandOff);
        Assert.False(policy.CanApplyDeletes(true, ["x.txt"]));
        var before = policy.DisplayWaiting;
        Assert.Same(Assert.Single(policy.Waiting), Assert.Single(before));
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scan = Task.Run(() => policy.CanSendChanges([], new PausedList(started, release)));
        try
        {
            await started.Task.WaitAsync(Limit);
            Assert.Same(before, policy.DisplayWaiting);
            Assert.False(policy.CanHandOff);
            Assert.False(scan.IsCompleted);
        }
        finally { release.Set(); }
        Assert.True(await scan.WaitAsync(Limit));
        Assert.Empty(policy.DisplayWaiting);
        Assert.True(policy.CanHandOff);
        Assert.Single(before);
    }

    private sealed class PausedList(TaskCompletionSource started, ManualResetEventSlim release)
        : IReadOnlyList<(string From, string To)>
    {
        public int Count
        {
            get
            {
                started.TrySetResult();
                if (!release.Wait(Limit)) throw new TimeoutException();
                return 0;
            }
        }
        public (string From, string To) this[int index] => throw new IndexOutOfRangeException();
        public IEnumerator<(string From, string To)> GetEnumerator() => Enumerable.Empty<(string, string)>().GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public async Task ConcurrentRootsBoundPayloadsBeforeReadingAndLeaveRoomForSmallDocuments()
    {
        var held = new List<IDisposable?>();
        using var stop = new CancellationTokenSource();
        try
        {
            for (int i = 0; i < 4; ++i)
                held.Add(await BackgroundIo.ReserveUploadAsync(false, stop.Token).AsTask().WaitAsync(Limit));
            var large = Enumerable.Range(0, 128)
                .Select(_ => BackgroundIo.ReserveUploadAsync(false, stop.Token).AsTask()).ToArray();
            using var doc = await BackgroundIo.ReserveUploadAsync(true, stop.Token).AsTask().WaitAsync(Limit);
            Assert.NotNull(doc);
            Assert.All(large, task => Assert.False(task.IsCompleted));
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(large).WaitAsync(Limit));
            Assert.All(large, task => Assert.True(task.IsCanceled));
        }
        finally
        {
            stop.Cancel();
            foreach (var lease in held) lease?.Dispose();
        }
        using var resumed = await BackgroundIo.ReserveUploadAsync(false, default).AsTask().WaitAsync(Limit);
        Assert.NotNull(resumed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CatalogueStallNeverPinsTheEditorsSmallFile(bool revision)
    {
        var temp = Directory.CreateTempSubdirectory("kitty-revision-");
        string path = Path.Combine(temp.FullName, "draft.txt");
        string folder = Path.Combine(temp.FullName, "copies");
        var store = new RecoveryStore(folder);
        byte[] original = new byte[4096];
        new Random(43).NextBytes(original);
        byte[] newer = [.. original];
        newer[7] ^= 1;
        await File.WriteAllBytesAsync(path, original);
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = BackgroundDisk.RunAsync(() =>
        {
            started.SetResult();
            if (!release.Wait(Limit)) throw new TimeoutException();
        }, default).AsTask();
        async Task Record()
        {
            if (revision)
            {
                using var pending = await store.PrepareRevisionAsync(path, default);
                return;
            }
            using var file = File.OpenRead(path);
            await store.SaveUnsentAsync(path, file);
        }
        try
        {
            await started.Task.WaitAsync(Limit);
            var storing = Record();
            try
            {
                using var timeout = new CancellationTokenSource(Limit);
                while (true)
                {
                    try
                    {
                        using var edit = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.None);
                        edit.Write(newer);
                        break;
                    }
                    catch (IOException ex) when ((ex.HResult & 0xffff) == 32)
                    {
                        await Task.Delay(10, timeout.Token);
                    }
                }
                Assert.False(storing.IsCompleted);
                Assert.False(blocked.IsCompleted);
            }
            finally { release.Set(); }
            if (revision)
            {
                var changed = await Assert.ThrowsAsync<DriveException>(() => storing.WaitAsync(Limit));
                Assert.Equal("FileBusy", changed.Code);
            }
            else await storing.WaitAsync(Limit);
            var entry = Assert.Single(store.List(kind: revision ? CopyKind.Revision : CopyKind.Unsent));
            Assert.Equal(original, await File.ReadAllBytesAsync(Path.Combine(folder, entry.Digest + ".bin")));
            Assert.Equal(newer, await File.ReadAllBytesAsync(path));
            Assert.Empty(Directory.EnumerateFiles(folder, "*.part"));
        }
        finally
        {
            release.Set();
            await blocked.WaitAsync(Limit);
            if (Directory.Exists(folder))
            {
                foreach (var copy in Directory.EnumerateFiles(folder)) File.Delete(copy);
                Directory.Delete(folder);
            }
            File.Delete(path);
            temp.Delete();
        }
    }

    [Fact]
    public async Task StalledFlushUsesNoPoolThreadAndQueuedCallsCanLeaveBeforeItFinishes()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var output = new BlockedFlush(path, entered, release);
        using var stop = new CancellationTokenSource();
        var writing = BackgroundIo.WriteBlockAsync(output, new byte[4096], 0, 4096, stop.Token).AsTask();
        try
        {
            Assert.False(await entered.Task.WaitAsync(Limit));
            var consumers = Enumerable.Range(0, 256).Select(_ =>
                BackgroundIo.WriteBlockAsync(output, new byte[1], 0, 1, stop.Token).AsTask()).ToArray();
            var queued = BackgroundDisk.RunAsync(() => throw new InvalidOperationException(), stop.Token).AsTask();
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(consumers).WaitAsync(Limit));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(Limit));
            Assert.False(writing.IsCompleted);
            Assert.True(await Task.Run(() => true).WaitAsync(Limit));
        }
        finally { release.Set(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing.WaitAsync(Limit));
        Assert.Equal(4096, output.Length);
        await Assert.ThrowsAsync<IOException>(() =>
            BackgroundDisk.RunAsync(() => throw new IOException("test"), default).AsTask().WaitAsync(Limit));
        await BackgroundIo.WriteBlockAsync(output, new byte[1024], 4096, 5120, default).AsTask().WaitAsync(Limit);
        Assert.Equal(5120, output.Length);
    }

    private sealed class BlockedFlush(string path, TaskCompletionSource<bool> entered, ManualResetEventSlim release)
        : FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose)
    {
        public override void Flush(bool flushToDisk)
        {
            if (flushToDisk)
            {
                entered.TrySetResult(Thread.CurrentThread.IsThreadPoolThread);
                if (!release.Wait(Limit)) throw new TimeoutException();
            }
            base.Flush(flushToDisk);
        }
    }

    [Fact]
    public async Task ImageLookAheadIsBoundedButDoesNotBlockSmallStartsOrHashing()
    {
        using var stop = new CancellationTokenSource();
        using var a = await BackgroundIo.ReserveImageBufferAsync(default);
        using var b = await BackgroundIo.ReserveImageBufferAsync(default);
        var more = BackgroundIo.ReserveImageBufferAsync(stop.Token).AsTask();
        Assert.False(more.IsCompleted);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(path, "independent read");
        try
        {
            var before = LocalFileVersion.ReviewStamp(path)!.Value;
            var digest = await RecoveryStore.ReadVerifiedBlocksAsync(path, null, before, null, stop.Token).WaitAsync(Limit);
            Assert.Equal(System.Security.Cryptography.SHA256.HashData("independent read"u8), digest);
        }
        finally { File.Delete(path); }
        using var remote = await BackgroundIo.PaceSmallAsync(false, default).AsTask().WaitAsync(Limit);
        Assert.Null(remote);
        using var local = await BackgroundIo.PaceSmallAsync(true, default).AsTask().WaitAsync(Limit);
        Assert.NotNull(local);
        var another = BackgroundIo.PaceSmallAsync(true, stop.Token).AsTask();
        Assert.False(another.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => more.WaitAsync(Limit));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => another.WaitAsync(Limit));
    }

    [Fact]
    public async Task QueuedRootCanCancelWhileAnotherRootIsScanning()
    {
        var db = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        var store = new SqliteMetadataStore(db);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            store.Initialize();
            store.UpsertFiles([new("doc/file", "file", "", 0, true, false, 1, null)]);
            var first = Task.Run(async () => await new FolderPresenceCache().ReadAsync(store, false, _ =>
            {
                entered.TrySetResult();
                return release.Wait(Limit);
            }, [], default));
            try
            {
                await entered.Task.WaitAsync(Limit);
                using var stop = new CancellationTokenSource();
                var second = new FolderPresenceCache().ReadAsync(store, false, _ => true, [], stop.Token).AsTask();
                Assert.False(second.IsCompleted);
                stop.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(Limit));
                Assert.False(first.IsCompleted);
            }
            finally { release.Set(); await first.WaitAsync(Limit); }
        }
        finally { SqliteMetadataStore.Delete(db); }
    }
}
