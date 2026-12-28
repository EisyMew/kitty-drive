using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Tests;

/// <summary>
/// Which listed folders the background sync keeps listing every run: those
/// with something local to protect (a downloaded file, a pinned folder, or an
/// edited file), and the root; the rest are online-only and are listed when
/// they are opened.
/// </summary>
public class HoldsLocalFilesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "opencfdrive-holds-local", Guid.NewGuid().ToString("N"));
    private readonly SqliteMetadataStore _store;

    public HoldsLocalFilesTests()
    {
        Directory.CreateDirectory(_root);
        _store = new SqliteMetadataStore(Path.Combine(_root, "state.db"));
        _store.Initialize();
    }

    // What the attributes say about a file's data: all on the server
    // (RECALL_ON_DATA_ACCESS set), or here (downloaded, edited or plain).
    private static bool OnlineOnly(string path) => false;

    private static bool Edited(string path) => true;

    [Fact]
    public async Task IdlePollReusesOnlyUnchangedCompletePresence()
    {
        var cache = new FolderPresenceCache();
        _store.UpsertFiles([new("docs/n", "local", "docs/n", 0, true, false, 1, null)]);
        int calls = 0;
        bool Probe(string path) { calls++; return true; }
        (await cache.ReadAsync(_store, false, Probe, [], default)).Add("pending");
        Assert.DoesNotContain("pending", await cache.ReadAsync(_store, false, Probe, [], default));
        Assert.Equal(1, calls);
        cache.Invalidate();
        await cache.ReadAsync(_store, false, Probe, [], default);
        Assert.Equal(2, calls);
        await cache.ReadAsync(_store, true, Probe, ["missing"], default);
        await cache.ReadAsync(_store, false, Probe, [], default);
        Assert.Equal(4, calls);
        await cache.ReadAsync(_store, true, _ => { cache.Invalidate(); return true; }, [], default);
        await cache.ReadAsync(_store, false, Probe, [], default);
        Assert.Equal(5, calls);
        _store.DeleteByRemotePath("docs/n");
        Assert.DoesNotContain("docs", await cache.ReadAsync(_store, false, Probe, [], default));
    }

    [Fact]
    public void ParentWalkUsesTheRemotePathAcrossPagesAndDifferentLocalNames()
    {
        _store.UpsertFiles(Enumerable.Range(0, 2080).Select(i => new FileRow(
            ((i % 5) switch { 0 => "音乐/🎵 共同/", 1 => "音乐/🎵 共同长/", 2 => "", _ => "a/" }) + $"track{i}.mp3",
            $"unrelated{i}", "", 0, true, false, 1, null)).ToArray());
        var rows = _store.ReadPaths(true).Select(x => (FolderPollSchedule.ParentOf(x.RemotePath), x.LocalPath));
        Assert.Equal(rows.ToArray(), _store.ReadFileParents(default).ToArray());
        using var stop = new CancellationTokenSource();
        using var walk = _store.ReadFileParents(stop.Token).GetEnumerator();
        Assert.True(walk.MoveNext());
        stop.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => walk.MoveNext());
    }

    [Fact]
    public async Task RenamingAFileOnlyChecksTheTwoNamesButUnknownAndDirectoryMovesStillRebuild()
    {
        _store.UpsertFiles(Enumerable.Range(0, 24).Select(i =>
            new FileRow($"doc/{i}", $"p{i}", "", 0, true, false, 1, null)).ToArray());
        var cache = new FolderPresenceCache();
        await cache.ReadAsync(_store, false, OnlineOnly, [], default);
        for (int i = 0; i < 10_000; i++)
            cache.Rename("tmp", "src/tmp", "draft", "dest/file", FileAttributes.Normal);
        int probes = 0;
        var local = await cache.ReadAsync(_store, false, p => { probes++; return p == "draft"; }, [], default);
        Assert.Equal(2, probes);
        Assert.Contains("dest", local);
        foreach (FileAttributes? attributes in new FileAttributes?[] { null, FileAttributes.Directory })
        {
            cache.Rename("old", "old", "new", "new", attributes);
            probes = 0;
            await cache.ReadAsync(_store, false, _ => { probes++; return false; }, [], default);
            Assert.Equal(24, probes);
        }
    }

    [Fact]
    public void TheRootIsAlwaysLocal() =>
        Assert.Contains("", CloudSyncEngine.LocalDirectories(_store, OnlineOnly));

    [Fact]
    public void APinnedFolderIsLocal()
    {
        var directory = Path.Combine(_root, "pinned");
        Directory.CreateDirectory(directory);
        File.SetAttributes(directory, File.GetAttributes(directory) | (FileAttributes)0x00080000);

        Assert.True(CloudSyncEngine.IsPinned(directory));
    }

    [Fact]
    public void AFileEditedSinceItsLastSyncMakesItsFolderLocal()
    {
        var directory = Path.Combine(_root, "edited");
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "a.txt");
        File.WriteAllText(file, "z");
        _store.UpsertFile("edited/a.txt", file, "edited/a.txt", 0, isPlaceholder: true, isDirectory: false, size: 1, modifiedUtc: DateTimeOffset.UtcNow, inSync: true);

        Assert.Contains("edited", CloudSyncEngine.LocalDirectories(_store, Edited));
    }

    [Fact]
    public void AFolderOfOnlineOnlyPlaceholdersIsNotLocal()
    {
        var directory = Path.Combine(_root, "online");
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "a.txt");
        File.WriteAllText(file, "z");
        var modified = DateTimeOffset.UtcNow;
        var info = new FileInfo(file);
        _store.UpsertFile("online/a.txt", file, "online/a.txt", 0, isPlaceholder: true, isDirectory: false, size: info.Length, modifiedUtc: modified, inSync: true, localSize: info.Length, localWriteUtc: info.LastWriteTimeUtc);

        Assert.DoesNotContain("online", CloudSyncEngine.LocalDirectories(_store, OnlineOnly));
    }

    [Fact]
    public void ADownloadedFileDeepBelow_MakesEveryFolderAboveItLocal_ButNotItsSibling()
    {
        var deep = Path.Combine(_root, "a", "b", "c");
        Directory.CreateDirectory(deep);
        Directory.CreateDirectory(Path.Combine(_root, "a", "sibling"));
        var file = Path.Combine(deep, "f.txt");
        File.WriteAllText(file, "z");
        var other = Path.Combine(_root, "a", "sibling", "g.txt");
        File.WriteAllText(other, "z");
        _store.UpsertFile("a/b/c/f.txt", file, "a/b/c/f.txt", 0, isPlaceholder: true, isDirectory: false, size: 1, modifiedUtc: DateTimeOffset.UtcNow, inSync: true);
        _store.UpsertFile("a/sibling/g.txt", other, "a/sibling/g.txt", 0, isPlaceholder: true, isDirectory: false, size: 1, modifiedUtc: DateTimeOffset.UtcNow, inSync: true);

        // Only f.txt's data is here.
        var local = CloudSyncEngine.LocalDirectories(_store, hasLocalData: path => path == file);

        Assert.Equal(["", "a", "a/b", "a/b/c"], local.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ByItsAttributes_APlainFileHoldsLocalData_AndAMissingOneDoesNot()
    {
        var file = Path.Combine(_root, "plain.txt");
        File.WriteAllText(file, "z");

        Assert.True(CloudPlaceholderService.HasLocalData(file));
        Assert.False(CloudPlaceholderService.HasLocalData(Path.Combine(_root, "missing.txt")));
        Assert.False(CloudPlaceholderService.HasLocalData(_root));
    }

    public void Dispose()
    {
        SqliteMetadataStore.Delete(_store.DbPath);
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // ignored
        }
    }
}
