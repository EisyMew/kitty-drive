namespace OpenCfDrive.Core.CloudFiles;

// Omitted names make absence ambiguous. A partial listing cannot authorize deletion.
public interface IFilteredListing
{
    bool HasOmissions(string folder);
}

// Hints only affect latency. Lost events never suppress normal reconciliation.
public interface IRemoteHints
{
    string[] TakeChangedFiles();
    string[] TakeChangedFolders() => [];
}

/// <summary>Opt-in safeguards for a single drive. Legacy clients keep their own policies.</summary>
public interface ISyncPolicy
{
    string FormatItemState(string value, bool failure) => value;
    bool CanQueuePlainFiles => false;
    bool Excluded(string relative);
    bool LocalProtected(string relative);
    bool ProtectedTree(string relative);
    bool CanApplyDeletes(bool onServer, IReadOnlyList<string> paths, string scope = "");
    void Preserve(string path, bool deleting) { }
    void SaveRevision(string path) { }
    ValueTask<IDisposable?> PrepareRevisionAsync(string path, CancellationToken ct)
    {
        SaveRevision(path);
        return ValueTask.FromResult<IDisposable?>(null);
    }
    bool CanSendBatch(IReadOnlyList<string> deletes, IReadOnlyList<(string From, string To)> moves,
        IEnumerable<string> overwrites) => CanSendChanges(deletes, moves);
    bool CanSendChanges(IReadOnlyList<string> deletes, IReadOnlyList<(string From, string To)> moves)
        => CanApplyDeletes(true, deletes);
    SyncRootRegistrar.RegistrationResult Register(string path, Guid rootId, Guid providerId, string? label);
}
