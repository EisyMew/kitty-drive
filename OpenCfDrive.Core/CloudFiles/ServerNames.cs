namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// Which names on the server Windows can use. Servers on other systems allow
/// more: a "?" or ":", or a dot or blank at the end, which Windows drops.
/// </summary>
public static class ServerNames
{
    // Stands for any folder on any drive: Windows gives the same answer for
    // every drive letter. No folder can be called "|", so nothing on a disk has
    // a say in it.
    private const string AnyFolder = @"C:\|\";

    private static readonly System.Buffers.SearchValues<char> Refused =
        System.Buffers.SearchValues.Create(Path.GetInvalidFileNameChars());

    /// <summary>
    /// Whether Windows takes the name as it is: at most 255 characters, and
    /// none it refuses or drops. Windows is asked; no list of names is kept.
    /// </summary>
    public static bool IsUsable(string name) => IsUsable(name.AsSpan());

    private static bool IsUsable(ReadOnlySpan<char> name)
    {
        if (name.Length is 0 or > 255 || name.ContainsAny(Refused)) return false;
        var candidate = string.Concat(AnyFolder, name);
        return Path.GetFullPath(candidate) == candidate;
    }

    /// <summary>The same for every name in a path ('/' separated, folders may end in '/').</summary>
    public static bool AreUsable(string path) => CheckParts(path.AsSpan().TrimEnd('/'));

    private static bool CheckParts(ReadOnlySpan<char> path)
    {
        foreach (var part in path.Split('/'))
            if (!IsUsable(path[part])) return false;
        return !path.IsEmpty;
    }

    // SQLite visits siblings together in a typical initial import. Remember
    // just one fully checked parent, including the slash boundary. This only
    // caches name syntax, never whether a filesystem path exists or is safe
    // to follow. Repeated leaf names (e.g. index.html or cover.jpg) can
    // reuse a positive result for the exact same spelling in this pass.
    internal sealed class SequentialCheck
    {
        private const int MaxLeaves = 256;
        private readonly HashSet<string> leaves = new(StringComparer.Ordinal);
        private string parent = string.Empty;

        internal bool Accept(string path)
        {
            var key = path.AsSpan().TrimEnd('/');
            int start = key.LastIndexOf('/') + 1;
            if (start > 0 && !key[..start].SequenceEqual(parent))
            {
                if (!CheckParts(key[..(start - 1)])) return false;
                parent = key[..start].ToString();
            }
            var leaf = key[start..];
            if (leaves.GetAlternateLookup<ReadOnlySpan<char>>().Contains(leaf)) return true;
            if (!IsUsable(leaf)) return false;
            if (leaves.Count < MaxLeaves) leaves.Add(leaf.ToString());
            return true;
        }
    }
}
