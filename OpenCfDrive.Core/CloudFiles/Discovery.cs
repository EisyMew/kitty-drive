using System.ComponentModel;
using System.Runtime.InteropServices;
using OpenCfDrive.Core.Interop;

namespace OpenCfDrive.Core.CloudFiles;

// Find data contains the cloud tag, size and timestamp. Inspecting a clean
// file does not require opening it, and never requests its contents.
internal static class Discovery
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Data
    {
        internal FileAttributes Attributes;
        internal uint CreatedLow, CreatedHigh, AccessLow, AccessHigh, WrittenLow, WrittenHigh;
        internal uint SizeHigh, SizeLow, Tag, Reserved;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] internal string ShortName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint FindFirstFileExW(string path, int info, out Data data, int op, nint filter, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool FindNextFileW(nint handle, out Data data);
    [DllImport("kernel32.dll")] private static extern bool FindClose(nint handle);
    [DllImport("kernel32.dll")] private static extern nint GetCurrentThread();
    [DllImport("kernel32.dll")] private static extern bool SetThreadPriority(nint thread, int priority);

    // A scope for synchronous work only. Do not carry it across awaits.
    internal readonly struct BackgroundScope : IDisposable
    {
        private readonly bool changed;
        public BackgroundScope() => changed = Thread.CurrentThread.IsThreadPoolThread &&
            SetThreadPriority(GetCurrentThread(), 0x10000); // THREAD_MODE_BACKGROUND_BEGIN
        public void Dispose()
        {
            if (changed) SetThreadPriority(GetCurrentThread(), 0x20000); // THREAD_MODE_BACKGROUND_END
        }
    }

    internal readonly record struct Entry(string Path, bool Directory, bool Clean, long Size, long WriteTime, FileAttributes Attributes);

    // Synchronous enumeration only. Never suspend a thread-pool thread across
    // an await with a changed priority, and never alter the UI thread.
    internal static IEnumerable<Entry> Read(string folder, CancellationToken ct)
    {
        var query = Path.Combine(folder, "*");
        if (!query.StartsWith(@"\\?\", StringComparison.Ordinal))
            query = query.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + query[2..] : @"\\?\" + query;
        using (new BackgroundScope())
        {
            var handle = FindFirstFileExW(query, 1, out var data, 0, 0, 2);
            if (handle == -1)
            {
                int error = Marshal.GetLastWin32Error();
                if (error is 2 or 3 or 5) yield break;
                throw new IOException("Cannot enumerate local directory", new Win32Exception(error));
            }
            try
            {
                do
                {
                    ct.ThrowIfCancellationRequested();
                    if (data.Name is "." or "..") continue;
                    bool clean = false;
                    if ((data.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        if (data.Tag == 0 || (data.Tag & 0x20000000) != 0) continue;
                        var state = CfApi.CfGetPlaceholderStateFromAttributeTag((uint)data.Attributes, data.Tag);
                        if (state == CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_INVALID ||
                            (state & CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_PLACEHOLDER) == 0) continue;
                        clean = (state & CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_IN_SYNC) != 0;
                    }
                    yield return new(Path.Combine(folder, data.Name), (data.Attributes & FileAttributes.Directory) != 0,
                        clean, ((long)data.SizeHigh << 32) | data.SizeLow, ((long)data.WrittenHigh << 32) | data.WrittenLow, data.Attributes);
                }
                while (FindNextFileW(handle, out data));
                int error = Marshal.GetLastWin32Error();
                if (error != 18) throw new IOException("Interrupted local listing", new Win32Exception(error));
            }
            finally { FindClose(handle); }
        }
    }
}
