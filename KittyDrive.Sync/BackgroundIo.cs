using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace KittyDrive.Sync;

// Sample only when there is work. No idle timer, process enumeration or paths.
// Foreground reads (Cloud Files hydration) never wait on this limiter.
internal static class BackgroundIo
{
    private static int sampling;
    private static readonly SemaphoreSlim singleWriter = new(1);
    private static long next, until, nextSmall, writesUntil, pressureUntil;
    private static readonly SemaphoreSlim copyGate = new(1, 1);
    private static long nextCopy, copyingUntil, smallUntil, lastFastBurst;
    private static int previousInterval;
    internal const int CopyBlock = 2 * 1024 * 1024;
    // Three pending 16 MiB flushes can monopolize a slow disk even
    // after all producers have been told to pause. Allow only one block
    // writer at a time, and shrink its next write as soon as it slows.
    private static readonly SemaphoreSlim imageWriter = new(1, 1);
    // Reserve before renting a block or opening a source. A stalled device
    // can retain only one writing block and one look-ahead block across roots.
    private static readonly SemaphoreSlim imageBuffers = new(2, 2);

    // One process may run many roots. Limit the number of frozen HTTP
    // payloads across them without making a document queue behind videos.
    // These permits are never held by Cloud Files downloads.
    private static readonly SemaphoreSlim largeUploads = new(4, 4);
    private static readonly SemaphoreSlim smallUploads = new(4, 4);

    internal static async ValueTask<IDisposable?> ReserveUploadAsync(bool small, CancellationToken ct)
    {
        var gate = small ? smallUploads : largeUploads;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        return new Lease(gate);
    }

    internal static async ValueTask<IDisposable> ReserveImageBufferAsync(CancellationToken ct)
    {
        await imageBuffers.WaitAsync(ct).ConfigureAwait(false);
        return new Lease(imageBuffers);
    }

    private static long slowWriteUntil, writeBackUntil;
    // Read and updated only by the image writer.
    private static long nextImageWrite;
    private static long shortWrites, slowWrites;
    internal static long ShortWrites => Interlocked.Read(ref shortWrites);
    internal static long SlowWrites => Interlocked.Read(ref slowWrites);

    internal static bool WriteBackPressure(double queue, double latency) =>
        latency >= 0.004 || (queue >= 2 && latency >= 0.002);

    internal static int WriteWindow(bool stressed) => stressed ? 256 * 1024 : 4 * 1024 * 1024;

    // After a slow flush, first test the device with one small write per
    // block. Then group at most 1 MiB between flushes. Eight back-to-back
    // forced flushes per 2 MiB can otherwise starve an editor's own flush.
    internal static bool ShouldDrain(long start, long end, long length, int window, bool slow) =>
        end == length || end % (slow && start % CopyBlock != 0 ? 1024 * 1024 : window) == 0;

