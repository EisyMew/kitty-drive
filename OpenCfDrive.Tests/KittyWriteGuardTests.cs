using KittyDrive.Sync.Safety;
using KittyDrive.Sync.Host;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Tests.TestSupport;

namespace OpenCfDrive.Tests;

public sealed partial class KittyIntegrationTests
{
    [Fact]
    public void SafetyWriteWindowKeepsDistinctPathsAndOriginalTimesAcrossRestart()
    {
        var clock = new ManualTime();
        DrivePolicy Open()
        {
            // The default "review every delete" mode must not disable overwrite protection.
            var rules = new DrivePolicy(threshold: 1, clock: clock);
            rules.RestoreReviewGuards(SqliteMetadataStore.Open(Options.StateFile, false, "test"));
            return rules;
        }

        var paths = Enumerable.Range(0, 32).Select(i => Path.Combine(Root, $"song {i}.txt")).ToArray();
        File.WriteAllText(paths[^1], "changed");
        var first = Open();
        Assert.True(first.CanSendBatch([], [], paths.Take(31)));
        first.FinishWriteReview();
        clock.Pass(TimeSpan.FromSeconds(59));
        var second = Open();
        Assert.True(second.CanSendBatch([], [], [paths[0].ToUpperInvariant()]));
        Assert.False(second.CanSendBatch([], [], [paths[^1]]));
        var batch = Assert.Single(second.Waiting);
        Assert.True(second.Approve(batch.Key));

        clock.Pass(TimeSpan.FromSeconds(2));
        var third = Open();
        Assert.False(third.CanSendBatch([], [], [paths[^1]])); // consent was not restored
        Assert.True(third.CanSendBatch([], [], [])); // deferred writes, not a drained queue
        Assert.False(Open().CanSendBatch([], [], [paths[^1]]));
        Assert.False(third.CanSendBatch([], [], [paths[^1]]));
        Assert.True(third.Approve(Assert.Single(third.Waiting).Key));
        Assert.True(third.CanSendBatch([], [], [paths[^1]]));
        Assert.False(Open().CanSendBatch([], [], [paths[^1]])); // failed upload, still outstanding
        third.FinishWriteReview();
        Assert.True(Open().CanSendBatch([], [], [paths[^1]])); // 30 unrefreshed paths expired
    }

    [Fact]
    public async Task SafetyWriteReviewSurvivesRestartWithOnlyOneOfThirtyTwoEditsLeft()
    {
        var paths = Enumerable.Range(0, 32).Select(i => Path.Combine(Root, $"track{i}.txt")).ToArray();
        var other = Path.Combine(Root, "other.txt");
        File.WriteAllText(other, "before");
        foreach (var path in paths) File.WriteAllText(path, "original");
        await StartAsync();
        await Until(() => Directory.GetFiles(Cloud).Length == paths.Length + 1 &&
            paths.Append(other).All(p => new CloudPlaceholderService().QueryState(p).InSync));
        await session!.DisposeAsync();
        session = null;
        foreach (var path in paths) File.WriteAllText(path, "changed");
        await StartAsync(reopen: true);
        await Until(() => session!.Policy.Waiting.Any(x => x.Overwrites && x.Paths.Count == 32));
        await session!.DisposeAsync();
        session = null;

        // Missing while stopped is not a request to delete from the cloud.
        foreach (var path in paths.Skip(1)) File.Delete(path);
        int published = 0;
        bool queuedDuringUpload = false;
        var backend = new LabBackend(Lab, policy)
        {
            UploadCheckpoint = committed =>
            {
                if (!committed || Interlocked.Increment(ref published) != 1) return;
                // Enqueue another edit before the approved upload returns.
                // The root's queue will never be empty between these batches.
                File.WriteAllText(other, "edited during upload");
                queuedDuringUpload = SpinWait.SpinUntil(() => session!.Engine.QueuedFiles().Contains(other),
                    TimeSpan.FromSeconds(3));
            }
        };
        session = await DriveSession.StartAsync(Options, backend);
        await Sync();
        await Until(() => session!.Policy.Waiting.Any(x => x.Overwrites));
        var rules = session!.Policy;
        var held = Assert.Single(rules.Waiting);
        Assert.Equal("track0.txt", Assert.Single(held.Paths));
        string remote = Path.Combine(Cloud, "track0.txt");
        Assert.Equal("original", File.ReadAllText(remote));
        Assert.True(rules.Approve(await rules.ReviewAsync(held)));
        await Sync();
        Assert.True(queuedDuringUpload);
        await Until(() => File.ReadAllText(remote) == "changed");
        await Until(() => File.ReadAllText(Path.Combine(Cloud, "other.txt")) == "edited during upload");
        File.WriteAllText(paths[0], "next ordinary edit");
        await Until(() => File.ReadAllText(remote) == "next ordinary edit");
        Assert.Empty(rules.Waiting);
    }
}
