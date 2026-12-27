using Microsoft.Win32.SafeHandles;
using OpenCfDrive.Core.Models;
using System.Runtime.InteropServices;

namespace KittyDrive.Sync.Safety;

// Reuse a digest only for a stable NTFS identity and journal record.
// An absent journal or unsupported record format always falls back to reading bytes.
internal sealed record ContentStamp(LocalFileVersion Version, uint Volume, long Created, long Changed, long Usn)
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Basic { public long Created, Access, Written, Changed; public uint Attributes; }

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out Basic info, int size);

    [DllImport("kernel32.dll")]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, IntPtr input, uint size,
        [Out] byte[] output, int length, out int returned, IntPtr overlapped);

    [ThreadStatic] private static byte[]? buffer;

    public static ContentStamp? Read(FileStream file, LocalFileVersion version)
    {
        if (version.FileId == 0) return null;
        try
        {
            // DeviceIoControl here requires a synchronous handle, even on an async upload stream.
            using var sync = file.IsAsync ? File.OpenHandle(file.Name, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete) : null;
            var handle = sync ?? file.SafeFileHandle;
            var bytes = buffer ??= new byte[1024];
            if (LocalFileVersion.Of(handle, out var volume) != version || volume == 0 ||
                !GetFileInformationByHandleEx(handle, 0, out var basic, Marshal.SizeOf<Basic>()) ||
                !DeviceIoControl(handle, 0x000900eb, IntPtr.Zero, 0, bytes, bytes.Length, out int length, IntPtr.Zero) ||
                length < 60 || BitConverter.ToUInt16(bytes, 4) != 2 ||
                BitConverter.ToInt64(bytes, 8) != version.FileId || BitConverter.ToInt64(bytes, 24) <= 0)
                return null;
            return new(version, volume, basic.Created, basic.Changed, BitConverter.ToInt64(bytes, 24));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}

internal sealed class VerifiedContent
{
    private readonly Dictionary<ContentStamp, string> hashes = [];
    internal int Reused { get; private set; }

    public async Task<string> HashAsync(FileStream file, LocalFileVersion version, CancellationToken ct)
    {
        var stamp = version.Length >= 1024 * 1024 ? ContentStamp.Read(file, version) : null;
        if (stamp != null && hashes.TryGetValue(stamp, out var cached))
        {
            Reused++;
            return cached;
        }
        var hash = "sha256:" + Convert.ToHexString(await DriveBackend.HashStreamAsync(file, ct).ConfigureAwait(false));
        if (stamp != null && hashes.Count < 8192 && stamp == ContentStamp.Read(file, version)) hashes[stamp] = hash;
        return hash;
    }
}
