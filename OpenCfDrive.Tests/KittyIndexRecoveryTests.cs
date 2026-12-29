using KittyDrive.Sync;
using KittyDrive.Sync.Host;
using KittyDrive.Sync.Safety;
using Microsoft.Data.Sqlite;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Tests;

public sealed partial class KittyIntegrationTests
{
    [Fact]
    public async Task IndexRecoveryClosingDuringExplorerEnumerationPublishesSnapshot()
    {
        for (int i = 0; i < 4; i++)
        {
            await using var app = new Workspace(Path.Combine(home, "Repair" + i));
            await app.StartLabAsync(false, default);
            var target = app.Session!;
            var db = target.Options.StateFile;
            try
            {
                await target.CheckNowAsync(default);
                await app.PauseAsync();
                Assert.True(File.Exists(db + ".snapshot"));
                Assert.True(File.Exists(db + ".snapshot.json"));
                using var closed = File.Open(db, FileMode.Open, FileAccess.Read, FileShare.None);
            }
            finally
            {
                DrivePolicy.Unregister(target.Options.Folder);
            }
        }
    }

    [Fact]
    public void IndexRecoveryAllowsLocalEfsMetadataButNeverEncryptedUploadCandidates()
    {
        const FileAttributes encrypted = FileAttributes.Archive | FileAttributes.Encrypted;
        Assert.True(LocalFileVersion.IsOrdinaryFile(encrypted, forUpload: false));
        Assert.False(LocalFileVersion.IsOrdinaryFile(encrypted, forUpload: true));
        foreach (var forbidden in new[] { FileAttributes.ReparsePoint, FileAttributes.Directory, FileAttributes.Offline })
            Assert.False(LocalFileVersion.IsOrdinaryFile(encrypted | forbidden, forUpload: false));
    }

    private async Task<string> CloseForRecoveryAsync()
    {
        File.WriteAllText(Path.Combine(Root, "keep.txt"), "on both sides");
        await StartAsync();
        await Until(() => File.Exists(Path.Combine(Cloud, "keep.txt")));
        string key = session!.Backend.RemoteKey;
        await session.DisposeAsync();
        session = null;
        Assert.True(File.Exists(Options.StateFile + ".snapshot"));
        return key;
    }

