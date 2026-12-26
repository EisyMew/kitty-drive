using System.Security.Cryptography;
using KittyDrive.Sync.Safety;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Services;

namespace KittyDrive.Sync.Host;

/// <summary>A private local disk acting as the server for an explicitly marked, network-free playground.</summary>
public sealed class LabBackend : DriveBackend
{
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

    protected override async Task<CloudItem?> FindAsync(string path, CancellationToken ct)
    {
        string full = Resolve(path);
        if (!Path.Exists(full)) return null;
        bool folder = Directory.Exists(full);
        return new CloudItem
        {
            Path = path, Name = Path.GetFileName(full), IsDirectory = folder,
            Size = folder ? 0 : new FileInfo(full).Length, ModifiedTime = File.GetLastWriteTimeUtc(full),
            Hash = folder ? null : "sha256:" + await HashLocalFileAsync(full, "sha256", ct).ConfigureAwait(false)
        };
    }

    protected override async Task<IReadOnlyList<CloudItem>> ListAsync(string folder, CancellationToken ct)
    {
        var result = new List<CloudItem>();
        var paths = Directory.GetFileSystemEntries(Resolve(folder));
        if (paths.Any(p => p.EndsWith(".cryptomator", StringComparison.OrdinalIgnoreCase))) throw new DriveException("Protected");
        foreach (string path in paths)
        {
            ct.ThrowIfCancellationRequested();
            if (filter.Excluded(Join(folder, Path.GetFileName(path)))) continue;
            if (await FindAsync(Join(folder, Path.GetFileName(path)), ct).ConfigureAwait(false) is { } item) result.Add(item);
        }
        return result;
    }

    protected override Task<Stream> DownloadAsync(string path, long offset, long length, Action<ServedVersion>? check, CancellationToken ct)
    {
        var file = File.Open(Resolve(path), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            check?.Invoke(new(file.Length, File.GetLastWriteTimeUtc(file.SafeFileHandle)));
            file.Position = offset;
            return Task.FromResult<Stream>(file);
        }
        catch { file.Dispose(); throw; }
    }

    private string BackupPath() => Path.Combine(trash, Guid.NewGuid().ToString("N"));

    protected override async Task UploadAsync(string path, FileStream file, LocalFileVersion version, Action<long> progress, CancellationToken ct)
    {
        var partial = Path.Combine(staging, Guid.NewGuid().ToString("N"));
        var dest = Resolve(path);
        try
        {
            await using (var target = File.Open(partial, FileMode.CreateNew, FileAccess.Write))
            {
                await file.CopyToAsync(target, ct).ConfigureAwait(false);
                progress(file.Length);
            }
            File.SetLastWriteTimeUtc(partial, version.WriteUtc);
            if (File.Exists(dest)) File.Replace(partial, dest, BackupPath());
            else File.Move(partial, dest);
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
        else if (File.Exists(b) && !a.Equals(b, StringComparison.OrdinalIgnoreCase)) File.Replace(a, b, BackupPath());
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
