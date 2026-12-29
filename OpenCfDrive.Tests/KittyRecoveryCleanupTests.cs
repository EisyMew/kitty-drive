using KittyDrive.Sync;
using KittyDrive.Sync.Safety;
using Microsoft.Data.Sqlite;

namespace OpenCfDrive.Tests;

public sealed class KittyRecoveryCleanupTests : IDisposable
{
    private readonly string home = Path.Combine(Environment.GetEnvironmentVariable("KITTY_TEST_HOME") ?? Path.GetTempPath(),
        "KittyDriveTests", Guid.NewGuid().ToString("N"));
    private string History => Path.Combine(home, "History");
    private RecoveryStore Store => new(History);
    private static DateTime Cut => DateTime.UtcNow.AddMinutes(1);

    public KittyRecoveryCleanupTests() => Directory.CreateDirectory(home);
    public void Dispose() => Directory.Delete(home, true);

    private void Save(string path, string text, CopyKind kind = CopyKind.Revision)
    {
        string source = Path.Combine(home, path);
        File.WriteAllText(source, text);
        Store.SaveFile(source, kind);
    }

    private string Blob(SavedCopy item) => Path.Combine(History, item.Digest + ".bin");

    private void ChangeDatabase(string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(History, "history.db"), Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void PreviewIsReadOnlyAndAgeCutoffIsStrict()
    {
        Assert.Equal(new RecoveryUsage(0, 0), Store.GetUsage());
        Assert.Empty(Store.PreviewCleanup(Cut).Candidates);
        Assert.False(Directory.Exists(History));
        Save("one", "old");
        var first = Assert.Single(Store.List());
        Save("one", "newer");
        Assert.Empty(Store.PreviewCleanup(first.Utc).Candidates);
        Assert.Equal(first, Assert.Single(Store.PreviewCleanup(first.Utc.AddTicks(1)).Candidates));
        Assert.Equal(2, Store.List().Count);
        Assert.Equal("old", File.ReadAllText(Blob(first)));
    }

    [Fact]
    public void SharesBytesAcrossPathsAndNeverFreesProtectedKindsLatestOrQuarantine()
    {
        Save("a", "same");
        Save("b", "same");
        Save("a", "shared");
        Save("b", "kept");
        Save("a", "kept");
        Save("b", "latest");
        foreach (var kind in new[] { CopyKind.Deleted, CopyKind.Replaced, CopyKind.Unsent }) Save("test", "shared", kind);
        var quarantine = Path.Combine(History, "old.bin.corrupt");
        File.WriteAllText(quarantine, "quarantined");
        var plan = Store.PreviewCleanup(Cut);
        Assert.Equal(new RecoveryUsage(9, 20), Store.GetUsage());
        Assert.Equal(20, plan.StoredBytes);
        Assert.Equal(4, plan.EligibleCopies);
        Assert.Equal(4, plan.ReclaimableBytes);
        Assert.Equal(new RecoveryCleanupResult(4, 4, 0), Store.ApplyCleanup(plan));
        Assert.Equal("RecoveryChanged", Assert.Throws<DriveException>(() => Store.ApplyCleanup(plan)).Code);
        Assert.Equal(new RecoveryUsage(5, 16), Store.GetUsage());
        Assert.Equal(3, Directory.GetFiles(History, "*.bin").Length);
        Assert.Equal("quarantined", File.ReadAllText(quarantine));
        foreach (var copy in Store.List())
            Assert.Equal(copy.Kind == CopyKind.Revision ? Path.GetFileName(copy.Original) == "a" ? "kept" : "latest" :
                "shared", File.ReadAllText(Blob(copy)));
        Assert.Empty(Store.PreviewCleanup(Cut).Candidates);
    }

    [Fact]
    public void ASecondStoreCannotReuseAnOldPlanAfterSavingTheSameContent()
    {
        Save("a", "old");
        Save("a", "new");
        var plan = Store.PreviewCleanup(Cut);
        Save("b", "old", CopyKind.Unsent);
        Assert.Equal("RecoveryChanged", Assert.Throws<DriveException>(() => Store.ApplyCleanup(plan)).Code);
        Assert.Equal(3, Store.List().Count);
        var current = Store.PreviewCleanup(Cut);
        Assert.Equal(0, current.ReclaimableBytes);
        Assert.Equal(new RecoveryCleanupResult(1, 0, 0), Store.ApplyCleanup(current));
        Assert.Equal("old", File.ReadAllText(Blob(Assert.Single(Store.List(kind: CopyKind.Unsent)))));
    }

    [Theory]
    [InlineData("old")]
    [InlineData("latest")]
    [InlineData("busy")]
    [InlineData("cancel")]
    [InlineData("database")]
    public void InterruptedOrUnsafeBatchLeavesEveryRecordAndFileInPlace(string reason)
    {
        Save("a", "old");
        Save("a", "new");
        var plan = Store.PreviewCleanup(Cut);
        var latest = Blob(Store.List()[0]);
        var old = Blob(Assert.Single(plan.Candidates));
        if (reason == "busy")
        {
            using var reader = File.OpenRead(old);
            Assert.ThrowsAny<IOException>(() => Store.ApplyCleanup(plan));
        }
        else if (reason == "cancel")
            Assert.Throws<OperationCanceledException>(() => Store.ApplyCleanup(plan, new CancellationToken(true)));
        else if (reason == "database")
        {
            ChangeDatabase("CREATE TRIGGER fail BEFORE DELETE ON Copies BEGIN SELECT RAISE(ABORT,'full'); END;");
            Assert.ThrowsAny<IOException>(() => Store.ApplyCleanup(plan));
        }
        else
        {
            File.WriteAllText(reason == "old" ? old : latest, "bad");
            Assert.Equal("RecoveryCorrupt", Assert.Throws<DriveException>(() => Store.ApplyCleanup(plan)).Code);
        }
        Assert.Equal(2, Store.List().Count);
        Assert.Equal(reason == "old" ? "bad" : "old", File.ReadAllText(old));
        Assert.Equal(reason == "latest" ? "bad" : "new", File.ReadAllText(latest));
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("deleted")]
    [InlineData("reused")]
    public void RestartAfterCommittedRemovalRequiresConfirmationAndChecksReferences(string state)
    {
        Save("a", "old");
        Save("a", "new");
        var old = Blob(Assert.Single(Store.PreviewCleanup(Cut).Candidates));
        ChangeDatabase("""
            CREATE TABLE PendingCleanup(Digest TEXT PRIMARY KEY COLLATE NOCASE, Size INTEGER NOT NULL);
            INSERT INTO PendingCleanup SELECT Digest,Size FROM Copies WHERE Id=1;
            DELETE FROM Copies WHERE Id=1;
            """);
        if (state == "deleted") File.Delete(old);
        if (state == "reused") Save("b", "old", CopyKind.Unsent);
        var retry = Store.PreviewCleanup(Cut);
        Assert.Empty(retry.Candidates);
        Assert.Equal(state != "deleted", File.Exists(old));
        Assert.Equal(state == "reused" ? 0 : 1, retry.PendingFiles);
        Assert.Equal(state == "pending" ? 3 : 0, retry.ReclaimableBytes);
        Assert.Equal(new RecoveryCleanupResult(0, retry.ReclaimableBytes, 0), Store.ApplyCleanup(retry));
        Assert.Equal(state == "reused", File.Exists(old));
        Assert.Equal(0, Store.PreviewCleanup(Cut).PendingFiles);
    }

    [Fact]
    public async Task CleanupYieldsToAnInFlightPublisherBeforeRemovingItsBlob()
    {
        Save("a", "old");
        Save("a", "new");
        var plan = Store.PreviewCleanup(Cut);
        var item = Assert.Single(plan.Candidates);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var publisher = Task.Run(() =>
        {
            using var gate = new Mutex(false, @"Global\KittyDrive.Recovery." + item.Digest,
                new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false });
            Assert.True(gate.WaitOne(TimeSpan.FromSeconds(10)));
            try
            {
                held.SetResult();
                Assert.True(release.Wait(TimeSpan.FromSeconds(15)));
            }
            finally { gate.ReleaseMutex(); }
        });
        try
        {
            await held.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.ThrowsAny<IOException>(() => Store.ApplyCleanup(plan));
            Assert.Equal(2, Store.List().Count);
            Assert.Equal("old", File.ReadAllText(Blob(item)));
        }
        finally { release.Set(); await publisher; }
        Assert.Equal(new RecoveryCleanupResult(1, 3, 0), Store.ApplyCleanup(plan));
    }

