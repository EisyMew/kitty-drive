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

    // A revision is made before the remote preconditions are evaluated.
    // Never wait for a catalogue write while holding a user's file open.
    internal async ValueTask<IDisposable?> PrepareRevisionAsync(string path, CancellationToken ct)
    {
        if (CloudPlaceholderService.IsLink(path) || OnlineOnly(path)) throw new DriveException("Protected");
        await using var source = OpenSource(path);
        var version = LocalFileVersion.Of(source.SafeFileHandle) ?? throw new DriveException("FileBusy");
        var frozen = await FreezeAsync(source, version, ct, reuse: false).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            await frozen.PreserveAsync(CopyKind.Revision, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (frozen.Data is MemoryStream)
            {
                // The editor may have saved again during a slow commit. Keep
                // the old revision, then replan, including the remote guards.
                frozen.Check();
                frozen.Dispose();
                return null;
            }
            // Only large images are pinned and reused for the transfer.
            lock (revisions)
            {
                if (!revisions.TryAdd(path, frozen)) throw new DriveException("FileBusy");
                frozen.Registered = true;
            }
            return frozen;
        }
        catch { frozen.Dispose(); throw; }
    }

    // On an early failure the open handle can still refer to a version
    // which the editor has since replaced. Never reopen it by name. A small
    // image can release that handle before waiting for durable publication.
    internal async ValueTask SaveUnsentAsync(string path, FileStream source)
    {
        CheckInput(path, source);
        if (source.Length > MemoryLimit)
        {
            await BackgroundDisk.RunAsync(() => SaveChecked(path, source, CopyKind.Unsent), default)
                .ConfigureAwait(false);
            return;
        }
        source.Position = 0;
        byte[] bytes = new byte[checked((int)source.Length)];
        await source.ReadExactlyAsync(bytes).ConfigureAwait(false);
        source.Dispose();
        using var image = new MemoryStream(bytes, writable: false);
        await BackgroundDisk.RunAsync(() => SaveChecked(path, image, CopyKind.Unsent), default)
            .ConfigureAwait(false);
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

        internal ValueTask PreserveAsync(CopyKind kind = CopyKind.Unsent, CancellationToken ct = default) =>
            saved ? ValueTask.CompletedTask : BackgroundDisk.RunAsync(() => Preserve(kind), ct);

        private void Preserve(CopyKind kind)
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
                        // WriteBlockAsync drained the final bytes to disk before
                        // validation. No writes occur after it returns.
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
        // Hash-only reads have no dependency on the write queue.
        var readBuffer = output == null ? ArrayPool<byte>.Shared.Rent(BackgroundIo.CopyBlock) : null;
        try
        {
            long started = Environment.TickCount64;
            for (long offset = 0; offset < initial.Version.Length; offset += BackgroundIo.CopyBlock)
            {
                ct.ThrowIfCancellationRequested();
                using var slot = output == null ? null :
                    await BackgroundIo.ReserveImageBufferAsync(ct).ConfigureAwait(false);
                if (output != null)
                    await BackgroundIo.ReserveCopyAsync(ct).ConfigureAwait(false);
                else if (offset > 0 && offset % (8 * 1024 * 1024) == 0)
                {
                    await BackgroundIo.YieldAsync(started, ct).ConfigureAwait(false);
                    started = Environment.TickCount64;
                }
                int count = (int)Math.Min(BackgroundIo.CopyBlock, initial.Version.Length - offset);
                var block = readBuffer ?? ArrayPool<byte>.Shared.Rent(BackgroundIo.CopyBlock);
                try
                {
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
                }
                finally
                {
                    if (readBuffer == null) ArrayPool<byte>.Shared.Return(block, true);
                }
                ct.ThrowIfCancellationRequested();
                progress?.Invoke(offset + count);
            }
            using var last = OpenSource(path);
            Verify(last);
            if (stamp != null && ContentStamp.Read(last, initial.Version) != stamp)
                throw new DriveException("FileBusy");
            return hash.GetHashAndReset();
        }
        finally { if (readBuffer != null) ArrayPool<byte>.Shared.Return(readBuffer, true); }
    }

    // FILE_FLAG_DELETE_ON_CLOSE cannot be cancelled. A disposition on our
    // exclusive handle can be cleared after validation to publish that file.
    internal static FileStream CreateImage(string path)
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

    internal static void SetDelete(SafeFileHandle handle, bool delete)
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
