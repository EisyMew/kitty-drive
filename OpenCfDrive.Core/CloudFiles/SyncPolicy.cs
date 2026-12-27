namespace OpenCfDrive.Core.CloudFiles;

/// <summary>Opt-in safeguards for a single drive. Legacy clients keep their own policies.</summary>
public interface ISyncPolicy
{
    string FormatItemState(string value, bool failure) => value;
    bool Excluded(string relative);
    bool LocalProtected(string relative);
    bool ProtectedTree(string relative);
    bool CanApplyDeletes(bool onServer, IReadOnlyList<string> paths, string scope = "");
    bool CanSendChanges(IReadOnlyList<string> deletes, IReadOnlyList<(string From, string To)> moves)
        => CanApplyDeletes(true, deletes);
    SyncRootRegistrar.RegistrationResult Register(string path, Guid rootId, Guid providerId, string? label);
}
