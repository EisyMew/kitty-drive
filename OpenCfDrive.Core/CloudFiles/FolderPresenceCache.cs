using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Core.CloudFiles;

/// <summary>Scheduling hints only. Never used as evidence for a deletion or upload.
/// Sync runs are serialized; watcher callbacks only queue paths or invalidate.</summary>
internal sealed class FolderPresenceCache
{
    // Only the expensive background attribute walk is serialized across roots.
    // Explorer callbacks and file reads never acquire this semaphore.
    private static readonly SemaphoreSlim ScanSlot = new(1, 1);
    private readonly object _gate = new();
    private Dictionary<string, string> _dirty = new(StringComparer.OrdinalIgnoreCase);
    private bool _tracking;
    private long _generation;
    internal void Track(SqliteMetadataStore store)
    {
        _tracking = true;
        store.FileWritten += Touch;
    }

    internal void Touch(string path, string relative)
    {
        lock (_gate)
        {
            if (_observed != _generation) return;
            if (_dirty.Count >= 8192) { Invalidate(); return; }
            _dirty[path] = relative;
        }
    }
    private long _observed;
    private long _revision;
    private long _expires;
    private HashSet<string>? _folders;

    // Atomic editor saves often replace a file by a rename. Only directory
    // moves (or an unknown target) can change a whole subtree of hints.
    internal void Rename(string oldPath, string oldRelative, string path, string relative, FileAttributes? attributes)
    {
        if (attributes is not { } flags || (flags & FileAttributes.Directory) != 0)
        {
            Invalidate();
            return;
        }
        Touch(oldPath, oldRelative);
        Touch(path, relative);
    }

    internal void Invalidate()
    {
        lock (_gate)
        {
            _generation++;
            _dirty.Clear();
        }
    }

    internal async ValueTask<HashSet<string>> ReadAsync(SqliteMetadataStore store, bool force, Func<string, bool> present,
        List<string> missingPinned, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        long start;
        long revision = _tracking ? store.StructuralRevision : store.Revision;
        Dictionary<string, string>? changes = null;
        lock (_gate)
        {
            start = _generation;
            if (!force && _folders != null && start == _observed && revision == _revision &&
                Environment.TickCount64 < _expires)
            {
                changes = _dirty;
                _dirty = new(StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                _observed = start;
                _dirty.Clear();
            }
        }
        if (changes != null)
        {
            try
            {
                // Only promote folders. A formerly local folder is polled a bit
                // longer, until the bounded full refresh verifies it is empty.
                foreach (var (path, relative) in changes)
                {
                    ct.ThrowIfCancellationRequested();
                    if (present(path))
                        CloudSyncEngine.AddWithParents(_folders!, FolderPollSchedule.ParentOf(relative));
                }
                if (missingPinned.Count != 0) Invalidate();
                return new(_folders!, StringComparer.OrdinalIgnoreCase);
            }
            catch { Invalidate(); throw; }
        }

        _folders = null;
        HashSet<string> found;
        await ScanSlot.WaitAsync(ct).ConfigureAwait(false);
        try { found = CloudSyncEngine.LocalDirectories(store, present, ct); }
        finally { ScanSlot.Release(); }
        // A missed download must be retried on the very next run. Changes during
        // the walk leave the generation stale so the next request rebuilds it.
        if (missingPinned.Count == 0)
        {
            _folders = new(found, StringComparer.OrdinalIgnoreCase);
            _revision = revision;
            _expires = Environment.TickCount64 + 300_000;
        }
        return found;
    }
}
