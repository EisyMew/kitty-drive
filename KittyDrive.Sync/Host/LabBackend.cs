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

    public override void Dispose()
    {
        changes?.Dispose();
        names.Dispose();
    }

    private readonly string server;
    private readonly string trash;
    private readonly string staging;
    internal Action<bool>? UploadCheckpoint { get; init; }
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

    public override int BulkUploadConcurrency => Environment.ProcessorCount >= 8 && !BackgroundIo.Busy() ? 3 : 2;

    public override Task<bool> ChangedAsync(CancellationToken ct) => Task.FromResult(false);
    public override Task CheckServerAsync(string remotePath, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(server)) throw new IOException("Lab unavailable");
        return Task.CompletedTask;
    }

    private readonly Dictionary<string, (LocalFileVersion Version, long Change, string Hash)> hashes = new(StringComparer.Ordinal);

    private long largeFileReads;
    internal long LargeFileReads => Interlocked.Read(ref largeFileReads);

    protected override Task<CloudItem?> FindAsync(string path, CancellationToken ct) => InspectAsync(path, ct);
    private async Task<CloudItem?> InspectAsync(string path, CancellationToken ct)
    {
        string full = Resolve(path);
        SafeFileHandle handle;
        long change;
        using (new NameLease(names))
        {
            if (!Path.Exists(full)) return null;
            if (Directory.Exists(full)) return new CloudItem { Path = path, Name = Path.GetFileName(full), IsDirectory = true,
                ModifiedTime = File.GetLastWriteTimeUtc(full) };
            handle = OpenListedEntry(full, false, out change);
        }
        using var opened = handle;
        await using var stream = new FileStream(opened, FileAccess.Read);
        return await DescribeFileAsync(path, stream, change, ct, verify: true).ConfigureAwait(false);
    }

    private async Task<CloudItem> DescribeFileAsync(string path, FileStream stream, long change, CancellationToken ct,
        bool verify = false)
    {
        var version = LocalFileVersion.Of(stream.SafeFileHandle) ?? throw new DriveException("FileBusy");
        // ChangeTime also moves when a writer restores the previous modification time.
        // Explicit verification always reads the bytes, as do files with no NTFS identity.
        if (version.FileId == 0) change = 0;
        string? hash = null;
        if (!verify && change != 0)
            lock (hashes)
                if (hashes.TryGetValue(path, out var cached) && cached.Version == version && cached.Change == change)
                    hash = cached.Hash;
        if (hash == null)
        {
            if (version.Length >= 1024 * 1024) Interlocked.Increment(ref largeFileReads);
            hash = "sha256:" + Convert.ToHexString(await DriveBackend.HashStreamAsync(stream, ct).ConfigureAwait(false));
            // A listing often immediately follows upload verification. Prime
            // the listing cache from that read only for a stable large file.
            // Explicit checks themselves never consume cached content.
            if (verify && (version.Length < 1024 * 1024 ||
                !LocalFileVersion.ReadBasic(stream.SafeFileHandle, out var now) ||
                now.Changed != change || LocalFileVersion.Of(stream.SafeFileHandle) != version))
                change = 0;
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
        // An open reader keeps the original object through an atomic
        // replacement. Sharing delete allows that switch without allowing
        // in-place modification of the bytes being hashed. Keep directories
        // stable until all their children have been opened.
        var handle = CreateFileW(full.StartsWith(@"\\?\") ? full : @"\\?\" + full, directory ? ReadAttributes : GenericRead,
            directory ? FileShare.ReadWrite : FileShare.Read | FileShare.Delete, IntPtr.Zero, FileMode.Open,
            directory ? OpenReparsePoint | BackupSemantics : OpenReparsePoint, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid || !LocalFileVersion.ReadBasic(handle, out var info))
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
        var parent = new DirectoryInfo(Resolve(folder));
        // Keep the parent from being renamed out from under a long listing.
        using var guard = OpenListedEntry(parent.FullName, true, out _);
        FileSystemInfo[] entries;
        using (new NameLease(names)) entries = parent.GetFileSystemInfos();
        if (entries.Any(p => p.Name.EndsWith(".cryptomator", StringComparison.OrdinalIgnoreCase))) throw new DriveException("Protected");
        var result = new List<CloudItem>(entries.Length);
        int omitted = 0;
        var chunk = new CloudItem?[Math.Min(256, entries.Length)];
        int resultOffset = 0;
        async ValueTask Load(int i, CancellationToken token)
        {
            var entry = entries[resultOffset + i];
            chunk[i] = null;
            // Never resolve a malformed name, even to inspect its attributes.
            if (!DrivePolicy.SafeComponent(entry.Name)) { Interlocked.Increment(ref omitted); return; }
            var path = Join(folder, entry.Name);
            if (filter.Excluded(path)) return;
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new DriveException("BadPath");
            if (entry is DirectoryInfo)
            {
                chunk[i] = new CloudItem { Path = path, Name = entry.Name, IsDirectory = true, ModifiedTime = File.GetLastWriteTimeUtc(entry.FullName) };
                return;
            }
            SafeFileHandle opened;
            long change;
            using (new NameLease(names)) opened = OpenListedEntry(entry.FullName, false, out change);
            using var handle = opened;
            await using var stream = new FileStream(handle, FileAccess.Read);
            chunk[i] = await DescribeFileAsync(path, stream, change, token).ConfigureAwait(false);
        }

        while (resultOffset < entries.Length)
        {
            int n = Math.Min(chunk.Length, entries.Length - resultOffset);
            // Once listing has warmed the cache, a wide directory still
            // needs handle validation. Give foreground I/O a turn per batch.
            if (resultOffset != 0 && BackgroundIo.Busy())
                await Task.Delay(BackgroundIo.ProtectWrites ? 25 : 5, ct).ConfigureAwait(false);
            await BackgroundIo.ForBatchAsync(n, Load, ct).ConfigureAwait(false);
            for (int i = 0; i < n; i++)
                if (chunk[i] is { } item) result.Add(item);
            resultOffset += n;
        }
        RecordOmissions(folder, omitted);
        return result;
    }

    protected override Task<Stream> DownloadAsync(string path, long offset, long length, Action<ServedVersion>? check, CancellationToken ct)
    {
        FileStream file;
        using (new NameLease(names)) file = File.Open(Resolve(path), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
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
    private readonly ReaderWriterLockSlim names = new();

    // Several readers can open distinct files at once. A replace has
    // exclusive access only for the name switch. Never cross an await.
    private readonly struct NameLease : IDisposable
    {
        private readonly ReaderWriterLockSlim gate;
        private readonly bool write;
        internal NameLease(ReaderWriterLockSlim gate, bool write = false)
        {
            this.gate = gate;
            this.write = write;
            if (write) gate.EnterWriteLock();
            else gate.EnterReadLock();
        }
        public void Dispose()
        {
            if (write) gate.ExitWriteLock();
            else gate.ExitReadLock();
        }
    }

    private string BackupPath() => Path.Combine(trash, Guid.NewGuid().ToString("N"));

    protected override async Task UploadAsync(string path, FileStream file, LocalFileVersion version, Action<long> progress, CancellationToken ct)
    {
        var partial = Path.Combine(staging, Guid.NewGuid().ToString("N"));
        var dest = Resolve(path);
        var source = file.Name;
        byte[]? digest = null;
        try
        {
            bool large = version.Length >= BackgroundIo.CopyBlock;
            var stamp = large ? ContentStamp.Read(file, version) : null;
            // The OS discards an unfinished image if the process exits mid-write.
            await using (var target = RecoveryStore.CreateImage(partial))
            {
                if (!large)
                {
                    await file.CopyToAsync(target, ct).ConfigureAwait(false);
                    progress(file.Length);
                }
                else
                {
                    // Use the same short read leases as the Google snapshot.
                    // No lock on an editor's file during output or backoff.
                    if (LocalFileVersion.ReviewStamp(source) is not { } initial || initial.Version != version)
                        throw new DriveException("FileBusy");
                    file.Dispose();
                    digest = await RecoveryStore.ReadVerifiedBlocksAsync(source, target, initial, stamp, ct, bytes =>
                    {
                        progress(bytes);
                        UploadCheckpoint?.Invoke(false);
                    }).ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                if (target.Length != version.Length) throw new IOException("Incomplete upload image");
                if (large) target.Flush(flushToDisk: true);
                RecoveryStore.SetDelete(target.SafeFileHandle, false);
            }
            ct.ThrowIfCancellationRequested();
            File.SetLastWriteTimeUtc(partial, version.WriteUtc);
            using (new NameLease(names, write: true))
            {
                if (File.Exists(dest)) File.Replace(partial, dest, BackupPath());
                else
                {
                    // A remote folder may have disappeared while a local edit was waiting.
                    // Rebuild only the ancestors of this verified upload, never the lab root.
                    var parent = Path.GetDirectoryName(dest)!;
                    if (!Directory.Exists(parent))
                    {
                        if (!Directory.Exists(server) || new DirectoryInfo(server).LinkTarget != null)
                            throw new DirectoryNotFoundException();
                        Directory.CreateDirectory(Resolve(Parent(path)));
                        dest = Resolve(path);
                    }
                    File.Move(partial, dest);
                }
            }
            UploadCheckpoint?.Invoke(true);
            if (stamp != null && digest != null) RememberUpload(stamp, Convert.ToHexString(digest));
        }
        catch (Exception failure) when (digest != null && Recovery != null && File.Exists(partial))
        {
            // A complete copy that failed at commit is recoverable. A
            // partially staged file must never be offered for restoration.
            try
            {
                using var complete = File.OpenRead(partial);
                await BackgroundDisk.RunAsync(() => Recovery.Save(source, complete, CopyKind.Unsent), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception error) { throw new IOException("Recovery failed", new AggregateException(failure, error)); }
            throw;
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
            using (new NameLease(names, write: true)) File.Replace(a, b, BackupPath());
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
