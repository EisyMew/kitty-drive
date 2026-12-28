using System.Collections.Concurrent;

namespace KittyDrive.Sync;

// Flush(true) and recovery publication have synchronous durability requirements.
// Never leave pool threads blocked on those calls, or dispose a stream still
// owned by the OS. One background thread, started only on first use.
internal static class BackgroundDisk
{
    private static readonly SemaphoreSlim admission = new(1, 1);
    private static readonly BlockingCollection<(Action Work, TaskCompletionSource Done)> jobs = new(1);

    static BackgroundDisk()
    {
        new Thread(Pump)
        {
            Name = "Kitty Drive background disk",
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal
        }.UnsafeStart();
    }

    private static void Pump()
    {
        while (true)
        {
            var (work, done) = jobs.Take();
            try
            {
                work();
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
        }
    }

    // Callers may cancel admission. Once submitted, wait for the real outcome
    // before releasing any handle, buffer or recovery record.
    internal static async ValueTask RunAsync(Action work, CancellationToken ct)
    {
        await admission.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!jobs.TryAdd((work, done))) throw new InvalidOperationException("Disk work already queued");
            await done.Task.ConfigureAwait(false);
        }
        finally { admission.Release(); }
    }
}
