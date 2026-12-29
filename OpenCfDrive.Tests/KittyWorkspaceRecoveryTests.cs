using KittyDrive.Sync;
using KittyDrive.Sync.Host;
using KittyDrive.Sync.Safety;

namespace OpenCfDrive.Tests;

public sealed partial class KittyIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkspaceIndexRepairRequiresFreshConfirmationForTheFailedRoot(bool companion)
    {
        var location = Path.Combine(home, "Repair");
        string? main = null;
        string extra = Path.Combine(home, "Companion");
        try
        {
            await using var app = new Workspace(location);
            await app.StartLabAsync(false, default);
            main = app.Profile!.Root;
            if (companion)
            {
                Directory.CreateDirectory(extra);
                var review = await app.PreviewFolderAsync(extra, default);
                using (review.Plan) await app.AddFolderAsync(review, default);
            }
            var target = companion ? app.Companions.Single().Session! : app.Session!;
            var db = target.Options.StateFile;
            await target.CheckNowAsync(default);
            await app.PauseAsync();
            Assert.Empty(app.IndexProblems);
            Assert.True(File.Exists(db + ".snapshot"));
            File.WriteAllText(db, "unreadable");

            Assert.Equal("IndexFailed", (await Assert.ThrowsAsync<DriveException>(() => app.ResumeAsync(default))).Code);
            Assert.Equal(companion, app.Session != null);
            Assert.False(app.Profile!.CleanPause);
            if (!companion)
                Assert.Equal("Pending", (await Assert.ThrowsAsync<DriveException>(app.DetachAsync)).Code);

            var problem = Assert.Single(app.IndexProblems);
            var repair = await app.PreviewIndexRepairAsync(problem, default);
            Assert.Equal(companion ? extra : main, repair.Root);
            Assert.Equal("unreadable", File.ReadAllText(db));
            using (File.Open(Path.Combine(location, "connections.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Equal("WorkspaceBusy", (await Assert.ThrowsAsync<DriveException>(() =>
                    app.RestoreIndexAsync(repair, default))).Code);
            }
            // Retrying a failed start replaces the problem. A dialog opened
            // before that retry no longer authorizes a restore.
            await Assert.ThrowsAsync<DriveException>(() => app.ResumeAsync(default));
            Assert.Equal("IndexUnavailable", (await Assert.ThrowsAsync<DriveException>(() =>
                app.RestoreIndexAsync(repair, default))).Code);
            Assert.Equal("unreadable", File.ReadAllText(db));
            var current = await app.PreviewIndexRepairAsync(Assert.Single(app.IndexProblems), default);
            var live = app.Session;
            string archive = await app.RestoreIndexAsync(current, default);
            Assert.Equal("unreadable", File.ReadAllText(Path.Combine(archive, Path.GetFileName(db))));
            Assert.Empty(app.IndexProblems);
            Assert.Same(live, app.Session);
            Assert.Equal(!companion, app.Profile!.Paused);
            if (companion) Assert.Null(app.Companions.Single().Session);
            await app.ResumeAsync(default);
            Assert.NotNull(app.Session);
            if (companion) Assert.NotNull(app.Companions.Single().Session);
            await Assert.ThrowsAsync<DriveException>(() => app.RestoreIndexAsync(current, default));
        }
        finally
        {
            if (companion) DrivePolicy.Unregister(extra);
            if (main != null) DrivePolicy.Unregister(main);
        }
    }

    [Fact]
    public async Task StaleIndexConfirmationCannotPauseTheOwnerAfterItHasReconnected()
    {
        string location = Path.Combine(home, "Restart");
        string? root = null;
        try
        {
            string db;
            await using (var first = new Workspace(location))
            {
                await first.StartLabAsync(false, default);
                root = first.Profile!.Root;
                db = first.Session!.Options.StateFile;
                await first.Session.CheckNowAsync(default);
            }
            File.WriteAllText(db, "broken");
            await using var stale = new Workspace(location);
            await using var owner = new Workspace(location);
            foreach (var app in new[] { stale, owner })
            {
                Assert.False(app.Profile!.Paused);
                Assert.Equal("IndexFailed", (await Assert.ThrowsAsync<DriveException>(() =>
                    app.ResumeOnLaunchAsync(default))).Code);
            }
            var oldPlan = await stale.PreviewIndexRepairAsync(Assert.Single(stale.IndexProblems), default);
            var plan = await owner.PreviewIndexRepairAsync(Assert.Single(owner.IndexProblems), default);
            await owner.RestoreIndexAsync(plan, default);
            await using (var tray = new Workspace(location))
            {
                Assert.True(tray.Profile!.Paused);
                await tray.ResumeOnLaunchAsync(default);
                Assert.Null(tray.Session);
            }
            await owner.ResumeAsync(default);
            Assert.Equal("IndexBusy", (await Assert.ThrowsAsync<DriveException>(() =>
                stale.RestoreIndexAsync(oldPlan, default))).Code);
            await using (var saved = new Workspace(location)) Assert.False(saved.Profile!.Paused);

            // After restoring the index, a fresh pause must still permit a
            // safe detach: local bytes stay usable, cloud-only entries go.
            var cloud = owner.LabCloud!;
            var local = Path.Combine(root, "Start here.txt");
            var remoteOnly = Path.Combine(root, "Free space test.bin");
            await owner.Session!.CheckNowAsync(default);
            Assert.Contains(remoteOnly, Directory.GetFiles(root));
            var expected = File.ReadAllText(Path.Combine(cloud, "Start here.txt"));
            Assert.Equal(expected, File.ReadAllText(local));
            Assert.True(RecoveryStore.OnlineOnly(remoteOnly));
            await owner.Session.CheckNowAsync(default);
            await owner.PauseAsync();
            Assert.True(owner.Profile!.CleanPause);
            await owner.DetachAsync();
            Assert.False(DrivePolicy.Registered(root));
            Assert.Equal(expected, File.ReadAllText(local));
            Assert.DoesNotContain(remoteOnly, Directory.GetFiles(root));
            Assert.Equal(4 * 1024 * 1024, new FileInfo(Path.Combine(cloud, "Free space test.bin")).Length);
        }
        finally { if (root != null) DrivePolicy.Unregister(root); }
    }

    [Fact]
    public async Task RepairedCompanionsWaitAcrossHandoffUntilEachIsResumed()
    {
        string location = Path.Combine(home, "Handoff");
        string? main = null;
        string[] roots = [Path.Combine(home, "First"), Path.Combine(home, "Second")];
        try
        {
            await using (var app = new Workspace(location))
            {
                await app.StartLabAsync(false, default);
                main = app.Profile!.Root;
                foreach (string root in roots)
                {
                    Directory.CreateDirectory(root);
                    var review = await app.PreviewFolderAsync(root, default);
                    using (review.Plan) await app.AddFolderAsync(review, default);
                    await app.Companions.Single(f => f.Root == root).Session!.CheckNowAsync(default);
                }
                var databases = app.Companions.Select(f => f.Session!.Options.StateFile).ToArray();
                await app.PauseAsync();
                foreach (string db in databases) File.WriteAllText(db, "broken");
                await Assert.ThrowsAsync<DriveException>(() => app.ResumeAsync(default));
                Assert.Equal(2, app.IndexProblems.Count);
                foreach (var problem in app.IndexProblems)
                    await app.RestoreIndexAsync(await app.PreviewIndexRepairAsync(problem, default), default);
                Assert.NotNull(app.Session);
            }
            await using (var tray = new Workspace(location))
            {
                await tray.ResumeOnLaunchAsync(default);
                Assert.NotNull(tray.Session);
                Assert.All(tray.Companions, f => Assert.Null(f.Session));
                await tray.ResumeCompanionAsync(tray.Companions.Single(f => f.Root == roots[0]), default);
                Assert.Null(tray.Companions.Single(f => f.Root == roots[1]).Session);
            }
            await using var window = new Workspace(location);
            await window.ResumeOnLaunchAsync(default);
            Assert.NotNull(window.Companions.Single(f => f.Root == roots[0]).Session);
            Assert.Null(window.Companions.Single(f => f.Root == roots[1]).Session);
            await window.ResumeAsync(default);
            Assert.All(window.Companions, f => Assert.NotNull(f.Session));
        }
        finally
        {
            foreach (string root in roots) DrivePolicy.Unregister(root);
            if (main != null) DrivePolicy.Unregister(main);
        }
    }

    [Fact]
    public async Task RecoveryReminderDoesNotReplaceNewerConnectionPreferences()
    {
        string location = Path.Combine(home, "Reminder");
        await using var app = new Workspace(location);
        await using var other = new Workspace(location);
        Assert.Equal(0, app.Settings.RecoveryReminderBytes);
        other.SetPreferences("zh-Hans", "dark", true, true);
        app.SetRecoveryReminder(10L << 30);
        other.SetPreferences("en", "light", false, true);
        await using var saved = new Workspace(location);
        Assert.Equal(10L << 30, saved.Settings.RecoveryReminderBytes);
        Assert.Equal("en", saved.Settings.Language);
        Assert.Throws<ArgumentOutOfRangeException>(() => saved.SetRecoveryReminder(-1));
        saved.SetRecoveryReminder(0);
        Assert.False(Directory.Exists(Path.Combine(location, "Recovery")));
    }
}
