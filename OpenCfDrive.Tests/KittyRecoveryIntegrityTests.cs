using KittyDrive.Sync.Safety;
using Microsoft.Data.Sqlite;
using OpenCfDrive.Core.Models;

namespace OpenCfDrive.Tests;

public sealed partial class KittyIntegrationTests
{
    [Fact]
    public async Task SafetyRecoveryRepairsSharedCorruptionOnceAcrossConcurrentSaves()
    {
        var folder = Path.Combine(home, "History");
        var store = new RecoveryStore(folder);
        var source = Path.Combine(Root, "original.txt");
        File.WriteAllText(source, "first");
        store.SaveFile(source, CopyKind.Replaced);
        var original = Assert.Single(store.List());
        var blob = Path.Combine(folder, original.Digest + ".bin");
        File.WriteAllText(blob, "wrong");
        File.WriteAllText(source, "newer");

        var names = Enumerable.Range(0, 4).Select(i => Path.Combine(Root, $"copy{i}.txt")).ToArray();
        foreach (var name in names) File.WriteAllText(name, "first");
        await Task.WhenAll(names.Select(name => Task.Run(() =>
            new RecoveryStore(folder).SaveFile(name, CopyKind.Deleted))));

        Assert.Equal("wrong", File.ReadAllText(Assert.Single(Directory.GetFiles(folder, "*.corrupt"))));
        Assert.Single(Directory.GetFiles(folder, "*.bin"));
        Assert.Equal(names.Length, store.List(kind: CopyKind.Deleted).Count);
        Assert.Equal("first", File.ReadAllText(store.Restore(original, Root)));
        Assert.Equal("newer", File.ReadAllText(source));
        Assert.Empty(Directory.GetFiles(folder, "*.part"));
    }

    [Fact]
    public void SafetyRecoveryLockedBlobIsNotCorruptionAndDoesNotPublishAnotherRecord()
    {
        var folder = Path.Combine(home, "History");
        var store = new RecoveryStore(folder);
        var source = Path.Combine(Root, "draft.txt");
        File.WriteAllText(source, "original");
        store.SaveFile(source, CopyKind.Revision);
        var blob = Assert.Single(Directory.GetFiles(folder, "*.bin"));
        using (File.Open(blob, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => store.SaveFile(source, CopyKind.Deleted));

        Assert.Single(store.List());
        Assert.Equal("original", File.ReadAllText(source));
        Assert.Equal("original", File.ReadAllText(blob));
        Assert.Empty(Directory.GetFiles(folder, "*.corrupt"));
        Assert.Empty(Directory.GetFiles(folder, "*.part"));
    }

    [Fact]
    public void SafetyRecoveryWrongCatalogueLengthCannotSuppressAValidCopy()
    {
        var folder = Path.Combine(home, "History");
        var store = new RecoveryStore(folder);
        var source = Path.Combine(Root, "draft.txt");
        File.WriteAllText(source, "original");
        store.SaveFile(source, CopyKind.Deleted);
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(folder, "history.db"), Pooling = false }.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE Copies SET Size = Size + 1";
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }
        store.SaveFile(source, CopyKind.Deleted);
        store.SaveFile(source, CopyKind.Deleted);
        var rows = store.List();
        Assert.Equal(2, rows.Count);
        Assert.Equal("original", File.ReadAllText(store.Restore(rows[0], Root)));
    }

    [Fact]
    public async Task SafetyRecoveryUnsentImageRepairsTruncatedRevisionAfterEditorReplacement()
    {
        var folder = Path.Combine(home, "History");
        var store = new RecoveryStore(folder);
        var source = Path.Combine(Root, "large.bin");
        using (var writer = File.Create(source))
        {
            writer.SetLength(5 * 1024 * 1024);
            writer.WriteByte(42);
        }
        store.SaveFile(source, CopyKind.Revision);
        var revision = Assert.Single(store.List());
        File.WriteAllText(Path.Combine(folder, revision.Digest + ".bin"), "short");
        using var input = File.OpenRead(source);
        using var image = await store.FreezeAsync(input, LocalFileVersion.Of(input.SafeFileHandle)!.Value, default);
        File.WriteAllText(source, "newer");
        await image.PreserveAsync();
        Assert.Equal(revision.Digest, Assert.Single(store.List(kind: CopyKind.Unsent)).Digest);
        Assert.Equal(42, image.Data.ReadByte());
        Assert.Equal("short", File.ReadAllText(Assert.Single(Directory.GetFiles(folder, "*.corrupt"))));
        Assert.Equal("newer", File.ReadAllText(source));
        using var restored = File.OpenRead(store.Restore(revision, Root));
        Assert.Equal(revision.Size, restored.Length);
        Assert.Equal(42, restored.ReadByte());
        Assert.Empty(Directory.GetFiles(folder, "*.part"));
    }
}
