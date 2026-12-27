using KittyDrive.Sync;
using KittyDrive.Sync.Host;
using KittyDrive.Sync.Safety;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Tests;

public class KittyLoadTests
{
    [Fact]
    public async Task CompetingWritesReduceTheSharedCopyBudgetAndCancellationIsObserved()
    {
        Assert.True(BackgroundIo.CopyInterval(false, false) < BackgroundIo.CopyInterval(true, false));
        Assert.True(BackgroundIo.CopyInterval(true, false) < BackgroundIo.CopyInterval(true, true));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await BackgroundIo.ReserveCopyAsync(new CancellationToken(true)));
        await BackgroundIo.ReserveCopyAsync(default);
    }

    [Fact]
    public void ForegroundCopyIsDetectedBeforeTheWriteOnlyThreshold()
    {
        const int mib = 1024 * 1024;
        Assert.True(BackgroundIo.CopyPressure(450 * mib, 210 * mib, 0.002));
        Assert.True(BackgroundIo.CopyPressure(330 * mib, 330 * mib, 0.002));
        Assert.True(BackgroundIo.CopyPressure(0, 0, 0.016));
        Assert.False(BackgroundIo.CopyPressure(240 * mib, 215 * mib, 0.002));
        Assert.False(BackgroundIo.CopyPressure(880 * mib, 0, 0.002));
    }

    [Fact]
    public void StalledQueueBacksOffEvenWhenNoRequestsComplete()
    {
        Assert.True(BackgroundIo.QueueStalled(19, 0));
        Assert.True(BackgroundIo.QueueStalled(2, 4096));
        Assert.False(BackgroundIo.QueueStalled(1, 0));
        Assert.False(BackgroundIo.QueueStalled(2, 16 * 1024 * 1024));
        Assert.True(BackgroundIo.QueueStalled(5, 39 * 1024 * 1024));
        Assert.False(BackgroundIo.QueueStalled(0, 0));
        Assert.False(BackgroundIo.QueueStalled(4, 512 * 1024 * 1024));
        int stall = BackgroundIo.CopyInterval(true, true, true);
        Assert.InRange(stall, BackgroundIo.CopyInterval(true, true) + 1, 500);
        Assert.Equal(100 + stall, BackgroundIo.NextDeadline(100, 12, true, 7, stall));
    }

    [Fact]
    public void OnlyQuietTimerOvershootEarnsOneBlockOfCredit()
    {
        int quiet = BackgroundIo.CopyInterval(false, false);
        int busy = BackgroundIo.CopyInterval(true, true);
        Assert.Equal(100 + quiet - 3, BackgroundIo.NextDeadline(100, 97, true, quiet, quiet));
        Assert.Equal(100, BackgroundIo.NextDeadline(100, 10, true, quiet, quiet));
        Assert.Equal(100 + quiet, BackgroundIo.NextDeadline(100, 10, false, quiet, quiet));
        Assert.Equal(100 + busy, BackgroundIo.NextDeadline(100, 90, true, quiet, busy));
        Assert.Equal(100 + quiet, BackgroundIo.NextDeadline(100, 90, true, busy, quiet));
    }

    [Fact]
    public void BatchShowsConfirmedFilesAndBytesSeparately()
    {
        var batch = new UploadBatch();
        batch.Plan(96);
        for (int i = 0; i < 4; ++i) batch.Plan(1);
        batch.Complete(96);
        Assert.Equal(new UploadProgress(1, 5, 96, 100), batch.Snapshot());
        Parallel.For(0, 4, _ => batch.Complete(2));
        Assert.Equal(new UploadProgress(5, 5, 104, 104), batch.Snapshot());
    }

    [Fact]
    public void PathChecksPreserveReservedNamesSegmentsAndUnicode()
    {
        var rules = new DrivePolicy(["private", @"路径\temp"]);
        foreach (var name in new[] { "", ".", "..", " ", "\t", "x ", "trail.", "bad<name", "A:B", "a/b", "a\\b",
            "con", "CONIN$.txt", "conOUT$", "aux .mp3", "NuL.log", "PRN", "com0", "Lpt¹.exe", "COM²", "lpt³", new string('a', 256) })
            Assert.False(DrivePolicy.SafeComponent(name), name);
        foreach (var name in new[] { ".git", "x a", "示例📁", "é.a", "CONx", "COM10", "LPT", "NUL2", new string('a', 255) })
            Assert.True(DrivePolicy.SafeComponent(name), name);
        foreach (var name in new[] { "Private", "PRIVATE/ok", @"路径\TEMP\file", @"x\.tmp.driveupload\y",
            "a/b/VAULT.CRYPTOMATOR", "a//b", "a/../b", "a/LPT1/f", @"C:\test" })
            Assert.True(rules.Excluded(name), name);
        foreach (var name in new[] { "", ".", "Private-box/a", "other/Private", "a/中文 📁/b", "路径/temp2" })
            Assert.False(rules.Excluded(name), name);
    }

    [Fact]
    public void ConversionBlocksJoinOnErrorAndDoNotLoseIndices()
    {
        int active = 0;
        void Fail(int start, int end)
        {
            Interlocked.Increment(ref active);
            try { if (start == 0) throw new IOException("busy"); }
            finally { Interlocked.Decrement(ref active); }
        }
        Assert.Throws<IOException>(() => BackgroundIo.ForBlocks(256, Fail, default));
        Assert.Equal(0, active);
        Assert.ThrowsAny<OperationCanceledException>(() => BackgroundIo.ForBlocks(32, Fail, new(true)));
        var seen = new int[127];
        BackgroundIo.ForBlocks(seen.Length, (start, end) =>
        {
            for (int i = start; i < end; ++i) Interlocked.Increment(ref seen[i]);
        }, default);
        Assert.All(seen, n => Assert.Equal(1, n));
    }

    [Fact]
    public void WriteIndexSurvivesCompactionAndStaleCompletions()
    {
        var changes = new LocalChanges(new SqliteMetadataStore(":memory:"));
        for (int i = 0; i < 20000; i++) changes.Changed($"dir/{i}");
        var batch = changes.Pending();
        Assert.False(changes.RepeatWrite("absent"));
        Assert.True(changes.RepeatWrite("DIR/19999"));
        changes.Complete(batch);
        var latest = Assert.Single(changes.Pending());
        Assert.True(latest.Seq > batch[^1].Seq);
        changes.Changed("dir/19999");
        changes.Changed("dir/1");
        changes.Complete([latest]);
        Assert.Equal(2, changes.Pending().Count);
        changes.Complete(changes.Pending());
        Assert.False(changes.RepeatWrite("DIR/1"));
        changes.Changed("DIR/1");
        Assert.Single(changes.Pending());
    }

    [Fact]
    public async Task IncompleteListingCannotBeMistakenForRemoteDeletion()
    {
        var lab = Directory.CreateTempSubdirectory("KittyBusy").FullName;
        try
        {
            using var backend = new LabBackend(lab, new DrivePolicy([], 1));
            var path = Path.Combine(lab, "Cloud", "item.log");
            File.WriteAllText(path, "sample");
            Task List() => backend.ListDirectoryAsync(backend.RemoteKey, "", new ListingOptions("sha256"));
            await List();
            using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                await Assert.ThrowsAsync<DriveException>(List);
            await List();
            File.WriteAllText(Path.Combine(lab, "Cloud", "vault.cryptomator"), "");
            await Assert.ThrowsAsync<DriveException>(List);
        }
        finally { Directory.Delete(lab, true); }
    }

    private sealed class WriteClock : TimeProvider
    {
        public long Tick;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Tick;
    }

    [Fact]
    public void PeriodicSyncMustLeaveActiveWritersAlone()
    {
        var clock = new WriteClock();
        var changes = new LocalChanges(new SqliteMetadataStore(":memory:"), clock);
        changes.Changed("live.log");
        changes.Changed("other.log");
        Assert.True(changes.RepeatWrite("LIVE.log"));
        clock.Tick = 900;
        Assert.True(changes.StillWriting("live.log"));
        Assert.False(changes.StillWriting("other.log"));
        changes.RepeatWrite("live.log");
        clock.Tick = 1100;
        Assert.True(changes.StillWriting("live.log"));
        clock.Tick = 1900;
        Assert.False(changes.StillWriting("live.log"));
        Assert.Equal(2, changes.Pending().Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65535)]
    [InlineData(65536)]
    [InlineData(1048583)]
    public async Task HashMatchesReferenceAndObservesCancellation(int size)
    {
        var data = new byte[size];
        new Random(42).NextBytes(data);
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, data);
            await using var file = File.OpenRead(path);
            Assert.Equal(System.Security.Cryptography.SHA256.HashData(data), await DriveBackend.HashStreamAsync(file, default));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DriveBackend.HashStreamAsync(file, new(true)));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LargePlanSpillsAndChecksEveryVersionRegardlessOfOrder()
    {
        var time = DateTime.UtcNow;
        IntakePlan Make(bool reverse, bool edit)
        {
            var rows = new IntakeRows();
            foreach (var i in reverse ? Enumerable.Range(0, 9000).Reverse() : Enumerable.Range(0, 9000))
                rows.Add(new($"目录/{i}", IntakeKind.Upload, i,
                    new LocalFileVersion(i, i, edit && i == 8999 ? time.AddTicks(1) : time)));
            rows.Add(new("📁", IntakeKind.Folder, 0, Cloud: new CloudItem { IsDirectory = true, Path = "📁", ModifiedTime = time }));
            rows.Complete();
            Assert.True(rows.OnDisk);
            Assert.True(Assert.Single(rows.ToSeed()).Cloud!.IsDirectory);
            return new("root", "lab", rows);
        }
        using var first = Make(false, false);
        using var second = Make(true, false);
        using var changed = Make(false, true);
        Assert.True(first.SameContents(second));
        Assert.False(first.SameContents(changed));
        Assert.Equal(9000, first.Count(IntakeKind.Upload));
        Assert.Equal(8999L * 4500, first.UploadBytes);
    }

    [Fact]
    public void RepeatedWritesOnlyProbeChangedPathUntilInvalidation()
    {
        var db = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        var store = new SqliteMetadataStore(db);
        try
        {
            store.Initialize();
            var cache = new FolderPresenceCache();
            cache.Track(store);
            store.UpsertFiles(Enumerable.Range(0, 10000).Select(i =>
                new FileRow($"doc/f{i}", $"p{i}", "", 0, true, false, 0, null)).ToArray());
            cache.Read(store, false, _ => false, [], default);
            for (var i = 0; i < 10000; i++) cache.Touch("p1", "doc/f1");
            store.UpsertFiles([new("doc/f1", "p1", "", 0, true, false, 7, null)]);
            int probes = 0;
            Assert.Contains("doc", cache.Read(store, false, _ => { probes++; return true; }, [], default));
            Assert.Equal(1, probes);
            cache.Invalidate();
            cache.Read(store, false, _ => { probes++; return false; }, [], default);
            Assert.Equal(10001, probes);
        }
        finally { SqliteMetadataStore.Delete(db); }
    }

    [Fact]
    public async Task BoundedBatchCompletesEachIndexOnceAndCanRestartAfterCancellation()
    {
        using var canceled = new CancellationTokenSource();
        int started = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BackgroundIo.ForBatchAsync(512, async (_, token) =>
            {
                // Both workers stop at the boundary even if the fifth
                // callback is descheduled before it can request cancellation.
                if (Interlocked.Increment(ref started) >= 5) canceled.Cancel();
                await Task.Yield();
                token.ThrowIfCancellationRequested();
            }, canceled.Token));
        Assert.InRange(started, 5, 6);
        int active = 0;
        var counts = new int[512];
        await BackgroundIo.ForBatchAsync(counts.Length, async (i, token) =>
        {
            Assert.InRange(Interlocked.Increment(ref active), 1, 2);
            Interlocked.Increment(ref counts[i]);
            await Task.Yield();
            Interlocked.Decrement(ref active);
        }, default);
        Assert.All(counts, n => Assert.Equal(1, n));
        Assert.Equal(0, active);
    }

    [Fact]
    public async Task ExplicitReadPrimesTheListingButCannotSkipAnotherVerification()
    {
        var lab = Directory.CreateTempSubdirectory("KittyPostUpload").FullName;
        try
        {
            using var backend = new LabBackend(lab, new DrivePolicy([], 1));
            var path = Path.Combine(lab, "Cloud", "video.bin");
            var bytes = new byte[1024 * 1024];
            File.WriteAllBytes(path, bytes);
            var time = File.GetLastWriteTimeUtc(path);
            async Task<string?> Inspect() => (await backend.StatAsync("", "video.bin", new("sha256")))?.Hash;
            async Task<string?> List() => Assert.Single(await backend.ListDirectoryAsync("", "", new("sha256"))).Hash;
            var first = await Inspect();
            Assert.NotNull(first);
            Assert.Equal(first, await List());
            Assert.Equal(1, backend.LargeFileReads);
            Assert.Equal(first, await Inspect());
            Assert.Equal(2, backend.LargeFileReads);
            bytes[100] = 1;
            await Task.Delay(30);
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, time);
            Assert.NotEqual(first, await List());
            Assert.Equal(3, backend.LargeFileReads);
        }
        finally { Directory.Delete(lab, true); }
    }

    [Fact]
    public async Task SimulatorDetectsReplacedFileAndRestoredTimestamp()
    {
        var lab = Directory.CreateTempSubdirectory("KittyCache").FullName;
        using var backend = new LabBackend(lab, new DrivePolicy([], 1));
        var path = Path.Combine(lab, "Cloud", "item.txt");
        async Task<string?> Hash() => (await backend.ListDirectoryAsync(backend.RemoteKey, "", new ListingOptions("sha256"))).Single().Hash;
        try
        {
            File.WriteAllText(path, "abc");
            var time = File.GetLastWriteTimeUtc(path);
            var first = await Hash();
            Assert.Equal(first, await Hash());
            await Task.Delay(30);
            File.WriteAllText(path, "xyz");
            File.SetLastWriteTimeUtc(path, time);
            var second = await Hash();
            Assert.NotEqual(first, second);
            File.WriteAllText(path + ".new", "def");
            File.SetLastWriteTimeUtc(path + ".new", time);
            File.Move(path + ".new", path, true);
            Assert.NotEqual(second, await Hash());
        }
        finally { Directory.Delete(lab, true); }
    }
}
