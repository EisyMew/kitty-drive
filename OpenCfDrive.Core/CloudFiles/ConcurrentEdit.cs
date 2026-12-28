using System.Runtime.CompilerServices;
using System.Threading.Channels;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Core.CloudFiles;

// An otherwise idle upload slot may take one existing document after the
// watcher's quiet interval. This never runs a second reconciliation pass.
internal static class ConcurrentEdit
{
    internal static PlannedItem? Plan(LocalChange[] snapshot, Func<string, bool> sending,
        ILocalSide side, Func<string, FileRecord?> lookup, DateTimeOffset now)
    {
        if (snapshot.Any(c => c.BeforeStart || c.Source != null || c.IsDirectory || c.FileId != 0 ||
                              c.Kind == LocalChangeKind.Deleted || now - c.RecordedAt < SyncScheduler.LocalChangeDelay))
            return null;

        var pending = snapshot.Where(c => c.Kind != LocalChangeKind.Changed || !sending(c.LocalPath)).ToArray();
        if (pending.Length == 0 || pending.Count(c => c.Kind == LocalChangeKind.Renamed) > 1) return null;

        var move = pending.FirstOrDefault(c => c.Kind == LocalChangeKind.Renamed);
        var path = move?.NewLocalPath ?? pending[0].LocalPath;
        if (sending(path) || (move != null && sending(move.LocalPath)) ||
            pending.Any(c => c.LocalPath != path && c.LocalPath != move?.LocalPath) ||
            lookup(path) is not { IsDirectory: false, SyncedLocalState: not null } record ||
            record.LocalPath != path || side.NameOf(path) != Path.GetFileName(path))
            return null;

        // Only the planner can identify an editor's vanished, untracked
        // temporary file. Never reorder a move or acknowledge a scratch
        // notification that the next normal pass still needs to examine.
        var saves = move == null ? null : LocalChangePlanner.EditorSaves(pending, side, lookup, _ => false);
        if (move != null && saves!.GetValueOrDefault(move.Seq) != path) return null;
        var plan = LocalChangePlanner.Plan(pending, side, now, saves);
        return plan is { Steps.Count: 0, Folders.Count: 0, Later.Count: 0, Uploads: [var edit] } &&
            edit.LocalPath == path && (move == null || edit.From.Contains(move)) ? edit : null;
    }

    internal static async Task SendAsync(IReadOnlyList<PlannedItem> uploads, ParallelOptions options,
        Func<PlannedItem, CancellationToken, ValueTask> send, SyncScheduler scheduler,
        Func<long> sequence, Func<long, PlannedItem?> take)
    {
        if (uploads.Count == 0) return;
        var ready = Channel.CreateBounded<long>(new BoundedChannelOptions(1)
        {
            SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest
        });
        int remaining = uploads.Count;
        void Signal() => ready.Writer.TryWrite(sequence());

        async IAsyncEnumerable<PlannedItem> Work([EnumeratorCancellation] CancellationToken stop = default)
        {
            foreach (var file in uploads) yield return file;
            await foreach (var version in ready.Reader.ReadAllAsync(stop).ConfigureAwait(false))
            {
                stop.ThrowIfCancellationRequested();
                if (Volatile.Read(ref remaining) == 0) yield break;
                if (take(version) is not { } edit) continue;
                Interlocked.Increment(ref remaining);
                yield return edit;
                yield break;
            }
        }

        scheduler.LocalReady += Signal;
        try
        {
            await Parallel.ForEachAsync(Work(), options, async (file, stop) =>
            {
                try { await send(file, stop).ConfigureAwait(false); }
                finally
                {
                    if (Interlocked.Decrement(ref remaining) == 0) ready.Writer.TryComplete();
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            scheduler.LocalReady -= Signal;
            ready.Writer.TryComplete();
        }
    }
}
