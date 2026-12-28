using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using KittyDrive.Sync.Safety;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Services;

namespace KittyDrive.Sync;

/// <summary>One remote bound to one folder. The same implementation serves CfAPI and the sync planner.</summary>
public abstract class DriveBackend(DrivePolicy rules, bool writable) : IKittyBackend, OpenCfDrive.Core.CloudFiles.IFilteredListing
{
    internal RecoveryStore? Recovery { get; set; }
    private readonly ConcurrentDictionary<string, int> omissions = new(StringComparer.OrdinalIgnoreCase);
    public int OmittedCount => omissions.Values.Sum();
    public bool HasOmissions(string folder) => omissions.ContainsKey(folder);
    public string[] AffectedFolders => omissions.Keys.Take(3).Select(p => p.Length == 0 ? "/" : p).ToArray();

    protected void RecordOmissions(string folder, int count)
    {
        if (count > 0) omissions[folder] = count;
        else omissions.TryRemove(folder, out _);
    }

    private long received;
    private readonly ConcurrentDictionary<string, RemovalEntry[]> approvals = new(StringComparer.Ordinal);

    internal abstract Task<RemovalEntry[]> InspectRemovalAsync(string path, CancellationToken ct);

    internal void SetRemovalReview(RemovalReview review)
    {
        approvals.Clear();
        foreach (var pair in review.Trees) approvals[pair.Key] = pair.Value;
    }

    private protected void VerifyRemoval(string path, RemovalEntry[] current)
    {
        if (!approvals.TryRemove(path, out var approved) || !approved.SequenceEqual(current))
            throw new DriveException("Changed");
    }

    private readonly ConcurrentDictionary<string, (long Bytes, double Speed)> transfers = new();
    public long BytesFetched => Interlocked.Read(ref received);
    public bool UsesTemporaryUploadNames => false;
    public virtual int BulkUploadConcurrency => 2;
    public bool Writable { get; } = writable;
    public abstract string RemoteKey { get; }
    public abstract Task<CloudCapacity?> CapacityAsync(CancellationToken ct);
    public abstract Task<bool> ChangedAsync(CancellationToken ct);
    public abstract Task CheckServerAsync(string remotePath, CancellationToken cancellationToken = default);
    protected abstract Task<IReadOnlyList<CloudItem>> ListAsync(string folder, CancellationToken ct);
    protected abstract Task<CloudItem?> FindAsync(string path, CancellationToken ct);
    protected abstract Task<Stream> DownloadAsync(string path, long offset, long length, Action<ServedVersion>? check, CancellationToken ct);
    protected virtual bool WritesToLocalDisk => true;
    protected abstract Task UploadAsync(string path, FileStream file, LocalFileVersion version, Action<long> progress, CancellationToken ct);
    protected abstract Task MoveAsync(string from, string to, bool directory, CancellationToken ct);
    protected abstract Task TrashAsync(string path, bool directory, bool onlyEmpty, CancellationToken ct);
    protected abstract Task CreateAsync(string path, CancellationToken ct);
    public virtual void Dispose() { }

    protected string Checked(string path, bool root = false)
    {
        path = path.TrimEnd('/');
        if (path.Length == 0 && root) return "";
        if (path.Length == 0 || path.Contains('\\') || path.StartsWith('/') || path.Split('/').Any(n => !DrivePolicy.SafeComponent(n)) ||
            rules.Excluded(path)) throw new DriveException("BadPath");
        return path;
    }

    protected static string Join(string folder, string name) => folder.Length == 0 ? name : folder + "/" + name;
    protected static string Parent(string path) => path.LastIndexOf('/') is var i && i >= 0 ? path[..i] : "";
    protected void RequireWritable()
    {
        if (!Writable) throw new DriveException("ReadOnly");
    }

