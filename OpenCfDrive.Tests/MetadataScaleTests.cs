using System.Diagnostics;
using OpenCfDrive.Core.Control;
using KittyDrive.Sync;
using KittyDrive.Sync.Host;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Storage;
using Xunit.Abstractions;

namespace OpenCfDrive.Tests;

// Run alone in Release with KITTY_SCALE_TEST=1 and --filter FullyQualifiedName~MetadataScaleTests.
// Only a temporary database is created. No sync roots, placeholders or network requests.
public sealed class MetadataScaleTests(ITestOutputHelper output)
{
    [Fact]
    public void ActiveBeforeHistoryAcrossRoots()
    {
        var one = new TransferLog();
        for (int i = 0; i < 60; i++) one.Done(one.Begin(TransferKind.Upload, $"{i}.log", 10));
        var two = new TransferLog();
        two.Begin(TransferKind.Download, "音乐/相同 名.mp3", 20);
        var view = TransferDashboard.Merge(("A", one.Now()), ("B", two.Now()));
        Assert.Equal("B/音乐/相同 名.mp3", Assert.Single(view.Active).Path);
        Assert.Equal(49, view.Recent.Count);
        Assert.Equal("A/59.log", view.Recent[0].Path);
    }

    [SkippableFact]
    public async Task ReadStatusWhileAProblemScanIsBlocked()
    {
        Skip.IfNot(Environment.GetEnvironmentVariable("KITTY_SCALE_TEST") == "1", "Opt-in scale test");
        var retries = new UploadRetries();
        var conflicts = new UnsettledConflicts();
        for (int i = 0; i < 100_000; ++i)
        {
            retries.InUse($"demo/{i}.log");
            conflicts.Found($"demo/{i} (conflicted copy 2026-12-22 101500).txt");
        }
        using var stop = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int loads = 0;
        var cache = new ProblemPreviewCache(ct =>
        {
            Interlocked.Increment(ref loads);
            entered.TrySetResult();
            ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(20));
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException();
        }, stop.Token);
        var activity = new SyncActivity(Conflicts: conflicts.KnownCount, HeldOpen: retries.HeldOpen);
        try
        {
            Assert.True(cache.Read(activity).Loading);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            long counted = 0;
            var timer = Stopwatch.StartNew();
            for (int i = 0; i < 100_000; ++i)
                if (cache.Read(activity).Loading) counted += retries.HeldOpen + conflicts.KnownCount;
            timer.Stop();
            output.WriteLine($"100k held + 100k conflicts, 100k display reads during stalled probes {timer.Elapsed.TotalMilliseconds:F2} ms, workers={loads}");
            Assert.Equal(20_000_000_000L, counted);
            Assert.Equal(1, loads);
            Assert.False(cache.Pending.IsCompleted);
        }
        finally
        {
            stop.Cancel();
            await cache.Pending.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [SkippableFact]
    public void FiveMillionTransferEvents()
    {
        Skip.IfNot(Environment.GetEnvironmentVariable("KITTY_SCALE_TEST") == "1", "Opt-in scale test");
        var log = new TransferLog();
        var timer = Stopwatch.StartNew();
        for (int i = 1; i <= 5_000_000; i++)
        {
            log.Done(log.Begin(TransferKind.Upload, $"demo/{i}.log", i));
            if (i % 10000 == 0)
                Assert.Equal(50, TransferDashboard.Merge(("Demo", log.Now())).Recent.Count);
        }
        output.WriteLine($"5M transfer events, 500 snapshots, {timer.Elapsed.TotalSeconds:F2}s");
    }

    [SkippableFact]
    public void FiveMillionObjectIds()
    {
        Skip.IfNot(Environment.GetEnvironmentVariable("KITTY_SCALE_TEST") == "1", "Opt-in scale test");
        var path = Path.Combine(Environment.GetEnvironmentVariable("KITTY_TEST_HOME") ?? Path.GetTempPath(),
            $"kitty-objects-{Guid.NewGuid():N}.db");
        using var process = Process.GetCurrentProcess();
        var priority = process.PriorityClass;
        try
        {
            process.PriorityClass = ProcessPriorityClass.Idle;
            var store = new SqliteMetadataStore(path);
            store.Initialize();
            store.InitializeObjectIndex();
            Measure("Object mappings", 5000000, () =>
            {
                for (int i = 0; i < 5000; ++i)
                    store.RememberObjects(Enumerable.Range(i * 1000, 1000)
                        .Select(n => ($"music/{i:D4}/track{n:D7}.mp3", $"id-{n:D7}")));
                return 5000000;
            });
            var next = new SqliteMetadataStore(path);
            Measure("Reopen and find by path", 1, () => next.ObjectAt("music/4999/track4999999.mp3") == "id-4999999" ? 1 : 0, 100);
            Measure("Find by object ID", 1, () => next.KnowsObject("id-2000001") ? 1 : 0, 100);
            Measure("Move 1000 identities", 1, () =>
            {
                next.RememberObjects([("renamed", "parent")], "music/4999", "renamed");
                return next.ObjectAt("renamed/track4999999.mp3") == "id-4999999" ? 1 : 0;
            });
            Assert.Null(next.ObjectAt("music/4999/track4999999.mp3"));
            output.WriteLine($"Database {new FileInfo(path).Length / 1048576.0:F1} MiB, peak working set {process.PeakWorkingSet64 / 1048576.0:F1} MiB");
        }
        finally
        {
            process.PriorityClass = priority;
            SqliteMetadataStore.ReleasePool(path);
            SqliteMetadataStore.Delete(path);
        }
    }

    [SkippableFact]
    public async Task FiveMillionFiles()
    {
        Skip.IfNot(Environment.GetEnvironmentVariable("KITTY_SCALE_TEST") == "1", "Opt-in scale test");
        var path = Path.Combine(Environment.GetEnvironmentVariable("KITTY_TEST_HOME") ?? Path.GetTempPath(),
            $"kitty-scale-{Guid.NewGuid():N}.db");
        using var process = Process.GetCurrentProcess();
        var priority = process.PriorityClass;
        var store = new SqliteMetadataStore(path);
        var stamp = DateTimeOffset.UtcNow;
        var random = new Random(717);
        try
        {
            process.PriorityClass = ProcessPriorityClass.Idle;
            store.Initialize();
            long fileId = 0;
            Measure("Insert", 5_040_402, () =>
            {
                for (int b = 0; b < 5000; b++)
                {
                    var batch = new List<FileRow>(1012);
                    void Add(string key, bool dir = false) => batch.Add(new(key, @"D:\simulated\" + key.Replace('/', '\\'),
                        Guid.NewGuid().ToString("N"), dir ? 0 : ++fileId, true, dir, dir ? 0 : random.NextInt64(1, 1L << random.Next(10, 35)), stamp, true));
                    if (b == 0)
                    {
                        Add("nested/", true);
                        Add("flat/", true);
                    }
                    if (b < 4000)
                    {
                        var group = $"nested/g{b / 10:D3}/";
                        if (b % 10 == 0) Add(group, true);
                        for (int i = 0; i < 10; i++)
                        {
                            var sub = group + $"sub{b * 10 + i:D5}/";
                            Add(sub, true);
                            for (int j = 0; j < 100; j++) Add(sub + $"file{j:D3}.dat");
                        }
                    }
                    else
                    {
                        for (int j = 0; j < 1000; j++) Add($"flat/item{b * 1000 + j}.dat");
                    }
                    store.UpsertFiles(batch);
                }
                return store.Count();
            });
            Measure("Offline file ID", 1, () => store.UniqueFileById(5_000_000)?.RemotePath == "flat/item4999999.dat" ? 1 : 0, 30);
            Measure("Leaf", 100, () => store.GetChildren("nested/g000/sub00000").Count, 30);
            Measure("Top level", 400, () => store.GetChildren("nested").Count, 30);
            Measure("First 500", 500, () => store.ReadChildren("flat").Take(500).Count(), 10);
            Measure("Bounded startup stamps", 65_536, () => store.ReadChildStamps("flat", default).Count);
            Measure("All flat entries", 1_000_000, () => store.ReadChildren("flat").Count());
            Measure("Path batches", 5_000_000, () => store.ReadPaths(true).Count());
            Measure("Validate", 1, () => { store.Initialize(); return 1; });
            Measure("Reopen", 1, () => { new SqliteMetadataStore(path).Initialize(); return 1; }, 3);
            var presence = new FolderPresenceCache();
            async Task Hints(string label, Func<string, bool> probe, int repetitions)
            {
                var before = GC.GetTotalAllocatedBytes(true);
                var watch = Stopwatch.StartNew();
                for (int i = 0; i < repetitions; i++)
                    Assert.Single(await presence.ReadAsync(store, false, probe, [], default));
                watch.Stop();
                var bytes = GC.GetTotalAllocatedBytes(true) - before;
                output.WriteLine($"{label} ({repetitions} runs): {watch.Elapsed.TotalMilliseconds / repetitions:F2} ms, " +
                    $"{bytes / repetitions / 1048576.0:F2} MiB allocated per run");
            }
            await Hints("Cold scheduling hints", _ => false, 1);
            await Hints("Idle scheduling hints", _ => throw new InvalidOperationException("Unexpected rescan"), 100);
            for (int i = 0; i < 100_000; i++)
                presence.Rename("draft.tmp", "flat/draft.tmp", "draft.txt", "flat/draft.txt", FileAttributes.Normal);
            int probes = 0;
            await Hints("After 100k editor renames", _ => { probes++; return false; }, 1);
            Assert.Equal(2, probes);
        }
        finally
        {
            process.PriorityClass = priority;
            SqliteMetadataStore.ReleasePool(path);
            SqliteMetadataStore.Delete(path);
        }
    }

    private void Measure(string name, int expected, Func<int> read, int repetitions = 1)
    {
        var before = GC.GetTotalAllocatedBytes(true);
        var timer = Stopwatch.StartNew();
        for (int i = 0; i < repetitions; i++) Assert.Equal(expected, read());
        timer.Stop();
        var bytes = GC.GetTotalAllocatedBytes(true) - before;
        output.WriteLine($"{name} ({repetitions} runs): {timer.Elapsed.TotalMilliseconds / repetitions:F2} ms, " +
            $"{bytes / repetitions / 1048576.0:F2} MiB allocated per run");
    }
}
