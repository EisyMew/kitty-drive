namespace OpenCfDrive.Core.CloudFiles;

// ReplaceFile without a backup briefly reserves a scratch name, removes it,
// moves the original there, installs the new file, then removes the scratch.
// Looking it up on each notification competes with the next save (the name
// can be reused within a clock tick). Hold at most one such sequence, not a
// queue per file. Cloud Files' own durable callbacks never pass through here.
internal sealed class ReplacementEvents(Action<FileSystemEventArgs> record,
    Func<string, string, string, bool> replace, Action requestRun)
{
    private readonly object gate = new();
    private readonly List<FileSystemEventArgs> pending = new(8);
    private string? target, scratch, input;
    private int step;

    internal void Observe(FileSystemEventArgs e)
    {
        lock (gate)
        {
            if (pending.Count > 0)
            {
                if (pending.Count < 8 && Accept(e))
                {
                    pending.Add(e);
                    if (step == 4)
                    {
                        if (replace(input!, target!, scratch!)) Reset();
                        else Flush();
                    }
                    return;
                }
                Flush();
            }
            if (e.ChangeType == WatcherChangeTypes.Created && LocalChangePlanner.BackupTarget(e.FullPath) is { } original)
            {
                target = original;
                scratch = e.FullPath;
                pending.Add(e);
                // A lone file with this name is a real file. The existing
                // quiet-period scheduler flushes it even if nothing follows.
                requestRun();
                return;
            }
        }
        record(e);
    }

    private bool Accept(FileSystemEventArgs e)
    {
        if (e.ChangeType == WatcherChangeTypes.Changed && e.FullPath == scratch) return true;
        if (step is 0 or 3 && e.ChangeType == WatcherChangeTypes.Deleted && e.FullPath == scratch)
        {
            step++;
            return true;
        }
        if (e is not RenamedEventArgs move) return false;
        if (step == 1 && move.OldFullPath == target && move.FullPath == scratch)
        {
            step++;
            return true;
        }
        if (step != 2 || move.FullPath != target || move.OldFullPath == scratch ||
            LocalChanges.Same(move.OldFullPath, target!) ||
            !move.OldFullPath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
            Path.GetDirectoryName(move.OldFullPath) != Path.GetDirectoryName(target)) return false;
        input = move.OldFullPath;
        step++;
        return true;
    }

    internal bool Busy
    {
        get
        {
            if (!Monitor.TryEnter(gate)) return true;
            try { return pending.Count != 0; }
            finally { Monitor.Exit(gate); }
        }
    }

    internal void Flush()
    {
        lock (gate)
        {
            if (pending.Count == 0) return;
            try { foreach (var e in pending) record(e); }
            finally { Reset(); }
        }
    }

    private void Reset()
    {
        pending.Clear();
        target = scratch = input = null;
        step = 0;
    }
}
