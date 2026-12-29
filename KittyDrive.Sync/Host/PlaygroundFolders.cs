using KittyDrive.Sync.Safety;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Interop;

namespace KittyDrive.Sync.Host;

public enum ConnectionKind { OriginalFolder, DedicatedDrive }

public sealed class PlaygroundFolder
{
    internal PlaygroundFolder(string root, string home, ConnectionKind kind) => (Root, Home, Kind) = (root, home, kind);
    public ConnectionKind Kind { get; }
    public bool InSidebar => Kind == ConnectionKind.DedicatedDrive;
    public string Root { get; }
    internal string Home { get; }
    internal string Marker => Path.Combine(Home, "root.txt");
    // Older markers did not rule out queued writes and retries.
    internal string CleanPause => Path.Combine(Home, "paused-clean-v3.txt");
    // A restored folder may remain stopped while its primary drive runs.
    internal string RepairPause => Path.Combine(Home, "paused-after-repair.txt");
    internal string Simulator => Path.Combine(Home, "Simulator");
    public string Cloud => Path.Combine(Simulator, "Cloud");
    public DriveSession? Session { get; internal set; }
}

public sealed class FolderOverlapException(string code, string existing) : IOException(code)
{
    public string Code { get; } = code;
    public string Existing { get; } = existing;
}

public sealed record FolderReview(PlaygroundFolder Folder, IntakePlan Plan);

public sealed partial class Workspace
{
    public IReadOnlyList<PlaygroundFolder> Companions { get; private set; } = [];
    private string FolderBase(ConnectionKind kind) => Path.Combine(Playground(Profile!.Key), kind switch
    {
        ConnectionKind.OriginalFolder => "Folders",
        ConnectionKind.DedicatedDrive => "Drives",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    });

