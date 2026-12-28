using KittyDrive.Sync;
using KittyDrive.Sync.Host;
using KittyDrive.Sync.Safety;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Control;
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
    public void ASlowBlockHasAShortProbeBoundedWriteBackAndAnUnconditionalTail()
    {
        const int mib = 1024 * 1024;
        var window = BackgroundIo.WriteWindow(true);
        long length = 2L * BackgroundIo.CopyBlock + 39;
        var drains = new List<long>();
        for (long start = 0; start < length; start += window)
        {
            long end = Math.Min(length, start + window);
            if (BackgroundIo.ShouldDrain(start, end, length, window, slow: true)) drains.Add(end);
        }
        Assert.Equal(new long[] { window, mib, 2 * mib, 2 * mib + window, 3 * mib, 4 * mib, length }, drains);
        Assert.True(BackgroundIo.ShouldDrain(0, length, length, BackgroundIo.WriteWindow(false), slow: false));
    }

    [Fact]
    public async Task SlowImageFlushShrinksTheNextWriteAndAlwaysDrainsTheTail()
    {
        Assert.False(BackgroundIo.WriteBackPressure(0, 0.0003));
        Assert.False(BackgroundIo.WriteBackPressure(3, 0.0003));
        Assert.True(BackgroundIo.WriteBackPressure(2, 0.002));
        Assert.True(BackgroundIo.WriteBackPressure(0, 0.005));
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var buffer = new byte[BackgroundIo.CopyBlock];
        long length = 3L * buffer.Length + 301;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var stream = new SlowFirstFlush(path);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await BackgroundIo.WriteBlockAsync(stream, buffer, 0, length, new CancellationToken(true)));
        for (long offset = 0; offset < length; offset += buffer.Length)
        {
            int count = (int)Math.Min(buffer.Length, length - offset);
            await BackgroundIo.WriteBlockAsync(stream, buffer.AsMemory(0, count), offset, length, stop.Token);
        }
        Assert.True(stream.Drained.Count >= 3);
        Assert.InRange(stream.Drained[0], 1L, 4 * 1024 * 1024L);
        // The shared writer may already have been under pressure at entry.
        // Every following full block starts with a 256 KiB probe.
        long nextBlock = (stream.Drained[0] + buffer.Length - 1) / buffer.Length * buffer.Length;
        Assert.Contains(nextBlock + BackgroundIo.WriteWindow(true), stream.Drained);
        if (stream.Drained[0] == nextBlock)
            Assert.Equal(BackgroundIo.WriteWindow(true), stream.Drained[1] - stream.Drained[0]);
        Assert.Equal(length, stream.Drained[^1]);
        Assert.Equal(length, stream.Length);
    }

    private sealed class SlowFirstFlush(string path) : FileStream(path, FileMode.CreateNew, FileAccess.Write,
        FileShare.None, 1, FileOptions.DeleteOnClose | FileOptions.Asynchronous)
    {
        public List<long> Drained { get; } = [];
        public override void Flush(bool flushToDisk)
        {
            if (flushToDisk)
            {
                Drained.Add(Position);
                if (Drained.Count == 1) Thread.Sleep(15);
            }
            base.Flush(flushToDisk);
        }
    }

    [Fact]
    public void AShortFlushIsNotASustainedBacklog()
    {
        const int mib = 1024 * 1024;
        Assert.True(BackgroundIo.BriefFlush(1, 337 * mib, 0.0004, 250));
        Assert.False(BackgroundIo.BriefFlush(1, 337 * mib, 0.0004, 90));
        Assert.False(BackgroundIo.BriefFlush(1, 337 * mib, 0.006, 250));
        Assert.False(BackgroundIo.BriefFlush(2, 337 * mib, 0.0004, 250));
        Assert.False(BackgroundIo.BriefFlush(0, 495 * mib, 0.0004, 250));
        Assert.True(BackgroundIo.MetadataPressure(2, 24 * mib, 0.002));
        Assert.True(BackgroundIo.MetadataPressure(0, 24 * mib, 0.006));
        Assert.False(BackgroundIo.MetadataPressure(0, 24 * mib, 0.0004));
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
    public void HistoryBatchRetainsLatestEntriesAndTrimsOnce()
    {
        var dir = Directory.CreateTempSubdirectory("KittyHistory");
        var path = Path.Combine(dir.FullName, "state.db");
        try
        {
            var store = new SqliteMetadataStore(path);
            store.Initialize();
            Transfer Upload(string file, int size) =>
                new(0, TransferKind.Upload, file, size, TransferState.Done, DateTimeOffset.UtcNow);
            store.AddTransfer(Upload("old", 9), 3);
            store.AddTransfers([Upload("A", 1), Upload("b", 2), Upload("a", 3), Upload("a", 4) with
                { Kind = TransferKind.Download }], 3);
            Assert.Equal(new long[] { 4, 3, 2 }, store.GetTransfers().Select(x => x.Size));
            store.AddTransfer(Upload("B", 5) with { State = TransferState.Failed, Problem = "failed" }, 3);
            Assert.Equal("failed", store.GetTransfers()[0].Problem);
            Assert.Equal(new long[] { 5, 4, 3 }, store.GetTransfers().Select(x => x.Size));
            store.RemoveTransfer(store.GetTransfers()[0]);
            Assert.Equal(2, store.GetTransfers().Count);
        }
        finally
        {
            SqliteMetadataStore.Delete(path);
            dir.Delete(true);
        }
    }

    [Fact]
    public void StructuralIndexKeepsBothNamesAcrossReplayAndStaleCompletions()
    {
        var dir = Directory.CreateTempSubdirectory("KittyJournal");
        var path = Path.Combine(dir.FullName, "state.db");
        try
        {
            var store = new SqliteMetadataStore(path);
            store.Initialize();
            var queue = new LocalChanges(store);
            queue.Renamed(@"C:\root\Temp", @"C:\root\Docs", "Temp/", null, 10);
            queue.Deleted(@"C:\root\docs", "docs/", 11, true);
            queue.Renamed(@"C:\root\File", @"C:\root\FILE", "File", null, 12);
            var replay = new LocalChanges(store);
            replay.LoadJournal();
            var moves = replay.Pending();
            Assert.Equal(3, moves.Count);
            for (int i = 0; i < 10000; ++i) replay.Changed($@"C:\root\data\{i}");
            Assert.True(replay.IsPending(@"C:\ROOT\temp\nested\x"));
            Assert.True(replay.IsPending(@"C:\root\Docs\song"));
            Assert.False(replay.IsPendingAt(@"C:\root\Docs\song"));
            Assert.False(replay.IsPending(@"C:\root\Docs2\song"));
            Assert.False(replay.IsPending(@"C:\root\data\1"));
            Assert.True(replay.HasChangeFor(@"C:\root\DOCS", [moves[0]]));
            Assert.False(replay.HasChangeFor(@"C:\root\DOCS", [moves[0], moves[1]]));
            replay.Complete([moves[0]]);
            replay.Complete([moves[0]]);
            Assert.False(replay.IsPending(@"C:\root\temp"));
            Assert.True(replay.IsPending(@"C:\root\docs"));
            replay.Complete(moves);
            Assert.False(replay.IsPendingAt(@"C:\root\file"));
            Assert.False(replay.HasMoveOrDelete);
            Assert.Equal(10000, replay.Pending().Count);
            Assert.Empty(store.GetPendingChanges());
        }
        finally
        {
            SqliteMetadataStore.Delete(path);
            dir.Delete(true);
        }
    }

    [Fact]
    public void SharedJournalRowOutlivesAnyOneWatcherNotification()
    {
        var dir = Directory.CreateTempSubdirectory("KittySharedRow");
        var path = Path.Combine(dir.FullName, "test.db");
        try
        {
            var db = new SqliteMetadataStore(path);
            db.Initialize();
            var queue = new LocalChanges(db);
            const string from = @"C:\root\save.tmp";
            const string to = @"C:\root\doc.txt";
            for (int i = 0; i < 32; ++i) queue.Renamed(from, to, "save.tmp", null);
            var entries = queue.Structural();
            Assert.Equal(32, entries.Count);
            var other = queue.OtherChangeCheck(entries);
            Assert.False(other(from));
            Assert.False(other(to));
            var id = Assert.Single(db.GetPendingChanges()).Id;
            queue.Complete(entries.Skip(1));
            queue.Complete(entries.Skip(1));
            Assert.Equal(id, Assert.Single(db.GetPendingChanges()).Id);
            queue.Renamed(from, to, "save.tmp", null);
            Assert.True(other(from));
            Assert.True(other(to));
            queue.Complete(entries);
            Assert.Equal(id, Assert.Single(db.GetPendingChanges()).Id);
            var replay = new LocalChanges(db);
            replay.LoadJournal();
            Assert.True(replay.IsPendingAt(to));
            queue.Complete(queue.Structural());
            Assert.Empty(db.GetPendingChanges());
            Assert.False(queue.IsPendingAt(to));
            Assert.False(other(to));
            queue.Changed(to);
            Assert.True(other(to));
        }
        finally
        {
            SqliteMetadataStore.Delete(path);
            dir.Delete(true);
        }
    }

    [Fact]
    public void ConfirmedReplacementsRefreshOnlyTheMostRecentMove()
    {
        var dir = Directory.CreateTempSubdirectory("EditorOrder");
        var path = Path.Combine(dir.FullName, "db.sqlite");
        try
        {
            const string from = @"C:\root\writing.tmp", to = @"C:\root\note.txt";
            var db = new SqliteMetadataStore(path);
            db.Initialize();
            var queue = new LocalChanges(db);
            queue.Deleted(@"C:\root\old", "old", 42, false);
            queue.Renamed(from, to, "writing.tmp", null);
            var original = queue.Structural().Last();
            Assert.False(queue.RepeatEditorSave(from, to));
            for (int i = 0; i < 1000; i++) Assert.True(queue.RepeatEditorSave(from, to, replacement: true));
            queue.Complete([original]);
            Assert.Equal(2, db.GetPendingChanges().Count);
            Assert.Equal(2, queue.Structural().Count);
            Assert.True(queue.HasChangeFor(to, [original]));
            Assert.True(queue.StillWriting(to));
            var replay = new LocalChanges(db);
            replay.LoadJournal();
            Assert.False(replay.RepeatEditorSave(from, to, replacement: true));
            queue.Renamed(to, @"C:\root\away.txt", "note.txt", null);
            Assert.False(queue.RepeatEditorSave(from, to, replacement: true));
            queue.Complete(queue.Structural());
            Assert.Empty(db.GetPendingChanges());
        }
        finally
        {
            SqliteMetadataStore.Delete(path);
            dir.Delete(true);
        }
    }

    [Fact]
    public void RepeatedEditorMoveKeepsOneDurableEntryAndNeverAcknowledgesALaterSave()
    {
        var dir = Directory.CreateTempSubdirectory("EditorJournal");
        var path = Path.Combine(dir.FullName, "db.sqlite");
        try
        {
            const string from = @"C:\root\draft.tmp", to = @"C:\root\note.txt";
            var db = new SqliteMetadataStore(path);
            db.Initialize();
            var queue = new LocalChanges(db);
            for (int i = 0; i < 10000; i++) queue.Changed($@"C:\root\tree\{i}.txt");
            Assert.False(queue.RepeatEditorSave(from, to));
            queue.Renamed(from, to, "draft.tmp", null);
            var first = Assert.Single(queue.Structural());
            for (int i = 0; i < 1000; i++) Assert.True(queue.RepeatEditorSave(from, to));
            queue.Complete([first]);
            var last = Assert.Single(queue.Structural());
            Assert.True(last.Seq > first.Seq);
            Assert.Equal(first.JournalId, Assert.Single(db.GetPendingChanges()).Id);
            Assert.True(queue.HasChangeFor(to, [first]));
            Assert.True(queue.StillWriting(to));
            var replay = new LocalChanges(db);
            replay.LoadJournal();
            Assert.False(replay.RepeatEditorSave(from, to));
            queue.Deleted(@"C:\root\other", "other", 42, false);
            Assert.False(queue.RepeatEditorSave(from, to));
            queue.Complete([last]);
            queue.Renamed(from, to, "draft.tmp", null);
            Assert.Equal(new[] { LocalChangeKind.Deleted, LocalChangeKind.Renamed }, queue.Structural().Select(x => x.Kind));
            queue.Complete(queue.Structural());
            Assert.Empty(db.GetPendingChanges());
        }
        finally
        {
            SqliteMetadataStore.Delete(path);
            dir.Delete(true);
        }
    }

    [Fact]
    public void ConcurrentEditCannotDrainAChangedOrLargeQueue()
    {
        var changes = new LocalChanges(new SqliteMetadataStore(":memory:"));
        changes.Changed("note");
        var signal = changes.LastSequence;
        var sent = Assert.Single(changes.SmallSnapshot(signal)!);
        changes.RepeatWrite("note");
        Assert.Null(changes.SmallSnapshot(signal));
        changes.Complete([sent]);
        Assert.True(Assert.Single(changes.Pending()).Seq > signal);
        for (int i = 0; i < 3; i++) changes.Changed($"{i}");
        Assert.Equal(4, changes.SmallSnapshot(changes.LastSequence)!.Length);
        changes.Changed("overflow");
        Assert.Null(changes.SmallSnapshot(changes.LastSequence));
        Assert.Equal(5, changes.Pending().Count);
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
    public async Task RepeatedWritesOnlyProbeChangedPathUntilInvalidation()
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
            await cache.ReadAsync(store, false, _ => false, [], default);
            for (var i = 0; i < 10000; i++) cache.Touch("p1", "doc/f1");
            store.UpsertFiles([new("doc/f1", "p1", "", 0, true, false, 7, null)]);
            int probes = 0;
            Assert.Contains("doc", await cache.ReadAsync(store, false, _ => { probes++; return true; }, [], default));
            Assert.Equal(1, probes);
            cache.Invalidate();
            await cache.ReadAsync(store, false, _ => { probes++; return false; }, [], default);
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
    public async Task ReadOnlyComparisonReleasesTheHandleAndRejectsAnEditBetweenBlocks()
    {
        string file = Path.GetTempFileName();
        try
        {
            using (var seed = File.OpenWrite(file)) seed.SetLength(BackgroundIo.CopyBlock + 1);
            var before = LocalFileVersion.ReviewStamp(file)!.Value;
            ContentStamp? stamp;
            using (var input = File.OpenRead(file)) stamp = ContentStamp.Read(input, before.Version);
            int reads = 0;
            // Separate the edit from creation even on a coarse system clock.
            await Task.Delay(35);
            var failure = await Assert.ThrowsAsync<DriveException>(() =>
                RecoveryStore.ReadVerifiedBlocksAsync(file, null, before, stamp, CancellationToken.None, count =>
                {
                    Assert.Equal(BackgroundIo.CopyBlock, count);
                    using (var editor = File.Open(file, FileMode.Open, FileAccess.Write, FileShare.None))
                        editor.WriteByte(1);
                    File.SetLastWriteTimeUtc(file, before.Version.WriteUtc);
                    reads++;
                }));
            Assert.Equal("FileBusy", failure.Code);
            Assert.Equal(1, reads);
            Assert.Equal(before.Version, LocalFileVersion.At(file));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task PostUploadComparisonRechecksIdentityAndDoesNotCacheAnEditedFile()
    {
        var lab = Directory.CreateTempSubdirectory("KittyVerifyUpload").FullName;
        try
        {
            using var backend = new LabBackend(lab, new DrivePolicy([], 1));
            string file = Path.Combine(lab, "source.bin");
            var bytes = new byte[BackgroundIo.CopyBlock + 127];
            new Random(42).NextBytes(bytes);
            string Digest() => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            File.WriteAllBytes(file, bytes);
            var time = File.GetLastWriteTimeUtc(file);
            await backend.UploadFileAsync(backend.RemoteKey, "", file);
            Assert.Equal(Digest(), await backend.HashLocalFileAsync(file, "sha256"));
            long skipped = backend.SkippedReadBytes;
            Assert.True(skipped == 0 || skipped == bytes.Length); // NTFS journal may not be available
            Assert.Equal(Digest(), await backend.HashLocalFileAsync(file, "sha256"));
            Assert.Equal(skipped, backend.SkippedReadBytes);
            await backend.UploadFileAsync(backend.RemoteKey, "", file);
            bytes[0] ^= 1;
            File.WriteAllBytes(file, bytes);
            File.SetLastWriteTimeUtc(file, time);
            Assert.Equal(Digest(), await backend.HashLocalFileAsync(file, "sha256"));
            Assert.Equal(skipped, backend.SkippedReadBytes);
            Assert.NotEqual("sha256:" + Digest(), (await backend.StatAsync("", "source.bin", new("sha256")))!.Hash);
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
