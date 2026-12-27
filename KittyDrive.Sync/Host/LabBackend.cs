using System.Security.Cryptography;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using KittyDrive.Sync.Safety;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Services;

namespace KittyDrive.Sync.Host;

/// <summary>A private local disk acting as the server for an explicitly marked, network-free playground.</summary>
public sealed class LabBackend : DriveBackend, OpenCfDrive.Core.CloudFiles.IRemoteHints
{
    private readonly FileSystemWatcher? changes;
    private readonly HashSet<string> hints = new(StringComparer.Ordinal);
    public string[] TakeChangedFiles()
    {
        lock (hints)
        {
            var paths = hints.ToArray();
            hints.Clear();
            return paths;
        }
    }

    public override void Dispose() => changes?.Dispose();

    private readonly string server;
    private readonly string trash;
    private readonly string staging;
    private readonly DrivePolicy filter;
    public override string RemoteKey { get; }

    public LabBackend(string lab, DrivePolicy policy, bool writable = true) : base(policy, writable)
    {
        filter = policy;
        lab = Path.GetFullPath(lab);
        server = Path.Combine(lab, "Cloud");
        trash = Path.Combine(lab, "Trash");
        staging = Path.Combine(lab, "Partial");
        foreach (string path in new[] { lab, server, trash, staging })
        {
            Directory.CreateDirectory(path);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new DriveException("BadPath");
        }
        try
        {
            changes = new FileSystemWatcher(server) { IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size };
            changes.Changed += (_, e) =>
            {
                if (e.Name is not { } name) return;
                lock (hints)
                    if (hints.Count < 64) hints.Add(name.Replace('\\', '/'));
            };
            changes.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            changes?.Dispose();
        }
        RemoteKey = "lab-" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(server)))[..20] + ":";
    }

    private string Resolve(string path)
    {
        var current = server;
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!DrivePolicy.SafeComponent(part)) throw new DriveException("BadPath");
            current = Path.Combine(current, part);
            if (new FileInfo(current).LinkTarget != null || new DirectoryInfo(current).LinkTarget != null)
                throw new DriveException("BadPath");
        }
        return current;
    }

    public override Task<CloudCapacity?> CapacityAsync(CancellationToken ct)
    {
        var drive = new DriveInfo(server);
        return Task.FromResult<CloudCapacity?>(new(drive.TotalSize - drive.AvailableFreeSpace, drive.TotalSize));
    }

    public override Task<bool> ChangedAsync(CancellationToken ct) => Task.FromResult(false);
    public override Task CheckServerAsync(string remotePath, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(server)) throw new IOException("Lab unavailable");
        return Task.CompletedTask;
    }

    private readonly Dictionary<string, (LocalFileVersion Version, long Change, string Hash)> hashes = new(StringComparer.Ordinal);
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo { public long Created, Accessed, Written, Changed; public uint Attributes; }
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out BasicInfo info, int size);

    protected override Task<CloudItem?> FindAsync(string path, CancellationToken ct) => InspectAsync(path, ct);
    private async Task<CloudItem?> InspectAsync(string path, CancellationToken ct)
    {
        string full = Resolve(path);
        FileStream stream;
        lock (names)
        {
            if (!Path.Exists(full)) return null;
            if (Directory.Exists(full)) return new CloudItem { Path = path, Name = Path.GetFileName(full), IsDirectory = true,
                ModifiedTime = File.GetLastWriteTimeUtc(full) };
            stream = File.Open(full, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        await using (stream)
            return await DescribeFileAsync(path, stream, 0, ct).ConfigureAwait(false);
    }

    private async Task<CloudItem> DescribeFileAsync(string path, FileStream stream, long change, CancellationToken ct)
    {
        var version = LocalFileVersion.Of(stream.SafeFileHandle) ?? throw new DriveException("FileBusy");
        // ChangeTime also moves when a writer restores the previous modification time.
        // Explicit verification always reads the bytes, as do files with no NTFS identity.
        if (version.FileId == 0) change = 0;
        string? hash = null;
        if (change != 0)
            lock (hashes)
                if (hashes.TryGetValue(path, out var cached) && cached.Version == version && cached.Change == change)
                    hash = cached.Hash;
        if (hash == null)
        {
            hash = "sha256:" + Convert.ToHexString(await DriveBackend.HashStreamAsync(stream, ct).ConfigureAwait(false));
            if (change != 0)
                lock (hashes)
                {
                    // A full-cache flush makes repeated walks of 32,769 files
                    // miss every time. Keep a bounded reserve for expensive reads.
                    var limit = version.Length >= 1024 * 1024 ? 73728 : 65536;
                    if (hashes.Count < limit || hashes.ContainsKey(path))
                        hashes[path] = (version, change, hash);
                }
        }
        return new CloudItem
        {
            Path = path, Name = Path.GetFileName(path), IsDirectory = false,
            Size = version.Length, ModifiedTime = version.WriteUtc, Hash = hash
        };
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);

    // Open the leaf itself, never a symlink target. Validate the same handle
    // that supplies both the file identity and the bytes used for the hash.
    private static SafeFileHandle OpenListedEntry(string full, bool directory, out long change)
    {
        const uint GenericRead = 0x80000000, OpenReparsePoint = 0x00200000;
        const uint BackupSemantics = 0x02000000, ReadAttributes = 0x80;
        var handle = CreateFileW(full.StartsWith(@"\\?\") ? full : @"\\?\" + full, directory ? ReadAttributes : GenericRead,
            directory ? FileShare.ReadWrite : FileShare.Read, IntPtr.Zero, FileMode.Open,
            directory ? OpenReparsePoint | BackupSemantics : OpenReparsePoint, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, 0, out var info, Marshal.SizeOf<BasicInfo>()))
                throw new DriveException("FileBusy");
            var attributes = (FileAttributes)info.Attributes;
            if ((attributes & FileAttributes.ReparsePoint) != 0 || attributes.HasFlag(FileAttributes.Directory) != directory)
                throw new DriveException("BadPath");
            change = info.Changed;
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    protected override async Task<IReadOnlyList<CloudItem>> ListAsync(string folder, CancellationToken ct)
    {
        var result = new List<CloudItem>();
        var parent = new DirectoryInfo(Resolve(folder));
        // Keep the parent from being renamed out from under a long listing.
        using var guard = OpenListedEntry(parent.FullName, true, out _);
        FileSystemInfo[] entries;
        lock (names) entries = parent.GetFileSystemInfos();
        if (entries.Any(p => p.Name.EndsWith(".cryptomator", StringComparison.OrdinalIgnoreCase))) throw new DriveException("Protected");
        int omitted = 0;
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            // Never resolve a malformed name, even to inspect its attributes.
            if (!DrivePolicy.SafeComponent(entry.Name)) { omitted++; continue; }
            var path = Join(folder, entry.Name);
            if (filter.Excluded(path)) continue;
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new DriveException("BadPath");
            if (entry is DirectoryInfo)
            {
                result.Add(new CloudItem { Path = path, Name = entry.Name, IsDirectory = true, ModifiedTime = File.GetLastWriteTimeUtc(entry.FullName) });
                continue;
            }
            SafeFileHandle opened;
            long change;
            lock (names) opened = OpenListedEntry(entry.FullName, false, out change);
            using var handle = opened;
            await using var stream = new FileStream(handle, FileAccess.Read);
            result.Add(await DescribeFileAsync(path, stream, change, ct).ConfigureAwait(false));
        }
        RecordOmissions(folder, omitted);
        return result;
    }

    protected override Task<Stream> DownloadAsync(string path, long offset, long length, Action<ServedVersion>? check, CancellationToken ct)
    {
        FileStream file;
        lock (names) file = File.Open(Resolve(path), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            check?.Invoke(new(file.Length, File.GetLastWriteTimeUtc(file.SafeFileHandle)));
            file.Position = offset;
            return Task.FromResult<Stream>(file);
        }
        catch { file.Dispose(); throw; }
    }

    // ReplaceFile with a backup may briefly hide the destination. Keep the
    // name snapshot consistent with our own replacements, never lock hashing.
    private readonly object names = new();

    private string BackupPath() => Path.Combine(trash, Guid.NewGuid().ToString("N"));

    protected override async Task UploadAsync(string path, FileStream file, LocalFileVersion version, Action<long> progress, CancellationToken ct)
    {
        var partial = Path.Combine(staging, Guid.NewGuid().ToString("N"));
        var dest = Resolve(path);
        try
        {
            await using (var target = File.Open(partial, FileMode.CreateNew, FileAccess.Write))
            {
                BackgroundIo.LowerPriority(target);
                await file.CopyToAsync(target, ct).ConfigureAwait(false);
                progress(file.Length);
            }
            File.SetLastWriteTimeUtc(partial, version.WriteUtc);
            lock (names)
            {
                if (File.Exists(dest)) File.Replace(partial, dest, BackupPath());
                else File.Move(partial, dest);
            }
        }
        finally { File.Delete(partial); }
    }

    internal override Task<RemovalEntry[]> InspectRemovalAsync(string path, CancellationToken ct) =>
        Task.FromResult(RemovalReview.OnDisk(server, Checked(path), filter, ct));

    protected override Task MoveAsync(string from, string to, bool directory, CancellationToken ct)
    {
        var a = Resolve(from);
        var b = Resolve(to);
        if (directory)
        {
            _ = RemovalReview.OnDisk(server, from, filter, ct);
            Directory.Move(a, b);
        }
        else if (File.Exists(b) && !a.Equals(b, StringComparison.OrdinalIgnoreCase))
        {
            lock (names) File.Replace(a, b, BackupPath());
        }
        else File.Move(a, b);
        return Task.CompletedTask;
    }

    protected override Task TrashAsync(string path, bool directory, bool onlyEmpty, CancellationToken ct)
    {
        var full = Resolve(path);
        if (directory && Directory.Exists(full))
        {
            if (onlyEmpty && Directory.EnumerateFileSystemEntries(full).Any()) return Task.CompletedTask;
            if (!onlyEmpty) VerifyRemoval(path, RemovalReview.OnDisk(server, path, filter, ct));
            Directory.Move(full, BackupPath());
        }
        else if (!directory && File.Exists(full)) File.Move(full, BackupPath());
        return Task.CompletedTask;
    }

    protected override Task CreateAsync(string path, CancellationToken ct)
    {
        Directory.CreateDirectory(Resolve(path));
        return Task.CompletedTask;
    }
}
