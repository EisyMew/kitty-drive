using System.Security.Cryptography;
using System.Text;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;

namespace KittyDrive.Sync.Safety;

public enum IntakeKind { Match, Folder, Upload, Online, Skip, Conflict, Blocked }
public sealed record IntakeRow(string Relative, IntakeKind Kind, long Size, LocalFileVersion? Local = null, CloudItem? Cloud = null);
public sealed record IntakePlan(string Root, string Remote, IReadOnlyList<IntakeRow> Items)
{
    public int Count(IntakeKind kind) => Items.Count(i => i.Kind == kind);
    public bool CanAttach => !Items.Any(i => i.Kind is IntakeKind.Blocked or IntakeKind.Conflict);
    public bool Existing => Items.Any(i => i.Kind is not IntakeKind.Online);
    public long UploadBytes => Items.Where(i => i.Kind == IntakeKind.Upload).Sum(i => i.Size);

    // A confirmation covers this snapshot, not a newly arrived file or a newer version.
    public bool SameContents(IntakePlan next)
    {
        static object Key(IntakeRow r) => (r.Relative, r.Kind, r.Size, r.Local, r.Cloud?.Hash, r.Cloud?.ModifiedTime, r.Cloud?.IsDirectory);
        return Root == next.Root && Remote == next.Remote && Items.Count == next.Items.Count &&
            Items.OrderBy(r => r.Relative, StringComparer.Ordinal).Select(Key)
                .SequenceEqual(next.Items.OrderBy(r => r.Relative, StringComparer.Ordinal).Select(Key));
    }
}

public static class Intake
{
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
        IProgress<int>? progress = null, CancellationToken ct = default)
    {
        root = RootPath(root);
        var rows = new List<IntakeRow>();
        var queue = new Queue<(string Relative, bool HasRemote)>();
        queue.Enqueue(("", true));
        while (queue.TryDequeue(out var current))
        {
            ct.ThrowIfCancellationRequested();
            string folder = Path.Combine(root, current.Relative);
            var local = Directory.Exists(folder) ? Directory.GetFileSystemEntries(folder) : [];
            if (local.Any(path => Path.GetFileName(path).EndsWith(".cryptomator", StringComparison.OrdinalIgnoreCase)))
            {
                rows.Add(new(current.Relative, IntakeKind.Blocked, 0));
                continue;
            }

            var remote = current.HasRemote
                ? await backend.ListDirectoryAsync(backend.RemoteKey, current.Relative, new ListingOptions("sha256"), ct).ConfigureAwait(false)
                : [];
            var cloud = remote.ToDictionary(x => x.Name, Names);
            var seen = new HashSet<string>(Names);
            foreach (var path in local)
            {
                ct.ThrowIfCancellationRequested();
                string name = Path.GetFileName(path);
                string relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                cloud.Remove(name, out var peer);
                if (DrivePolicy.IsTemporary(name))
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
                    var kind = peer != null ? IntakeKind.Folder : backend.Writable ? IntakeKind.Upload : IntakeKind.Blocked;
                    rows.Add(new(relative, kind, 0, Cloud: peer));
                    queue.Enqueue((relative, peer != null));
                    continue;
                }

                var ver = LocalFileVersion.At(path) ?? throw new DriveException("FileBusy");
                var decision = peer == null
                    ? (backend.Writable ? IntakeKind.Upload : IntakeKind.Blocked)
                    : IntakeKind.Conflict;
                if (peer != null && peer.Size == ver.Length && peer.Hash != null)
                {
                    await using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    var hash = "sha256:" + Convert.ToHexString(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
                    if (LocalFileVersion.Of(file.SafeFileHandle) != ver) throw new DriveException("FileBusy");
                    if (FileVersions.SameHash(hash, peer.Hash) == true) decision = IntakeKind.Match;
                }
                rows.Add(new(relative, decision, ver.Length, ver, peer));
                if (rows.Count % 32 == 0) progress?.Report(rows.Count);
            }
            foreach (var item in cloud.Values)
                rows.Add(new(item.Path, IntakeKind.Online, item.Size, Cloud: item));
            progress?.Report(rows.Count);
        }
        return new(root, backend.RemoteKey, rows);
    }

    /// <summary>Called only after the user approved an unchanged, clean plan. No dehydrate, delete or network write here.</summary>
    internal static void Attach(IntakePlan plan, SqliteMetadataStore store)
    {
        if (!plan.CanAttach || store.Remote != plan.Remote || !DrivePolicy.Registered(plan.Root))
            throw new DriveException("ReviewAgain");
        var cf = new CloudPlaceholderService();
        var seeded = new List<FileRow>();
        foreach (var row in plan.Items.Where(x => x.Kind is IntakeKind.Match or IntakeKind.Folder)
                     .OrderByDescending(x => x.Relative.Length))
        {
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
        }
        store.UpsertFiles(seeded);
        store.SetConfig("HashType", "sha256");
        foreach (var dir in seeded.Where(x => x.IsDirectory)) store.MarkListed(dir.RemotePath.TrimEnd('/'));
        store.MarkListed("");
    }
}
