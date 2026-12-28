using OpenCfDrive.Core.Services;

namespace KittyDrive.Sync;

public sealed record CloudCapacity(long Used, long? Total)
{
    public double? Ratio => Total > 0 ? Math.Clamp((double)Used / Total.Value, 0, 1) : null;
    public long? Remaining => Total > 0 ? Math.Max(Total.Value - Used, 0) : null;
}

public interface IKittyBackend : ICloudBackend
{
    string RemoteKey { get; }
    bool Writable { get; }
    Task<CloudCapacity?> CapacityAsync(CancellationToken ct);
    Task<bool> ChangedAsync(CancellationToken ct);
}

// Errors are classified for translation in the UI. Never put API responses, tokens or URLs in the message.
public sealed class DriveException(string code, Exception? inner = null) : IOException(code, inner)
{
    public string Code { get; } = code;
    internal OpenCfDrive.Core.Models.CloudItem? ConfirmedUpload { get; init; }
}
