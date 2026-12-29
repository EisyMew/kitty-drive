using KittyDrive.Sync.Safety;
using OpenCfDrive.Core.CloudFiles;

namespace KittyDrive.Sync.Host;

// Explorer calls its COM event sinks synchronously for every tab, including
// ones outside our roots. Subscribe once per process, not once per drive.
internal sealed class ExplorerView : IFolderWindows
{
    private static readonly object Gate = new();
    private static ExplorerWindows? shared;
    private static int users;
    private readonly ExplorerWindows windows;
    private readonly string root;
    private readonly DrivePolicy policy;
    private readonly CancellationToken stop;
    private readonly Action<string>? log;
    private readonly LocalListings listings = new();
    private volatile bool disposed;

    internal ExplorerView(string root, DrivePolicy policy, CancellationToken stop, Action<string>? log)
    {
        this.root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        this.policy = policy;
        this.stop = stop;
        this.log = log;
        lock (Gate)
        {
            windows = shared ??= new ExplorerWindows();
            users++;
            windows.Shown += OnShown;
        }
    }

    public event Action<string, bool>? Shown;
    public IReadOnlyCollection<string> Folders => windows.Folders.Where(Owns).ToArray();
    public void Find() => windows.Poll();

    private bool Owns(string folder) => folder.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        folder.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    // ExplorerWindows dispatches on a worker after returning to Explorer.
    private void OnShown(string folder, bool refreshed)
    {
        if (disposed || stop.IsCancellationRequested || !Owns(folder)) return;
        string relative = DrivePolicy.Normalize(Path.GetRelativePath(root, folder));
        if (!policy.Excluded(relative))
        {
            Shown?.Invoke(folder, refreshed);
            return;
        }
        try
        {
            listings.Run(folder, () =>
            {
                if (!disposed && !stop.IsCancellationRequested && windows.Folders.Contains(folder, StringComparer.OrdinalIgnoreCase))
                    policy.MarkVisibleLocalItems(folder, relative, stop, log);
            });
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (IOException e) { log?.Invoke($"Explorer exclusion listing failed (0x{e.HResult:X8})."); }
    }

    // Pinning items can itself trigger DocumentComplete. One pass per
    // folder at a time; retain a trailing pass for changes during a scan.
    internal sealed class LocalListings
    {
        private readonly Dictionary<string, bool> pending = new(StringComparer.OrdinalIgnoreCase);

        internal void Run(string folder, Action scan)
        {
            lock (pending)
            {
                if (!pending.TryAdd(folder, false))
                {
                    pending[folder] = true;
                    return;
                }
            }

            while (true)
            {
                try { scan(); }
                catch
                {
                    lock (pending) pending.Remove(folder);
                    throw;
                }
                lock (pending)
                {
                    if (!pending[folder])
                    {
                        pending.Remove(folder);
                        return;
                    }
                    pending[folder] = false;
                }
            }
        }
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (disposed) return;
            disposed = true;
            windows.Shown -= OnShown;
            if (--users != 0) return;
            shared = null;
        }
        windows.Dispose();
    }
}
