using KittyDrive.Sync;
using KittyDrive.Sync.Google;
using KittyDrive.Sync.Host;
using KittyDrive.Sync.Safety;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Tests;

// Opt-in only: exercise an actual, dedicated Google folder. Never use the desktop
// connection or sign in interactively. See docs/kitty-drive.md for preparation.
public sealed class GoogleLiveRenameTests
{
    [SkippableFact]
    public async Task RenameAfterAppliedEditButNotAfterListingAlone()
    {
        var input = Environment.GetEnvironmentVariable("KITTY_LIVE_RENAME_FOLDER");
        Skip.If(string.IsNullOrWhiteSpace(input), "Requires a private Google Drive test folder.");
        var parent = GoogleDrive.ParseId(input!);
        Assert.NotEqual("root", parent);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = timeout.Token;
        var login = new GoogleLogin(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KittyDrive", "LiveTest", "Google"));
        Assert.True(login.Account is { Writable: true });
        await login.ReadCapacityAsync(ct);
        var api = login.Transport();
        const string folderType = "application/vnd.google-apps.folder";
        const string fields = "id,name,mimeType,parents,ownedByMe,shared,trashed";
        var box = await api.GetAsync($"files/{parent}?fields={fields}", ct);
        Assert.True(box.Required("id") == parent && box.Required("name") == "Kitty Drive - Rename QA" &&
            box.Required("mimeType") == folderType &&
            box.Flag("ownedByMe") && !box.Flag("shared") && !box.Flag("trashed"));
        var name = "Rename-" + Guid.NewGuid().ToString("N");
        var child = await api.WriteAsync(HttpMethod.Post, "files?fields=" + fields,
            new { name, mimeType = folderType, parents = new[] { parent } }, ct);
        var folder = GoogleDrive.ParseId(child.Required("id"));
        Assert.True(folder != "root" && folder != parent && child.Required("name") == name &&
            child.Required("mimeType") == folderType && child.GetProperty("parents")[0].GetString() == parent &&
            child.Flag("ownedByMe") && !child.Flag("shared") && !child.Flag("trashed"));
        var query = Uri.EscapeDataString($"'{folder}' in parents and trashed=false");
        var first = await api.GetAsync($"files?q={query}&fields=files(id),nextPageToken,incompleteSearch", ct);
        Assert.True(!first.Flag("incompleteSearch") && first.Optional("nextPageToken") == null &&
            first.GetProperty("files").GetArrayLength() == 0);

        var home = Path.Combine(Environment.GetEnvironmentVariable("KITTY_TEST_HOME") ?? Path.GetTempPath(),
            "GoogleRename", name);
        var root = Directory.CreateDirectory(Path.Combine(home, "Mount")).FullName;
        var options = new SessionOptions(root, "Kitty Drive - Rename QA", Path.Combine(home, "Data"), []);
        var policy = new DrivePolicy([], options.DeleteThreshold);
        using var peer = new GoogleDrive(login, folder, policy, true);
        using var drive = new GoogleDrive(login, folder, policy, true);
        await File.WriteAllTextAsync(Path.Combine(root, "draft.txt"), "first", ct);
        using var plan = await Intake.InspectAsync(root, drive, policy, ct: ct);
        Assert.True(plan.CanAttach && plan.OmittedCount == 0 && Assert.Single(plan.Items).Kind == IntakeKind.Upload);
        var db = new SqliteMetadataStore(options.StateFile);
        var cf = new CloudPlaceholderService();
        var session = await DriveSession.StartAsync(options, drive, plan, ct: ct);
        try
        {
            async Task SyncUntil(Func<bool> ready)
            {
                do
                {
                    await session.CheckNowAsync(ct);
                    Assert.Null(session.CheckError);
                    if (session.CanDetach && ready()) return;
                    await Task.Delay(750, ct);
                } while (!ct.IsCancellationRequested);
                throw new TimeoutException();
            }

            await SyncUntil(() => db.ObjectAt("draft.txt") != null);
            var id = db.ObjectAt("draft.txt");
            Assert.True((await peer.StatAsync("", "draft.txt", new(), ct))?.ObjectId == id);
            var edit = Path.Combine(home, "draft.txt");
            await File.WriteAllTextAsync(edit, "second", ct);
            await peer.UploadFileAsync(peer.RemoteKey, "", edit, ct);
            await SyncUntil(() => db.GetByRemotePath("draft.txt") is { InSync: true, Size: 6 });
            await KittyIntegrationTests.InExplorerAsync(root, """
                if ([IO.File]::ReadAllText('draft.txt') -ne 'second') { throw 'Wrong revision' }
                Rename-Item -LiteralPath 'draft.txt' -NewName 'final.txt'
                """);
            await SyncUntil(() =>
            {
                Assert.False(File.Exists(Path.Combine(root, "draft.txt")), "The client rolled back the rename.");
                return db.ObjectAt("final.txt") == id && !cf.QueryState(Path.Combine(root, "final.txt")).Partial;
            });
            Assert.Null(db.ObjectAt("draft.txt"));
            var renamed = Assert.Single(await peer.ListDirectoryAsync("", "", new(), ct));
            Assert.True(renamed.Name == "final.txt" && renamed.ObjectId == id);
            Assert.Equal("second", await File.ReadAllTextAsync(Path.Combine(root, "final.txt"), ct));
        }
        finally
        {
            await session.DisposeAsync();
            OtherProviders.Check(root, true);
            DrivePolicy.Unregister(root);
        }
        Assert.False(DrivePolicy.Registered(root) || SyncRootRegistrar.IsSyncRoot(root));

        // Read a later edit from Drive without applying it to the stopped client's
        // index. Equal size and timestamp must not let that new content be renamed.
        using var reader = new GoogleDrive(login, folder, policy, true);
        try
        {
            reader.Bind(db);
            var before = await reader.StatAsync("", "final.txt", new(), ct);
            Assert.NotNull(before);
            Assert.True(before.ObjectId == db.ObjectAt("final.txt") && before.Hash == db.GetByRemotePath("final.txt")?.Hash);
            Assert.True((await peer.StatAsync("", "final.txt", new(), ct))?.ObjectId == before.ObjectId);
            var changed = Path.Combine(home, "final.txt");
            await File.WriteAllTextAsync(changed, "third!", ct);
            File.SetLastWriteTimeUtc(changed, before.ModifiedTime!.Value.UtcDateTime);
            await peer.UploadFileAsync(peer.RemoteKey, "", changed, ct);
            var after = Assert.Single(await reader.ListDirectoryAsync("", "", new(), ct));
            Assert.True(after.ObjectId == before.ObjectId && after.Size == before.Size &&
                after.ModifiedTime == before.ModifiedTime && after.Hash != before.Hash);
            var error = await Assert.ThrowsAsync<DriveException>(() =>
                reader.MoveFileAsync("", "final.txt", "unexpected.txt", ct));
            Assert.Equal("Changed", error.Code);
            await reader.StatAsync("", "final.txt", new(), ct);
            var afterStat = await Assert.ThrowsAsync<DriveException>(() =>
                reader.MoveFileAsync("", "final.txt", "unexpected.txt", ct));
            Assert.Equal("Changed", afterStat.Code);
            var last = Assert.Single(await peer.ListDirectoryAsync("", "", new(), ct));
            Assert.True(last.ObjectId == before.ObjectId && last.Name == "final.txt" && last.Hash == after.Hash);

            // Even a byte-for-byte replacement is a different object. A new
            // stat must not rebind the old client's path to the replacement.
            await peer.MoveFileAsync("", "final.txt", "original.txt", ct);
            await peer.UploadFileAsync(peer.RemoteKey, "", changed, ct);
            var replacement = await reader.StatAsync("", "final.txt", new(), ct);
            Assert.NotNull(replacement);
            Assert.True(replacement.ObjectId != before.ObjectId && replacement.Hash == last.Hash);
            var moved = await Assert.ThrowsAsync<DriveException>(() =>
                reader.MoveFileAsync("", "final.txt", "unexpected.txt", ct));
            Assert.Equal("MovedElsewhere", moved.Code);
            var files = await peer.ListDirectoryAsync("", "", new(), ct);
            Assert.True(files.Count == 2 &&
                files.Any(f => f.Name == "original.txt" && f.ObjectId == before.ObjectId) &&
                files.Any(f => f.Name == "final.txt" && f.ObjectId == replacement.ObjectId));
        }
        finally { SqliteMetadataStore.ReleasePool(options.StateFile); }
    }
}
