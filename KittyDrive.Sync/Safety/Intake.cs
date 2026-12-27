using System.Security.Cryptography;
using System.Text;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;

namespace KittyDrive.Sync.Safety;

public enum IntakeKind { Match, Folder, Upload, Online, Skip, Conflict, Blocked }
public sealed record IntakeRow(string Relative, IntakeKind Kind, long Size, LocalFileVersion? Local = null, CloudItem? Cloud = null, string? RelatedPath = null, bool SimilarAudio = false);
public sealed record IntakePlan(string Root, string Remote, IReadOnlyList<IntakeRow> Items) : IDisposable
{
    public void Dispose() => (Items as IntakeRows)?.Dispose();
    public int Count(IntakeKind kind) => Items is IntakeRows rows ? rows.Total(kind) : Items.Count(i => i.Kind == kind);
    public bool AudioLimitReached => Items is IntakeRows { AudioLimitReached: true };
    internal VerifiedContent Verified { get; init; } = new();
    public int OmittedCount { get; init; }
    public bool ReadOnly { get; init; }
    public bool CanAttach => !ReadOnly && Count(IntakeKind.Blocked) == 0 && Count(IntakeKind.Conflict) == 0;
    public bool Existing => Items.Any(i => i.Kind is not IntakeKind.Online);
    public long UploadBytes => Items is IntakeRows rows ? rows.Bytes : Items.Where(i => i.Kind == IntakeKind.Upload).Sum(i => i.Size);

    // A confirmation covers this snapshot, not a newly arrived file or a newer version.
    public bool SameContents(IntakePlan next)
    {
        if (OmittedCount != next.OmittedCount || Root != next.Root || Remote != next.Remote || ReadOnly != next.ReadOnly || Items.Count != next.Items.Count)
            return false;
        static bool SameVersion(IntakeRow a, IntakeRow b) =>
            a.Cloud?.ObjectId == b.Cloud?.ObjectId && a.SimilarAudio == b.SimilarAudio && a.RelatedPath == b.RelatedPath && a.Kind == b.Kind && a.Size == b.Size && a.Local == b.Local && a.Cloud?.Hash == b.Cloud?.Hash &&
            a.Cloud?.ModifiedTime == b.Cloud?.ModifiedTime && a.Cloud?.IsDirectory == b.Cloud?.IsDirectory;
        if (Items is IntakeRows { OnDisk: true } a && next.Items is IntakeRows { OnDisk: true } b)
        {
            if (ReferenceEquals(a, b)) return true;
            using var firstRows = a.GetEnumerator();
            using var secondRows = b.GetEnumerator();
            while (firstRows.MoveNext())
            {
                if (!secondRows.MoveNext()) return false;
                if (firstRows.Current.Relative != secondRows.Current.Relative)
                    return a.Ordered().Zip(b.Ordered()).All(pair => pair.First.Relative == pair.Second.Relative &&
                        SameVersion(pair.First, pair.Second));
                if (!SameVersion(firstRows.Current, secondRows.Current)) return false;
            }
            return !secondRows.MoveNext();
        }
        // Repeated walks normally arrive in the same order. Avoid sorting two
        // entire trees and boxing a tuple for every file in that common case.
        for (var i = 0; i < Items.Count; ++i)
        {
            var left = Items[i];
            var right = next.Items[i];
            if (left.Relative != right.Relative)
            {
                var first = Items.OrderBy(row => row.Relative, StringComparer.Ordinal);
                var second = next.Items.OrderBy(row => row.Relative, StringComparer.Ordinal);
                return first.Zip(second).All(pair => pair.First.Relative == pair.Second.Relative &&
                    SameVersion(pair.First, pair.Second));
            }
            if (!SameVersion(left, right)) return false;
        }
        return true;
    }
}

