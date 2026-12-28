using KittyDrive.Sync.Google;
using OpenCfDrive.Core.Storage;

namespace KittyDrive.Sync.Host;

// Manual refresh and the periodic changes feed must never advance the same cursor in parallel.
// These snapshots are for the UI. Only a successful probe may change the last checked time.
internal sealed class ChangeMonitor
{
    internal sealed record Result(DateTimeOffset? LastSuccess, string? Error);
    private readonly SemaphoreSlim gate = new(1);
    private volatile Result state = new(null, null);
    private int reported;
    private int reviewed;
    // The feed can advance before the associated reconciliation finishes.
    // Keep this under gate until a complete pass succeeds, even after cancellation.
    private bool pending;

    private readonly IKittyBackend backend;
    private readonly Func<bool, CancellationToken, Task> synchronize;
    private readonly SqliteMetadataStore? journal;
    private string checkpoint = "";
    private const string Slot = "KittyFeedV1";

    internal ChangeMonitor(IKittyBackend backend, Func<bool, CancellationToken, Task> synchronize, SqliteMetadataStore? journal = null)
    {
        this.backend = backend;
        this.synchronize = synchronize;
        this.journal = journal;
        if (journal == null) return;
        checkpoint = journal.GetConfig(Slot);
        pending = checkpoint.StartsWith('1');
        if (backend is GoogleDrive drive && checkpoint.Length > 1) drive.RestoreCursor(checkpoint[1..]);
    }

    // Cursor and unfinished work are one SQLite value. A crash can repeat a
    // reconciliation, but cannot acknowledge a cursor ahead of its changes.
    private void Save(bool unfinished)
    {
        if (journal == null) return;
        var next = (unfinished ? "1" : "0") + (backend as GoogleDrive)?.Cursor;
        if (next == checkpoint) return;
        journal.SetConfig(Slot, next);
        checkpoint = next;
    }

    internal Result State => state;
    internal bool HasSyncErrors => Volatile.Read(ref reported) != Volatile.Read(ref reviewed);
    internal void ReportSyncIssue() => Interlocked.Increment(ref reported);

    internal async Task CheckAsync(bool manual, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            pending |= manual;
            if (pending) Save(true);
            int before = Volatile.Read(ref reported);
            bool changed = await backend.ChangedAsync(ct).ConfigureAwait(false);
            pending |= changed;
            if (pending)
            {
                Save(true);
                await synchronize(manual, ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            Save(false);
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