    private IReadOnlyList<PlaygroundFolder> ReadCompanions()
    {
        if (Profile is not { Demo: true } p) return [];
        // Preserve the original 0.2.16 simulator, index and registration in place.
        var homes = new List<(string, ConnectionKind)> { (Path.Combine(Playground(p.Key), "Companion"), ConnectionKind.OriginalFolder) };
        foreach (var kind in Enum.GetValues<ConnectionKind>())
        {
            var parent = FolderBase(kind);
            if (Directory.Exists(parent))
                homes.AddRange(Directory.EnumerateDirectories(parent)
                    .Where(dir => Guid.TryParseExact(Path.GetFileName(dir), "N", out _)).Select(dir => (dir, kind)));
        }
        var folders = new List<PlaygroundFolder>();
        foreach (var (home, kind) in homes)
        {
            var marker = Path.Combine(home, "root.txt");
            if (!File.Exists(marker)) continue;
            var path = File.ReadAllText(marker).Trim();
            if (!Path.IsPathFullyQualified(path)) throw new DriveException("BadRoot");
            folders.Add(new(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), home, kind));
        }
        return folders;
    }

    internal static void CheckOverlap(string candidate, IEnumerable<string> existing)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        foreach (var other in existing)
        {
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(other));
            if (string.Equals(root, path, StringComparison.OrdinalIgnoreCase)) throw new FolderOverlapException("AlreadyAdded", path);
            if (Intake.Under(root, path)) throw new FolderOverlapException("InsideFolder", path);
            if (Intake.Under(path, root)) throw new FolderOverlapException("AroundFolder", path);
        }
    }

    private void CheckFolder(string root, PlaygroundFolder? reopening = null)
    {
        if (Profile is not { Demo: true } p || Session == null) throw new DriveException("ResumeFolders");
        CheckOverlap(root, Companions.Where(f => f != reopening).Select(f => f.Root).Prepend(p.Root));
        if (Intake.Under(Home, root) || Intake.Under(root, Home)) throw new DriveException("BadRoot");
        if (!Directory.Exists(root)) throw new DriveException("BadRoot");
        if (reopening == null) Intake.RootPath(root);
        else OtherProviders.Check(root, true);
    }

    public async Task<FolderReview> PreviewFolderAsync(string path, CancellationToken ct, ConnectionKind kind = ConnectionKind.OriginalFolder)
    {
        await changes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.Length < 4)
                throw new DriveException("BadRoot");
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            CheckFolder(root);
            if (kind == ConnectionKind.DedicatedDrive && Directory.EnumerateFileSystemEntries(root).Any())
                throw new DriveException("EmptyDriveRequired");
            var folder = new PlaygroundFolder(root, Path.Combine(FolderBase(kind), Guid.NewGuid().ToString("N")), kind);
            var rules = new DrivePolicy([], 1);
            try
            {
                using var backend = new LabBackend(folder.Simulator, rules);
                var plan = await Intake.InspectAsync(root, backend, rules, ct: ct).ConfigureAwait(false);
                if (plan.UploadBytes > new DriveInfo(folder.Home).AvailableFreeSpace)
                {
                    plan.Dispose();
                    throw new DriveException("QuotaTooSmall");
                }
                return new(folder, plan);
            }
            finally
            {
                // Only remove empty preview directories. Cancelling must leave no active marker.
                foreach (var emptyDir in new[] { folder.Cloud, Path.Combine(folder.Simulator, "Partial"),
                    Path.Combine(folder.Simulator, "Trash"), folder.Simulator, folder.Home })
                {
                    try { Directory.Delete(emptyDir, recursive: false); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        finally { changes.Release(); }
    }

    public async Task AddFolderAsync(FolderReview review, CancellationToken ct)
    {
        await changes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var transition = BeginConnectionChange();
            var folder = review.Folder;
            CheckFolder(folder.Root);
            if (Path.GetDirectoryName(folder.Home) != FolderBase(folder.Kind) ||
                (folder.InSidebar && (review.Plan.Items.Count != 0 || Directory.EnumerateFileSystemEntries(folder.Root).Any())) || review.Plan.Root != folder.Root ||
                !review.Plan.CanAttach || File.Exists(folder.Marker) || DrivePolicy.Registered(folder.Root))
                throw new DriveException("ReviewAgain");
            if (review.Plan.UploadBytes > new DriveInfo(folder.Home).AvailableFreeSpace) throw new DriveException("QuotaTooSmall");
            Directory.CreateDirectory(folder.Cloud);
            File.WriteAllText(folder.Marker + ".new", folder.Root);
            File.Move(folder.Marker + ".new", folder.Marker);
            try { await StartCompanionAsync(folder, review.Plan, ct).ConfigureAwait(false); }
            catch
            {
                if (!DrivePolicy.Registered(folder.Root)) File.Delete(folder.Marker);
                else Companions = [.. Companions, folder];
                throw;
            }
            Companions = [.. Companions, folder];
        }
        finally { changes.Release(); }
    }

    private async Task StartCompanionAsync(PlaygroundFolder folder, IntakePlan? plan, CancellationToken ct)
    {
        var root = folder.Root;
        File.Delete(folder.CleanPause);
        CheckFolder(root, plan == null ? folder : null);
        if (!Directory.Exists(folder.Cloud)) throw new DriveException("RemoteMissing");
        var options = new SessionOptions(root, "Kitty Drive · " + Path.GetFileName(root),
            Path.Combine(folder.Home, "Data"), [], 1) { Translate = Translate, RecoveryHome = Path.Combine(Home, "Recovery") };
        var backend = new LabBackend(folder.Simulator, new DrivePolicy([], 1));
        try { folder.Session = await OpenSessionAsync(options, backend, plan, ct).ConfigureAwait(false); }
        catch { backend.Dispose(); throw; }
        try
        {
            var cls = SyncRootRegistrar.NavigationPaneClsid(DrivePolicy.ShellId(root));
            if (!Guid.TryParse(cls, out _) || cls == SyncRootRegistrar.NavigationPaneClsid(DrivePolicy.ShellId(Profile!.Root))) return;
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Classes\CLSID\" + cls, true);
            const string pin = "System.IsPinnedToNameSpaceTree";
            int desired = folder.InSidebar ? 1 : 0;
            if (key != null && !Equals(key.GetValue(pin), desired))
            {
                key.SetValue(pin, desired, Microsoft.Win32.RegistryValueKind.DWord);
                ShellNotify.NavigationEntryChanged(cls!);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { /* A navigation preference must not interrupt synchronization. */ }
    }

    public async Task DetachCompanionAsync(PlaygroundFolder folder)
    {
        await changes.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Companions.Contains(folder)) return;
            using var transition = BeginConnectionChange();
            var root = folder.Root;
            var live = folder.Session;
            if (live != null ? !live.CanDetach :
                Profile is not { Paused: true } || !File.Exists(folder.CleanPause) ||
                File.ReadAllText(folder.CleanPause) != root)
                throw new DriveException("Pending");
            if (!Directory.Exists(root)) throw new DriveException("BadRoot");
            OtherProviders.Check(root, true);
            void CheckLocal(string path)
            {
                foreach (var file in new DirectoryInfo(path).EnumerateFileSystemInfos())
                {
                    if (file.LinkTarget != null || DrivePolicy.IsTemporary(file.Name) ||
                        (file.Attributes & (FileAttributes.Offline | (FileAttributes)0x400000 | (FileAttributes)0x40000)) != 0)
                        throw new DriveException("KeepCompanion");
                    if (file is DirectoryInfo child) CheckLocal(child.FullName);
                }
            }
            if (live != null)
            {
                CheckLocal(root);
                if (!live.CanDetach) throw new DriveException("Pending");
                folder.Session = null;
                await live.DisposeAsync().ConfigureAwait(false);
            }
            try { CheckLocal(root); }
            catch (IOException ex) when (ex.HResult == unchecked((int)0x8007016A) && DrivePolicy.Registered(root))
            {
                // A cold sync root needs a connected provider even to list local
                // entries. Do not start a session, fetch remote data or skip checks.
                if (!CfApi.Succeeded(CfApi.CfConnectSyncRoot(root,
                    [new CF_CALLBACK_REGISTRATION { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NONE }],
                    IntPtr.Zero, 0, out var key))) throw new DriveException("KeepCompanion");
                try { CheckLocal(root); }
                catch (IOException) { throw new DriveException("KeepCompanion"); }
                finally { CfApi.CfDisconnectSyncRoot(key); }
            }
            await Task.Run(() => DrivePolicy.Unregister(root)).ConfigureAwait(false);
            File.Delete(folder.Marker);
            Companions = Companions.Where(other => other != folder).ToArray();
        }
        finally { changes.Release(); }
    }

}