public static class Intake
{
    private static readonly HashSet<string> Music = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".flac", ".m4a", ".aac", ".ogg", ".opus", ".wav", ".wma", ".ape", ".alac", ".aiff" };
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    // Windows may disguise reparse points for ordinary apps. A sync provider must see
    // the real bits before enumerating files or deciding whether to upload them.
    [System.Runtime.InteropServices.DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern sbyte RtlSetProcessPlaceholderCompatibilityMode(sbyte mode);
    internal static void ExposePlaceholders()
    {
        if (RtlSetProcessPlaceholderCompatibilityMode(2) < 0) throw new DriveException("RegistrationFailed");
    }

    public static string RootPath(string path)
    {
        ExposePlaceholders();
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            path.StartsWith(@"\\") || path.Length < 4 || path[1] != ':') throw new DriveException("BadRoot");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (root.Length <= 3 || root[3..].Split('\\').Any(n => !DrivePolicy.SafeComponent(n) || DrivePolicy.IsTemporary(n)) || File.Exists(root))
            throw new DriveException("BadRoot");
        if (new DriveInfo(root).DriveFormat != "NTFS") throw new DriveException("NeedNtfs");
        foreach (var protectedPath in new[] {
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            AppContext.BaseDirectory })
        {
            if (!string.IsNullOrEmpty(protectedPath) && Under(protectedPath, root)) throw new DriveException("BadRoot");
        }
        for (var d = new DirectoryInfo(root); d != null; d = d.Parent)
        {
            if (d.LinkTarget != null || d.Exists && (d.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new DriveException("BadRoot");
            if (d.Exists && SyncRootRegistrar.IsSyncRoot(d.FullName)) throw new DriveException("ForeignRoot");
        }
        return root;
    }

    public static bool Under(string path, string root)
    {
        var p = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return Names.Equals(p, r) || p.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    // Only enumerate cloud folders corresponding to local ones. Other branches stay online-only.
    public static async Task<IntakePlan> InspectAsync(string root, IKittyBackend backend, DrivePolicy policy,
        IProgress<int>? progress = null, CancellationToken ct = default, IntakePlan? previous = null)
    {
        root = RootPath(root);
        var verified = previous?.Root == root && previous.Remote == backend.RemoteKey ? previous.Verified : new VerifiedContent();
        var rows = new IntakeRows();
        try
        {
            await WalkAsync(root, backend, policy, rows, verified, progress, ct).ConfigureAwait(false);
            rows.Complete();
            return new(root, backend.RemoteKey, rows) { Verified = verified, ReadOnly = !backend.Writable, OmittedCount = (backend as DriveBackend)?.OmittedCount ?? 0 };
        }
        catch { rows.Dispose(); throw; }
    }

    private static async Task WalkAsync(string root, IKittyBackend backend, DrivePolicy policy, IntakeRows rows, VerifiedContent verified,
        IProgress<int>? progress, CancellationToken ct)
    {
        long reportAt = 0;
        int audioBudget = 64;
        void Report()
        {
            if (progress == null || Environment.TickCount64 < reportAt) return;
            reportAt = Environment.TickCount64 + 150;
            progress.Report(rows.Count);
        }
        var queue = new Queue<(string Relative, bool HasRemote)>();
        queue.Enqueue(("", true));
        while (queue.TryDequeue(out var current))
        {
            ct.ThrowIfCancellationRequested();
            string folder = Path.Combine(root, current.Relative);
            IEnumerable<string> local = Directory.Exists(folder) ? Directory.EnumerateFileSystemEntries(folder) : [];
            if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder, "*.cryptomator").Any())
            {
                rows.Add(new(current.Relative, IntakeKind.Blocked, 0));
                continue;
            }

            var remote = current.HasRemote
                ? await backend.ListDirectoryAsync(backend.RemoteKey, current.Relative, new ListingOptions("sha256"), ct).ConfigureAwait(false)
                : [];
            var cloud = remote.ToDictionary(x => x.Name, Names);
            var seen = new HashSet<string>(Names);
            List<IntakeRow>? music = null;
            foreach (var path in local)
            {
                ct.ThrowIfCancellationRequested();
                string name = Path.GetFileName(path);
                string relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                cloud.Remove(name, out var peer);
                if (DrivePolicy.IsTemporary(name) || name.EndsWith(".cryptomator", StringComparison.OrdinalIgnoreCase))
                {
                    // A Drive for Desktop staging folder signals a possible competing writer.
                    // Do not open the directory or inspect any of its children.
                    rows.Add(new(relative, IntakeKind.Blocked, 0));
                    continue;
                }
                if (policy.Excluded(relative))
                {
                    rows.Add(new(relative, IntakeKind.Skip, 0));
                    continue;
                }
                var attributes = File.GetAttributes(path);
                if (!seen.Add(name) || (attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Encrypted)) != 0 ||
                    Encoding.UTF8.GetByteCount(relative) >= 4096)
                {
                    rows.Add(new(relative, IntakeKind.Blocked, 0));
                    continue;
                }
                bool directory = attributes.HasFlag(FileAttributes.Directory);
                if (peer != null && (peer.IsDirectory != directory || peer.Name != name))
                {
                    rows.Add(new(relative, IntakeKind.Conflict, 0));
                    continue;
                }

                if (directory)
                {
                    var kind = peer != null ? IntakeKind.Folder : IntakeKind.Upload;
                    rows.Add(new(relative, kind, 0, Cloud: peer));
                    queue.Enqueue((relative, peer != null));
                    continue;
                }

                // Open a paired file only once for identity and content. Unpaired
                // files need metadata only and must not be read just to plan.
                await using var paired = peer?.Hash != null
                    ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
                var ver = (paired == null ? LocalFileVersion.At(path) : LocalFileVersion.Of(paired.SafeFileHandle))
                    ?? throw new DriveException("FileBusy");
                // Wait until all exact names are paired. A track already
                // present on both sides is not a candidate for a rename.
                if (peer == null && ver.Length > 0 && cloud.Count > 0 && Music.Contains(Path.GetExtension(name)))
                {
                    (music ??= []).Add(new(relative, IntakeKind.Upload, ver.Length, ver));
                    continue;
                }
                var decision = peer == null ? IntakeKind.Upload : IntakeKind.Conflict;
                if (peer != null && peer.Size == ver.Length && peer.Hash != null)
                {
                    var hash = await verified.HashAsync(paired!, ver, ct).ConfigureAwait(false);
                    if (LocalFileVersion.Of(paired!.SafeFileHandle) != ver) throw new DriveException("FileBusy");
                    if (FileVersions.SameHash(hash, peer.Hash) == true) decision = IntakeKind.Match;
                }
                rows.Add(new(relative, decision, ver.Length, ver, peer));
                if (rows.Count % 32 == 0) Report();
            }
            if (music != null)
            {
                var sizes = new HashSet<long>();
                var candidates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in cloud.Values)
                {
                    if (item.IsDirectory || item.Hash == null || !Music.Contains(Path.GetExtension(item.Name))) continue;
                    sizes.Add(item.Size);
                    candidates.TryAdd(item.Hash, item.Path);
                }
                Dictionary<string, string>? sounds = null;
                foreach (var row in music)
                {
                    ct.ThrowIfCancellationRequested();
                    if (audioBudget == 0 && sounds == null && AudioFingerprint.Supports(row.Relative))
                        rows.AudioLimitReached = true;
                    bool compareSound = AudioFingerprint.Supports(row.Relative) && (sounds?.Count > 0 ||
                        sounds == null && audioBudget > 0 && cloud.Values.Any(n => !n.IsDirectory && AudioFingerprint.Supports(n.Name)));
                    if (sizes.Contains(row.Size) || compareSound)
                    {
                        var path = Path.Combine(root, row.Relative);
                        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
                            throw new DriveException("FileBusy");
                        await using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                        if (sizes.Contains(row.Size))
                        {
                            var hash = "sha256:" + Convert.ToHexString(await DriveBackend.HashStreamAsync(file, ct).ConfigureAwait(false));
                            if (LocalFileVersion.Of(file.SafeFileHandle) != row.Local) throw new DriveException("FileBusy");
                            if (candidates.TryGetValue(hash, out var other))
                            {
                                rows.Add(row with { Kind = IntakeKind.Conflict, RelatedPath = other });
                                continue;
                            }
                        }
                        if (compareSound)
                        {
                            if (sounds == null)
                            {
                                sounds = new();
                                foreach (var item in cloud.Values)
                                {
                                    if (audioBudget <= 0) { rows.AudioLimitReached = true; break; }
                                    if (item.IsDirectory || !AudioFingerprint.Supports(item.Name)) continue;
                                    audioBudget--;
                                    var signature = await AudioFingerprint.ReadAsync(item.Path, item.Size, async (at, length) =>
                                    {
                                        await using var source = await backend.OpenRangeAsync(item.Path, at, length, ct).ConfigureAwait(false);
                                        var bytes = new byte[length];
                                        await source.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
                                        return bytes;
                                    }).ConfigureAwait(false);
                                    if (signature != null) sounds.TryAdd(signature, item.Path);
                                }
                            }
                            var localSignature = await AudioFingerprint.ReadAsync(path, row.Size, async (at, length) =>
                            {
                                file.Position = at;
                                var bytes = new byte[length];
                                await file.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
                                return bytes;
                            }).ConfigureAwait(false);
                            if (LocalFileVersion.Of(file.SafeFileHandle) != row.Local) throw new DriveException("FileBusy");
                            if (localSignature != null && sounds.TryGetValue(localSignature, out var match))
                            {
                                rows.Add(row with { Kind = IntakeKind.Conflict, RelatedPath = match, SimilarAudio = true });
                                continue;
                            }
                        }
                    }
                    rows.Add(row);
                }
            }
            foreach (var item in cloud.Values)
                rows.Add(new(item.Path, IntakeKind.Online, item.Size, Cloud: item));
            Report();
        }
        progress?.Report(rows.Count);
    }

    /// <summary>Called only after the user approved an unchanged, clean plan. No dehydrate, delete or network write here.</summary>
    internal static void Attach(IntakePlan plan, SqliteMetadataStore store)
    {
        if (!plan.CanAttach || store.Remote != plan.Remote || !DrivePolicy.Registered(plan.Root))
            throw new DriveException("ReviewAgain");
        var cf = new CloudPlaceholderService();
        var seeded = new List<FileRow>();
        var ids = new List<(string, string)>();
        void Flush()
        {
            store.UpsertFiles(seeded);
            if (ids.Count > 0) { store.RememberObjects(ids); ids.Clear(); }
            foreach (var dir in seeded.Where(x => x.IsDirectory)) store.MarkListed(dir.RemotePath.TrimEnd('/'));
            seeded.Clear();
        }
        // WalkAsync is breadth-first. Reverse order keeps children before parents.
        var matches = plan.Items is IntakeRows { OnDisk: true } rows ? rows.ToSeed() :
            plan.Items.Where(x => x.Kind is IntakeKind.Match or IntakeKind.Folder).OrderByDescending(x => x.Relative.Length);
        foreach (var row in matches)
        {
            if (row.Cloud?.ObjectId is { } id) ids.Add((row.Relative, id));
            var path = Path.Combine(plan.Root, row.Relative.Replace('/', '\\'));
            bool dir = row.Kind == IntakeKind.Folder;
            var key = dir ? row.Relative + "/" : row.Relative;
            if (!Under(path, plan.Root) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                !cf.ConvertToPlaceholder(path, CloudPlaceholderService.BuildFileIdentity(key), markInSync: true,
                    unchangedFrom: row.Local))
                throw new DriveException("FileBusy");
            var state = cf.QueryState(path);
            if (!state.IsPlaceholder || state.Partial || !state.InSync) throw new DriveException("FileBusy", new IOException($"directory={dir}, state={state}"));
            seeded.Add(new FileRow(key, path, key, state.FileId, true, dir, row.Size, row.Cloud!.ModifiedTime, true,
                row.Local?.Length, row.Local?.WriteUtc, row.Cloud.Hash));
            if (seeded.Count == 1024) Flush();
        }
        Flush();
        store.SetConfig("HashType", "sha256");
        store.MarkListed("");
    }
}
