using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Models;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace KittyDrive.Sync.Safety;

// A Google request must see one immutable version without pinning the editor's
// file for the duration of the upload. Only a fully validated image may be sent.
public sealed partial class RecoveryStore
{
    private const int MemoryLimit = 4 * 1024 * 1024;
    private readonly Dictionary<string, UploadSnapshot> revisions = new(StringComparer.OrdinalIgnoreCase);

    // A revision is made before the remote preconditions are evaluated. Pin it
    // until the guarded operation ends so that retries share the same bytes.
    internal async ValueTask<IDisposable> PrepareRevisionAsync(string path, CancellationToken ct)
    {
        if (CloudPlaceholderService.IsLink(path) || OnlineOnly(path)) throw new DriveException("Protected");
        await using var source = OpenSource(path);
        var version = LocalFileVersion.Of(source.SafeFileHandle) ?? throw new DriveException("FileBusy");
        var frozen = await FreezeAsync(source, version, ct, reuse: false).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            frozen.Preserve(CopyKind.Revision);
            lock (revisions)
            {
                if (!revisions.TryAdd(path, frozen)) throw new DriveException("FileBusy");
                frozen.Registered = true;
            }
            return frozen;
        }
        catch { frozen.Dispose(); throw; }
    }

    internal sealed class UploadSnapshot(RecoveryStore store, string source, Stream data, string? temp,
        (LocalFileVersion Version, long ChangeTime) initial, ContentStamp? stamp, string digest) : IDisposable
    {
        internal bool Registered { get; set; }
        private bool saved;
        public Stream Data { get; private set; } = data;
        internal string Digest => digest;
        internal ContentStamp? Stamp => stamp;
        internal void Check()
        {
            if (LocalFileVersion.ReviewStamp(source) != initial || CloudPlaceholderService.IsLink(source))
                throw new DriveException("FileBusy");
        }

        internal UploadSnapshot Reopen((LocalFileVersion Version, long ChangeTime) current, ContentStamp? currentStamp)
        {
            if (current != initial || currentStamp != stamp) throw new DriveException("FileBusy");
            return new(store, source, File.OpenRead(store.Blob(digest)), null, initial, stamp, digest);
        }

        internal void Preserve(CopyKind kind = CopyKind.Unsent)
        {
            if (saved) return;
            if (Data is MemoryStream)
            {
                store.SaveChecked(source, Data, kind);
            }
            else
            {
                try
                {
                    using var db = store.Open();
                    if (temp != null)
                    {
                        var file = (FileStream)Data;
                        file.Flush(true);
                        if (file.Length != initial.Version.Length) throw new IOException("Short upload snapshot");
                        SetDelete(file.SafeFileHandle, false);
                        file.Dispose();
                        // Publish by a same-directory rename. Never need a
                        // second file's worth of free space on a failed PUT.
                        store.Publish(temp, digest);
                        Data = File.OpenRead(store.Blob(digest));
                        if (File.Exists(temp)) File.Delete(temp); // verified duplicate
                        temp = null;
                    }
                    Record(db, source, kind, initial.Version.Length, digest);
                }
                catch (SqliteException ex) { throw new IOException("Recovery catalogue", ex); }
            }
            saved = true;
        }

        public void Dispose()
        {
            if (Registered)
            {
                lock (store.revisions)
                {
                    if (Registered) store.revisions.Remove(source);
                    Registered = false;
                }
            }
            Data.Dispose();
            if (temp != null && File.Exists(temp)) File.Delete(temp);
        }
    }

    private static FileStream OpenSource(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.Read | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);

    internal async Task<UploadSnapshot> FreezeAsync(FileStream source, LocalFileVersion version,
        CancellationToken ct, bool reuse = true)
    {
        var path = source.Name;
        CheckInput(path, source);
        if (LocalFileVersion.ReviewStamp(path) is not { } initial || initial.Version != version)
            throw new DriveException("FileBusy");
        var small = version.Length <= MemoryLimit;
        var stamp = small ? null : ContentStamp.Read(source, version);
        if (!small) source.Dispose(); // before disk budgeting, network or recovery I/O
        if (!small && reuse)
        {
            lock (revisions)
                if (revisions.TryGetValue(path, out var ready)) return ready.Reopen(initial, stamp);
        }

        Stream? image = null;
        string? temp = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            byte[] digest;
            if (small)
            {
                image = new MemoryStream((int)version.Length);
                digest = await DriveBackend.HashStreamAsync(source, ct, image).ConfigureAwait(false);
            }
            else
            {
                Directory.CreateDirectory(root);
                CheckDirectory(root);
                RequireSpace(version.Length);
                var name = Path.Combine(root, Guid.NewGuid().ToString("N") + ".part");
                var staged = CreateImage(name);
                image = staged;
                temp = name;
                digest = await ReadVerifiedBlocksAsync(path, staged, initial, stamp, ct).ConfigureAwait(false);
            }
            if (image.Length != version.Length) throw new DriveException("FileBusy");
            var result = new UploadSnapshot(this, path, image, temp, initial, stamp, Convert.ToHexString(digest));
            result.Check();
            image.Position = 0;
            source.Dispose();
            return result;
        }
        catch
        {
            image?.Dispose();
            if (temp != null && File.Exists(temp)) File.Delete(temp);
            throw;
        }
    }

    // With no destination this is a read-only comparison. It shares the
    // short source leases and validation, but does not spend a write budget.
    internal static async Task<byte[]> ReadVerifiedBlocksAsync(string path, FileStream? output,
        (LocalFileVersion Version, long ChangeTime) initial, ContentStamp? stamp, CancellationToken ct,
        Action<long>? progress = null)
    {
        void Verify(FileStream part)
        {
            var handle = part.SafeFileHandle;
            if (LocalFileVersion.Of(handle) != initial.Version || !LocalFileVersion.ReadBasic(handle, out var info) ||
                info.Changed != initial.ChangeTime || ((FileAttributes)info.Attributes).HasFlag(FileAttributes.Encrypted))
                throw new DriveException("FileBusy");
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var block = ArrayPool<byte>.Shared.Rent(BackgroundIo.CopyBlock);
        try
        {
            long started = Environment.TickCount64;
            for (long offset = 0; offset < initial.Version.Length; offset += BackgroundIo.CopyBlock)
            {
                ct.ThrowIfCancellationRequested();
                if (output != null)
                    await BackgroundIo.ReserveCopyAsync(ct).ConfigureAwait(false);
                else if (offset > 0 && offset % (8 * 1024 * 1024) == 0)
                {
                    await BackgroundIo.YieldAsync(started, ct).ConfigureAwait(false);
                    started = Environment.TickCount64;
                }
                int count = (int)Math.Min(BackgroundIo.CopyBlock, initial.Version.Length - offset);
                // Do not hold a source handle across hashing, writing or a
                // throttle delay. An edit between blocks invalidates the whole
                // image, including same-size, same-timestamp replacements.
                using (var part = OpenSource(path))
                {
                    Verify(part);
                    BackgroundIo.LowerPriority(part);
                    part.Position = offset;
                    await part.ReadExactlyAsync(block.AsMemory(0, count), ct).ConfigureAwait(false);
                }
                hash.AppendData(block, 0, count);
                if (output != null)
                    await BackgroundIo.WriteBlockAsync(output, block.AsMemory(0, count), offset, initial.Version.Length, ct)
                        .ConfigureAwait(false);
                progress?.Invoke(offset + count);
            }
            using var last = OpenSource(path);
            Verify(last);
            if (stamp != null && ContentStamp.Read(last, initial.Version) != stamp)
                throw new DriveException("FileBusy");
            return hash.GetHashAndReset();
        }
        finally { ArrayPool<byte>.Shared.Return(block, true); }
    }

    // FILE_FLAG_DELETE_ON_CLOSE cannot be cancelled. A disposition on our
    // exclusive handle can be cleared after validation to publish that file.
    private static FileStream CreateImage(string path)
    {
        const uint readWriteDelete = 0xC0010000;
        var handle = CreateFileW(path, readWriteDelete, FileShare.None, 0, FileMode.CreateNew,
            FileOptions.Asynchronous | FileOptions.SequentialScan, 0);
        if (handle.IsInvalid)
        {
            var error = new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            handle.Dispose();
            throw new IOException("Creating upload snapshot", error);
        }
        try
        {
            SetDelete(handle, true);
            var image = new FileStream(handle, FileAccess.ReadWrite, 1, true);
            BackgroundIo.LowerPriority(image);
            return image;
        }
        catch
        {
            handle.Dispose();
            if (File.Exists(path)) File.Delete(path);
            throw;
        }
    }

    private static void SetDelete(SafeFileHandle handle, bool delete)
    {
        byte flag = delete ? (byte)1 : (byte)0;
        if (!SetFileInformationByHandle(handle, 4, ref flag, sizeof(byte)))
            throw new IOException("Setting upload snapshot disposition",
                new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, nint security,
        FileMode mode, FileOptions flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref byte value, uint size);
}
