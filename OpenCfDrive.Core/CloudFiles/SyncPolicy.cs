namespace OpenCfDrive.Core.CloudFiles;

// Omitted names make absence ambiguous. A partial listing cannot authorize deletion.
public interface IFilteredListing
{
    bool HasOmissions(string folder);
}

// A retry may find a move already applied and never call the backend's
// move operation. In that case only the backend knows the original object.
internal interface IMoveReceipt
{
    void ConfirmExistingMove(string from, string to, Models.CloudItem destination);
}

// A content-verified upload can be accepted without calling the backend's
// upload method. Confirm its identity before recording the file as in sync.
internal interface IUploadReceipt
{
    // The immutable payload of an attempted commit, not proof of success.
    string? SentSnapshotHash(Exception failure);
    void ConfirmExistingUpload(string path, Models.CloudItem file, Models.LocalFileVersion? sentSnapshot);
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
    bool ChecksSmallUploadStamp => false;
    long ConcurrentEditLimit => 0;
    bool TryReserveConcurrentEdit(string path) => false;
    ValueTask<IDisposable?> ReserveUploadAsync(string path, CancellationToken ct) => default;
    bool SourceChangedDuringUpload(IOException error) => false;
    // The backend verified a receipt against the actual bytes it sent, but
    // the file changed again. Never infer this from time or size alone.
    Models.CloudItem? ConfirmedBeforeEdit(IOException error) => null;
    bool Excluded(string relative);
    bool IsExclusionRoot(string relative) => false;
    bool LocalProtected(string relative);
    bool ProtectedTree(string relative);
    bool CanApplyDeletes(bool onServer, IReadOnlyList<string> paths, string scope = "");
    void IncompleteListing(string scope) { }
    // A complete plan has been confirmed, or no local work remains.
    // An empty overwrite list alone may mean an editor save or a retry is deferred.
    void FinishWriteReview() { }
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
