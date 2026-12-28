using System.Collections.Concurrent;
using OpenCfDrive.Core.CloudFiles;

namespace OpenCfDrive.Tests;

/// <summary>
/// The per-file states Explorer is given are applied off the sync thread, and
/// requests made while the shell is being written to are merged per path: a
/// burst of sync outcomes for one file results in one write of the state that
/// matters, and recording it never waits for the shell. A conflict copy, told
/// by its name, stays one until it is renamed or deleted.
/// </summary>
public class ItemStatesTests
{
    private const string Copy = @"C:\drive\a (conflicted copy 2026-11-04 120000).txt";

    private sealed class RecordingWriter(bool block = false) : IItemStateWriter
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<(string Path, string? Value)> Applied { get; } = new();

        /// <summary>The first write has begun (and, blocking, waits for <see cref="Release"/>).</summary>
        public Task Started => _started.Task;

        public void Release() => _gate.TrySetResult();

        public async Task ApplyAsync(string localPath, ItemState? state, CancellationToken cancellationToken)
        {
            _started.TrySetResult();
            if (block)
            {
                await _gate.Task.WaitAsync(cancellationToken);
            }

            Applied.Enqueue((localPath, state?.Value));
        }

        public IReadOnlyList<string?> ValuesFor(string localPath) =>
            Applied.Where(a => string.Equals(a.Path, localPath, StringComparison.OrdinalIgnoreCase)).Select(a => a.Value).ToList();
    }

    [Fact]
    public async Task SnapshotDefersOnlyItsOwnExplorerHintsAndStillCoalescesTheClear()
    {
        var writer = new RecordingWriter();
        using var states = new ItemStates(writer, workers: 2, paceHints: true);
        using (await states.BeginReadAsync("video", default))
        {
            states.FirstWait("video");
            states.WaitingToUpload("note");
            await writer.Started.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(writer.ValuesFor("video"));
            states.ConvertedNewFile("video");
        }
        await states.WhenIdleAsync();
        Assert.Empty(writer.ValuesFor("video"));
        Assert.Single(writer.ValuesFor("note"));
        Assert.Equal(0, states.PendingCount);
    }

    [Fact]
    public async Task SlowInitialExplorerHintDoesNotRaceTheFirstReadOfThatFile()
    {
        var writer = new RecordingWriter(block: true);
        using var states = new ItemStates(writer, workers: 2, paceHints: true);
        states.WaitingToUpload("video");
        await writer.Started.WaitAsync(TimeSpan.FromSeconds(5));
        var reading = states.BeginReadAsync("video", default).AsTask();
        try
        {
            using var independent = await states.BeginReadAsync("note", default).AsTask().WaitAsync(TimeSpan.FromSeconds(1));
            await Task.Delay(700);
            Assert.False(reading.IsCompleted);
        }
        finally { writer.Release(); }
        using var lease = await reading.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(writer.ValuesFor("video"));
    }

    [Fact]
    public async Task ActivePropertyWriteFinishesBeforeSnapshotAndCancellationReleasesThePath()
    {
        // Failing excludes paths that have since disappeared.
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
            FileShare.ReadWrite, 1, FileOptions.DeleteOnClose);
        var writer = new RecordingWriter(block: true);
        using var states = new ItemStates(writer, paceHints: true);
        states.WaitingToUpload(path);
        await writer.Started.WaitAsync(TimeSpan.FromSeconds(5));
        var held = states.BeginReadAsync(path, default).AsTask();
        using var token = new CancellationTokenSource();
        var second = states.BeginReadAsync(path.ToUpperInvariant(), token.Token).AsTask();
        Assert.False(held.IsCompleted);
        token.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        writer.Release();
        using (await held)
        {
            Assert.Single(writer.ValuesFor(path));
            states.CouldNotSync(path, "problem");
            Assert.Equal(1, states.Failing);
            Assert.Equal(1, states.PendingCount);
            states.Clear(path);
            Assert.Equal(0, states.Failing);
        }
        await states.WhenIdleAsync();
        Assert.Equal(2, writer.ValuesFor(path).Count);
        Assert.Null(writer.ValuesFor(path)[1]);
    }

    [Fact]
    public async Task PausingAQueuedPathDoesNotConsumeAnotherPathsSignal()
    {
        var writer = new RecordingWriter(block: true);
        using var states = new ItemStates(writer, paceHints: true);
        states.WaitingToUpload("blocked");
        await writer.Started.WaitAsync(TimeSpan.FromSeconds(5));
        states.FirstWait("pending");
        using (await states.BeginReadAsync("pending", default))
        {
            using (await states.BeginReadAsync("pending", default)) states.Clear("pending");
            states.WaitingToUpload("other");
            Assert.Equal(2, states.PendingCount);
            writer.Release();
        }
        await states.WhenIdleAsync();
        Assert.Single(writer.ValuesFor("pending"));
        Assert.Null(writer.ValuesFor("pending")[0]);
        Assert.Single(writer.ValuesFor("other"));
    }

    [Fact]
    public async Task FirstBurstCanCollapseBeforeExplorerGetsAWaitingHint()
    {
        var writer = new RecordingWriter();
        using var states = new ItemStates(writer, workers: 2, paceHints: true);
        states.FirstWait("new");
        states.ConvertedNewFile("new");
        states.WaitingToUpload("edit");
        await states.WhenIdleAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(writer.ValuesFor("new"));
        Assert.Single(writer.ValuesFor("edit"));
    }

    [Fact]
    public async Task RapidInitialConversionDefersOnlySpeculativeHints()
    {
        var writer = new RecordingWriter(block: true);
        using var states = new ItemStates(writer, paceHints: true);
        states.WaitingToUpload("busy");
        await writer.Started.WaitAsync(TimeSpan.FromSeconds(5));
        for (int i = 0; i < 512; i++) states.FirstWait($"f{i}");
        states.ConvertedNewFile("f0");
        states.CouldNotSync("failure", "check");
        states.WaitingToUpload("edited");
        writer.Release();
        for (int i = 0; i < 150 && writer.Applied.Count < 3; i++) await Task.Delay(5);
        Assert.NotEmpty(writer.ValuesFor("failure"));
        Assert.NotEmpty(writer.ValuesFor("edited"));
        for (int i = 1; i < 512; i++) states.ConvertedNewFile($"f{i}");
        await states.WhenIdleAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, writer.Applied.Count);
        states.FirstWait("after");
        await states.WhenIdleAsync(TimeSpan.FromSeconds(5));
        Assert.Single(writer.ValuesFor("after"));
    }

    [Fact]
    public async Task OnlyUnpublishedFirstHintsCanDisappearWithANewConversion()
    {
        var writer = new RecordingWriter(block: true);
        using var states = new ItemStates(writer);
        const string started = @"C:\drive\started";
        const string old = @"C:\drive\old";
        states.FirstWait(started);
        await writer.Started.WaitAsync(TimeSpan.FromSeconds(5));
        states.ConvertedNewFile(started);
        for (int i = 0; i < 12000; ++i)
        {
            var name = $@"C:\drive\new{i}";
            states.FirstWait(name);
            states.WaitingToUpload(name);
            states.ConvertedNewFile(name);
            states.ClearEcho(name);
        }
        states.WaitingToUpload(old);
        states.ConvertedNewFile(old);
        Assert.Equal(1, states.PendingCount);
        writer.Release();
        await states.WhenIdleAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([ItemState.WaitingToUpload.Value, null], writer.ValuesFor(started));
        Assert.Equal([null], writer.ValuesFor(old));
        Assert.Equal(3, writer.Applied.Count);
    }

    [Fact]
    public async Task OnlyFreshFoldersSkipTheirUnpublishedHintAndFollowingEcho()
    {
        var writer = new RecordingWriter(block: true);
        using var states = new ItemStates(writer);
        states.WaitingToUpload("busy");
        await writer.Started.WaitAsync(TimeSpan.FromSeconds(5));
        states.FirstWait("fresh");
        states.WaitingToUpload("fresh");
        states.ConvertedNewFolder("fresh");
        states.ClearEcho("fresh");
        states.WaitingToUpload("old");
        states.ConvertedNewFolder("old");
        states.ClearEcho("old");
        states.CouldNotSync("failed", "error");
        states.ConvertedNewFolder("failed");
        writer.Release();
        await states.WhenIdleAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(writer.ValuesFor("fresh"));
        Assert.Equal([null], writer.ValuesFor("old"));
        Assert.Equal(["error"], writer.ValuesFor("failed"));
    }

    [Fact]
    public async Task EchoSkipsOnlyAnUninterruptedSuccessfulClear()
    {
        var writer = new RecordingWriter();
        using var states = new ItemStates(writer, workers: 3);
        const string file = @"C:\drive\track.mp3";
        states.Clear(file);
        await states.WhenIdleAsync(TimeSpan.FromSeconds(5));
        states.ClearEcho(file);
        await states.WhenIdleAsync(TimeSpan.FromSeconds(5));
        Assert.Single(writer.Applied);
        states.WaitingToUpload(file);
        await states.WhenIdleAsync(TimeSpan.FromSeconds(5));
        states.ClearEcho(file);
        await states.WhenIdleAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([null, ItemState.WaitingToUpload.Value, null], writer.ValuesFor(file));
    }

    [Fact]
    public async Task CompletedFilesJumpAheadOfTheWaitingBacklog()
    {
        var writer = new RecordingWriter(block: true);
        using var states = new ItemStates(writer);
        const string busy = @"C:\drive\busy";
        const string last = @"C:\drive\last";
        states.WaitingToUpload(busy);
        await writer.Started.WaitAsync(TimeSpan.FromSeconds(5));
        for (int i = 0; i < 12000; ++i) states.WaitingToUpload($@"C:\drive\{i}");
        states.WaitingToUpload(last);
        states.Clear(last);
        states.Clear(busy);
        writer.Release();
        await states.WhenIdleAsync(TimeSpan.FromSeconds(10));
        Assert.Equal([ItemState.WaitingToUpload.Value, null], writer.ValuesFor(busy));
        Assert.Equal([null], writer.ValuesFor(last));
        Assert.All(writer.Applied.Skip(1).Take(2), entry => Assert.Null(entry.Value));
        Assert.Equal(12003, writer.Applied.Count);
    }

    [Fact]
    public async Task ABurstForOneFile_WhileTheShellIsBusy_IsAppliedOnce()
    {
        var writer = new RecordingWriter(block: true);
        using var states = new ItemStates(writer);
        var busy = @"C:\drive\busy.txt";
        var file = @"C:\drive\a.txt";
        var other = @"C:\drive\b.txt";

        // The worker is writing busy.txt's state, and waits.
        states.WaitingToUpload(busy);
        await writer.Started.WaitAsync(TimeSpan.FromSeconds(5));

        states.WaitingToUpload(file);
        states.CouldNotSync(file, "refused");
        states.WaitingToUpload(file);
        states.WaitingToUpload(other);

        // One entry per path while the shell has not been asked yet.
        Assert.Equal(2, states.PendingCount);

        writer.Release();
        await states.WhenIdleAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([ItemState.WaitingToUpload.Value], writer.ValuesFor(file));
        Assert.Equal([ItemState.WaitingToUpload.Value], writer.ValuesFor(other));
    }

    /// <summary>Whoever waits for all states to be applied does not wait for one that is never set.</summary>
    [Fact]
    public async Task WithNoStateSet_NothingIsWaitedFor()
    {
        using var states = new ItemStates(new RecordingWriter());
        await states.WhenIdleAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, states.PendingCount);
    }

    /// <summary>One set while others are applied is waited for too, also by who waited already.</summary>
    [Fact]
    public async Task AStateSet_WhileOthersAreAppliedAndWaitedFor_IsWaitedForWithThem()
    {
        var writer = new RecordingWriter(block: true);
        using var states = new ItemStates(writer);
        var later = @"C:\drive\b.txt";
        states.WaitingToUpload(@"C:\drive\a.txt");
        await writer.Started.WaitAsync(TimeSpan.FromSeconds(5));

        var idle = states.WhenIdleAsync(TimeSpan.FromSeconds(5));
        states.WaitingToUpload(later);
        writer.Release();
        await idle;
        Assert.Equal([ItemState.WaitingToUpload.Value], writer.ValuesFor(later));
    }

    [Fact]
    public async Task AConflictCopy_StaysMarked_WhenUploadedOrSent_UntilItIsRenamed()
    {
        var writer = new RecordingWriter();
        using var states = new ItemStates(writer);
        var renamed = @"C:\drive\a.txt";

        states.ConflictCopy(Copy);
        states.WaitingToUpload(Copy);
        states.Clear(Copy);
        await states.WhenIdleAsync(TimeSpan.FromSeconds(5));
        Assert.NotEmpty(writer.ValuesFor(Copy));
        Assert.All(writer.ValuesFor(Copy), value => Assert.Equal(ItemState.ConflictCopy.Value, value));

        // Renamed (resolved): the run that sends the rename clears it under the new name.
        states.Clear(renamed);
        await states.WhenIdleAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([null], writer.ValuesFor(renamed));
    }

    [Fact]
    public async Task AFailure_ReplacesAConflictCopy_AndTheNextSuccessBringsItBack()
    {
        var writer = new RecordingWriter();
        using var states = new ItemStates(writer);

        states.CouldNotSync(Copy, "the server refused the upload");
        await states.WhenIdleAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("the server refused the upload", writer.ValuesFor(Copy)[^1]);

        states.Clear(Copy);
        await states.WhenIdleAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ItemState.ConflictCopy.Value, writer.ValuesFor(Copy)[^1]);
    }

    [Fact]
    public async Task AFailure_IsShown_AndTheNextSuccessClearsIt()
    {
        var writer = new RecordingWriter();
        using var states = new ItemStates(writer);
        var file = @"C:\drive\a.txt";

        states.CouldNotSync(file, "the server refused the upload");
        await states.WhenIdleAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("the server refused the upload", writer.ValuesFor(file)[^1]);

        states.Clear(file);
        await states.WhenIdleAsync(TimeSpan.FromSeconds(5));
        Assert.Null(writer.ValuesFor(file)[^1]);
    }

    [Fact]
    public async Task ARememberedFailure_IsNotWrittenAgain_AndANewFailureIs()
    {
        var writer = new RecordingWriter();
        using var states = new ItemStates(writer);
        var file = @"C:\drive\a.txt";

        states.CouldNotSync(file, "first");
        await states.WhenIdleAsync(TimeSpan.FromSeconds(5));
        states.CouldNotSync(file, "second");
        await states.WhenIdleAsync(TimeSpan.FromSeconds(5));

        // The state is written each time it is requested; what is remembered
        // is only that a write failed, so a broken shell is logged once.
        Assert.Equal(["first", "second"], writer.ValuesFor(file));
    }

    [Fact]
    public async Task AWriterFailure_IsLoggedOnceAndDoesNotStopLaterStates()
    {
        var writer = new FailingWriter();
        var log = new ConcurrentQueue<string>();
        using var states = new ItemStates(writer, log.Enqueue);
        var broken = @"C:\drive\broken.txt";
        var working = @"C:\drive\working.txt";

        states.WaitingToUpload(broken);
        states.WaitingToUpload(broken);
        states.WaitingToUpload(working);
        await states.WhenIdleAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, log.Count(l => l.Contains("broken.txt", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains(working, writer.Applied);
    }

    private sealed class FailingWriter : IItemStateWriter
    {
        public ConcurrentQueue<string> Applied { get; } = new();

        public Task ApplyAsync(string localPath, ItemState? state, CancellationToken cancellationToken)
        {
            if (localPath.EndsWith("broken.txt", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("the shell refused");
            }

            Applied.Enqueue(localPath);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void FilesThatCouldNotSync_AreCounted_UntilTheySyncOrAreGone()
    {
        var folder = Directory.CreateTempSubdirectory("opencfdrive-failing").FullName;
        try
        {
            var a = Path.Combine(folder, "a.txt");
            var b = Path.Combine(folder, "b.txt");
            File.WriteAllText(a, "a");
            File.WriteAllText(b, "b");

            using var states = new ItemStates(new RecordingWriter());
            var told = 0;
            states.FailingChanged += () => told++;

            states.CouldNotSync(a, "refused");
            states.CouldNotSync(b, "refused");
            states.CouldNotSync(b, "refused again");
            Assert.Equal(2, states.Failing);
            Assert.Equal(2, told);

            states.Clear(a); // it reached the server
            Assert.Equal(1, states.Failing);
            Assert.Equal(3, told);

            File.Delete(b);
            Assert.Equal(1, states.KnownFailures);
            Assert.Throws<OperationCanceledException>(() => states.NotSynced(10, new CancellationToken(true)));
            Assert.Equal(0, states.Failing);
            Assert.Equal(0, states.KnownFailures);

            // Changed again, it is sent anew: not failing while it waits.
            states.CouldNotSync(a, "refused");
            states.WaitingToUpload(a);
            Assert.Equal(0, states.Failing);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>
    /// The files counted as not synced are listed for the app, newest first,
    /// each with what went wrong the last time, until they sync or are gone.
    /// </summary>
    [Fact]
    public void FilesThatCouldNotSync_AreListed_WithWhatWentWrong()
    {
        var folder = Directory.CreateTempSubdirectory("opencfdrive-failing").FullName;
        try
        {
            var a = Path.Combine(folder, "a.txt");
            var b = Path.Combine(folder, "b.txt");
            var c = Path.Combine(folder, "c.txt");
            foreach (var file in new[] { a, b, c })
            {
                File.WriteAllText(file, "x");
            }

            using var states = new ItemStates(new RecordingWriter());
            states.CouldNotSync(a, "<html>413</html>", "Upload failed. The server answered 413 Payload Too Large.");
            states.CouldNotSync(b, "refused");
            states.CouldNotSync(c, "locked", "Renaming it on the server failed. Locked.");
            Assert.Equal(
                [(c, "Renaming it on the server failed. Locked."), (b, "refused"), (a, "Upload failed. The server answered 413 Payload Too Large.")],
                states.NotSynced(10).Select(i => (i.LocalPath, i.Problem)));
            Assert.Equal([c, b], states.NotSynced(2).Select(i => i.LocalPath));

            // Failing again, it says why this time, and comes first.
            states.CouldNotSync(a, "<html>507</html>", "Upload failed. The server answered 507 Insufficient Storage.");
            var first = states.NotSynced(10)[0];
            Assert.Equal((a, "Upload failed. The server answered 507 Insufficient Storage."), (first.LocalPath, first.Problem));
            Assert.InRange(first.Time, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow);

            states.Clear(b);
            File.Delete(c);
            Assert.Equal([a], states.NotSynced(10).Select(i => i.LocalPath));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