    internal static async ValueTask WriteBlockAsync(FileStream output, ReadOnlyMemory<byte> block, long offset,
        long length, CancellationToken ct)
    {
        await imageWriter.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (!block.IsEmpty)
            {
                ct.ThrowIfCancellationRequested();
                int pause = (int)Math.Clamp(nextImageWrite - Environment.TickCount64, 0, 100);
                if (pause != 0) await Task.Delay(pause, ct).ConfigureAwait(false);
                var now = Environment.TickCount64;
                bool slow = now < Volatile.Read(ref slowWriteUntil);
                bool pressured = slow || now < Volatile.Read(ref writeBackUntil) || now < Volatile.Read(ref pressureUntil);
                if (pressured) Interlocked.Increment(ref shortWrites);
                int window = WriteWindow(pressured);
                int size = Math.Min(block.Length, window - (int)(offset % window));
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                await output.WriteAsync(block[..size], ct).ConfigureAwait(false);
                offset += size;
                block = block[size..];
                bool drain = ShouldDrain(offset - size, offset, length, window, slow);
                if (drain)
                {
                    await BackgroundDisk.RunAsync(() => output.Flush(true), ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                }

                // PDH is sampled asynchronously and may not be available.
                // React to the actual write as well, including the flush.
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (elapsed >= 8)
                {
                    Interlocked.Increment(ref slowWrites);
                    Volatile.Write(ref slowWriteUntil, Environment.TickCount64 + 1500);
                    nextImageWrite = Environment.TickCount64 + Math.Clamp((long)elapsed, 16L, 100L);
                }
                else if (slow && drain)
                {
                    nextImageWrite = Environment.TickCount64 + 12;
                }
            }
        }
        finally { imageWriter.Release(); }
    }
    private static nint query, throughput, latency, writes, queueLength;
    private static long stalledUntil;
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
        // Initializing PDH can take more than a second. Never hold a
        // transfer or a UI request behind it, and never queue a backlog.
        if (now >= Volatile.Read(ref next) && Interlocked.CompareExchange(ref sampling, 1, 0) == 0)
        {
            if (now < Volatile.Read(ref next) ||
                !ThreadPool.UnsafeQueueUserWorkItem(static _ => Sample(), null))
                Volatile.Write(ref sampling, 0);
        }
        return now < Volatile.Read(ref until);
    }

    private static void Sample()
    {
        long retry = 300;
        try
        {
            if (query == 0)
            {
                // One process-lifetime query shared across all roots.
                if (PdhOpenQueryW(null, 0, out query) != 0 ||
                    PdhAddEnglishCounterW(query, @"\PhysicalDisk(_Total)\Disk Bytes/sec", 0, out throughput) != 0 ||
                    PdhAddEnglishCounterW(query, @"\PhysicalDisk(_Total)\Avg. Disk sec/Transfer", 0, out latency) != 0)
                {
                    if (query != 0) PdhCloseQuery(query);
                    query = 0;
                    retry = 60000;
                    return;
                }
                // Optional counter. Keep basic pressure sampling even on systems
                // where the separate write counter is unavailable.
                if (PdhAddEnglishCounterW(query, @"\PhysicalDisk(_Total)\Disk Write Bytes/sec", 0, out writes) != 0)
                    writes = 0;
                if (PdhAddEnglishCounterW(query, @"\PhysicalDisk(_Total)\Current Disk Queue Length", 0, out queueLength) != 0)
                    queueLength = 0;
            }
            if (PdhCollectQueryData(query) == 0)
            {
                var slow = Read(latency);
                var total = Read(throughput);
                // Sample faster only while streaming. Distinguish a read +
                // write burst (a foreground copy) from our own cached writes.
                var now = Environment.TickCount64;
                bool streaming = now < Volatile.Read(ref copyingUntil);
                bool small = now < Volatile.Read(ref smallUntil);
                if (streaming || small) retry = 75;
                var writeSpeed = writes != 0 ? Read(writes) : 0;
                // With no completions both throughput and measured latency
                // can fall to zero even though the device is backlogged.
                var queued = queueLength == 0 ? 0 : Read(queueLength);
                var stalled = QueueStalled(queued, total);
                var burst = CopyPressure(total, writeSpeed, slow);
                // A 16 MiB flush can briefly look like a competing copy.
                // Give way immediately but reserve the deep backoff for a
                // backlog, slow operation or consecutive high-rate samples.
                var brief = burst && streaming && queueLength != 0 &&
                    BriefFlush(queued, writeSpeed, slow, now - lastFastBurst);
                if (burst) lastFastBurst = now;
                if (streaming && WriteBackPressure(queued, slow))
                    Volatile.Write(ref writeBackUntil, now + 1500);
                var pressure = stalled || (burst && !brief);
                var protectWrites = burst || stalled || writeSpeed >= 128 * 1024 * 1024 ||
                    (small && MetadataPressure(queued, total, slow));
                var expiry = now + (pressure ? 900 : 450);
                if (stalled) Volatile.Write(ref stalledUntil, expiry);
                if (pressure) Volatile.Write(ref pressureUntil, expiry);
                if (protectWrites) Volatile.Write(ref writesUntil, Math.Max(expiry, Volatile.Read(ref writesUntil)));
                if (protectWrites || Contended(total, slow))
                    Volatile.Write(ref until, Math.Max(expiry, Volatile.Read(ref until)));
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            retry = 60000;
        }
        finally
        {
            Volatile.Write(ref next, Environment.TickCount64 + retry);
            Volatile.Write(ref sampling, 0);
        }
    }

    // One extra worker across all roots. Serial execution when the disk
    // is busy, and no per-file task fanout even for a huge directory.
    private static readonly SemaphoreSlim spare = new(1, 1);
    private static bool TrySpare(int count) =>
        count >= 16 && Environment.ProcessorCount >= 4 && !Busy() && spare.Wait(0);

    // A synchronous CFAPI registration callback cannot await. Group
    // independent file conversions, but join every worker on failure too.
    internal static void ForBlocks(int count, Action<int, int> block, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (count < 64 || !TrySpare(count))
        {
            block(0, count);
            return;
        }
        try
        {
            const int size = 16;
            Parallel.For(0, (count + size - 1) / size,
                new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct },
                i => block(i * size, Math.Min(count, (i + 1) * size)));
        }
        catch (AggregateException e)
        {
            // Preserve the original error type for the connection dialog.
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.Flatten().InnerExceptions[0]).Throw();
        }
        finally { spare.Release(); }
    }

    internal static async Task ForBatchAsync(int count, Func<int, CancellationToken, ValueTask> action, CancellationToken ct)
    {
        if (TrySpare(count))
        {
            try
            {
                await Parallel.ForAsync(0, count, new ParallelOptions
                {
                    MaxDegreeOfParallelism = 2,
                    CancellationToken = ct
                }, (i, worker) =>
                {
                    // The loop token can lag behind an external cancellation
                    // while its callbacks run. Check the caller before opening.
                    ct.ThrowIfCancellationRequested();
                    return action(i, worker);
                }).ConfigureAwait(false);
            }
            finally { spare.Release(); }
        }
        else
        {
            for (int i = 0; i < count; ++i)
            {
                ct.ThrowIfCancellationRequested();
                await action(i, ct).ConfigureAwait(false);
            }
        }
    }

    internal static bool ProtectWrites => Environment.TickCount64 < Volatile.Read(ref writesUntil);

    // All simulated roots share the same disk budget. Never let multiple
    // transfers each spend a full budget, or accumulate credit when idle.
    internal static bool CopyPressure(double total, double writes, double latency) =>
        latency > 0.015 || writes >= 320 * 1024 * 1024 ||
        (writes >= 160 * 1024 * 1024 && total - writes >= 192 * 1024 * 1024);

    internal static bool BriefFlush(double queue, double writes, double latency, long sinceBurst) =>
        queue <= 1 && writes < 480 * 1024 * 1024 && latency < 0.0025 && sinceBurst > 200;

    internal static bool MetadataPressure(double queue, double bytes, double latency) =>
        latency >= 0.004 || (queue >= 2 && bytes < 64 * 1024 * 1024);

    internal static bool QueueStalled(double queued, double bytesPerSecond) =>
        (queued >= 2 && bytesPerSecond < 1024 * 1024) ||
        (queued >= 4 && bytesPerSecond < 64 * 1024 * 1024);

    // Give the foreground queue time to drain before issuing *more* I/O.
    // Keep sampling even if our last request completed too long ago.
    // Bound each pause in case the counter is stale or a different disk is busy.
    private static async ValueTask DrainAsync(CancellationToken ct)
    {
        long stop = Environment.TickCount64 + 3000;
        while (Environment.TickCount64 < Volatile.Read(ref stalledUntil) && Environment.TickCount64 < stop)
        {
            Busy();
            Interlocked.Increment(ref waits);
            await Task.Delay(150, ct).ConfigureAwait(false);
        }
    }

    internal static int CopyInterval(bool writing, bool pressure, bool stalled = false) =>
        stalled ? 320 : pressure ? 88 : writing ? 12 : 7;

    // Windows timers can oversleep a small budget by a full tick. Credit
    // at most one block, only for time actually spent waiting on a quiet
    // disk. Never bank idle time or catch up after foreground pressure.
    internal static long NextDeadline(long now, long due, bool waited, int previous, int interval)
    {
        bool credit = waited && previous == interval && interval == CopyInterval(false, false);
        return credit ? Math.Clamp(due, now - interval, now) + interval : now + interval;
    }

    internal static async ValueTask ReserveCopyAsync(CancellationToken ct)
    {
        await copyGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Volatile.Write(ref copyingUntil, Environment.TickCount64 + 500);
            Busy();
            int delay = (int)Math.Clamp(nextCopy - Environment.TickCount64, 0, CopyInterval(true, true, true));
            if (delay > 0) await Task.Delay(delay, ct).ConfigureAwait(false);
            await DrainAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var now = Environment.TickCount64;
            var interval = CopyInterval(ProtectWrites, now < Volatile.Read(ref pressureUntil) ||
                now < Volatile.Read(ref slowWriteUntil),
                now < Volatile.Read(ref stalledUntil));
            nextCopy = NextDeadline(now, nextCopy, delay > 0, previousInterval, interval);
            previousInterval = interval;
        }
        finally { copyGate.Release(); }
    }

    // Charge only the unused portion of an 8 MiB read budget.
    internal static int ReadDelay(long elapsedMs, bool protectWrites = false)
    {
        // Fast, read-only throughput can be our own hash pass. Do not
        // penalize it like a competing write or a high-latency device.
        int budget = protectWrites ? 80 : 8;
        return (int)Math.Clamp(budget - elapsedMs, 0, budget);
    }

    internal static async ValueTask YieldAsync(long started, CancellationToken ct)
    {
        if (!Busy()) return;
        await DrainAsync(ct).ConfigureAwait(false);
        // A lab transfer also sees its own buffered writes. Reserve the
        // long read pause for sustained pressure while that copy is active.
        var now = Environment.TickCount64;
        bool competing = now < Volatile.Read(ref pressureUntil) ||
            (ProtectWrites && now >= Volatile.Read(ref copyingUntil));
        int delay = now < Volatile.Read(ref stalledUntil)
            ? (int)Math.Clamp(320 - (now - started), 0, 320)
            : ReadDelay(now - started, competing);
        if (delay == 0) return;
        Interlocked.Increment(ref waits);
        await Task.Delay(delay, ct).ConfigureAwait(false);
    }

    internal static ValueTask<IDisposable?> LimitSmallAsync(bool localWriter, CancellationToken ct)
    {
        Volatile.Write(ref smallUntil, Environment.TickCount64 + 500);
        return Busy() ? PaceSmallAsync(localWriter, ct) : default;
    }

    internal static async ValueTask<IDisposable?> PaceSmallAsync(bool localWriter, CancellationToken ct)
    {
        await singleWriter.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await DrainAsync(ct).ConfigureAwait(false);
            // Even one writer can saturate metadata I/O. Space out starts
            // while busy, without adding a delay after a slow network write.
            int delay = (int)Math.Clamp(nextSmall - Environment.TickCount64, 0, 100);
            if (delay > 0) await Task.Delay(delay, ct).ConfigureAwait(false);
            var now = Environment.TickCount64;
            nextSmall = now + (now < Volatile.Read(ref stalledUntil) ? 100 : 16);
            Interlocked.Increment(ref throttled);
            // Only local copies need the writer while work is in flight.
            // HTTP responses and retry delays must not block another root.
            if (localWriter) return new Lease(singleWriter);
            singleWriter.Release();
            return null;
        }
        catch
        {
            singleWriter.Release();
            throw;
        }
    }

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? held = gate;
        public void Dispose() => Interlocked.Exchange(ref held, null)?.Release();
    }
}
