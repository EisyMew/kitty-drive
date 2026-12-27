using OpenCfDrive.Core.Models;

namespace OpenCfDrive.Core.Services;

/// <summary>Metadata and write operations used by the planner. Paths are relative to the selected root.</summary>
public interface ICloudOperations : IDisposable
{
    Task<IReadOnlyList<CloudItem>> ListFilesAsync(string remotePath, ListingOptions options, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CloudItem>> ListDirectoryAsync(string remotePath, string relativeDirectory, ListingOptions options, CancellationToken cancellationToken = default);
    Task<CloudItem?> StatAsync(string remotePath, string relativePath, ListingOptions options, CancellationToken cancellationToken = default);
    Task CheckServerAsync(string remotePath, CancellationToken cancellationToken = default);
    Task UploadFileAsync(string fs, string remoteDirectory, string localFilePath, CancellationToken cancellationToken = default,
        string? group = null, Action<LocalFileVersion>? opened = null);
    Task<bool> SeesLocalFilesAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<string, (long Bytes, double Speed)>> GetUploadProgressAsync(CancellationToken cancellationToken = default);
    Task<bool> TryDeleteFileAsync(string fs, string remoteFile, CancellationToken cancellationToken = default);
    Task MoveFileAsync(string fs, string sourceRemote, string destinationRemote, CancellationToken cancellationToken = default);
    Task<RemoteCapabilities> GetCapabilitiesAsync(string remotePath, CancellationToken cancellationToken = default);
    Task<string?> HashLocalFileAsync(string localPath, string hashType, CancellationToken cancellationToken = default);
    Task MakeDirectoryAsync(string fs, string remoteDirectory, CancellationToken cancellationToken = default);
    Task MoveDirectoryAsync(string fs, string sourceRemote, string destinationRemote, CancellationToken cancellationToken = default);
    Task DeleteDirectoryAsync(string fs, string remoteDirectory, CancellationToken cancellationToken = default);
    Task RemoveEmptyDirectoriesAsync(string fs, string remoteDirectory, CancellationToken cancellationToken = default);
}

public interface IRangeSource : IDisposable
{
    long BytesFetched { get; }
    Task<Stream> OpenRangeAsync(string remoteRelativePath, long offset, long length, CancellationToken cancellationToken = default,
        Action<ServedVersion>? check = null);
}

public interface ICloudBackend : ICloudOperations, IRangeSource
{
    // rclone can expose temporary names in a listing while uploading.
    // Backends that never do so need no extra listing after a successful write.
    bool UsesTemporaryUploadNames => true;

    // Backends can opt into a third worker on idle hardware. Disk pressure
    // during the batch is handled by the backend's shared I/O gates.
    int BulkUploadConcurrency => 2;
}
