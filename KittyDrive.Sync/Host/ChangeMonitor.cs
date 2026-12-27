namespace KittyDrive.Sync.Host;

// Manual refresh and the periodic changes feed must never advance the same cursor in parallel.
// These snapshots are for the UI. Only a successful probe may change the last checked time.
internal sealed class ChangeMonitor(IKittyBackend backend, Func<Task> synchronize)
{
    internal sealed record Result(DateTimeOffset? LastSuccess, string? Error);
    private readonly SemaphoreSlim gate = new(1);
    private volatile Result state = new(null, null);
    private int reported;
    private int reviewed;
    // The feed can advance before the associated reconciliation finishes.
    // Keep this under gate until a complete pass succeeds, even after cancellation.
    private bool pending;

    internal Result State => state;
    internal bool HasSyncErrors => Volatile.Read(ref reported) != Volatile.Read(ref reviewed);
    internal void ReportSyncIssue() => Interlocked.Increment(ref reported);

    internal async Task CheckAsync(bool manual, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            pending |= manual;
            int before = Volatile.Read(ref reported);
            bool changed = await backend.ChangedAsync(ct).ConfigureAwait(false);
            pending |= changed;
            if (pending) await synchronize().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            pending = false;
            // A successful account-wide change check alone does not clear an earlier file error.
            if (manual) Volatile.Write(ref reviewed, before);
            state = new(DateTimeOffset.Now, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            state = state with
            {
                Error = ex switch
                {
                    DriveException d => d.Code,
                    OperationCanceledException or TimeoutException => "Timeout",
                    HttpRequestException => "Offline",
                    _ => "DriveRequest"
                }
            };
        }
        finally { gate.Release(); }
    }
}
