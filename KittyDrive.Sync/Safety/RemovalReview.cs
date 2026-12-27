using OpenCfDrive.Core.CloudFiles;

namespace KittyDrive.Sync.Safety;

// Stamps are kept in memory only. The UI gets paths, never Google file IDs or revision identifiers.
internal sealed record RemovalEntry(string Path, string Stamp);

public sealed class RemovalReview
{
    public PendingDeletion Batch { get; }
    public IReadOnlyList<string> Paths { get; }
    internal IReadOnlyDictionary<string, RemovalEntry[]> Trees { get; }

    internal RemovalReview(PendingDeletion batch, Dictionary<string, RemovalEntry[]> trees)
    {
        Batch = batch;
        Trees = trees;
        Paths = batch.Renames || batch.Overwrites ? batch.Paths : batch.Paths.Concat(trees.Values.SelectMany(t => t).Select(r => r.Path))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static RemovalEntry[] OnDisk(string root, string relative, DrivePolicy rules, CancellationToken ct)
    {
        var seen = new List<RemovalEntry>();
        var stack = new Stack<string>();
        stack.Push(relative.TrimEnd('/'));
        while (stack.TryPop(out var folder))
        {
            ct.ThrowIfCancellationRequested();
            var full = Path.Combine(root, folder);
            if (!Intake.Under(full, root) || rules.Excluded(folder) || CloudPlaceholderService.IsLink(full) || DrivePolicy.Vault(full))
                throw new DriveException("Protected");
            if (!Directory.Exists(full)) throw new DriveException("Changed");
            seen.Add(new(folder + "/", "folder"));
            foreach (var path in Directory.EnumerateFileSystemEntries(full))
            {
                ct.ThrowIfCancellationRequested();
                var name = folder + "/" + Path.GetFileName(path);
                if (rules.Excluded(name) || CloudPlaceholderService.IsLink(path))
                    throw new DriveException("Protected");
                if (Directory.Exists(path)) stack.Push(name);
                else
                {
                    var file = new FileInfo(path);
                    seen.Add(new(name, file.Length + "/" + file.LastWriteTimeUtc.Ticks));
                }
            }
        }
        return seen.OrderBy(item => item.Path, StringComparer.Ordinal).ToArray();
    }
}