    public Task<RemoteCapabilities> GetCapabilitiesAsync(string remotePath, CancellationToken cancellationToken = default) =>
        Task.FromResult(new RemoteCapabilities(["sha256"], 1_000_000, false, false, true));
    public Task<bool> SeesLocalFilesAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<IReadOnlyDictionary<string, (long Bytes, double Speed)>> GetUploadProgressAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<string, (long Bytes, double Speed)>>(transfers.ToDictionary());
    // Keep one bounded read in flight. Avoid a thread-pool round trip per
    // 4 KiB of large files while retaining cancellation between chunks.
    internal static async Task<byte[]> HashStreamAsync(FileStream file, CancellationToken ct, Stream? snapshot = null)
    {
        ct.ThrowIfCancellationRequested();
        if (file.Length < 65536 && snapshot == null)
            return file.IsAsync ? await SHA256.HashDataAsync(file, ct).ConfigureAwait(false) : SHA256.HashData(file);
        BackgroundIo.LowerPriority(file);
        int sinceYield = 0;
        long started = Environment.TickCount64;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(256 * 1024);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int n = file.IsAsync
                    ? await file.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)
                    : file.Read(buffer);
                if (n == 0) return hash.GetHashAndReset();
                if (snapshot != null)
                {
                    if (snapshot is FileStream && sinceYield % BackgroundIo.CopyBlock == 0)
                        await BackgroundIo.ReserveCopyAsync(ct).ConfigureAwait(false);
                    await snapshot.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                }
                hash.AppendData(buffer, 0, n);
                sinceYield += n;
                if (sinceYield >= 8 * 1024 * 1024 && file.Position < file.Length)
                {
                    sinceYield = 0;
                    await BackgroundIo.YieldAsync(started, ct).ConfigureAwait(false);
                    started = Environment.TickCount64;
                }
            }
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    // One local post-upload comparison can use the digest taken from the
    // actual upload stream. Never use it for the remote verification or
    // without a matching NTFS journal entry, including the same-volume ID.
    private readonly Dictionary<ContentStamp, string> uploaded = [];
    private long skippedReadBytes;
    internal long SkippedReadBytes => Interlocked.Read(ref skippedReadBytes);

    private protected void RememberUpload(ContentStamp? stamp, string digest)
    {
        if (stamp == null) return;
        lock (uploaded)
        {
            if (uploaded.Count >= 32) uploaded.Clear();
            uploaded[stamp] = digest;
        }
    }

    public async Task<string?> HashLocalFileAsync(string localPath, string hashType, CancellationToken cancellationToken = default)
    {
        if (!hashType.Equals("sha256", StringComparison.OrdinalIgnoreCase)) return null;
        cancellationToken.ThrowIfCancellationRequested();
        await using var file = File.Open(localPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length >= BackgroundIo.CopyBlock && LocalFileVersion.Of(file.SafeFileHandle) is { } version &&
            ContentStamp.Read(file, version) is { } stamp)
        {
            lock (uploaded)
            {
                if (uploaded.Remove(stamp, out var digest))
                {
                    Interlocked.Add(ref skippedReadBytes, version.Length);
                    return digest;
                }
            }
            // Re-attaching a downloaded file can require a full hash pass.
            // Only let go between reads if we can prove the NTFS identity
            // and journal record still match. Do not reopen a cloud link.
            if (LocalFileVersion.ReadBasic(file.SafeFileHandle, out var info) &&
                ((FileAttributes)info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline |
                    FileAttributes.Encrypted)) == 0)
            {
                file.Dispose();
                var digest = await RecoveryStore.ReadVerifiedBlocksAsync(localPath, null,
                    (version, stamp.Changed), stamp, cancellationToken).ConfigureAwait(false);
                return Convert.ToHexString(digest);
            }
        }
        return Convert.ToHexString(await HashStreamAsync(file, cancellationToken).ConfigureAwait(false));
    }

    public async Task<IReadOnlyList<CloudItem>> ListDirectoryAsync(string remotePath, string relativeDirectory, ListingOptions options, CancellationToken cancellationToken = default)
    {
        string folder = Checked(relativeDirectory, true);
        var rows = await ListAsync(folder, cancellationToken).ConfigureAwait(false);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<CloudItem>(rows.Count);
        foreach (var row in rows)
        {
            if (!DrivePolicy.SafeComponent(row.Name) || row.Path != Join(folder, row.Name))
                throw new DriveException("BadPath");
            if (!names.Add(row.Name)) throw new DriveException("DuplicateName");
            if (!rules.Excluded(row.Path)) result.Add(row);
        }
        return result;
    }

    public async Task<IReadOnlyList<CloudItem>> ListFilesAsync(string remotePath, ListingOptions options, CancellationToken cancellationToken = default)
    {
        var (_, prefix) = RcloneRcClient.SplitRemote(remotePath);
        var queue = new Queue<string>();
        queue.Enqueue(prefix);
        var result = new List<CloudItem>();
        while (queue.TryDequeue(out var folder))
        {
            foreach (var item in await ListDirectoryAsync(RemoteKey, folder, options, cancellationToken).ConfigureAwait(false))
            {
                if (item.IsDirectory) queue.Enqueue(item.Path);
                result.Add(new CloudItem { Path = prefix.Length == 0 ? item.Path : item.Path[(prefix.Length + 1)..],
                    Name = item.Name, IsDirectory = item.IsDirectory, Size = item.Size, Hash = item.Hash, ModifiedTime = item.ModifiedTime });
            }
        }
        return result;
    }

    public Task<CloudItem?> StatAsync(string remotePath, string relativePath, ListingOptions options, CancellationToken cancellationToken = default) =>
        FindAsync(Checked(relativePath, true), cancellationToken);

    public async Task<Stream> OpenRangeAsync(string remoteRelativePath, long offset, long length,
        CancellationToken cancellationToken = default, Action<ServedVersion>? check = null)
    {
        if (offset < 0 || length < -1) throw new ArgumentOutOfRangeException(nameof(offset));
        if (length == 0) return Stream.Null;
        var data = await DownloadAsync(Checked(remoteRelativePath), offset, length, check, cancellationToken).ConfigureAwait(false);
        return new CountedRead(data, length, n => Interlocked.Add(ref received, n));
    }

    public async Task UploadFileAsync(string fs, string remoteDirectory, string localFilePath, CancellationToken cancellationToken = default,
        string? group = null, Action<LocalFileVersion>? opened = null)
    {
        RequireWritable();
        cancellationToken.ThrowIfCancellationRequested();
        var relative = Checked(Join(remoteDirectory.TrimEnd('/'), Path.GetFileName(localFilePath)));
        if (new FileInfo(localFilePath).LinkTarget != null) throw new DriveException("BadPath");
        using var lane = new FileInfo(localFilePath).Length <= 256 * 1024
            ? await BackgroundIo.LimitSmallAsync(WritesToLocalDisk, cancellationToken).ConfigureAwait(false) : null;
        cancellationToken.ThrowIfCancellationRequested();
        await using var file = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var version = LocalFileVersion.Of(file.SafeFileHandle) ?? throw new IOException("Unable to read the opened file.");
        BackgroundIo.LowerPriority(file);
        opened?.Invoke(version);
        var clock = Stopwatch.StartNew();
        try
        {
            await UploadAsync(relative, file, version, bytes =>
            {
                if (!string.IsNullOrEmpty(group)) transfers[group] = (bytes, bytes / Math.Max(0.05, clock.Elapsed.TotalSeconds));
            }, cancellationToken).ConfigureAwait(false);
        }
        // Google can hand off ownership of recovery to a frozen snapshot.
        catch (Exception failure) when (Recovery != null && file.CanRead)
        {
            // Keep the exact bytes opened for upload even if an editor has replaced the path.
            try { await Recovery.SaveUnsentAsync(localFilePath, file).ConfigureAwait(false); }
            catch (Exception error) { throw new IOException("Recovery failed", new AggregateException(failure, error)); }
            throw;
        }
        finally { if (group != null) transfers.TryRemove(group, out _); }
    }

    public async Task<bool> TryDeleteFileAsync(string fs, string remoteFile, CancellationToken cancellationToken = default)
    {
        RequireWritable();
        await TrashAsync(Checked(remoteFile), false, false, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public Task MakeDirectoryAsync(string fs, string remoteDirectory, CancellationToken cancellationToken = default)
    {
        RequireWritable();
        return CreateAsync(Checked(remoteDirectory), cancellationToken);
    }

    public Task MoveFileAsync(string fs, string sourceRemote, string destinationRemote, CancellationToken cancellationToken = default)
    {
        RequireWritable();
        return MoveAsync(Checked(sourceRemote), Checked(destinationRemote), false, cancellationToken);
    }

    public Task MoveDirectoryAsync(string fs, string sourceRemote, string destinationRemote, CancellationToken cancellationToken = default)
    {
        RequireWritable();
        if (rules.ContainsExclusion(sourceRemote) || rules.ContainsExclusion(destinationRemote)) throw new DriveException("Protected");
        return MoveAsync(Checked(sourceRemote), Checked(destinationRemote), true, cancellationToken);
    }

    public Task DeleteDirectoryAsync(string fs, string remoteDirectory, CancellationToken cancellationToken = default)
    {
        RequireWritable();
        if (rules.ContainsExclusion(remoteDirectory)) throw new DriveException("Protected");
        return TrashAsync(Checked(remoteDirectory), true, false, cancellationToken);
    }

    public Task RemoveEmptyDirectoriesAsync(string fs, string remoteDirectory, CancellationToken cancellationToken = default)
    {
        RequireWritable();
        if (rules.ContainsExclusion(remoteDirectory)) return Task.CompletedTask;
        return TrashAsync(Checked(remoteDirectory), true, true, cancellationToken);
    }

    private sealed class CountedRead(Stream source, long remaining, Action<int> count) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        private int Limit(int n) => remaining < 0 ? n : (int)Math.Min(n, remaining);
        private int Record(int n)
        {
            if (remaining >= 0) remaining -= n;
            if (n != 0) count(n);
            return n;
        }
        public override int Read(byte[] buffer, int offset, int size) => Record(source.Read(buffer, offset, Limit(size)));
        public override int Read(Span<byte> buffer) => Record(source.Read(buffer[..Limit(buffer.Length)]));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Record(await source.ReadAsync(buffer[..Limit(buffer.Length)], cancellationToken).ConfigureAwait(false));
        protected override void Dispose(bool disposing) { if (disposing) source.Dispose(); base.Dispose(disposing); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