    [Fact]
    public async Task IndexRecoveryRollsBackHotJournalOnlyOnStart()
    {
        string key = await CloseForRecoveryAsync();
        string db = Options.StateFile;
        string receipt = db + ".snapshot.json";
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(receipt));
        string ticket = json.RootElement.GetProperty("Id").GetString()!;
        string staging = Path.Combine(home, "dirty.db");
        File.Copy(db, staging);
        // Freeze a real DELETE-mode transaction after dirty pages reached disk.
        using (var writer = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = staging, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
        {
            writer.Open();
            using var cmd = writer.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode=DELETE;
                PRAGMA synchronous=FULL;
                PRAGMA cache_size=1;
                PRAGMA cache_spill=ON;
                DROP INDEX idx_files_directories;
                BEGIN IMMEDIATE;
                DELETE FROM Config;
                DELETE FROM Files;
                CREATE TABLE Spill(Data BLOB);
                INSERT INTO Spill VALUES(zeroblob(262144));
                """;
            cmd.ExecuteNonQuery();
            File.Copy(staging, db, true);
            File.Copy(staging + "-journal", db + "-journal");
        }
        Assert.Null(await IndexRecovery.ProbeAsync(Options, key));
        await Assert.ThrowsAsync<DriveException>(() => IndexRecovery.RestoreAsync(Options, key, ticket));
        Assert.True(File.Exists(receipt));
        Assert.True(File.Exists(db + "-journal"));
        using var lease = File.Open(db + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using (var readOnly = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = db, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        {
            var error = Assert.Throws<SqliteException>(() =>
            {
                readOnly.Open();
                using var cmd = readOnly.CreateCommand();
                cmd.CommandText = "PRAGMA quick_check(1)";
                cmd.ExecuteScalar();
            });
            Assert.Equal(776, error.SqliteExtendedErrorCode);
        }
        // A failure to retire the previous ticket must precede any write.
        using (File.OpenRead(receipt))
            Assert.Equal("IndexBusy", Assert.Throws<DriveException>(() =>
                IndexRecovery.BeforeOpen(Options, key, true, default)).Code);
        Assert.True(File.Exists(db + "-journal"));
        IndexRecovery.BeforeOpen(Options, key, true, default);
        Assert.False(File.Exists(receipt));
        Assert.False(File.Exists(db + "-journal"));
        using var check = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = db, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        check.Open();
        using var query = check.CreateCommand();
        query.CommandText = "SELECT 1 FROM sqlite_schema WHERE name IN ('idx_files_directories', 'Spill')";
        Assert.Null(query.ExecuteScalar());
        query.CommandText = "SELECT COUNT(*) FROM Files WHERE RemotePath='keep.txt'";
        Assert.Equal(1L, query.ExecuteScalar());
    }

    [Fact]
    public async Task IndexRecoveryOnlyAcceptsLastClosedRootAndPreservesDamagedOriginal()
    {
        string key = await CloseForRecoveryAsync();
        string db = Options.StateFile;
        Assert.Null(await IndexRecovery.ProbeAsync(Options, key));
        File.WriteAllText(db + ".lock", "legacy lease");
        File.WriteAllText(db, "broken");
        Assert.Null(await IndexRecovery.ProbeAsync(Options, "other:"));
        Assert.Null(await IndexRecovery.ProbeAsync(Options with { Exclusions = [] }, key));
        Assert.Null(await IndexRecovery.ProbeAsync(Options with { DeleteThreshold = 1 }, key));
        using (var backend = new LabBackend(Lab, policy))
            await Assert.ThrowsAsync<InvalidDataException>(() => DriveSession.StartAsync(Options, backend));
        string ticket = Assert.IsType<string>(await IndexRecovery.ProbeAsync(Options, key));
        int calls = 0;
        void BeforeReplace()
        {
            ++calls;
            Assert.Equal("broken", File.ReadAllText(db));
            Assert.Throws<IOException>(() => File.Open(db + ".lock", FileMode.Open, FileAccess.Read, FileShare.None));
        }
        var canceled = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            IndexRecovery.RestoreAsync(Options, key, ticket, canceled));
        using (File.Open(db, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal("IndexBusy", (await Assert.ThrowsAsync<DriveException>(() =>
                IndexRecovery.ProbeAsync(Options, key))).Code);
            Assert.Equal("IndexBusy", (await Assert.ThrowsAsync<DriveException>(() =>
                IndexRecovery.RestoreAsync(Options, key, ticket, beforeReplace: BeforeReplace))).Code);
        }
        Assert.Equal(0, calls);
        Assert.Equal("broken", File.ReadAllText(db));
        File.WriteAllText(Path.Combine(Root, "keep.txt"), "while stopped");
        string archive = await IndexRecovery.RestoreAsync(Options, key, ticket, beforeReplace: BeforeReplace);
        Assert.Equal(1, calls);
        Assert.Equal("broken", File.ReadAllText(Path.Combine(archive, Path.GetFileName(db))));
        Assert.Equal("on both sides", File.ReadAllText(Path.Combine(Cloud, "keep.txt")));
        Assert.Null(await IndexRecovery.ProbeAsync(Options, key));
        await Assert.ThrowsAsync<DriveException>(() =>
            IndexRecovery.RestoreAsync(Options, key, ticket, beforeReplace: BeforeReplace));
        Assert.Equal(1, calls);
        await StartAsync(reopen: true);
        await Until(() => File.ReadAllText(Path.Combine(Cloud, "keep.txt")) == "while stopped");
        await session!.DisposeAsync();
        session = null;
        Assert.Equal("legacy lease", File.ReadAllText(db + ".lock"));
        File.Delete(db);
        string next = Assert.IsType<string>(await IndexRecovery.ProbeAsync(Options, key));
        Assert.NotEqual(ticket, next);
        await Assert.ThrowsAsync<DriveException>(() => IndexRecovery.RestoreAsync(Options, key, ticket));
        Assert.False(File.Exists(db));
        var missing = await IndexRecovery.RestoreAsync(Options, key, next);
        Assert.True(File.Exists(Path.Combine(missing, "missing.txt")));
        await StartAsync(reopen: true);
        Assert.Equal("while stopped", File.ReadAllText(Path.Combine(Root, "keep.txt")));
    }

    [Fact]
    public async Task IndexRecoveryRefusesAnotherRootAndNewerLegacyGeneration()
    {
        string key = await CloseForRecoveryAsync();
        var other = Options with { Folder = Directory.CreateDirectory(Path.Combine(home, "Other")).FullName };
        foreach (string suffix in new[] { ".lock", ".snapshot", ".snapshot.json" })
            File.Copy(Options.StateFile + suffix, other.StateFile + suffix);
        Assert.Null(await IndexRecovery.ProbeAsync(other, key));

        // A client predating the ticket wrote the index, then a page was lost.
        var db = Options.StateFile;
        var legacy = SqliteMetadataStore.Open(db, true, key);
        legacy.SetConfig("newer", "must not roll back");
        SqliteMetadataStore.ReleasePool(db);
        Assert.Null(await IndexRecovery.ProbeAsync(Options, key));
        using (var main = File.OpenWrite(db)) main.SetLength(1024);
        Assert.Null(await IndexRecovery.ProbeAsync(Options, key));
        Assert.Equal(1024, new FileInfo(db).Length);
    }

    [Fact]
    public async Task IndexRecoveryRejectsHotJournalSwappedBackupAndExpiredLease()
    {
        string key = await CloseForRecoveryAsync();
        string db = Options.StateFile;
        string snapshot = db + ".snapshot";
        File.WriteAllText(db, "broken");
        string ticket = Assert.IsType<string>(await IndexRecovery.ProbeAsync(Options, key));
        string alias = Path.Combine(home, "alias");
        foreach (string file in new[] { db, snapshot })
        {
            Assert.True(CreateHardLink(alias, file, IntPtr.Zero));
            Assert.Null(await IndexRecovery.ProbeAsync(Options, key));
            await Assert.ThrowsAsync<DriveException>(() => IndexRecovery.RestoreAsync(Options, key, ticket));
            File.Delete(alias);
        }
        File.WriteAllText(db + "-wal", "not checkpointed");
        Assert.Null(await IndexRecovery.ProbeAsync(Options, key));
        await Assert.ThrowsAsync<DriveException>(() => IndexRecovery.RestoreAsync(Options, key, ticket));
        File.Delete(db + "-wal");
        File.Copy(snapshot, db, true);
        File.WriteAllText(snapshot, "bad copy");
        await StartAsync(reopen: true);
        using (File.Open(snapshot, FileMode.Open, FileAccess.Read, FileShare.None))
            await session!.DisposeAsync(); // publishing the new copy fails; the old ticket is already invalid
        session = null;
        File.Copy(db, snapshot, true);
        File.WriteAllText(db, "broken again");
        Assert.Null(await IndexRecovery.ProbeAsync(Options, key));
        await Assert.ThrowsAsync<DriveException>(() => IndexRecovery.RestoreAsync(Options, key, ticket));
        Assert.Equal("broken again", File.ReadAllText(db));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool CreateHardLink(string path, string existing, IntPtr attributes);

    [Fact]
    public async Task IndexRecoveryKeepsQueuedMovesAndReviewGuards()
    {
        string key = await CloseForRecoveryAsync();
        string db = Options.StateFile;
        var store = new SqliteMetadataStore(db);
        using (var lease = File.Open(db + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            IndexRecovery.BeforeOpen(Options, key, true, default);
            store.AddPendingChange(PendingChangeKind.Rename, "keep.txt", Path.Combine(Root, "keep.txt"),
                Path.Combine(Root, "next.txt"));
            var guard = new DrivePolicy(threshold: 2);
            guard.RestoreReviewGuards(store);
            Assert.False(guard.CanApplyDeletes(true, ["one", "two"]));
            Assert.True(guard.Approve(Assert.Single(guard.Waiting).Key));
            SqliteMetadataStore.ReleasePool(db);
            IndexRecovery.Save(Options, key);
        }
        File.WriteAllText(db, "broken");
        string ticket = Assert.IsType<string>(await IndexRecovery.ProbeAsync(Options, key));
        string snapshot = db + ".snapshot";
        byte[] intact = File.ReadAllBytes(snapshot);
        File.WriteAllText(snapshot, "invalid");
        await Assert.ThrowsAsync<DriveException>(() => IndexRecovery.RestoreAsync(Options, key, ticket));
        Assert.Equal("broken", File.ReadAllText(db));
        File.WriteAllBytes(snapshot, intact);
        await IndexRecovery.RestoreAsync(Options, key, ticket);
        var row = Assert.Single(store.GetPendingChanges());
        Assert.Equal(Path.Combine(Root, "next.txt"), row.NewLocalPath);
        var restored = new DrivePolicy(threshold: 2);
        restored.RestoreReviewGuards(store);
        Assert.False(restored.CanApplyDeletes(true, ["one", "two"]));
        Assert.False(restored.CanApplyDeletes(true, ["one"]));
    }
}