    [Fact]
    public void LedgerFailureAfterUnlinkReportsPendingAndCanBeAcknowledgedAfterRestart()
    {
        Save("a", "old");
        Save("a", "new");
        ChangeDatabase("""
            CREATE TABLE PendingCleanup(Digest TEXT PRIMARY KEY COLLATE NOCASE, Size INTEGER NOT NULL);
            CREATE TRIGGER fail AFTER DELETE ON PendingCleanup BEGIN SELECT RAISE(ABORT,'full'); END;
            """);
        var plan = Store.PreviewCleanup(Cut);
        var old = Blob(Assert.Single(plan.Candidates));
        Assert.Equal(new RecoveryCleanupResult(1, 3, 1), Store.ApplyCleanup(plan));
        Assert.False(File.Exists(old));
        Assert.Equal("new", File.ReadAllText(Blob(Assert.Single(Store.List()))));
        ChangeDatabase("DROP TRIGGER fail");
        var retry = Store.PreviewCleanup(Cut);
        Assert.Equal(1, retry.PendingFiles);
        Assert.Equal(0, retry.ReclaimableBytes);
        Assert.Equal(new RecoveryCleanupResult(0, 0, 0), Store.ApplyCleanup(retry));
    }

    [Fact]
    public void CorruptPendingBlobCanBeExcludedWithoutLosingTheRetryMarker()
    {
        Save("a", "old");
        Save("a", "new");
        var item = Assert.Single(Store.PreviewCleanup(Cut).Candidates);
        ChangeDatabase("""
            CREATE TABLE PendingCleanup(Digest TEXT PRIMARY KEY COLLATE NOCASE, Size INTEGER NOT NULL);
            INSERT INTO PendingCleanup SELECT Digest,Size FROM Copies WHERE Id=1;
            DELETE FROM Copies WHERE Id=1;
            """);
        File.WriteAllText(Blob(item), "bad");
        Save("b", "first");
        Save("b", "second");
        var plan = Store.PreviewCleanup(Cut);
        var error = Assert.Throws<DriveException>(() => Store.ApplyCleanup(plan));
        Assert.Equal(item.Digest, RecoveryStore.BlockedDigest(error));
        var retry = Store.PreviewCleanup(Cut, excludedDigests: [item.Digest]);
        Assert.Equal(1, retry.SkippedPendingFiles);
        Assert.Equal(0, retry.PendingFiles);
        Assert.Equal(new RecoveryCleanupResult(1, 5, 0), Store.ApplyCleanup(retry));
        Assert.Equal("bad", File.ReadAllText(Blob(item)));
        Assert.Equal(1, Store.PreviewCleanup(Cut).PendingFiles);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void SkippingDamageRequiresNewConsentAndRetainsTheEntirePath(bool latest, bool missing)
    {
        Save("a", "old");
        Save("a", "mid");
        Save("a", "new");
        var bad = Store.List()[latest ? 0 : 2];
        if (missing) File.Delete(Blob(bad));
        else File.WriteAllText(Blob(bad), "bad");
        Save("b", "first");
        Save("b", "second");
        var plan = Store.PreviewCleanup(Cut);
        var error = Assert.Throws<DriveException>(() => Store.ApplyCleanup(plan));
        Assert.Equal(bad.Digest, RecoveryStore.BlockedDigest(error));
        var skip = new HashSet<string> { bad.Digest };
        var retry = Store.PreviewCleanup(Cut, excludedDigests: skip);
        skip.Clear();
        Assert.Equal(1, retry.SkippedPathCount);
        Assert.Equal(bad.Original, Assert.Single(retry.SkippedPaths));
        Assert.Equal(Path.Combine(home, "b"), Assert.Single(retry.Candidates).Original);
        Assert.Equal(5, Store.List().Count);
        Assert.Equal(new RecoveryCleanupResult(1, 5, 0), Store.ApplyCleanup(retry));
        Assert.Equal(3, Store.List().Count(c => c.Original == bad.Original));
        Assert.Equal(!missing, File.Exists(Blob(bad)));
        if (!missing) Assert.Equal("bad", File.ReadAllText(Blob(bad)));
        var onlyDamage = Store.PreviewCleanup(Cut, excludedDigests: [bad.Digest]);
        Assert.Empty(onlyDamage.Candidates);
        Assert.Equal(bad.Original, Assert.Single(onlyDamage.SkippedPaths));
        Assert.Equal(2, Store.PreviewCleanup(Cut).EligibleCopies);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FirstReadRollsBackAHotJournalWithoutMigratingTheCatalogue(bool preview)
    {
        Save("a", "old");
        Save("a", "new");
        ChangeDatabase("DROP INDEX ByKind");
        var dbPath = Path.Combine(History, "history.db");
        var crash = Directory.CreateDirectory(Path.Combine(home, "AfterCrash")).FullName;
        var snapshot = Path.Combine(crash, "history.db");
        // Freeze real SQLite files after dirty pages spill but prior to COMMIT.
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = dbPath, Pooling = false }.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode=DELETE;
                PRAGMA synchronous=FULL;
                PRAGMA cache_size=1;
                PRAGMA cache_spill=ON;
                BEGIN IMMEDIATE;
                DELETE FROM Copies;
                CREATE TABLE Spill(Data BLOB);
                INSERT INTO Spill VALUES(zeroblob(262144));
                """;
            cmd.ExecuteNonQuery();
            File.Copy(dbPath, snapshot);
            File.Copy(dbPath + "-journal", snapshot + "-journal");
        }
        using (var probe = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = snapshot, Pooling = false, Mode = SqliteOpenMode.ReadOnly }.ToString()))
        {
            var error = Assert.Throws<SqliteException>(() =>
            {
                probe.Open();
                using var cmd = probe.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM Copies";
                cmd.ExecuteScalar();
            });
            Assert.Equal(776, error.SqliteExtendedErrorCode);
        }
        var recovered = new RecoveryStore(crash);
        if (preview) Assert.Single(recovered.PreviewCleanup(Cut).Candidates);
        else Assert.Equal(new RecoveryUsage(2, 6), recovered.GetUsage());
        Assert.False(File.Exists(snapshot + "-journal"));
        using var check = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = snapshot, Pooling = false, Mode = SqliteOpenMode.ReadOnly }.ToString());
        check.Open();
        using var lookup = check.CreateCommand();
        lookup.CommandText = "SELECT 1 FROM sqlite_master WHERE name IN ('ByKind','Spill')";
        Assert.Null(lookup.ExecuteScalar());
    }

    [Fact]
    public void BatchBoundaryCountsOnlyBytesFreedByThisConfirmation()
    {
        Save("a", "A");
        Save("a", "B");
        ChangeDatabase("""
            WITH RECURSIVE seq(i) AS (VALUES(3) UNION ALL SELECT i+1 FROM seq WHERE i<102)
            INSERT INTO Copies(Original,Kind,Utc,Size,Digest)
            SELECT Original,Kind,Utc,Size,Digest FROM seq JOIN Copies ON Copies.Id=2-(i%2);
            """);
        var plan = Store.PreviewCleanup(Cut);
        Assert.Equal(101, plan.EligibleCopies);
        Assert.Equal(100, plan.Candidates.Count);
        Assert.Equal(new RecoveryCleanupResult(100, 0, 0), Store.ApplyCleanup(plan));
        var remaining = Store.PreviewCleanup(Cut);
        Assert.Single(remaining.Candidates);
        Assert.Equal(new RecoveryCleanupResult(1, 1, 0), Store.ApplyCleanup(remaining));
        Assert.Equal("B", File.ReadAllText(Blob(Assert.Single(Store.List()))));
    }
}
