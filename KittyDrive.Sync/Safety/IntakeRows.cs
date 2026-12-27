using Microsoft.Data.Sqlite;
using System.Collections;
using System.Text.Json;

namespace KittyDrive.Sync.Safety;

// Small plans stay in memory. SQLite's empty filename opens a private temporary
// file that disappears when the (non-pooled) connection closes.
internal sealed class IntakeRows : IReadOnlyList<IntakeRow>, IDisposable
{
    private const int Threshold = 8192;
    private readonly List<IntakeRow> small = [];
    private readonly int[] counts = new int[Enum.GetValues<IntakeKind>().Length];
    private SqliteConnection? db;
    private SqliteCommand? insert;
    public int Count { get; private set; }
    public int Total(IntakeKind kind) => counts[(int)kind];
    public bool AudioLimitReached { get; set; }
    public long Bytes { get; private set; }
    internal bool OnDisk => db != null;

    public void Add(IntakeRow row)
    {
        if (Count == Threshold)
        {
            db = new SqliteConnection("Data Source=;Pooling=False");
            db.Open();
            using var init = db.CreateCommand();
            init.CommandText = """
                PRAGMA cache_size=-4096;
                PRAGMA temp_store=FILE;
                CREATE TABLE Plan(Id INTEGER PRIMARY KEY, Path TEXT NOT NULL, Kind INTEGER, Payload BLOB);
                BEGIN;
                """;
            init.ExecuteNonQuery();
            insert = db.CreateCommand();
            insert.CommandText = "INSERT INTO Plan(Path, Kind, Payload) VALUES ($path, $kind, $row)";
            insert.Parameters.Add("$path", SqliteType.Text);
            insert.Parameters.Add("$kind", SqliteType.Integer);
            insert.Parameters.Add("$row", SqliteType.Blob);
            foreach (var old in small) Write(old);
            small.Clear();
        }
        if (db == null) small.Add(row);
        else Write(row);
        counts[(int)row.Kind]++;
        if (row.Kind == IntakeKind.Upload) Bytes = checked(Bytes + row.Size);
        Count++;
    }

    private void Write(IntakeRow row)
    {
        insert!.Parameters[0].Value = row.Relative;
        insert.Parameters[1].Value = (int)row.Kind;
        insert.Parameters[2].Value = JsonSerializer.SerializeToUtf8Bytes(row);
        insert.ExecuteNonQuery();
    }

    public void Complete()
    {
        if (db == null) return;
        insert!.Dispose();
        insert = null;
        using var cmd = db.CreateCommand();
        cmd.CommandText = "COMMIT; CREATE INDEX plan_path ON Plan(Path)";
        cmd.ExecuteNonQuery();
    }

    private IEnumerable<IntakeRow> Read(string query)
    {
        using var cmd = db!.CreateCommand();
        cmd.CommandText = query;
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) yield return JsonSerializer.Deserialize<IntakeRow>((byte[])reader[0])!;
    }

    public IEnumerable<IntakeRow> Ordered() => Read("SELECT Payload FROM Plan ORDER BY Path, Id");
    public IEnumerable<IntakeRow> ToSeed() => Read($"SELECT Payload FROM Plan WHERE Kind IN ({(int)IntakeKind.Match},{(int)IntakeKind.Folder}) ORDER BY Id DESC");
    public IntakeRow this[int index] => (uint)index >= Count ? throw new ArgumentOutOfRangeException(nameof(index)) :
        db == null ? small[index] : Read($"SELECT Payload FROM Plan WHERE Id={index + 1}").Single();
    public IEnumerator<IntakeRow> GetEnumerator() => db == null ? small.GetEnumerator() :
        Read("SELECT Payload FROM Plan ORDER BY Id").GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public void Dispose()
    {
        insert?.Dispose();
        db?.Dispose();
    }
}
