namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// The conflicts the user has not settled yet, for the app: the conflict
/// copies on this PC, which are told by their name
/// (<see cref="ConflictCopies"/>), whichever PC made them. One counts until
/// it is renamed or deleted, as Nextcloud's client counts them
/// (SyncEngine::conflictRecordMaintenance) and as Explorer marks them
/// (<see cref="ItemStates"/>). One moved elsewhere, or in a folder that is
/// renamed, keeps its conflict name, and still counts.
/// </summary>
internal sealed class UnsettledConflicts
{
    private readonly object _gate = new();
    private int _knownCount;
    internal int KnownCount => Volatile.Read(ref _knownCount);

    // By path; and where a rename told of takes it, for one that may be
    // there by now.
    private readonly Dictionary<string, string?> _copies = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A file or folder on the drive: kept in mind if it is a conflict copy, else ignored.</summary>
    public void Found(string localPath)
    {
        lock (_gate)
        {
            Add(localPath);
        }
    }

    /// <summary>
    /// Those tracked, by the paths they were last known at, and the renames
    /// since, in order, that are not on the server yet. In one step: a copy
    /// already renamed is not at its old path, and would be taken for settled.
    /// </summary>
    public void Found(IEnumerable<string> localPaths, IEnumerable<(string Old, string New)> renames)
    {
        lock (_gate)
        {
            foreach (var localPath in localPaths)
            {
                Add(localPath);
            }

            foreach (var (oldLocalPath, newLocalPath) in renames)
            {
                Follow(oldLocalPath, newLocalPath);
            }
        }
    }

    /// <summary>
    /// A file or folder is renamed or moved, and with a folder what is in it.
    /// Windows tells before it does it, and may not do it after all: a copy
    /// is at its new path once it is no longer at the old one.
    /// </summary>
    public void Renamed(string oldLocalPath, string newLocalPath)
    {
        lock (_gate)
        {
            Follow(oldLocalPath, newLocalPath);
        }
    }

    /// <summary>How many there are; one renamed or deleted since is not counted.</summary>
    public int Count
    {
        get
        {
            ForgetSettled();
            return KnownCount;
        }
    }

    /// <summary>Their local paths, in order: at most <paramref name="most"/>.</summary>
    public IReadOnlyList<string> List(int most, CancellationToken ct = default)
    {
        ForgetSettled(ct);
        string[] paths;
        lock (_gate) paths = _copies.Keys.ToArray();
        return paths.Order(StringComparer.OrdinalIgnoreCase).Take(most).ToList();
    }

    // Add and Follow must be called under _gate.
    private void Add(string localPath)
    {
        if (ConflictCopies.IsConflictCopy(Path.GetFileName(localPath)))
        {
            if (_copies.TryAdd(localPath, null)) Volatile.Write(ref _knownCount, _copies.Count);
        }
    }

    private void Follow(string oldLocalPath, string newLocalPath)
    {
        foreach (var (path, renamedTo) in _copies.ToList())
        {
            // Still at its path, an earlier rename of it was not done.
            var at = renamedTo is null || IsThere(path) ? path : renamedTo;
            if (LocalChanges.IsAtOrUnder(at, oldLocalPath))
            {
                _copies[path] = newLocalPath + at[oldLocalPath.Length..];
            }
        }
    }

    private void ForgetSettled(CancellationToken ct = default)
    {
        if (KnownCount == 0) return;
        KeyValuePair<string, string?>[] recorded;
        lock (_gate) recorded = _copies.ToArray();
        foreach (var (path, renamedTo) in recorded)
        {
            ct.ThrowIfCancellationRequested();
            if (IsThere(path)) continue;
            bool moved = renamedTo != null && IsThere(renamedTo);
            lock (_gate)
            {
                // Never discard a newer rename reported during a slow probe.
                if (!_copies.TryGetValue(path, out var current) || current != renamedTo) continue;
                _copies.Remove(path);
                if (moved) Add(renamedTo!);
                Volatile.Write(ref _knownCount, _copies.Count);
            }
        }
    }

    private static bool IsThere(string path) => File.Exists(path) || Directory.Exists(path);
}
