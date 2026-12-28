using OpenCfDrive.Core.Control;

namespace KittyDrive.Sync.Host;

public sealed record ProblemPreview(IReadOnlyList<ConflictItem> Conflicts, IReadOnlyList<NotSyncedItem> Failed, bool Loading = false)
{
    internal static ProblemPreview Empty { get; } = new([], []);
    internal static ProblemPreview Checking { get; } = new([], [], true);
}

// The tray and WinUI poll the same preview. Only the worker probes the
// filesystem. Authoritative sync and detach operations never read this cache.
internal sealed class ProblemPreviewCache(Func<CancellationToken, ProblemPreview> load, CancellationToken stop)
{
    private static readonly SemaphoreSlim Reader = new(1);
    private readonly object gate = new();
    private ProblemPreview current = ProblemPreview.Empty;
    private Task pending = Task.CompletedTask;
    private long nextRead;
    private int generation;

    internal Task Pending { get { lock (gate) return pending; } }

    internal ProblemPreview Read(SyncActivity activity)
    {
        lock (gate)
        {
            if (activity.Conflicts == 0 && activity.Failing == 0)
            {
                if (current != ProblemPreview.Empty)
                {
                    generation++;
                    nextRead = 0;
                    current = ProblemPreview.Empty;
                }
                return current;
            }
            if (current == ProblemPreview.Empty) current = ProblemPreview.Checking;
            if (!stop.IsCancellationRequested && pending.IsCompleted && Environment.TickCount64 >= nextRead)
            {
                int request = generation;
                int cooldown = Math.Max(activity.Conflicts, activity.Failing) > 1000 ? 30_000 : 5000;
                pending = Task.Run(() => RefreshAsync(request, cooldown));
            }
            return current;
        }
    }

    private async Task RefreshAsync(int request, int cooldown)
    {
        ProblemPreview? result = null;
        try
        {
            await Reader.WaitAsync(stop).ConfigureAwait(false);
            try
            {
                stop.ThrowIfCancellationRequested();
                result = load(stop);
            }
            finally { Reader.Release(); }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        catch (Exception) { /* Keep the last preview and retry on a later poll. */ }
        lock (gate)
        {
            if (request != generation || stop.IsCancellationRequested) return;
            if (result != null)
                current = result.Conflicts.Count + result.Failed.Count > 0 ? result : ProblemPreview.Checking;
            nextRead = Environment.TickCount64 + cooldown;
        }
    }
}
