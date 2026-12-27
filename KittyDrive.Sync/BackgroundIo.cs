using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace KittyDrive.Sync;

// Sample only when there is work. No idle timer, process enumeration or paths.
// Foreground reads (Cloud Files hydration) never wait on this limiter.
internal static class BackgroundIo
{
    private static readonly object gate = new();
    private static readonly SemaphoreSlim singleWriter = new(1);
    private static long next, until, nextSmall;
    private static nint query, throughput, latency;
    private static long throttled, waits;
    internal static long Throttled => Interlocked.Read(ref throttled);
    internal static long Delays => Interlocked.Read(ref waits);

    [StructLayout(LayoutKind.Explicit)]
    private struct Value
    {
        [FieldOffset(0)] public uint Status;
        [FieldOffset(8)] public double Number;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? source, nuint user, out nint result);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(nint handle, string path, nuint user, out nint counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(nint handle);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(nint handle);
    [DllImport("pdh.dll")] private static extern uint PdhGetFormattedCounterValue(nint counter, uint format, nint type, out Value value);
    [DllImport("kernel32.dll")] private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref int priority, uint size);

    internal static void LowerPriority(FileStream stream)
    {
        // Best effort. Some volumes and read-only handles reject the hint.
        int low = 1;
        _ = SetFileInformationByHandle(stream.SafeFileHandle, 12, ref low, sizeof(int));
    }

    internal static bool Contended(double bytesPerSecond, double secondsPerTransfer) =>
        bytesPerSecond > 512 * 1024 * 1024 || secondsPerTransfer > 0.015;

    private static double Read(nint counter) =>
        PdhGetFormattedCounterValue(counter, 0x200, 0, out var value) == 0 && value.Status <= 1 ? value.Number : 0;

    internal static bool Busy()
    {
        long now = Environment.TickCount64;
        if (now < Volatile.Read(ref next) || !Monitor.TryEnter(gate)) return now < Volatile.Read(ref until);
        try
        {
            if (now < next) return now < until;
            Volatile.Write(ref next, now + 300);
            if (query == 0)
            {
                // One process-lifetime query shared across all roots.
                if (PdhOpenQueryW(null, 0, out query) != 0 ||
                    PdhAddEnglishCounterW(query, @"\PhysicalDisk(_Total)\Disk Bytes/sec", 0, out throughput) != 0 ||
                    PdhAddEnglishCounterW(query, @"\PhysicalDisk(_Total)\Avg. Disk sec/Transfer", 0, out latency) != 0)
                {
                    if (query != 0) PdhCloseQuery(query);
                    query = 0;
                    Volatile.Write(ref next, now + 60000);
                    return false;
                }
            }
            if (PdhCollectQueryData(query) == 0 && Contended(Read(throughput), Read(latency)))
                Volatile.Write(ref until, now + 600);
            return now < until;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            Volatile.Write(ref next, long.MaxValue);
            return false;
        }
        finally { Monitor.Exit(gate); }
    }

    internal static async ValueTask YieldAsync(CancellationToken ct)
    {
        if (!Busy()) return;
        Interlocked.Increment(ref waits);
        await Task.Delay(5, ct).ConfigureAwait(false);
    }

    internal static async ValueTask<IDisposable?> LimitSmallAsync(CancellationToken ct)
    {
        if (!Busy()) return null;
        await singleWriter.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Even one writer can saturate metadata I/O. Space out starts
            // while busy, without adding a delay after a slow network write.
            int delay = (int)Math.Clamp(nextSmall - Environment.TickCount64, 0, 16);
            if (delay > 0) await Task.Delay(delay, ct).ConfigureAwait(false);
            nextSmall = Environment.TickCount64 + 16;
            Interlocked.Increment(ref throttled);
            return new Lease();
        }
        catch
        {
            singleWriter.Release();
            throw;
        }
    }

    private sealed class Lease : IDisposable
    {
        public void Dispose() => singleWriter.Release();
    }
}
