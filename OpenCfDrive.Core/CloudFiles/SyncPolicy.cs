namespace OpenCfDrive.Core.CloudFiles;

/// <summary>Opt-in safeguards for a single drive. Legacy clients keep their own policies.</summary>
public interface ISyncPolicy
{
    bool Excluded(string relative);
    bool CanApplyDeletes(bool onServer, IReadOnlyList<string> paths, string scope = "");
    SyncRootRegistrar.RegistrationResult Register(string path, Guid rootId, Guid providerId, string? label);
}
