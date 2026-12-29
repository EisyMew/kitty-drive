using KittyDrive.Sync;
using KittyDrive.Sync.Host;
using KittyDrive.Sync.Safety;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Storage;
using Xunit.Abstractions;

namespace OpenCfDrive.Tests;

public sealed partial class KittyIntegrationTests(ITestOutputHelper output) : IAsyncLifetime
{
    private readonly string home = Path.Combine(Environment.GetEnvironmentVariable("KITTY_TEST_HOME") ?? Path.GetTempPath(),
        "KittyDriveTests", Guid.NewGuid().ToString("N"));
    private string Root => Path.Combine(home, "Mount");
    private string Lab => Path.Combine(home, "Simulator");
    private string Cloud => Path.Combine(Lab, "Cloud");
    private SessionOptions Options => new(Root, "Kitty test " + Path.GetFileName(home)[..6], Path.Combine(home, "Data"), ["Excluded"], 2);
    private readonly DrivePolicy policy = new(["Excluded"], 2);
    private DriveSession? session;
    private readonly List<string> log = [];
    public Task InitializeAsync()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Cloud);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (session != null) await session.DisposeAsync();
        DrivePolicy.Unregister(Root);
        Assert.False(DrivePolicy.Registered(Root));
        if (File.Exists(Options.StateFile)) SqliteMetadataStore.Delete(Options.StateFile);
        if (Path.GetFileName(Path.GetDirectoryName(home)) == "KittyDriveTests" && Guid.TryParseExact(Path.GetFileName(home), "N", out _))
            Directory.Delete(home, true);
    }

    [Fact]
    public async Task EditorReusingOneTemporaryFileSavesEachDocumentWithoutHoldingFakeMoves()
    {
        for (int i = 0; i < 6; ++i) File.WriteAllText(Path.Combine(Root, $"{i}.txt"), "draft");
        await StartAsync();
        await Until(() => Directory.GetFiles(Cloud).Length == 6);
        await UserAction("""
            for ($n = 0; $n -lt 6; $n++) {
                $path = "$n.txt"
                $old = [IO.File]::GetLastWriteTimeUtc($path)
                for ($i=1; $i -le 5; ++$i) {
                    [IO.File]::WriteAllBytes('writing.tmp',[Text.Encoding]::ASCII.GetBytes(('{0}-{1:000}' -f $n, $i)))
                    [IO.File]::SetLastWriteTimeUtc('writing.tmp',$old)
                    [IO.File]::Replace('writing.tmp',$path,[System.Management.Automation.Language.NullString]::Value)
                }
            }
            [IO.File]::WriteAllText('5.txt~RF1234.TMP', 'keep')
            """);
        var db = new SqliteMetadataStore(Options.StateFile);
        await Until(() => db.GetPendingChanges().Count == 0 && session!.Policy.Waiting.Length == 0 &&
            File.Exists(Path.Combine(Cloud, "5.txt~RF1234.TMP")) &&
            Enumerable.Range(0, 6).All(i => File.ReadAllText(Path.Combine(Cloud, $"{i}.txt")) == $"{i}-005"));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(Cloud, "5.txt~RF1234.TMP")));
        Assert.Equal(7, Directory.GetFiles(Cloud).Length);
        Assert.Equal(7, Directory.GetFiles(Root).Length);
        Assert.Empty(session!.Policy.Waiting);
    }

    [Fact]
    public async Task EditorReplacementWithSameSizeAndTimeUploadsOnlyTheNewDocument()
    {
        for (int i = 0; i < 48; ++i) File.WriteAllText(Path.Combine(Root, $"{i}.txt"), "draft");
        await StartAsync();
        await Until(() => Directory.GetFiles(Cloud).Length == 48);
        var original = File.GetLastWriteTimeUtc(Path.Combine(Root, "0.txt"));
        await UserAction("""
            $old = [IO.File]::GetLastWriteTimeUtc('0.txt')
            for ($i=1; $i -le 20; ++$i) {
                [IO.File]::WriteAllBytes('writing.tmp',[Text.Encoding]::ASCII.GetBytes(('v{0:0000}' -f $i)))
                [IO.File]::SetLastWriteTimeUtc('writing.tmp',$old)
                [IO.File]::Replace('writing.tmp','0.txt',[System.Management.Automation.Language.NullString]::Value)
            }
            """);
        Assert.Equal(original, File.GetLastWriteTimeUtc(Path.Combine(Root, "0.txt")));
        await Sync();
        var db = new SqliteMetadataStore(Options.StateFile);
        await Until(() => File.ReadAllText(Path.Combine(Cloud, "0.txt")) == "v0020");
        await Sync();
        try { await Until(() => db.GetPendingChanges().Count == 0 && session!.Policy.Waiting.Length == 0); }
        catch
        {
            foreach (var row in db.GetPendingChanges()) output.WriteLine($"left {row.Kind} {row.RemotePath} {Path.GetFileName(row.LocalPath)} -> {Path.GetFileName(row.NewLocalPath)} id={row.FileId}");
            foreach (var hold in session!.Policy.Waiting) output.WriteLine($"hold {hold.Scope} {string.Join(",",hold.Paths)}");
            throw;
        }
        Assert.Empty(session!.Policy.Waiting);
        Assert.Equal(48, Directory.GetFiles(Cloud).Length);
        Assert.Equal(48, Directory.GetFiles(Root).Length);
        Assert.Equal("v0020", File.ReadAllText(Path.Combine(Root, "0.txt")));
    }

    [Fact]
    public async Task SafetyBatchRequiresUnchangedVersionsAndSingleUseConsent()
    {
        var paths = Enumerable.Range(0, 32).Select(i => Path.Combine(Root, $"音乐 {i}.txt")).ToArray();
        foreach (var path in paths) File.WriteAllText(path, "original");
        Assert.True(policy.CanSendBatch([], [], paths.Take(31)));
        Assert.True(policy.CanSendBatch([], [], paths.Take(31)));
        Assert.False(policy.CanSendBatch([], [], paths.TakeLast(1)));
        var batch = Assert.Single(policy.Waiting);
        Assert.True(batch.Overwrites);
        Assert.True(policy.Approve(await policy.ReviewAsync(batch)));
        var time = File.GetLastWriteTimeUtc(paths[^1]);
        await Task.Delay(20);
        File.WriteAllText(paths[^1], "modified");
        File.SetLastWriteTimeUtc(paths[^1], time);
        Assert.False(policy.CanSendBatch([], [], paths.TakeLast(1)));
        Assert.False(policy.Approve(batch.Key));
        Assert.True(policy.Approve(Assert.Single(policy.Waiting).Key));
        Assert.True(policy.CanSendBatch([], [], paths.TakeLast(1)));
        Assert.False(policy.CanSendBatch([], [], paths));
    }

    [Fact]
    public void SafetyRestoreVerifiesDataAndNeverReplacesFiles()
    {
        var dir = Path.Combine(home, "History");
        var store = new RecoveryStore(dir);
        string source = Path.Combine(Root, "曲目 01.mp3");
        File.WriteAllText(source, "first");
        store.SaveFile(source, CopyKind.Replaced);
        store.SaveFile(source, CopyKind.Replaced);
        var item = Assert.Single(store.List(filter: "曲目"));
        File.WriteAllText(source, "second");
        store.SaveFile(source, CopyKind.Revision);
        Assert.Equal(2, store.List().Count);
        Assert.Equal("first", File.ReadAllText(store.Restore(item, Root)));
        Assert.Equal("second", File.ReadAllText(source));
        Assert.ThrowsAny<IOException>(() => store.Restore(item, Root));
        File.WriteAllText(Path.Combine(dir, item.Digest + ".bin"), "wrong");
        Assert.Equal("RecoveryCorrupt", Assert.Throws<DriveException>(() => store.Restore(item, Root)).Code);
        Assert.Empty(Directory.GetFiles(Root, "*.part"));
        Assert.Empty(store.List(kind: CopyKind.Unsent));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconnectWithReplaceFileNotificationsRecoversTheLatestVersion(bool edited)
    {
        const string name = "draft.txt";
        var target = Path.Combine(Root, name);
        var other = Path.Combine(Root, "other.txt");
        File.WriteAllText(target, "v0260");
        File.WriteAllText(other, "other");
        await StartAsync();
        await Until(() => Directory.GetFiles(Cloud).Length == 2);
        await Sync();
        await session!.DisposeAsync();
        session = null;
        DrivePolicy.Unregister(Root);
        var db = new SqliteMetadataStore(Options.StateFile);
        var time = File.GetLastWriteTimeUtc(target);
        if (edited)
        {
            var input = Path.Combine(Root, "writing.tmp");
            File.WriteAllText(input, "v0900");
            File.SetLastWriteTimeUtc(input, time);
            File.Replace(input, target, null);
            db.AddPendingChange(PendingChangeKind.Rename, "writing.tmp", input, target);
        }
        // One orphan and twelve completed moves. Deletion of the scratch
        // can be observed before the document is moved into it.
        for (int i = 0; i < 13; ++i)
        {
            string backup = name + $"~RF{i:x7}.TMP";
            string path = Path.Combine(Root, backup);
            db.AddPendingChange(PendingChangeKind.Delete, backup, path);
            if (i > 0) db.AddPendingChange(PendingChangeKind.Rename, name, target, path);
        }
        Assert.Equal(edited ? 26 : 25, db.GetPendingChanges().Count);
        lock (log) log.Clear();
        policy.Register(Root, Guid.NewGuid(), Guid.NewGuid(), Options.Label);
        await StartAsync(reopen: true);
        await Until(() => db.GetPendingChanges().Count == 0 && session!.Policy.Waiting.Length == 0);
        await Sync();
        Assert.Empty(session!.RecentErrors);
        foreach (var folder in new[] { Root, Cloud })
        {
            Assert.Equal(2, Directory.GetFiles(folder).Length);
            Assert.Equal(edited ? "v0900" : "v0260", File.ReadAllText(Path.Combine(folder, name)));
            Assert.Equal("other", File.ReadAllText(Path.Combine(folder, "other.txt")));
        }
        lock (log)
        {
            Assert.DoesNotContain(log, entry => entry.StartsWith("Deleted remote ", StringComparison.Ordinal));
            Assert.Equal(edited ? 1 : 0, log.Count(entry => entry.StartsWith("Uploaded 'draft.txt'", StringComparison.Ordinal)));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(32)]
    public async Task ReattachedPlainFilesOnlyCountRealEditsTowardsTheOverwriteLimit(int edits)
    {
        var names = Enumerable.Range(0, 48).Select(i => $"note-{i}.txt").ToArray();
        foreach (var name in names) File.WriteAllText(Path.Combine(Root, name), "old");
        await StartAsync();
        await Until(() => Directory.GetFiles(Cloud).Length == names.Length);
        await Sync();
        await session!.DisposeAsync();
        session = null;
        DrivePolicy.Unregister(Root);
        foreach (var name in names.Take(edits))
        {
            var path = Path.Combine(Root, name);
            var before = LocalFileVersion.At(path)!.Value;
            File.WriteAllText(path, "new");
            File.SetLastWriteTimeUtc(path, before.WriteUtc);
            Assert.Equal(before, LocalFileVersion.At(path));
        }
        policy.Register(Root, Guid.NewGuid(), Guid.NewGuid(), Options.Label);
        await StartAsync(reopen: true);
        if (edits == 32)
        {
            await Until(() => session!.Policy.Waiting.Length > 0);
            var held = Assert.Single(session!.Policy.Waiting);
            Assert.True(held.Overwrites);
            Assert.Equal(names.Take(edits).Order(), held.Paths.Order());
        }
        else
        {
            await Until(() => File.ReadAllText(Path.Combine(Cloud, names[0])) == "new");
            Assert.Empty(session!.Policy.Waiting);
        }
        var cf = new CloudPlaceholderService();
        foreach (var name in names.Skip(edits))
            Assert.True(cf.QueryState(Path.Combine(Root, name)).InSync);
        foreach (var name in names)
        {
            Assert.Equal(edits == 1 && name == names[0] ? "new" : "old", File.ReadAllText(Path.Combine(Cloud, name)));
            Assert.Equal(names.Take(edits).Contains(name) ? "new" : "old", File.ReadAllText(Path.Combine(Root, name)));
        }
    }

    [Fact]
    public async Task LargeLabCopyLetsAnEditorSaveAndNeverPublishesMixedBlocks()
    {
        var store = new RecoveryStore(Path.Combine(home, "History"));
        using var backend = new LabBackend(Lab, policy) { Recovery = store };
        var path = Path.Combine(Root, "editing.bin");
        var target = Path.Combine(Cloud, "editing.bin");
        var scratch = Path.Combine(Lab, "Partial");
        using (var f = File.Create(path)) f.SetLength(48 * 1024 * 1024);
        var original = File.GetLastWriteTimeUtc(path);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var transfer = backend.UploadFileAsync("", "", path, stop.Token);
        try
        {
            while (!transfer.IsCompleted && !Directory.EnumerateFiles(scratch).Any(p => new FileInfo(p).Length > 0))
                await Task.Delay(1, stop.Token);
            Assert.False(transfer.IsCompleted);
            // The first block has already been copied. An exclusive writer
            // must be able to save between blocks, even on a saturated disk.
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using var editor = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.None);
                    editor.WriteByte(42);
                    break;
                }
                catch (IOException) when (attempt < 100 && !transfer.IsCompleted) { await Task.Delay(1, stop.Token); }
            }
            File.SetLastWriteTimeUtc(path, original);
            await Assert.ThrowsAnyAsync<IOException>(() => transfer);
            Assert.False(File.Exists(target));
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            Assert.Empty(store.List(kind: CopyKind.Unsent));
            await backend.UploadFileAsync("", "", path, stop.Token);
            Assert.Equal(new FileInfo(path).Length, new FileInfo(target).Length);
            using var copy = File.OpenRead(target);
            Assert.Equal(42, copy.ReadByte());
        }
        finally
        {
            stop.Cancel();
            try { await transfer; }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task LargeLabFailureRecoversOnlyACompleteImage()
    {
        var store = new RecoveryStore(Path.Combine(home, "History"));
        using var backend = new LabBackend(Lab, policy) { Recovery = store };
        var path = Path.Combine(Root, "busy.bin");
        using (var f = File.Create(path)) { f.SetLength(5 * 1024 * 1024); f.WriteByte(81); }
        Directory.CreateDirectory(Path.Combine(Cloud, "busy.bin"));
        await Assert.ThrowsAnyAsync<IOException>(() => backend.UploadFileAsync("", "", path));
        File.WriteAllText(path, "new");
        var record = Assert.Single(store.List(kind: CopyKind.Unsent));
        using var restored = File.OpenRead(store.Restore(record, Root));
        Assert.Equal(5 * 1024 * 1024, restored.Length);
        Assert.Equal(81, restored.ReadByte());
    }

    [Fact]
    public async Task SafetyFailedUploadPreservesExactBytes()
    {
        var store = new RecoveryStore(Path.Combine(home, "History"));
        using var backend = new LabBackend(Lab, policy) { Recovery = store };
        var path = Path.Combine(Root, "busy.txt");
        File.WriteAllText(path, "unsent");
        Directory.CreateDirectory(Path.Combine(Cloud, "busy.txt"));
        await Assert.ThrowsAnyAsync<IOException>(() => backend.UploadFileAsync("", "", path));
        File.WriteAllText(path, "replacement");
        Assert.Equal("unsent", File.ReadAllText(store.Restore(Assert.Single(store.List(kind: CopyKind.Unsent)), Root)));
    }

    [Fact]
    public async Task SafetyChecksRealBytesWithoutHydratingAndRecoversServerDeletes()
    {
        var file = Path.Combine(Root, "music.txt");
        File.WriteAllText(Path.Combine(Cloud, "music.txt"), "original");
        File.WriteAllText(Path.Combine(Cloud, "online.txt"), "remote");
        await StartAsync();
        await UserAction("[void][IO.File]::ReadAllBytes('music.txt')");
        await Until(() => !new CloudPlaceholderService().QueryState(file).Partial);
        using var remote = new LabBackend(Lab, policy);
        var report = new SafetyReport();
        await Workspace.InspectRootAsync(session!, remote, report, default);
        Assert.Equal(1, report.Match);
        Assert.Equal(1, report.Online);
        Assert.True(new CloudPlaceholderService().QueryState(Path.Combine(Root, "online.txt")).Partial);
        var recovery = session!.Policy.Recovery!;
        File.Delete(Path.Combine(Cloud, "music.txt"));
        File.Delete(Path.Combine(Cloud, "online.txt"));
        await Until(() => session.Policy.Waiting.Length > 0);
        Assert.True(session.Policy.Approve(Assert.Single(session.Policy.Waiting).Key));
        await Until(() => !File.Exists(file));
        Assert.Equal("original", File.ReadAllText(recovery.Restore(Assert.Single(recovery.List(kind: CopyKind.Deleted)), Directory.CreateDirectory(Path.Combine(home, "Export")).FullName)));
    }

    [Fact]
    public async Task SafetySavesBeforeRemoteReplacement()
    {
        string remote = Path.Combine(Cloud, "sample.txt");
        File.WriteAllText(remote, "before");
        await StartAsync();
        await UserAction("[void][IO.File]::ReadAllBytes('sample.txt')");
        File.WriteAllText(remote, "after a change");
        var store = session!.Policy.Recovery!;
        await Until(() => store.List(kind: CopyKind.Replaced).Count != 0);
        var target = Directory.CreateDirectory(Path.Combine(home, "Restore")).FullName;
        Assert.Equal("before", File.ReadAllText(store.Restore(Assert.Single(store.List()), target)));
        await UserAction("[void][IO.File]::ReadAllBytes('sample.txt')");
        Assert.Equal("after a change", File.ReadAllText(Path.Combine(Root, "sample.txt")));
    }

    [Fact]
    public void SafetyLocalAuditFindsUntrackedFilesWithoutEnteringProtectedTrees()
    {
        var db = new SqliteMetadataStore(Options.StateFile);
        db.Initialize();
        var album = Directory.CreateDirectory(Path.Combine(Root, "Album")).FullName;
        var known = Path.Combine(album, "known.txt");
        File.WriteAllText(known, "tracked");
        db.UpsertFile("album/", album, "dir", 1, false, true, 0, null);
        db.UpsertFile("album/known.txt", known, "file", 2, false, false, 7, null);
        foreach (var name in new[] { "Excluded", ".tmp.driveupload", "Private", "New" })
        {
            var dir = Directory.CreateDirectory(Path.Combine(Root, name));
            File.WriteAllText(Path.Combine(dir.FullName, "draft.txt"), "new");
        }
        File.WriteAllText(Path.Combine(Root, "Private", "vault.cryptomator"), "");
        var extra = Path.Combine(album, "edit.txt");
        using var held = File.Create(extra);
        var report = new SafetyReport();
        Workspace.InspectLocalIndex(Root, policy, db, report, default);
        Assert.Equal(2, report.Untracked);
        Assert.Equal(0, report.UnreadableFolders);
        Assert.Contains(("AuditUntracked", extra), report.Examples);
        Assert.Contains(("AuditUntracked", Path.Combine(Root, "New", "draft.txt")), report.Examples);
        Assert.Null(db.GetByLocalPath(extra));
        Assert.Throws<OperationCanceledException>(() =>
            Workspace.InspectLocalIndex(Root, policy, db, report, new CancellationToken(true)));
        Directory.Delete(Path.Combine(Root, "New"), true);
        Workspace.InspectLocalIndex(Path.Combine(Root, "New"), policy, db, report, default);
        Assert.Equal(1, report.UnreadableFolders);
    }

    [Fact]
    public async Task SafetyBulkEditsHeldAcrossRestartAndExportableWhileWaiting()
    {
        var names = Enumerable.Range(0, 33).Select(i => $"song {i}.txt").ToArray();
        foreach (var name in names) File.WriteAllText(Path.Combine(Root, name), name);
        await StartAsync();
        await Until(() => names.All(n => File.Exists(Path.Combine(Cloud, n)) &&
            new CloudPlaceholderService().QueryState(Path.Combine(Root, n)).InSync));
        Assert.Empty(session!.Policy.Waiting);
        await session.DisposeAsync();
        session = null;
        foreach (var name in names) File.WriteAllText(Path.Combine(Root, name), "new " + name);
        await StartAsync(reopen: true);
        await Until(() => session!.Policy.Waiting.Any(x => x.Overwrites));
        Assert.All(names, n => Assert.Equal(n, File.ReadAllText(Path.Combine(Cloud, n))));
        Assert.Equal(names.Length, Workspace.ProtectQueue(session!, default));
        var store = session!.Policy.Recovery!;
        Assert.Equal(names.Length, store.List(kind: CopyKind.Unsent).Count);
        var report = new SafetyReport();
        using var reader = new LabBackend(Lab, policy);
        await Workspace.InspectRootAsync(session, reader, report, default);
        Assert.Equal(names.Length, report.Different);
        await session.DisposeAsync();
        session = null;
        await StartAsync(reopen: true);
        await Until(() => session!.Policy.Waiting.Any(x => x.Overwrites));
        var held = Assert.Single(session!.Policy.Waiting);
        Assert.True(session.Policy.Approve(await session.Policy.ReviewAsync(held)));
        await Sync();
        await Until(() => names.All(n => File.ReadAllText(Path.Combine(Cloud, n)) == "new " + n));
        Assert.Equal(names.Length, store.List(kind: CopyKind.Revision).Count);
        Assert.Equal(names.Length, Directory.GetFiles(Path.Combine(home, "Data", "Recovery"), "*.bin").Length);
        var page = store.List();
        Assert.Equal(51, page.Count);
        Assert.Equal(16, store.List(page[49].Id).Count);
    }

    [Fact]
    public async Task SafetyFolderRemovalKeepsLocalBytesAndSkipsPlaceholders()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Cloud, "album")).FullName;
        File.WriteAllText(Path.Combine(dir, "heard.txt"), "heard");
        File.WriteAllText(Path.Combine(dir, "online.txt"), "online");
        await StartAsync();
        await UserAction(@"Get-ChildItem -LiteralPath album | Out-Null; [void][IO.File]::ReadAllBytes('album\heard.txt')");
        Directory.Move(dir, Path.Combine(Lab, "Removed"));
        await Until(() => session!.Policy.Waiting.Any(x => x.Paths.Contains("album/")));
        var rules = session!.Policy;
        Assert.True(rules.Approve(await rules.ReviewAsync(Assert.Single(rules.Waiting))));
        await Until(() => !Directory.Exists(Path.Combine(Root, "album")));
        var copy = Assert.Single(rules.Recovery!.List());
        Assert.Equal("heard.txt", Path.GetFileName(copy.Original));
        Assert.Equal(CopyKind.Deleted, copy.Kind);
    }

    [Fact]
    public async Task SafetyRecoveryWriteFailureStopsRemoval()
    {
        foreach (string name in new[] { "a.txt", "b.txt" }) File.WriteAllText(Path.Combine(Cloud, name), name);
        await StartAsync();
        await UserAction("[void][IO.File]::ReadAllBytes('a.txt'); [void][IO.File]::ReadAllBytes('b.txt')");
        File.WriteAllText(Path.Combine(Options.DataDirectory, "Recovery"), "blocked");
        foreach (string name in new[] { "a.txt", "b.txt" }) File.Move(Path.Combine(Cloud, name), Path.Combine(Lab, name));
        await Until(() => session!.Policy.Waiting.Length > 0);
        var rules = session!.Policy;
        Assert.True(rules.Approve(Assert.Single(rules.Waiting).Key));
        await Sync();
        foreach (string name in new[] { "a.txt", "b.txt" }) Assert.Equal(name, File.ReadAllText(Path.Combine(Root, name)));
    }

    [Fact]
    public void ProviderBoundariesAndReadBudgets()
    {
        var other = Path.Combine(home, "OneDrive");
        Assert.True(OtherProviders.Overlaps(other, other.ToUpperInvariant()));
        Assert.True(OtherProviders.Overlaps(Path.Combine(other, "Music"), other));
        Assert.True(OtherProviders.Overlaps(home, other));
        Assert.False(OtherProviders.Overlaps(other + "2", other));
        Assert.True(policy.Excluded("abc/.Dropbox.Cache/a"));
        Assert.True(policy.Excluded(".stfolder/marker"));
        Assert.False(policy.Excluded("OneDrive Music/album.flac"));
        Assert.Equal(0, BackgroundIo.ReadDelay(35));
        Assert.Equal(3, BackgroundIo.ReadDelay(5));
        Assert.Equal(8, BackgroundIo.ReadDelay(0));
        Assert.Equal(68, BackgroundIo.ReadDelay(12, true));
        Assert.Equal(0, BackgroundIo.ReadDelay(140, true));
    }

    [Fact]
    public async Task DoesNotAdoptParentOrChildOfAnotherRoot()
    {
        await StartAsync();
        Assert.Equal("ForeignRoot", Assert.Throws<DriveException>(() => Intake.RootPath(home)).Code);
        Assert.Equal("ForeignRoot", Assert.Throws<DriveException>(() => Intake.RootPath(Path.Combine(Root, "Music"))).Code);
        Assert.True(DrivePolicy.Registered(Root));
    }

    [Fact]
    public async Task MarkerStopsOnlyTheAffectedSessionWithoutDeletingFiles()
    {
        await StartAsync();
        var marker = Directory.CreateDirectory(Path.Combine(Root, ".dropbox.cache"));
        await session!.CheckNowAsync(default);
        Assert.Equal("ProviderMarker", session.CheckError);
        Assert.True(DrivePolicy.Registered(Root));
        Assert.True(marker.Exists);
        Assert.False(Directory.Exists(Path.Combine(Cloud, marker.Name)));
        Assert.Equal("ProviderMarker", Assert.Throws<DriveException>(() => OtherProviders.Check(Root, true)).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OfflineTruncateThenRenamePreservesIdentityAndLatestBytes(bool restoreTimestamp)
    {
        var old = Path.Combine(Root, "doc.txt");
        var next = Path.Combine(Root, "doc renamed.txt");
        File.WriteAllText(old, "v1 original");
        await StartAsync();
        var cf = new CloudPlaceholderService();
        await Until(() => File.Exists(Path.Combine(Cloud, "doc.txt")) && cf.QueryState(old).InSync);
        var id = LocalFileVersion.At(old)!.Value.FileId;
        var originalRow = new SqliteMetadataStore(Options.StateFile).GetByRemotePath("doc.txt");
        Assert.Equal(id, originalRow?.FileId);
        var stamp = File.GetLastWriteTimeUtc(old);
        var updated = restoreTimestamp ? "v2 modified" : "v2 saved while paused";
        await session!.DisposeAsync();
        File.WriteAllText(old, updated);
        if (restoreTimestamp) File.SetLastWriteTimeUtc(old, stamp);
        await UserAction("Rename-Item -LiteralPath 'doc.txt' -NewName 'doc renamed.txt'");
        await StartAsync(reopen: true);
        Assert.Equal(id, LocalFileVersion.At(next)!.Value.FileId);
        var remote = Path.Combine(Cloud, Path.GetFileName(next));
        await Until(() => File.Exists(remote) && File.ReadAllText(remote) == updated);
        await Sync();
        Assert.False(File.Exists(Path.Combine(Cloud, "doc.txt")));
        Assert.False(File.Exists(old));
        Assert.Equal(updated, File.ReadAllText(next));
        Assert.Empty(session.Policy.Waiting);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, "École 中文.TXT", "école 中文.txt")]
    [InlineData(true, "École 中文.TXT", "école 中文.txt")]
    public async Task OfflineCaseOnlyRenameHasNoPhantomDeletion(bool edit,
        string before = "Mixed Case.TXT", string after = "mixed case.txt")
    {
        var old = Path.Combine(Root, before);
        File.WriteAllText(old, "before");
        await StartAsync();
        var cf = new CloudPlaceholderService();
        await Until(() => File.Exists(Path.Combine(Cloud, before)) && cf.QueryState(old).InSync);
        await session!.DisposeAsync();
        if (edit) File.WriteAllText(old, "updated");
        File.Move(old, Path.Combine(Root, after));
        await StartAsync(reopen: true);
        for (int i = 0; i < 3; i++) await Sync();
        Assert.Empty(session!.Policy.Waiting);
        Assert.Equal(after, Path.GetFileName(Assert.Single(Directory.GetFiles(Cloud, "*.txt"))));
        Assert.Equal(after, cf.ServerPathOf(Path.Combine(Root, after)));
        Assert.Equal(edit ? "updated" : "before", File.ReadAllText(Path.Combine(Cloud, after)));
        Assert.True(session.Policy.CanHandOff);
        await session.DisposeAsync();
        await StartAsync(reopen: true);
        await Sync();
        Assert.Empty(session!.Policy.Waiting);
        Assert.Equal(after, cf.ServerPathOf(Path.Combine(Root, after)));
    }

    [Theory]
    [InlineData("École 中文.TXT", "école 中文.txt")]
    [InlineData("Mixed Case.TXT", "mixed case.txt")]
    public async Task OnlineCaseEditKeepsLatestBytes(string before, string after)
    {
        var old = Path.Combine(Root, before);
        File.WriteAllText(old, "original");
        await StartAsync();
        var cf = new CloudPlaceholderService();
        await Until(() => File.Exists(Path.Combine(Cloud, before)) && cf.QueryState(old).InSync);
        await UserAction($"[IO.File]::WriteAllText((Join-Path (Get-Location) '{before}'),'updated!'); Rename-Item -LiteralPath '{before}' -NewName '{after}'");
        await Task.Delay(1600);
        await Sync();
        await Sync();
        lock (log) foreach (var line in log.TakeLast(24)) output.WriteLine(line);
        foreach (var folder in new[] { Root, Cloud })
        {
            output.WriteLine(Path.GetFileName(folder) + " " + string.Join(",", Directory.GetFiles(folder).Select(Path.GetFileName)));
            Assert.Equal("updated!", File.ReadAllText(Path.Combine(folder, after)));
            Assert.Equal(after, Path.GetFileName(Assert.Single(Directory.GetFiles(folder, "*.txt"))));
        }
        Assert.Empty(session!.Policy.Waiting);
        Assert.Equal(0, session.Engine.Activity.Conflicts);
    }

    [Fact]
    public async Task OfflineCopyDoesNotMoveTheOriginal()
    {
        var old = Path.Combine(Root, "original.txt");
        File.WriteAllText(old, "same bytes");
        await StartAsync();
        await Until(() => File.Exists(Path.Combine(Cloud, "original.txt")));
        // Populate the parent before disconnecting. An uncached directory may
        // otherwise require its provider merely to resolve a new child name.
        await UserAction("Get-ChildItem -Force | Out-Null");
        await Sync();
        await session!.DisposeAsync();
        await UserAction("[IO.File]::WriteAllText('copy.txt','same bytes')");
        await StartAsync(reopen: true);
        await Until(() => File.Exists(Path.Combine(Cloud, "copy.txt")));
        Assert.Equal("same bytes", File.ReadAllText(Path.Combine(Cloud, "original.txt")));
        Assert.Equal("same bytes", File.ReadAllText(Path.Combine(Cloud, "copy.txt")));
        Assert.Empty(session.Policy.Waiting);
    }

    [Theory]
    [InlineData("album")]
    [InlineData("album/disc")]
    public async Task RemoteFolderDeletionRecoversOnlyEditedFile(string parent)
    {
        var remote = Path.Combine(Cloud, parent, "a.txt");
        var local = Path.Combine(Root, parent, "a.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(remote)!);
        File.WriteAllText(remote, "base");
        File.WriteAllText(Path.Combine(Cloud, parent, "b.txt"), "unchanged");
        await StartAsync();
        await Until(() => Directory.Exists(Path.Combine(Root, "album")));
        await UserAction($"[void][IO.File]::ReadAllBytes('{parent}/a.txt')");
        File.WriteAllText(local, "unsent edit");
        Directory.Delete(Path.Combine(Cloud, "album"), recursive: true);
        await Sync();
        await Until(() => File.Exists(remote) && File.ReadAllText(remote) == "unsent edit");
        await session!.DisposeAsync();
        await StartAsync(reopen: true);
        await Sync();
        Assert.Equal("unsent edit", File.ReadAllText(local));
        Assert.Equal("unsent edit", File.ReadAllText(remote));
        Assert.False(File.Exists(Path.Combine(Cloud, parent, "b.txt")));
        Assert.Equal(0, session.Engine.Activity.Failing);
    }

    [Theory]
    [InlineData(ConnectionKind.OriginalFolder)]
    [InlineData(ConnectionKind.DedicatedDrive)]
    public async Task DashboardStatusIncludesPendingCompanionAndClearsAfterRecovery(ConnectionKind kind)
    {
        await StartAsync();
        var folder = new PlaygroundFolder(Root, home, kind) { Session = session };
        Assert.False(session!.Policy.CanApplyDeletes(true, ["one.txt", "two.txt"], ""));
        Assert.Equal("ReviewNeeded", DashboardStatus.Overall("Ready", [folder]));
        Assert.Equal("ReviewNeeded", DashboardStatus.Overall("Syncing", [folder]));
        Assert.Equal("Ready", DashboardStatus.Overall("Ready", []));
        Assert.True(session.Policy.CanApplyDeletes(true, [], ""));
        Assert.NotEqual("ReviewNeeded", DashboardStatus.Overall("Ready", [folder]));
        folder.Session = null;
        Assert.Equal("NeedsHelp", DashboardStatus.Overall("Ready", [folder]));
        Assert.Equal("Paused", DashboardStatus.Overall("Paused", [folder]));
    }

    private async Task StartAsync(bool reopen = false)
    {
        var backend = new LabBackend(Lab, policy);
        var plan = reopen ? null : await Intake.InspectAsync(Root, backend, policy);
        session = await DriveSession.StartAsync(Options, backend, plan, m =>
        {
            lock (log)
            {
                if (log.Count >= 160) log.RemoveAt(0);
                log.Add(m);
            }
        });
        await Sync();
    }

    // The provider's own I/O never triggers Windows Cloud Files callbacks.
    // Execute Explorer-equivalent actions in a separate, non-interactive process.
    private Task UserAction(string operation) => InExplorerAsync(Root, operation);

    private Task MenuAction(string pattern) => InExplorerAsync(Root, $$"""
        $item=(New-Object -ComObject Shell.Application).Namespace((Get-Location).Path).ParseName('sample.bin')
        $verb=$item.Verbs() | Where-Object { ($_.Name -replace '&','') -match '{{pattern}}' } | Select-Object -First 1
        if(!$verb){throw 'Shell verb missing'}
        $verb.DoIt() | Out-Null
        [Console]::Out.WriteLine('Shell verb returned')
        [Console]::Out.Flush()
        """, message => output.WriteLine(message));

    internal static async Task InExplorerAsync(string folder, string operation, Action<string>? menuLog = null)
    {
        var start = new System.Diagnostics.ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment["KITTY_SHELL_ID"] = DrivePolicy.ShellId(folder);
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", "$ErrorActionPreference='Stop'; " + operation })
            start.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(start)!;
        // A third-party extension can block menu enumeration for a minute,
        // or hang on process shutdown after the native command has returned.
        // Require the actual command to return and verify the file independently.
        var errors = process.StandardError.ReadToEndAsync();
        var exited = process.WaitForExitAsync();
        bool returned = false;
        try
        {
            if (menuLog != null)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(90));
                if (line != "Shell verb returned")
                    throw new InvalidOperationException("Shell verb did not return: " +
                        (line ?? await errors.WaitAsync(TimeSpan.FromSeconds(5))));
                returned = true;
                menuLog($"Shell verb returned after {watch.Elapsed.TotalSeconds:F2} s.");
            }
            var remaining = process.StandardOutput.ReadToEndAsync();
            await exited.WaitAsync(TimeSpan.FromSeconds(returned ? 5 : 40));
            await remaining;
            Assert.True(process.ExitCode == 0, await errors);
        }
        catch (TimeoutException) when (returned)
        {
            // The helper is private to this test. Never terminate Explorer.
            menuLog!("Shell extension cleanup stalled after the command returned. Closing the test helper.");
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            await exited.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private async Task Sync()
    {
        await session!.Engine.SyncNowAsync().WaitAsync(TimeSpan.FromSeconds(30));
    }

    private async Task Until(Func<bool> condition)
    {
        for (int i = 0; i < 16; i++)
        {
            if (condition()) return;
            await Task.Delay(280);
            await Sync();
        }
        lock (log) foreach (var line in log.TakeLast(30)) output.WriteLine(line);
        Assert.True(condition(), "Timed out waiting for sync");
    }

    [Fact]
    public void PressureUsesBothThroughputAndResponseTime()
    {
        Assert.False(BackgroundIo.Contended(5_000_000, 0.003));
        Assert.True(BackgroundIo.Contended(700_000_000, 0.002));
        Assert.True(BackgroundIo.Contended(2_000_000, 0.030));
    }

    [Fact]
    public async Task OfflineSmallEditsAreDiscoveredOnRestart()
    {
        var directory = Path.Combine(Root, "测试 目录");
        var remote = Path.Combine(Cloud, "测试 目录");
        Directory.CreateDirectory(directory);
        Directory.CreateDirectory(remote);
        for (int i = 0; i < 32; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, $"{i}.txt"), "base");
            await File.WriteAllTextAsync(Path.Combine(remote, $"{i}.txt"), "base");
        }
        await StartAsync();
        await session!.DisposeAsync();
        session = null;
        for (int i = 0; i < 32; i += 2)
            await File.WriteAllTextAsync(Path.Combine(directory, $"{i}.txt"), "edit");
        await StartAsync(true);
        await Until(() => Enumerable.Range(0, 32).All(i =>
            File.ReadAllText(Path.Combine(remote, $"{i}.txt")) == (i % 2 == 0 ? "edit" : "base")));
        Assert.Empty(session!.Policy.Waiting);
    }

    [Fact]
    public async Task InvalidRenameDoesNotDeleteOrBlockAdjacentTransfers()
    {
        var normal = Path.Combine(Cloud, "original.txt");
        var malformed = @"\\?\" + normal + ".";
        await File.WriteAllTextAsync(normal, "safe");
        await File.WriteAllTextAsync(Path.Combine(Root, "original.txt"), "safe");
        await StartAsync();
        File.Move(@"\\?\" + normal, malformed);
        try
        {
            await Sync();
            var backend = Assert.IsType<LabBackend>(session!.Backend);
            if (backend.OmittedCount != 1)
            {
                output.WriteLine("names " + string.Join(",", new DirectoryInfo(Cloud).GetFileSystemInfos().Select(f => "[" + f.Name + "]")));
                lock(log) foreach(var line in log.TakeLast(20)) output.WriteLine(line);
                var rows = await backend.ListDirectoryAsync("", "", new());
                output.WriteLine($"direct valid={rows.Count} omitted={backend.OmittedCount}");
                Assert.Fail("Missed invalid rename");
            }
            Assert.Equal("safe", await File.ReadAllTextAsync(Path.Combine(Root, "original.txt")));
            Assert.Empty(session.Policy.Waiting);
            await File.WriteAllTextAsync(Path.Combine(Cloud, "download.txt"), "from cloud");
            await File.WriteAllTextAsync(Path.Combine(Root, "upload.txt"), "from local");
            await Until(() => File.Exists(Path.Combine(Cloud, "upload.txt")) &&
                              File.Exists(Path.Combine(Root, "download.txt")));
            Assert.Equal("from local", await File.ReadAllTextAsync(Path.Combine(Cloud, "upload.txt")));
            await UserAction("if ([IO.File]::ReadAllText((Join-Path $pwd 'download.txt')) -ne 'from cloud') {throw 'contents'}");
            Assert.Empty(session.Policy.Waiting);
            Assert.False(File.Exists(normal));
        }
        finally { File.Move(malformed, @"\\?\" + normal); }
        await Sync();
        Assert.Equal(0, Assert.IsType<LabBackend>(session!.Backend).OmittedCount);
    }

    [Fact]
    public async Task PreflightCacheRejectsSameSizeAndRestoredTimestamp()
    {
        using var backend = new LabBackend(Lab, policy);
        var file = Path.Combine(Root, "large.cache");
        var data = new byte[2 * 1024 * 1024];
        await File.WriteAllBytesAsync(file, data);
        await File.WriteAllBytesAsync(Path.Combine(Cloud, "large.cache"), data);
        using var first = await Intake.InspectAsync(Root, backend, policy);
        using var same = await Intake.InspectAsync(Root, backend, policy, previous: first);
        Assert.True(first.SameContents(same));
        var time = File.GetLastWriteTimeUtc(file);
        data[1000000] = 42;
        await File.WriteAllBytesAsync(file, data);
        File.SetLastWriteTimeUtc(file, time);
        using var changed = await Intake.InspectAsync(Root, backend, policy, previous: first);
        Assert.False(first.SameContents(changed));
        Assert.Equal(1, changed.Count(IntakeKind.Conflict));
    }

    [Fact]
    public async Task RestoredWriteTimeDoesNotAuthorizeANewUpload()
    {
        using var backend = new LabBackend(Lab, policy);
        string path = Path.Combine(Root, "new.txt");
        File.WriteAllText(path, "old");
        using var approved = await Intake.InspectAsync(Root, backend, policy);
        var stamp = File.GetLastWriteTimeUtc(path);
        await Task.Delay(30);
        File.WriteAllText(path, "new");
        File.SetLastWriteTimeUtc(path, stamp);
        using var changed = await Intake.InspectAsync(Root, backend, policy, previous: approved);
        Assert.Equal(approved.Items.Single().Local, changed.Items.Single().Local);
        Assert.False(approved.SameContents(changed));
        var error = await Assert.ThrowsAsync<DriveException>(() => DriveSession.StartAsync(Options, backend, approved));
        Assert.Equal("ReviewAgain", error.Code);
        Assert.False(DrivePolicy.Registered(Root));
        Assert.Empty(Directory.EnumerateFiles(Cloud));
        Assert.Equal("new", File.ReadAllText(path));
    }

    [Fact]
    public async Task AdoptionRejectsAnOpenWriterEvenBeforeItsFirstWrite()
    {
        using var backend = new LabBackend(Lab, policy);
        const string name = "unfinished.txt";
        var path = Path.Combine(Root, name);
        File.WriteAllText(path, "original");
        File.WriteAllText(Path.Combine(Cloud, name), "original");
        using var plan = await Intake.InspectAsync(Root, backend, policy);
        var match = Assert.Single(plan.Items);
        Assert.Equal(IntakeKind.Match, match.Kind);
        var identity = CloudPlaceholderService.BuildFileIdentity(name);
        var cf = new CloudPlaceholderService();
        policy.Register(Root, Guid.NewGuid(), Guid.NewGuid(), Options.Label);
        using (var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            // No version or timestamp changed yet. A write through this
            // existing handle may leave the converted file marked in sync.
            Assert.Null(cf.AdoptFile(path, identity, match.Local!.Value, match.LocalChangeTime!.Value, out var error));
            Assert.Equal(32, error);
            writer.Write("modified"u8);
        }
        Assert.False(cf.QueryState(path).IsPlaceholder);
        Assert.Equal("modified", File.ReadAllText(path));
        Assert.Equal("original", File.ReadAllText(Path.Combine(Cloud, name)));
        DrivePolicy.Unregister(Root);
        using var reviewed = await Intake.InspectAsync(Root, backend, policy);
        Assert.Equal(1, reviewed.Count(IntakeKind.Conflict));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransientLockCannotBypassAdoptionChecks(bool replace)
    {
        const string name = "held.txt";
        var path = Path.Combine(Root, name);
        File.WriteAllText(path, "original");
        File.WriteAllText(Path.Combine(Cloud, name), "original");
        using var backend = new LabBackend(Lab, policy);
        using var plan = await Intake.InspectAsync(Root, backend, policy);
        var item = Assert.Single(plan.Items);
        Directory.CreateDirectory(Path.GetDirectoryName(Options.StateFile)!);
        var store = SqliteMetadataStore.Open(Options.StateFile, false, backend.RemoteKey);
        policy.Register(Root, Guid.NewGuid(), Guid.NewGuid(), Options.Label);
        using var held = File.Open(path, FileMode.Open, replace ? FileAccess.Write : FileAccess.Read, FileShare.None);
        var cf = new CloudPlaceholderService();
        Assert.Null(cf.AdoptFile(path, CloudPlaceholderService.BuildFileIdentity(name), item.Local!.Value,
            item.LocalChangeTime!.Value, out var error));
        Assert.Equal(32, error);
        var release = new Thread(() =>
        {
            Thread.Sleep(50);
            if (replace) held.Write("modified"u8);
            held.Dispose();
        });
        release.Start();
        try
        {
            if (replace)
                Assert.Equal("FileBusy", Assert.Throws<DriveException>(() => Intake.Attach(plan, store)).Code);
            else Intake.Attach(plan, store);
        }
        finally { release.Join(); }
        Assert.Equal(!replace, cf.QueryState(path).IsPlaceholder);
        Assert.Equal(replace ? "modified" : "original", File.ReadAllText(path));
        Assert.Equal("original", File.ReadAllText(Path.Combine(Cloud, name)));
    }

    [Fact]
    public async Task AdoptionCanShareAnOrdinaryReadOnlyFileWithAReader()
    {
        const string name = "reading.txt";
        var path = Path.Combine(Root, name);
        File.WriteAllText(path, "original");
        File.WriteAllText(Path.Combine(Cloud, name), "original");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            using var reader = File.OpenRead(path);
            await StartAsync();
            Assert.True(new CloudPlaceholderService().QueryState(path).InSync);
            Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly));
            Assert.Equal("original", File.ReadAllText(path));
        }
        finally { File.SetAttributes(path, FileAttributes.Normal); }
    }

    [Fact]
    public async Task AdoptedFilesHaveOriginalIdsAndCompleteFolderFlagsAcrossBatches()
    {
        var local = Directory.CreateDirectory(Path.Combine(Root, "nested")).FullName;
        var remote = Directory.CreateDirectory(Path.Combine(Cloud, "nested")).FullName;
        var ids = new Dictionary<string, long>();
        for (int i = 0; i < 270; i++)
        {
            var name = $"文件 {i}.log";
            var path = Path.Combine(local, name);
            File.WriteAllText(path, i.ToString());
            File.WriteAllText(Path.Combine(remote, name), i.ToString());
            ids.Add(path, LocalFileVersion.At(path)!.Value.FileId);
        }
        await StartAsync();
        var store = new SqliteMetadataStore(Options.StateFile);
        Assert.Equal("done", store.GetConfig(UnreadableItemsCleanup.Marker));
        Assert.True(store.WasListed("nested"));
        var cf = new CloudPlaceholderService();
        foreach (var (path, id) in ids)
        {
            var state = cf.QueryState(path);
            Assert.True(state.IsPlaceholder && state.InSync && !state.Partial);
            Assert.Equal(id, state.FileId);
            Assert.Equal(id, store.GetByLocalPath(path)!.FileId);
        }
        Assert.Empty(session!.RecentErrors);
    }

    [Fact]
    public async Task ExplorerLocalOnlyFolder()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Root, "Excluded")).FullName;
        var file = Path.Combine(folder, "private.txt");
        File.WriteAllText(file, "local");
        var store = new SqliteMetadataStore(Options.StateFile);
        store.Initialize();
        using var serve = new RcloneServeClient("http://127.0.0.1:1", "unused:");
        policy.Register(Root, Guid.NewGuid(), Guid.NewGuid(), Options.Label);
        using var connection = new SyncRootConnection(store, serve);
        Assert.True(connection.Connect(Root));
        Assert.True(policy.IsExclusionRoot("excluded"));
        Assert.False(policy.IsExclusionRoot("Excluded/private.txt"));
        var hr = CloudPlaceholderService.MarkExcluded(folder);
        Assert.True(hr >= 0, $"{hr:X8}");
        var state = new CloudPlaceholderService().QueryState(folder);
        Assert.False(state.IsPlaceholder);
        const uint excluded = (uint)(CloudSyncEngine.PinnedAttribute | CloudSyncEngine.UnpinnedAttribute);
        Assert.Equal(excluded, state.RawAttributes & excluded);
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
        dynamic item = shell.NameSpace(Root).Items().Item(0);
        var status = item.ExtendedProperty("System.StorageProviderState");
        output.WriteLine($"Explorer: {item.Name} state {status}");
        Assert.Equal("Excluded", (string)item.Name);
        Assert.Equal(9, Convert.ToInt32((object)status));
        policy.MarkVisibleLocalItems(folder, "Excluded", CancellationToken.None, output.WriteLine);
        dynamic child = shell.NameSpace(folder).Items().Item(0);
        Assert.Equal(9, Convert.ToInt32((object)child.ExtendedProperty("System.StorageProviderState")));
        Assert.False(new CloudPlaceholderService().QueryState(file).IsPlaceholder);
        connection.Disconnect();
        Assert.Single(Directory.EnumerateFiles(folder));
        Assert.Equal("local", File.ReadAllText(file));
        await InExplorerAsync(Root, """
            $path = Join-Path $pwd.Path 'Excluded'
            if ([IO.File]::ReadAllText((Join-Path $path 'private.txt')) -ne 'local') { throw 'Local file unavailable' }
            """);
        Assert.True(connection.Connect(Root));
        string moved = Path.Combine(Root, "included.txt");
        File.Move(file, moved);
        Assert.Equal("local", File.ReadAllText(moved));
        Assert.Equal(0u, (uint)File.GetAttributes(moved) & excluded);
    }

    [Fact]
    public async Task PreflightDetectsCollisionAndNeverChangesData()
    {
        File.WriteAllText(Path.Combine(Root, "one.txt"), "aa");
        File.WriteAllText(Path.Combine(Cloud, "one.txt"), "ab");
        File.WriteAllText(Path.Combine(Root, "local.txt"), "abc");
        File.WriteAllText(Path.Combine(Cloud, "cloud.txt"), "abc");
        Directory.CreateDirectory(Path.Combine(Root, "Excluded"));
        File.WriteAllText(Path.Combine(Root, "Excluded", "private.txt"), "test");
        using var backend = new LabBackend(Lab, policy);
        var rejected = await Intake.InspectAsync(Root, backend, policy);
        Assert.False(rejected.CanAttach);
        Assert.Equal(1, rejected.Count(IntakeKind.Conflict));
        Assert.Equal(1, rejected.Count(IntakeKind.Skip));
        Assert.Equal(1, rejected.Count(IntakeKind.Upload));
        Assert.Equal(1, rejected.Count(IntakeKind.Online));
        File.WriteAllText(Path.Combine(Cloud, "one.txt"), "aa");
        var plan = await Intake.InspectAsync(Root, backend, policy);
        Assert.True(plan.CanAttach);
        File.WriteAllText(Path.Combine(Root, "one.txt"), "xx");
        await Assert.ThrowsAsync<DriveException>(() => DriveSession.StartAsync(Options, backend, plan));
        Assert.Equal("aa", File.ReadAllText(Path.Combine(Cloud, "one.txt")));
        Assert.False(DrivePolicy.Registered(Root));
    }

    [Fact]
    public void ANewDeletePlanNeedsAnotherDecision()
    {
        Assert.False(policy.CanApplyDeletes(true, ["a", "b"]));
        Assert.True(policy.Approve(Assert.Single(policy.Waiting).Key));
        Assert.False(policy.CanApplyDeletes(true, ["a", "b", "c"]));
        Assert.True(policy.Approve(Assert.Single(policy.Waiting).Key));
        Assert.True(policy.CanApplyDeletes(true, ["c", "a", "b"]));
        Assert.False(policy.CanApplyDeletes(true, ["c", "a", "b"]));
        Assert.True(policy.Excluded(".tmp.driveupload/no-file"));
        Assert.True(policy.Excluded("EXCLUDED/nested/file"));
        Assert.False(policy.Excluded("excluded-other/file"));
    }

    [Fact]
    public async Task ExistingAndOnlineFilesRoundTripAndResume()
    {
        string existing = Path.Combine(Root, "nested", "already.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(existing)!);
        Directory.CreateDirectory(Path.Combine(Cloud, "nested"));
        Directory.CreateDirectory(Path.Combine(Root, "Excluded"));
        var bytes = new byte[1_048_593];
        new Random(777).NextBytes(bytes);
        File.WriteAllBytes(existing, bytes);
        var originalId = LocalFileVersion.At(existing)!.Value.FileId;
        File.WriteAllBytes(Path.Combine(Cloud, "nested", "already.bin"), bytes);
        File.WriteAllBytes(Path.Combine(Cloud, "online.bin"), bytes);
        File.WriteAllText(Path.Combine(Root, "local.txt"), "hello");
        File.WriteAllText(Path.Combine(Root, "Excluded", "test.txt"), "private");
        await StartAsync();
        await UserAction("Get-ChildItem -Force | Out-Null");
        await Until(() => File.Exists(Path.Combine(Cloud, "local.txt")));
        Assert.Equal(originalId, LocalFileVersion.At(existing)!.Value.FileId);
        var cf = new CloudPlaceholderService();
        Assert.True(cf.QueryState(existing).InSync);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(Lab, "Trash")));
        Assert.False(Directory.Exists(Path.Combine(Cloud, "Excluded")));
        var online = Path.Combine(Root, "online.bin");
        await Until(() => File.Exists(online));
        Assert.True(cf.QueryState(online).Partial);
        await UserAction("[void][IO.File]::ReadAllBytes('online.bin')");
        Assert.Equal(bytes, File.ReadAllBytes(online));
        Assert.True(cf.Dehydrate(existing, bytes.Length));
        Assert.True(cf.QueryState(existing).Partial);
        await UserAction("[void][IO.File]::ReadAllBytes('nested/already.bin')");
        Assert.Equal(bytes, File.ReadAllBytes(existing));
        await session!.DisposeAsync();
        session = null;
        Assert.True(DrivePolicy.Registered(Root));
        await StartAsync(reopen: true);
        Assert.Equal(bytes, File.ReadAllBytes(existing));
        Assert.Equal("hello", File.ReadAllText(Path.Combine(Cloud, "local.txt")));
    }

    [Fact]
    public async Task MusicPreflightFlagsDifferentNamesWithoutMergingOrWriting()
    {
        using var backend = new LabBackend(Lab, policy);
        File.WriteAllText(Path.Combine(Root, "晴天.mp3"), "ID3 v1 music");
        File.WriteAllText(Path.Combine(Cloud, "garbled-123.mp3"), "ID3 v1 music");
        File.WriteAllText(Path.Combine(Cloud, "other.mp3"), "ID3 v2 music");
        using var plan = await Intake.InspectAsync(Root, backend, policy);
        Assert.False(plan.CanAttach);
        Assert.Equal("garbled-123.mp3", Assert.Single(plan.Items, x => x.Kind == IntakeKind.Conflict).RelatedPath);
        Assert.Equal(0, plan.Count(IntakeKind.Upload));
        Assert.Single(Directory.GetFiles(Root));
        Assert.Equal(2, Directory.GetFiles(Cloud).Length);
    }

    [Theory]
    [InlineData("afterRestart")]
    [InlineData("beforeRename")]
    [InlineData("afterRename")]
    public async Task MusicRenameAcrossRestartThenTagEditKeepsOneFile(string edit)
    {
        const string old = "track.mp3";
        const string name = "晴天 - 演唱者.mp3";
        var local = Path.Combine(Root, name);
        var remote = Path.Combine(Cloud, name);
        // Optional FFmpeg fixture: ID3v2.3 TIT2=Take1, followed by MPEG audio.
        var song = Environment.GetEnvironmentVariable("KITTY_TEST_TRACK") is { } fixture
            ? File.ReadAllBytes(fixture) : "ID3\x03\0\0\0\0\0\x11TIT2\0\0\0\x07\0\0\0Take1\0"u8.ToArray();
        int at = song.AsSpan().IndexOf("Take1"u8);
        Assert.True(at >= 0);
        File.WriteAllBytes(Path.Combine(Root, old), song);
        song[at + 4] = (byte)'2';
        Task EditTitle(string target) => UserAction(
            $"$s=[IO.File]::Open('{target}','Open','ReadWrite','ReadWrite, Delete'); " +
            $"try {{ $s.Position={at + 4}; $s.WriteByte(50) }} finally {{ $s.Dispose() }}");
        await StartAsync();
        await Until(() => File.Exists(Path.Combine(Cloud, old)) && new CloudPlaceholderService().QueryState(Path.Combine(Root, old)).InSync);
        // Populate the folder before disconnecting. Windows can otherwise need
        // the stopped provider just to check whether the target name exists.
        await UserAction("Get-ChildItem -Force | Out-Null");
        await Sync();
        await session!.DisposeAsync();
        session = null;
        if (edit == "beforeRename") await EditTitle(old);
        await UserAction($"Rename-Item -LiteralPath '{old}' -NewName '{name}'");
        bool blocked = false;
        if (edit == "afterRename")
        {
            try
            {
                using var stream = File.Open(local, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                stream.Position = at + 4;
                stream.WriteByte((byte)'2');
            }
            catch (IOException ex) when (ex.HResult == unchecked((int)0x801F0005))
            {
                // Some Windows builds reject opening a just-renamed placeholder
                // while disconnected. Verify both originals before retrying.
                blocked = true;
            }
        }
        await StartAsync(reopen: true);
        await Until(() => File.Exists(remote) && !File.Exists(Path.Combine(Cloud, old)));
        if (edit == "afterRestart" || blocked)
        {
            var original = song.ToArray();
            original[at + 4] = (byte)'1';
            Assert.Equal(original, File.ReadAllBytes(local));
            Assert.Equal(original, File.ReadAllBytes(remote));
            await EditTitle(name);
        }
        await Until(() => File.Exists(remote) && File.ReadAllBytes(remote).SequenceEqual(song));
        Assert.Equal(song, File.ReadAllBytes(local));
        await Sync();
        Assert.Equal(remote, Assert.Single(Directory.GetFiles(Cloud, "*.mp3")));
        var localTracks = Directory.GetFiles(Root, "*.mp3");
        if (localTracks.Length != 1)
        {
            output.WriteLine("Tracks: " + string.Join(" | ", localTracks.Select(Path.GetFileName)));
            lock (log) foreach (var line in log.TakeLast(40)) output.WriteLine(line);
        }
        Assert.Equal(local, Assert.Single(localTracks));
        Assert.Empty(session!.Policy.Waiting);
    }

    [Fact]
    public async Task OfflineBulkMovesWaitForReviewAndSurviveRestart()
    {
        var files = Enumerable.Range(0, 35).Select(i => $"track-{i}.txt").ToArray();
        foreach (var name in files) File.WriteAllText(Path.Combine(Root, name), name);
        await StartAsync();
        await Until(() => files.All(n => File.Exists(Path.Combine(Cloud, n)) &&
            new CloudPlaceholderService().QueryState(Path.Combine(Root, n)).InSync));
        await session!.DisposeAsync();
        session = null;
        foreach (var name in files) File.Move(Path.Combine(Root, name), Path.Combine(Root, "new-" + name));
        await StartAsync(reopen: true);
        await Until(() => session!.Policy.Waiting.Any(x => x.Renames));
        Assert.All(files, n => Assert.True(File.Exists(Path.Combine(Cloud, n))));
        await session!.DisposeAsync();
        session = null;
        await StartAsync(reopen: true);
        await Until(() => session!.Policy.Waiting.Any(x => x.Renames));
        var review = await session!.Policy.ReviewAsync(Assert.Single(session.Policy.Waiting, x => x.Renames));
        Assert.Equal(files.Length, review.Paths.Count);
        Assert.True(session.Policy.Approve(review));
        await Sync();
        await Until(() => files.All(n => File.Exists(Path.Combine(Cloud, "new-" + n))));
        Assert.Equal(files.Length, Directory.GetFiles(Cloud).Length);
        Assert.All(files, n => Assert.Equal(n, File.ReadAllText(Path.Combine(Cloud, "new-" + n))));
    }

    [Fact]
    public async Task RenameUploadDownloadAndHoldDeletes()
    {
        await StartAsync();
        await UserAction("Get-ChildItem -Force | Out-Null");
        File.WriteAllText(Path.Combine(Root, "a.txt"), "local-a");
        File.WriteAllText(Path.Combine(Root, "b.txt"), "local-b");
        await Until(() => File.Exists(Path.Combine(Cloud, "a.txt")) && File.Exists(Path.Combine(Cloud, "b.txt")));
        await Until(() => new CloudPlaceholderService().QueryState(Path.Combine(Root, "a.txt")).InSync);
        await UserAction("Rename-Item -LiteralPath a.txt -NewName new.txt");
        await Until(() => File.Exists(Path.Combine(Cloud, "new.txt")));
        await Until(() => !File.Exists(Path.Combine(Cloud, "a.txt")));
        File.WriteAllText(Path.Combine(Cloud, "server.txt"), "from-server");
        await Until(() => File.Exists(Path.Combine(Root, "server.txt")));
        await UserAction("[void][IO.File]::ReadAllBytes('server.txt')");
        Assert.Equal("from-server", File.ReadAllText(Path.Combine(Root, "server.txt")));
        await UserAction("Remove-Item -LiteralPath new.txt,b.txt");
        await Until(() => session!.Policy.Waiting.Length > 0);
        Assert.True(File.Exists(Path.Combine(Cloud, "new.txt")) && File.Exists(Path.Combine(Cloud, "b.txt")));
        Assert.True(session!.Policy.Approve(Assert.Single(session.Policy.Waiting).Key));
        await Until(() => !File.Exists(Path.Combine(Cloud, "new.txt")) && !File.Exists(Path.Combine(Cloud, "b.txt")));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(Lab, "Trash")).Length);
    }

    [Fact]
    public async Task RestoringCloudBeforeApprovalCancelsThePlan()
    {
        foreach (var name in new[] { "a.bin", "b.bin" }) File.WriteAllText(Path.Combine(Cloud, name), name);
        await StartAsync();
        await UserAction("Get-ChildItem -Force | Out-Null");
        await Until(() => File.Exists(Path.Combine(Root, "a.bin")) && File.Exists(Path.Combine(Root, "b.bin")));
        foreach (var name in new[] { "a.bin", "b.bin" }) File.Move(Path.Combine(Cloud, name), Path.Combine(Lab, name));
        await Until(() => session!.Policy.Waiting.Length != 0);
        var held = Assert.Single(session!.Policy.Waiting);
        Assert.False(held.OnServer);
        foreach (var name in new[] { "a.bin", "b.bin" }) File.Move(Path.Combine(Lab, name), Path.Combine(Cloud, name));
        Assert.True(session.Policy.Approve(held.Key));
        await Sync();
        await Until(() => session.Policy.Waiting.Length == 0);
        Assert.False(session.Policy.Approve(held.Key));
        foreach (var name in new[] { "a.bin", "b.bin" })
            Assert.True(File.Exists(Path.Combine(Root, name)));
    }

    [Fact]
    public async Task StopsAtVaultAndStagingRoots()
    {
        Directory.CreateDirectory(Path.Combine(Root, ".tmp.driveupload"));
        var vault = Directory.CreateDirectory(Path.Combine(Root, "vault")).FullName;
        File.WriteAllText(Path.Combine(vault, "vault.cryptomator"), "marker");
        File.WriteAllText(Path.Combine(vault, "hidden.txt"), "secret");
        using var backend = new LabBackend(Lab, policy);
        var blocked = await Intake.InspectAsync(Root, backend, policy);
        Assert.False(blocked.CanAttach);
        Assert.Equal(2, blocked.Count(IntakeKind.Blocked));
        Assert.DoesNotContain(blocked.Items, item => item.Relative.EndsWith("hidden.txt"));
        Assert.Empty(Directory.EnumerateFiles(Cloud));
    }

    [Fact]
    public async Task WindowsPinAttributesReleaseAndReadBackWithoutLoadingContextMenus()
    {
        const string name = "offline.bin";
        string path = Path.Combine(Root, name);
        var bytes = new byte[1024 * 1024];
        new Random(911).NextBytes(bytes);
        File.WriteAllBytes(Path.Combine(Cloud, name), bytes);
        await StartAsync();
        var cf = new CloudPlaceholderService();
        await UserAction("Get-ChildItem -Force | Out-Null");
        await Until(() => cf.QueryState(path).Partial);
        await UserAction("attrib.exe +P -U offline.bin; exit $LASTEXITCODE");
        await Until(() => !cf.QueryState(path).Partial && (cf.QueryState(path).RawAttributes & 0x80000) != 0);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        var before = session!.Engine.BytesFetched;
        await UserAction("attrib.exe -P +U offline.bin; exit $LASTEXITCODE");
        await Until(() => cf.QueryState(path).Partial);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(Cloud, name)));
        await UserAction("[void][IO.File]::ReadAllBytes('offline.bin')");
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.True(session.Engine.BytesFetched > before);
    }

    [Fact]
    public async Task ExplorerSidebarPinReleaseAndReopenUseTheKittyProvider()
    {
        string path = Path.Combine(Root, "sample.bin");
        byte[] content = new byte[1024 * 1024];
        new Random(887).NextBytes(content);
        File.WriteAllBytes(Path.Combine(Cloud, "sample.bin"), content);
        await StartAsync();
        await UserAction("""
            $dir=(Get-Location).Path
            $key="HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager\$env:KITTY_SHELL_ID"
            $cls=(Get-ItemProperty -LiteralPath $key).NamespaceCLSID
            if ((Get-ItemProperty "Registry::HKEY_CLASSES_ROOT\CLSID\$cls").'System.IsPinnedToNameSpaceTree' -ne 1) {throw 'Sidebar not pinned'}
            $shell=New-Object -ComObject Shell.Application
            if(@($shell.Namespace(0).Items() | Where-Object {$_.Path -eq $dir}).Count -lt 1){throw 'Shell namespace entry missing'}
            Get-ChildItem -Force | Out-Null
            """);
        var cf = new CloudPlaceholderService();
        await Until(() => cf.QueryState(path).Partial);
        await MenuAction("始终保留|Always keep");
        await Until(() => !cf.QueryState(path).Partial && (cf.QueryState(path).RawAttributes & 0x80000) != 0);
        Assert.Equal(content, File.ReadAllBytes(path));
        long before = session!.Engine.BytesFetched;
        Assert.True(before >= content.Length);
        await MenuAction("释放空间|Free up space");
        await Until(() => cf.QueryState(path).Partial);
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(Cloud, "sample.bin")));
        await UserAction("[void][IO.File]::ReadAllBytes('sample.bin')");
        Assert.Equal(content, File.ReadAllBytes(path));
        Assert.True(session.Engine.BytesFetched > before);
    }

    [Fact]
    public async Task ProtectedChildrenCannotBeRemovedWithTheirParent()
    {
        await StartAsync();
        var dir = Path.Combine(Root, "folder");
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, ".tmp.driveupload"));
        Assert.True(session!.Policy.ProtectedTree("folder/"));
        Assert.False(session.Policy.CanApplyDeletes(false, ["folder/"]));
        var batch = Assert.Single(session.Policy.Waiting);
        Assert.True(batch.Protected);
        Assert.False(session.Policy.Approve(batch.Key));
        string safe = Path.Combine(Root, "private");
        Directory.CreateDirectory(safe);
        File.WriteAllText(Path.Combine(safe, "vault.cryptomator"), "synthetic");
        File.WriteAllText(Path.Combine(safe, "keys.txt"), "synthetic");
        Assert.True(session.Policy.LocalProtected("private/keys.txt"));
        await Sync();
        Assert.False(File.Exists(Path.Combine(Cloud, "private", "keys.txt")));
    }

    [Fact]
    public async Task NewLocalChildrenInvalidateAnApprovedFolderRemoval()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Root, "folder")).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "a.txt"), "test");
        await StartAsync();
        var rules = session!.Policy;
        Assert.False(rules.CanApplyDeletes(false, ["folder/"], "fixture"));
        var first = await rules.ReviewAsync(Assert.Single(rules.Waiting));
        Assert.Contains("folder/a.txt", first.Paths);
        Assert.True(rules.Approve(first));
        await File.WriteAllTextAsync(Path.Combine(folder, "b.txt"), "new content");
        Assert.False(rules.CanApplyDeletes(false, ["folder/"], "fixture"));
        var revised = await rules.ReviewAsync(Assert.Single(rules.Waiting));
        Assert.Contains("folder/b.txt", revised.Paths);
        Assert.True(File.Exists(Path.Combine(folder, "b.txt")));
    }

    [Fact]
    public async Task FolderReviewNamesUnopenedFilesBeforeMovingToLabTrash()
    {
        var nested = Directory.CreateDirectory(Path.Combine(Cloud, "outer", "inside")).FullName;
        await File.WriteAllTextAsync(Path.Combine(nested, "example.txt"), "test content");
        await StartAsync();
        await UserAction("Get-ChildItem -Force | Out-Null");
        await Until(() => Directory.Exists(Path.Combine(Root, "outer")));
        await UserAction("Remove-Item -LiteralPath outer -Recurse -Force");
        await Until(() => session!.Policy.Waiting.Length > 0);
        var rules = session!.Policy;
        var batch = Assert.Single(rules.Waiting);
        var review = await rules.ReviewAsync(batch);
        Assert.Contains("outer/inside/example.txt", review.Paths);
        Assert.True(rules.Approve(review));
        await Until(() => !Directory.Exists(Path.Combine(Cloud, "outer")));
        Assert.Equal("test content", File.ReadAllText(Directory.EnumerateFiles(Path.Combine(Lab, "Trash"),
            "example.txt", SearchOption.AllDirectories).Single()));
    }

    [Fact]
    public async Task LabReplacementRemainsVisibleToConcurrentReaders()
    {
        using var drive = new LabBackend(Lab, policy);
        const string name = "live.log";
        var source = Path.Combine(Root, name);
        await File.WriteAllTextAsync(source, "new");
        await File.WriteAllTextAsync(Path.Combine(Cloud, name), "old");
        var writes = Task.Run(async () =>
        {
            for (int i = 0; i < 64; i++) await drive.UploadFileAsync("", "", source);
        });
        try
        {
            for (int i = 0; i < 128; i++)
            {
                var item = await drive.StatAsync("", name, new());
                Assert.NotNull(item);
                Assert.Equal(3, item.Size);
            }
        }
        finally { await writes; }
        Assert.Equal("new", File.ReadAllText(Path.Combine(Cloud, name)));
        Assert.Equal(64, Directory.GetFiles(Path.Combine(Lab, "Trash")).Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualRefreshWhileCopyIsPausedKeepsOtherFilesMoving(bool overwrite)
    {
        const string name = "long copy.bin";
        var target = Path.Combine(Cloud, name);
        var local = Path.Combine(Root, name);
        byte[] previous = [1, 2, 3];
        if (overwrite)
        {
            File.WriteAllBytes(local, previous);
            File.WriteAllBytes(target, previous);
        }
        await StartAsync();
        var next = new byte[2 * 1024 * 1024];
        new Random(349).NextBytes(next);
        using (var writer = new FileStream(local, FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            writer.Write(next, 0, 65536);
            writer.Flush();
            File.WriteAllText(Path.Combine(Root, "unrelated.txt"), "complete");
            await Until(() => File.Exists(Path.Combine(Cloud, "unrelated.txt")));
            // A manual run during a quiet pause still sees an open writer.
            await Task.Delay(1100);
            await Sync();
            Assert.Equal("complete", File.ReadAllText(Path.Combine(Cloud, "unrelated.txt")));
            if (overwrite) Assert.Equal(previous, File.ReadAllBytes(target));
            else Assert.False(File.Exists(target));
            writer.Write(next, 65536, next.Length - 65536);
        }
        await Until(() => File.Exists(target) && new FileInfo(target).Length == next.Length);
        await Sync();
        Assert.Equal(next, File.ReadAllBytes(target));
        Assert.Equal(next, File.ReadAllBytes(local));
        Assert.Empty(session!.Policy.Waiting);
        var backups = Directory.GetFiles(Path.Combine(Lab, "Trash"));
        if (overwrite) Assert.Equal(previous, File.ReadAllBytes(Assert.Single(backups)));
        else Assert.Empty(backups);
    }

    [Fact]
    public async Task ListingAFileDoesNotBlockAnAtomicReplacement()
    {
        using var drive = new LabBackend(Lab, policy);
        const string name = "copy.bin";
        var source = Path.Combine(Root, name);
        var target = Path.Combine(Cloud, name);
        var old = new byte[8 * 1024 * 1024];
        var updated = new byte[old.Length];
        new Random(27).NextBytes(old);
        new Random(28).NextBytes(updated);
        await File.WriteAllBytesAsync(target, old);
        await File.WriteAllBytesAsync(source, updated);
        string Hash(byte[] bytes) => "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        var versions = new[] { Hash(old), Hash(updated) };
        var listing = Task.Run(async () =>
        {
            for (int i = 0; i < 24; ++i)
            {
                var files = await drive.ListDirectoryAsync("", "", new("sha256"));
                var item = Assert.Single(files);
                Assert.Equal(updated.Length, item.Size);
                Assert.Contains(item.Hash, versions);
            }
        });
        try
        {
            for (int i = 0; i < 8; ++i) await drive.UploadFileAsync("", "", source);
        }
        finally { await listing; }
        Assert.Equal(updated, File.ReadAllBytes(target));
        Assert.Equal(versions[1], Assert.Single(await drive.ListDirectoryAsync("", "", new("sha256"))).Hash);
        var backups = Directory.GetFiles(Path.Combine(Lab, "Trash"));
        Assert.Equal(8, backups.Length);
        Assert.Contains(versions[0], backups.Select(f => Hash(File.ReadAllBytes(f))));
    }

    [Fact]
    public async Task UnopenedLabVaultStaysInPlace()
    {
        var vault = Directory.CreateDirectory(Path.Combine(Cloud, "outer", "nested")).FullName;
        await File.WriteAllTextAsync(Path.Combine(vault, "vault.cryptomator"), "synthetic");
        using var drive = new LabBackend(Lab, policy);
        var deletion = await Assert.ThrowsAsync<DriveException>(() => drive.DeleteDirectoryAsync("", "outer"));
        var rename = await Assert.ThrowsAsync<DriveException>(() => drive.MoveDirectoryAsync("", "outer", "moved"));
        Assert.Equal("Protected", deletion.Code);
        Assert.Equal("Protected", rename.Code);
        Assert.True(File.Exists(Path.Combine(vault, "vault.cryptomator")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(Lab, "Trash")));
    }

    [Theory]
    [InlineData(@"D:\Example\Documents\", @"d:\example\DOCUMENTS", "AlreadyAdded")]
    [InlineData(@"D:\Example\Documents\Printing", @"D:\Example\Documents", "InsideFolder")]
    [InlineData(@"D:\Example\Documents", @"D:\Example\Documents\Printing", "AroundFolder")]
    public void RejectOverlappingFolders(string candidate, string existing, string reason)
    {
        Assert.Equal(reason, Assert.Throws<FolderOverlapException>(() =>
            Workspace.CheckOverlap(candidate, [existing])).Code);
        Workspace.CheckOverlap(@"D:\Example\Documents2", [existing]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public async Task PausedCompanionDetachRequiresCleanStop(bool pending, bool restart, bool dedicated = false)
    {
        var location = Path.Combine(home, "Desktop");
        var root = Directory.CreateDirectory(Path.Combine(home, "Detach")).FullName;
        string? primary = null;
        try
        {
            await using var first = new Workspace(location);
            await first.StartLabAsync(true, default);
            primary = first.Profile!.Root;
            if (!dedicated) File.WriteAllText(Path.Combine(root, "keep.txt"), "keep");
            await first.AddFolderAsync(await first.PreviewFolderAsync(root, default,
                dedicated ? ConnectionKind.DedicatedDrive : ConnectionKind.OriginalFolder), default);
            var live = Assert.Single(first.Companions).Session!;
            await live.CheckNowAsync(default);
            if (pending) Assert.False(live.Policy.CanApplyDeletes(false, ["pending.txt"]));
            await first.PauseAsync();
            await using var second = restart ? new Workspace(location) : null;
            var current = second ?? first;
            var folder = Assert.Single(current.Companions);
            if (pending)
            {
                Assert.Equal("Pending", (await Assert.ThrowsAsync<DriveException>(
                    () => current.DetachCompanionAsync(folder))).Code);
                Assert.True(DrivePolicy.Registered(root));
            }
            else
            {
                await current.DetachCompanionAsync(folder);
                Assert.False(DrivePolicy.Registered(root));
                Assert.Empty(current.Companions);
            }
            Assert.Null(current.Session);
            Assert.True(current.Profile!.Paused);
            if (!dedicated) Assert.Equal("keep", File.ReadAllText(Path.Combine(root, "keep.txt")));
            Assert.True(Directory.Exists(root));
        }
        finally
        {
            DrivePolicy.Unregister(root);
            if (primary != null) DrivePolicy.Unregister(primary);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StalePauseCannotDetachResumedDrive(bool stopped)
    {
        var location = Path.Combine(home, "Shared");
        string? root = null;
        try
        {
            await using var owner = new Workspace(location);
            await owner.StartLabAsync(false, default);
            root = owner.Profile!.Root;
            await owner.Session!.CheckNowAsync(default);
            await owner.PauseAsync();
            Assert.True(owner.Profile!.CleanPause);
            await using var stale = new Workspace(location);
            await owner.ResumeAsync(default);
            if (stopped) await owner.DisposeAsync();
            stale.SetPreferences("zh-Hans", "dark", true, true);
            await using var saved = new Workspace(location);
            Assert.Equal("dark", saved.Settings.Theme);
            Assert.False(saved.Profile!.Paused);
            Assert.Equal("WorkspaceBusy", (await Assert.ThrowsAsync<DriveException>(() => stale.DetachAsync())).Code);
            Assert.True(DrivePolicy.Registered(root));
            await using var current = new Workspace(location);
            Assert.Equal(root, current.Profile!.Root);
            Assert.False(current.Profile.Paused);
        }
        finally { if (root != null) DrivePolicy.Unregister(root); }
    }

    [Fact]
    public async Task StalePauseCannotStopAnotherOwner()
    {
        var location = Path.Combine(home, "Shared");
        string? primary = null;
        try
        {
            await using var owner = new Workspace(location);
            await owner.StartLabAsync(false, default);
            primary = owner.Profile!.Root;
            await using var other = new Workspace(location);
            Assert.Equal("WorkspaceBusy", (await Assert.ThrowsAsync<DriveException>(other.PauseAsync)).Code);
            using (File.Open(Path.Combine(location, "connections.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Equal("WorkspaceBusy", (await Assert.ThrowsAsync<DriveException>(owner.PauseAsync)).Code);
                Assert.Equal("WorkspaceBusy", Assert.Throws<DriveException>(other.AcceptNotice).Code);
            }
            Assert.NotNull(owner.Session);
            await using var saved = new Workspace(location);
            Assert.False(saved.Profile!.Paused);
            await owner.PauseAsync();
            Assert.True(owner.Profile!.Paused);
        }
        finally { if (primary != null) DrivePolicy.Unregister(primary); }
    }

    [Fact]
    public async Task StalePauseCannotDetachReattachedFolder()
    {
        var location = Path.Combine(home, "Shared");
        var root = Directory.CreateDirectory(Path.Combine(home, "SharedFolder")).FullName;
        string? primary = null;
        try
        {
            await using var owner = new Workspace(location);
            await owner.StartLabAsync(false, default);
            primary = owner.Profile!.Root;
            await owner.AddFolderAsync(await owner.PreviewFolderAsync(root, default), default);
            var folder = Assert.Single(owner.Companions);
            await folder.Session!.CheckNowAsync(default);
            await owner.PauseAsync();
            await using var stale = new Workspace(location);
            var old = Assert.Single(stale.Companions);
            await owner.DetachCompanionAsync(folder);
            await owner.ResumeAsync(default);
            await owner.AddFolderAsync(await owner.PreviewFolderAsync(root, default), default);
            Assert.NotEqual(old.Home, Assert.Single(owner.Companions).Home);
            await Assert.Single(owner.Companions).Session!.CheckNowAsync(default);
            await owner.PauseAsync();
            Assert.True(owner.Profile!.CleanPause);
            Assert.Equal("WorkspaceBusy", (await Assert.ThrowsAsync<DriveException>(() =>
                stale.DetachCompanionAsync(old))).Code);
            Assert.True(DrivePolicy.Registered(root));
            await using var current = new Workspace(location);
            Assert.Equal(Assert.Single(owner.Companions).Home, Assert.Single(current.Companions).Home);
        }
        finally
        {
            DrivePolicy.Unregister(root);
            if (primary != null) DrivePolicy.Unregister(primary);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task HeldEditBlocksDetachUntilUploaded(bool primary, bool pause)
    {
        var location = Path.Combine(home, "Held");
        string? main = null, extra = null;
        try
        {
            await using var ws = new Workspace(location);
            await ws.StartLabAsync(false, default);
            main = ws.Profile!.Root;
            if (!primary)
            {
                extra = Directory.CreateDirectory(Path.Combine(home, "Extra")).FullName;
                File.WriteAllText(Path.Combine(extra, "keep.txt"), "keep");
                await ws.AddFolderAsync(await ws.PreviewFolderAsync(extra, default), default);
            }
            var folder = ws.Companions.SingleOrDefault();
            var root = extra ?? main;
            string name = primary ? "My notes.txt" : "keep.txt";
            var local = Path.Combine(root, name);
            var remote = Path.Combine(folder?.Cloud ?? ws.LabCloud!, name);
            var live = folder?.Session ?? ws.Session!;
            await live.CheckNowAsync(default);
            string original = File.ReadAllText(remote);
            Task Detach(Workspace app) => primary ? app.DetachAsync() : app.DetachCompanionAsync(Assert.Single(app.Companions));
            const string updated = "held-open unsent edit";
            using (var file = new FileStream(local, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                file.SetLength(0);
                file.Write(System.Text.Encoding.UTF8.GetBytes(updated));
                file.Flush(true);
                for (int i = 0; i < 60 && live.Engine.Activity.HeldOpen == 0; i++) await Task.Delay(150);
                Assert.True(live.Engine.Activity.HeldOpen > 0);
                Assert.True(DashboardStatus.IsSyncing(live.DisplayActivity));
                Assert.Equal(original, File.ReadAllText(remote));
                if (pause) await ws.PauseAsync();
                Assert.Equal("Pending", (await Assert.ThrowsAsync<DriveException>(() => Detach(ws))).Code);
                Assert.True(DrivePolicy.Registered(root));
                if (pause)
                {
                    await using var reopened = new Workspace(location);
                    Assert.Equal("Pending", (await Assert.ThrowsAsync<DriveException>(() => Detach(reopened))).Code);
                }
            }
            if (pause) await ws.ResumeAsync(default);
            live = folder?.Session ?? ws.Session!;
            for (int i = 0; i < 10; i++)
            {
                await live.CheckNowAsync(default);
                if (File.ReadAllText(remote) == updated && live.CanDetach) break;
                await Task.Delay(250);
            }
            Assert.Equal(updated, File.ReadAllText(remote));
            Assert.True(live.CanDetach, live.Engine.Activity + " pending=" + live.Engine.HasPendingLocalWork);
            await ws.PauseAsync();
            await Detach(ws);
            Assert.False(DrivePolicy.Registered(root));
            Assert.Equal(updated, File.ReadAllText(local));
        }
        finally
        {
            if (extra != null) DrivePolicy.Unregister(extra);
            if (main != null) DrivePolicy.Unregister(main);
        }
    }

    [Theory]
    [InlineData("keep.txt")]
    [InlineData("new.txt")]
    public async Task QueuedWriteBlocksPausedDetach(string name)
    {
        var root = Directory.CreateDirectory(Path.Combine(home, "Queued")).FullName;
        string? primary = null;
        try
        {
            await using var ws = new Workspace(Path.Combine(home, "Desktop"));
            await ws.StartLabAsync(false, default);
            primary = ws.Profile!.Root;
            File.WriteAllText(Path.Combine(root, "keep.txt"), "keep");
            await ws.AddFolderAsync(await ws.PreviewFolderAsync(root, default), default);
            var folder = Assert.Single(ws.Companions);
            var live = folder.Session!;
            await live.CheckNowAsync(default);
            var path = Path.Combine(root, name);
            File.WriteAllText(path, "changed before pause");
            Assert.True(SpinWait.SpinUntil(() => live.Engine.QueuedFiles().Contains(path), 2500));
            await ws.PauseAsync();
            Assert.False(File.Exists(folder.CleanPause));
            Assert.Equal("Pending", (await Assert.ThrowsAsync<DriveException>(() => ws.DetachCompanionAsync(folder))).Code);
            Assert.True(DrivePolicy.Registered(root));
            Assert.Equal("changed before pause", File.ReadAllText(path));
        }
        finally
        {
            DrivePolicy.Unregister(root);
            if (primary != null) DrivePolicy.Unregister(primary);
        }
    }

    [Fact]
    public async Task PlaygroundFoldersSurviveRestartAndRejectNestedOrChangedSelections()
    {
        var location = Path.Combine(home, "Desktop");
        var docs = Directory.CreateDirectory(Path.Combine(home, "Data", "Documents")).FullName;
        var sibling = Directory.CreateDirectory(docs + "2").FullName;
        string? primary = null;
        try
        {
            await using (var first = new Workspace(location))
            {
                await first.StartLabAsync(true, default);
                primary = first.Profile!.Root;
                await Assert.ThrowsAsync<FolderOverlapException>(() => first.PreviewFolderAsync(primary, default));
                var stale = await first.PreviewFolderAsync(docs, default);
                File.WriteAllText(Path.Combine(docs, "note.txt"), "kept");
                await Assert.ThrowsAsync<DriveException>(() => first.AddFolderAsync(stale, default));
                Assert.False(DrivePolicy.Registered(docs));
                await first.AddFolderAsync(await first.PreviewFolderAsync(docs, default), default);
                await Assert.ThrowsAsync<FolderOverlapException>(() => first.PreviewFolderAsync(Path.Combine(docs, "Printing"), default));
                await Assert.ThrowsAsync<FolderOverlapException>(() => first.PreviewFolderAsync(Path.GetDirectoryName(docs)!, default));
                File.WriteAllText(Path.Combine(sibling, "before.txt"), "keep");
                var bad = await Assert.ThrowsAsync<DriveException>(() =>
                    first.PreviewFolderAsync(sibling, default, ConnectionKind.DedicatedDrive));
                Assert.Equal("EmptyDriveRequired", bad.Code);
                File.Delete(Path.Combine(sibling, "before.txt"));
                var changed = await first.PreviewFolderAsync(sibling, default, ConnectionKind.DedicatedDrive);
                File.WriteAllText(Path.Combine(sibling, "after.txt"), "keep");
                await Assert.ThrowsAsync<DriveException>(() => first.AddFolderAsync(changed, default));
                Assert.False(DrivePolicy.Registered(sibling));
                File.Delete(Path.Combine(sibling, "after.txt"));
                await first.AddFolderAsync(await first.PreviewFolderAsync(sibling, default, ConnectionKind.DedicatedDrive), default);
                await Assert.ThrowsAsync<FolderOverlapException>(() => first.PreviewFolderAsync(sibling, default));
                Assert.Equal(2, first.Companions.Count);
                Assert.NotEqual(first.Companions[0].Cloud, first.Companions[1].Cloud);
                await first.PauseAsync();
            }
            await using var second = new Workspace(location);
            Assert.Equal(2, second.Companions.Count);
            Assert.True(second.Companions.Single(f => f.Root == sibling).InSidebar);
            Assert.False(second.Companions.Single(f => f.Root == docs).InSidebar);
            await second.ResumeAsync(default);
            Assert.All(second.Companions, f =>
            {
                Assert.NotNull(f.Session);
                var cls = SyncRootRegistrar.NavigationPaneClsid(DrivePolicy.ShellId(f.Root));
                if (!Guid.TryParse(cls, out _)) return; // no shell integration on headless test hosts
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Classes\CLSID\" + cls);
                if (key != null) Assert.Equal(f.InSidebar ? 1 : 0, key.GetValue("System.IsPinnedToNameSpaceTree"));
            });
            await Assert.ThrowsAsync<FolderOverlapException>(() => second.PreviewFolderAsync(docs, default));
            var empty = second.Companions.Single(f => f.Root == sibling);
            await empty.Session!.CheckNowAsync(default);
            await second.DetachCompanionAsync(empty);
            Assert.False(DrivePolicy.Registered(sibling));
            Assert.True(DrivePolicy.Registered(docs));
            Assert.Equal("kept", File.ReadAllText(Path.Combine(docs, "note.txt")));
        }
        finally
        {
            DrivePolicy.Unregister(docs);
            DrivePolicy.Unregister(sibling);
            if (primary != null) DrivePolicy.Unregister(primary);
        }
    }

    [Fact]
    public async Task PausedWorkspaceSurvivesRestartAndCanDisconnect()
    {
        void CheckShellFolder(string root, string phase)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
            dynamic parent = shell.NameSpace(root);
            Assert.NotNull((object?)parent);
            dynamic entry = parent.ParseName("仅本机");
            Assert.NotNull((object?)entry);
            dynamic local = entry.GetFolder;
            dynamic items = local.Items();
            Assert.Equal(1, (int)items.Count);
            Assert.Equal(Path.Combine(root, "仅本机", "不会上传.txt"), (string)items.Item(0).Path);
            output.WriteLine($"{phase}: Shell directory enumeration {timer.ElapsedMilliseconds} ms");
        }

        var location = Path.Combine(home, "Desktop");
        string path;
        await using (var first = new Workspace(location))
        {
            first.SetPreferences("zh-Hans", "dark", false, true);
            await first.StartLabAsync(true, default);
            path = first.Profile!.Root;
            await first.Session!.Engine.SyncNowAsync();
            await first.PauseAsync();
            Assert.Null(first.Session);
            Assert.True(DrivePolicy.Registered(path));
        }
        try
        {
            CheckShellFolder(path, "Paused");
            await using var second = new Workspace(location);
            Assert.True(second.Profile!.Paused);
            Assert.Equal("zh-Hans", second.Settings.Language);
            Assert.Equal("dark", second.Settings.Theme);
            Assert.False(second.Settings.Motion);
            CheckShellFolder(path, "Restarted while paused");
            await second.ResumeAsync(default);
            await second.Session!.Engine.SyncNowAsync();
            CheckShellFolder(path, "Resumed");
            Assert.True(File.Exists(Path.Combine(second.LabCloud!, "本地笔记.txt")));
            Assert.True(File.Exists(Path.Combine(path, "仅本机", "不会上传.txt")));
            Assert.False(Directory.Exists(Path.Combine(second.LabCloud!, "仅本机")));
            string copy = File.ReadAllText(Path.Combine(path, "本地笔记.txt"));
            await second.DetachAsync();
            Assert.Null(second.Profile);
            Assert.False(DrivePolicy.Registered(path));
            Assert.Equal(copy, File.ReadAllText(Path.Combine(path, "本地笔记.txt")));
        }
        finally { DrivePolicy.Unregister(path); }
    }
}
