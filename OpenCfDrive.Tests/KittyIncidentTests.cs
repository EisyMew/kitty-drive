using System.Diagnostics;
using System.Security.Cryptography;
using KittyDrive.Sync;
using KittyDrive.Sync.Host;
using KittyDrive.Sync.Safety;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Tests;

public sealed partial class KittyIntegrationTests
{
    [Fact]
    public async Task IncidentMassDisappearanceSurvivesRestartAndReturn()
    {
        var names = Enumerable.Range(0, 256).Select(i => $"track {i:D3} 音乐.txt").ToArray();
        foreach (var name in names) File.WriteAllText(Path.Combine(Root, name), name);
        await StartAsync();
        await Until(() => Directory.GetFiles(Cloud).Length == names.Length);
        await session!.DisposeAsync();
        var missing = Directory.CreateDirectory(Path.Combine(home, "Missing")).FullName;
        foreach (var name in names) File.Move(Path.Combine(Cloud, name), Path.Combine(missing, name));
        for (int i = 0; i < 2; i++)
        {
            await StartAsync(reopen: true);
            await Until(() => session!.Policy.Waiting.Any(d => !d.OnServer && d.Paths.Count == names.Length));
            foreach (var name in names) Assert.Equal(name, File.ReadAllText(Path.Combine(Root, name)));
            Assert.Empty(Directory.GetFiles(Cloud));
            if (i == 0) await session!.DisposeAsync();
        }
        var rules = session!.Policy;
        var review = await rules.ReviewAsync(Assert.Single(rules.Waiting));
        await session.DisposeAsync();
        foreach (var name in names.Skip(1)) File.Move(Path.Combine(missing, name), Path.Combine(Cloud, name));
        var malformed = @"\\?\" + Path.Combine(Cloud, "ambiguous.");
        File.WriteAllText(malformed, "unlistable");
        try
        {
            await StartAsync(reopen: true);
            Assert.Equal(1, Assert.IsType<LabBackend>(session!.Backend).OmittedCount);
            Assert.Equal(names[0], File.ReadAllText(Path.Combine(Root, names[0])));
        }
        finally { File.Move(malformed, @"\\?\" + Path.Combine(missing, "ambiguous.txt")); }
        rules = session!.Policy;
        await Until(() => rules.Waiting.Length > 0);
        Assert.Equal(names[0], Assert.Single(Assert.Single(rules.Waiting).Paths));
        Assert.False(rules.Approve(review));
        Assert.Equal(names[0], File.ReadAllText(Path.Combine(Root, names[0])));
        review = await rules.ReviewAsync(Assert.Single(rules.Waiting));
        File.Move(Path.Combine(missing, names[0]), Path.Combine(Cloud, names[0]));
        await Sync();
        await Until(() => rules.Waiting.Length == 0);
        Assert.False(rules.Approve(review));
        foreach (var name in names)
        {
            Assert.Equal(name, File.ReadAllText(Path.Combine(Root, name)));
            Assert.Equal(name, File.ReadAllText(Path.Combine(Cloud, name)));
        }
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("rename")]
    [InlineData("delete")]
    [InlineData("bothRename")]
    public async Task IncidentTwoWriters(string action)
    {
        var local = Path.Combine(Root, "shared.txt");
        var remote = Path.Combine(Cloud, "shared.txt");
        File.WriteAllText(local, "common base");
        await StartAsync();
        await Until(() => File.Exists(remote));
        await session!.DisposeAsync();
        File.WriteAllText(local, "offline version A");
        if (action == "bothRename") File.Move(local, Path.Combine(Root, "renamed-local.txt"));
        if (action == "delete") File.Move(remote, Path.Combine(Lab, "removed.txt"));
        else
        {
            File.WriteAllText(remote, "remote version B changed");
            if (action is "rename" or "bothRename") File.Move(remote, Path.Combine(Cloud, "renamed.txt"));
        }
        await StartAsync(reopen: true);
        await Sync();
        await Sync();
        await session!.DisposeAsync();
        await StartAsync(reopen: true);
        await Sync();
        var copies = Directory.GetFiles(Root).Where(p => !new CloudPlaceholderService().QueryState(p).Partial)
            .Concat(Directory.GetFiles(Cloud)).Select(File.ReadAllText).ToArray();
        output.WriteLine(string.Join(" / ", copies));
        Assert.Contains("offline version A", copies);
        if (action != "delete") Assert.Contains("remote version B changed", copies);
    }

    [Theory]
    [InlineData("database")]
    [InlineData("folder")]
    public async Task IncidentMissingStateFailsClosed(string fault)
    {
        var item = Path.Combine(Root, "proof.txt");
        var remote = Path.Combine(Cloud, "proof.txt");
        File.WriteAllText(item, "safe");
        await StartAsync();
        await Until(() => File.Exists(remote));
        await session!.DisposeAsync();
        var backup = Path.Combine(home, "backup");
        var db = Options.StateFile;
        if (fault == "database")
        {
            SqliteMetadataStore.ReleasePool(db);
            File.Copy(db, backup);
            File.WriteAllText(db, "corrupted database");
        }
        else Directory.Move(Root, backup);
        try
        {
            using var backend = new LabBackend(Lab, policy);
            var failure = await Record.ExceptionAsync(async () =>
            {
                await using var unexpected = await DriveSession.StartAsync(Options, backend);
            });
            if (fault == "database") Assert.IsType<InvalidDataException>(failure);
            else Assert.Equal("ForeignRoot", Assert.IsType<DriveException>(failure).Code);
            Assert.Equal("safe", File.ReadAllText(remote));
            Assert.False(Directory.Exists(Path.Combine(Lab, "Trash")) && Directory.EnumerateFileSystemEntries(Path.Combine(Lab, "Trash")).Any());
        }
        finally
        {
            if (fault == "database")
            {
                SqliteMetadataStore.ReleasePool(db);
                File.Copy(backup, db, true);
            }
            else Directory.Move(backup, Root);
        }
        await StartAsync(reopen: true);
        Assert.Equal("safe", File.ReadAllText(item));
        Assert.Equal("safe", File.ReadAllText(remote));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IncidentShrinkMustNotBypassReview(bool onServer)
    {
        var rules = new DrivePolicy(threshold: 5);
        var lost = Enumerable.Range(0, 256).Select(i => $"track{i}.txt").ToArray();
        Assert.False(rules.CanApplyDeletes(onServer, lost));
        var old = await rules.ReviewAsync(Assert.Single(rules.Waiting));
        Assert.False(rules.CanApplyDeletes(onServer, [lost[0]]));
        Assert.False(rules.Approve(old));
        var current = Assert.Single(rules.Waiting);
        Assert.Equal(lost[0], Assert.Single(current.Paths));
        Assert.True(rules.Approve(await rules.ReviewAsync(current)));
        Assert.True(rules.CanApplyDeletes(onServer, [lost[0]]));
        Assert.False(rules.CanApplyDeletes(onServer, [lost[0]]));
        Assert.True(rules.CanApplyDeletes(onServer, []));
        Assert.True(rules.CanApplyDeletes(onServer, [lost[0]]));
    }

    [Fact]
    public async Task IncidentIncompleteListingRevokesConsent()
    {
        var rules = new DrivePolicy(threshold: 2);
        Assert.False(rules.CanApplyDeletes(false, ["a", "b"], "album"));
        Assert.True(rules.Approve(await rules.ReviewAsync(Assert.Single(rules.Waiting))));
        rules.IncompleteListing("album");
        Assert.False(rules.CanApplyDeletes(false, ["a", "b"], "album"));
        Assert.False(rules.CanApplyDeletes(false, ["b"], "album"));
        Assert.True(rules.CanApplyDeletes(false, ["other"], "other"));
    }

    [Fact]
    public async Task IncidentDiskFullDuringUpload()
    {
        var source = Path.Combine(Root, "song.bin");
        var target = Path.Combine(Cloud, "song.bin");
        File.WriteAllText(target, "original");
        var data = RandomNumberGenerator.GetBytes(5 * 1024 * 1024);
        File.WriteAllBytes(source, data);
        using var backend = new LabBackend(Lab, policy)
        {
            UploadCheckpoint = complete =>
            {
                if (!complete) throw new IOException("Simulated disk full", unchecked((int)0x80070070));
            }
        };
        var error = await Assert.ThrowsAsync<IOException>(() => backend.UploadFileAsync("", "", source));
        Assert.Equal(unchecked((int)0x80070070), error.HResult);
        Assert.Equal("original", File.ReadAllText(target));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(Lab, "Partial")));
        using var retry = new LabBackend(Lab, policy);
        await retry.UploadFileAsync("", "", source);
        Assert.True(data.AsSpan().SequenceEqual(File.ReadAllBytes(target)));
    }
}

// A separate testhost owns the CF connection. The parent terminates only its
// own worker tree after a real write or publish, without invoking Dispose.
public sealed class KittyCrashTests
{
    [Fact]
    public async Task IncidentAbruptUploadExit()
    {
        const string token = "KITTY_CRASH_WORKER";
        var worker = Environment.GetEnvironmentVariable(token);
        if (worker != null)
        {
            var pieces = worker.Split(':');
            Assert.True(Guid.TryParseExact(pieces[0], "N", out _));
            var home = Path.Combine(Path.GetTempPath(), "KittyCrash-" + pieces[0]);
            var published = bool.Parse(pieces[1]);
            using var backend = new LabBackend(Path.Combine(home, "Lab"), new DrivePolicy())
            {
                UploadCheckpoint = complete =>
                {
                    if (complete != published) return;
                    File.WriteAllText(Path.Combine(home, "checkpoint.new"), complete.ToString());
                    File.Move(Path.Combine(home, "checkpoint.new"), Path.Combine(home, "checkpoint"));
                    Thread.Sleep(TimeSpan.FromSeconds(60));
                    throw new TimeoutException();
                }
            };
            await using var session = await DriveSession.StartAsync(Options(home), backend);
            await session.Engine.SyncNowAsync();
            await Task.Delay(TimeSpan.FromSeconds(60));
            return;
        }

        foreach (var published in new[] { false, true })
        {
            var id = Guid.NewGuid().ToString("N");
            var home = Path.Combine(Path.GetTempPath(), "KittyCrash-" + id);
            var options = Options(home);
            var root = Directory.CreateDirectory(options.Folder).FullName;
            var lab = Path.Combine(home, "Lab");
            var local = Path.Combine(root, "part.bin");
            var remote = Path.Combine(lab, "Cloud", "part.bin");
            var data = RandomNumberGenerator.GetBytes(6 * 1024 * 1024);
            try
            {
                File.WriteAllText(local, "old");
                var policy = new DrivePolicy();
                using (var backend = new LabBackend(lab, policy))
                {
                    var plan = await Intake.InspectAsync(root, backend, policy);
                    await using var first = await DriveSession.StartAsync(options, backend, plan);
                    await first.Engine.SyncNowAsync();
                    Assert.Equal("old", File.ReadAllText(remote));
                }
                File.WriteAllBytes(local, data);
                var start = new ProcessStartInfo("dotnet")
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    ArgumentList = { "vstest", typeof(KittyCrashTests).Assembly.Location,
                        "--TestCaseFilter:FullyQualifiedName=" + typeof(KittyCrashTests).FullName + "." + nameof(IncidentAbruptUploadExit) }
                };
                start.Environment[token] = $"{id}:{published}";
                using var child = Process.Start(start)!;
                var stdout = child.StandardOutput.ReadToEndAsync();
                var stderr = child.StandardError.ReadToEndAsync();
                var checkpoint = Path.Combine(home, "checkpoint");
                try
                {
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                    while (!File.Exists(checkpoint) && !child.HasExited) await Task.Delay(50, limit.Token);
                    if (child.HasExited) Assert.Fail(await stdout + await stderr);
                }
                finally
                {
                    if (!child.HasExited) child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
                Assert.Equal(published.ToString(), File.ReadAllText(checkpoint));
                Assert.True(data.AsSpan().SequenceEqual(File.ReadAllBytes(local)));
                if (published) Assert.True(data.AsSpan().SequenceEqual(File.ReadAllBytes(remote)));
                else Assert.Equal("old", File.ReadAllText(remote));
                using var retry = new LabBackend(lab, policy);
                await using var resumed = await DriveSession.StartAsync(options, retry);
                for (int i = 0; i < 4; i++) await resumed.Engine.SyncNowAsync();
                Assert.True(data.AsSpan().SequenceEqual(File.ReadAllBytes(remote)));
                Assert.True(data.AsSpan().SequenceEqual(File.ReadAllBytes(local)));
                Assert.Single(Directory.GetFiles(root));
                Assert.Empty(Directory.GetFiles(Path.Combine(lab, "Partial")));
            }
            finally
            {
                DrivePolicy.Unregister(root);
                if (!DrivePolicy.Registered(root)) Directory.Delete(home, recursive: true);
            }
        }
    }

    private static SessionOptions Options(string home) =>
        new(Path.Combine(home, "Mount"), "Kitty isolated crash test", Path.Combine(home, "State"), [], 1);
}
