using Windows.Storage.Provider;

namespace KittyDrive.Sync.Safety;

// Never discover roots by walking a user's files or by matching display names.
internal static class OtherProviders
{
    internal const FileAttributes Recall = FileAttributes.Offline | (FileAttributes)0x40000 | (FileAttributes)0x400000;
    internal static bool Overlaps(string root, string other) =>
        Intake.Under(root, other) || Intake.Under(other, root);

    internal static void Check(string root, bool reconnect)
    {
        try
        {
            string? own = reconnect ? DrivePolicy.ShellId(root) : null;
            foreach (var entry in StorageProviderSyncRootManager.GetCurrentSyncRoots())
            {
                if (entry.Path?.Path is not { Length: > 0 } path) continue;
                if (entry.Id == own && string.Equals(Path.TrimEndingDirectorySeparator(path), root, StringComparison.OrdinalIgnoreCase)) continue;
                if (Overlaps(root, path)) throw new DriveException("ForeignRoot");
            }
            foreach (var key in new[] { "OneDrive", "OneDriveCommercial", "OneDriveConsumer" })
            {
                var other = Environment.GetEnvironmentVariable(key);
                if (!string.IsNullOrWhiteSpace(other) && Path.IsPathFullyQualified(other)
                    && Overlaps(root, other) && Directory.Exists(other)) throw new DriveException("ForeignRoot");
            }
            for (var d = new DirectoryInfo(root); d != null; d = d.Parent)
            {
                if (Directory.Exists(Path.Combine(d.FullName, ".dropbox.cache")) ||
                    Directory.Exists(Path.Combine(d.FullName, ".stfolder")))
                    throw new DriveException("ProviderMarker");
            }
        }
        catch (DriveException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException
                                   or ArgumentException or InvalidOperationException or System.Security.SecurityException)
        {
            throw new DriveException("RootCheckFailed", ex);
        }
    }
}
