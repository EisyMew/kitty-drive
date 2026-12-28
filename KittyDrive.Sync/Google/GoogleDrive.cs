using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KittyDrive.Sync.Safety;
using OpenCfDrive.Core.Models;

namespace KittyDrive.Sync.Google;

public sealed record GoogleFolder(string Id, string Name, bool CanAdd, bool IsDriveRoot);
public sealed partial class GoogleDrive : DriveBackend, OpenCfDrive.Core.CloudFiles.IRemoteHints
{
    private const string FolderMime = "application/vnd.google-apps.folder";
    private const string Fields = "id,name,parents,mimeType,trashed,size,modifiedTime,sha256Checksum,headRevisionId,version," +
        "capabilities(canListChildren,canAddChildren,canEdit,canDownload,canTrash,canRename)";
    private const string Query = "supportsAllDrives=true&fields=" + Fields;
    private readonly DriveTransport api;
    private readonly DrivePolicy filter;
    private readonly GoogleIdentity account;
    private readonly string folder;
    private readonly ConcurrentDictionary<string, Node> paths = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> knownIds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Snapshot> observed = new(StringComparer.Ordinal);
    private readonly HashSet<string> priority = new(StringComparer.Ordinal);
    public string[] TakeChangedFiles() => [];
    public string[] TakeChangedFolders()
    {
        lock (priority)
        {
            var folders = priority.ToArray();
            priority.Clear();
            return folders;
        }
    }
    private string? position;
    private OpenCfDrive.Core.Storage.SqliteMetadataStore? index;
    internal string? Cursor => position;
    internal void RestoreCursor(string value) => position = value;
    internal void Bind(OpenCfDrive.Core.Storage.SqliteMetadataStore store)
    {
        store.InitializeObjectIndex();
        index = store;
        knownIds[folder] = 0;
    }
    private bool Known(string id) => knownIds.ContainsKey(id) || index?.KnowsObject(id) == true;
    private sealed record Node(string Id, string Name, string? ParentId, string Mime, long Size, DateTimeOffset? Modified,
        string? Sha256, string? Revision, string Version, bool CanAdd, bool CanEdit, bool CanDownload, bool CanTrash,
        bool CanRename, bool CanList)
    {
        public bool Folder => Mime == FolderMime;
        public CloudItem Item(string path) => new()
        {
            Path = path, Name = Name, ObjectId = Id, Size = Size, IsDirectory = Folder,
            Hash = Sha256 == null ? null : "sha256:" + Sha256,
            MimeType = Mime, ModifiedTime = Modified
        };
    }
    private sealed record Snapshot(string? Id, string? Version, Node? File = null);
    public override string RemoteKey { get; }

    public GoogleDrive(GoogleLogin login, string id, DrivePolicy rules, bool write)
        : this(login.Transport(), login.Account ?? throw new DriveException("SignIn"), id, rules, write) { }
    internal GoogleDrive(DriveTransport api, GoogleIdentity account, string id, DrivePolicy rules, bool write)
        : base(rules, write)
    {
        if (write && !account.Writable) throw new DriveException("Consent");
        this.account = account;
        this.api = api;
        filter = rules;
        folder = ParseId(id);
        RemoteKey = "gdrive-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account.Id + "\0" + folder)))[..32] + ":";
    }

    public static string ParseId(string input)
    {
        string id = input.Trim();
        if (Uri.TryCreate(id, UriKind.Absolute, out var url) && url is { Scheme: "https", Host: "drive.google.com", IsDefaultPort: true, UserInfo: "" })
        {
            string[] parts = url.AbsolutePath.Trim('/').Split('/');
            if (parts.Length >= 2 && parts[^2] == "folders") id = parts[^1];
            else if (url.AbsolutePath == "/open") id = System.Web.HttpUtility.ParseQueryString(url.Query)["id"] ?? "";
        }
        if (!Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{1,256}\z", RegexOptions.CultureInvariant)) throw new DriveException("BadFolderId");
        return id;
    }

    private static Node Decode(JsonElement file)
    {
        if (file.Flag("trashed")) throw new DriveException("RemoteMissing");
        var id = ParseId(file.Required("id"));
        string mime = file.Required("mimeType");
        string? parent = null;
        if (file.TryGetProperty("parents", out var parents) && parents.GetArrayLength() > 0)
            parent = ParseId(parents[0].GetString() ?? "");
        var caps = file.GetProperty("capabilities");
        var revision = file.Optional("headRevisionId");
        return new(id, file.Required("name"), parent, mime, file.Number("size") ?? 0,
            file.TryGetProperty("modifiedTime", out var when) ? when.GetDateTimeOffset() : null,
            file.Optional("sha256Checksum"), revision, file.Required("version"),
            caps.Flag("canAddChildren"), caps.Flag("canEdit"), caps.Flag("canDownload"), caps.Flag("canTrash"),
            caps.Flag("canRename"), caps.Flag("canListChildren"));
    }

    private Node Remember(string path, Node node)
    {
        paths[path] = node;
        knownIds[node.Id] = 0;
        return node;
    }

    private void Forget(string path)
    {
        // Parent IDs are checked on descent. Missing names and single-file
        // moves must not copy the entire path cache on every lookup.
        observed.TryRemove(path, out _);
        if (!paths.TryRemove(path, out var removed) || !removed.Folder) return;
        foreach (var (key, _) in paths)
        {
            if (!key.StartsWith(path + "/", StringComparison.Ordinal)) continue;
            paths.TryRemove(key, out _);
            observed.TryRemove(key, out _);
        }
    }

    private async Task<Node> ByIdAsync(string id, CancellationToken ct)
    {
        var node = Decode(await api.GetAsync($"files/{id}?{Query}", ct).ConfigureAwait(false));
        if (id != "root" && node.Id != id) throw new DriveException("Changed");
        return node;
    }

    private async Task<Node> RootAsync(CancellationToken ct, bool fresh = false)
    {
        if (!fresh && paths.TryGetValue("", out var cached)) return cached;
        var root = await ByIdAsync(folder, ct).ConfigureAwait(false);
        if (!root.Folder || !root.CanList) throw new DriveException("NotFolder");
        if (Writable && !root.CanAdd) throw new DriveException("Permission");
        return Remember("", root);
    }

    public async Task<GoogleFolder> DescribeAsync(CancellationToken ct = default)
    {
        var root = await RootAsync(ct, true).ConfigureAwait(false);
        return new(root.Id, root.Name, root.CanAdd, folder == "root");
    }

    public override async Task CheckServerAsync(string remotePath, CancellationToken cancellationToken = default) =>
        _ = await RootAsync(cancellationToken, true).ConfigureAwait(false);

    public override async Task<CloudCapacity?> CapacityAsync(CancellationToken ct)
    {
        var result = await DriveTransport.AboutAsync(api, Writable, ct).ConfigureAwait(false);
        if (result.Identity.Id != account.Id) throw new DriveException("WrongAccount");
        return result.Capacity;
    }

    private async Task<List<Node>> ChildrenAsync(Node parent, string? name, CancellationToken ct)
    {
        if (!parent.Folder || !parent.CanList) throw new DriveException("NotFolder");
        var query = $"'{parent.Id}' in parents and trashed = false";
        if (name != null) query += " and name = '" + name.Replace("\\", "\\\\").Replace("'", "\\'") + "'";
        var list = new List<Node>();
        string? next = null;
        HashSet<string> pages = [];
        do
        {
            var path = "files?supportsAllDrives=true&includeItemsFromAllDrives=true&spaces=drive&pageSize=1000" +
                "&fields=incompleteSearch,nextPageToken,files(" + Fields + ")&q=" + Uri.EscapeDataString(query) +
                (next == null ? "" : "&pageToken=" + Uri.EscapeDataString(next));
            var data = await api.GetAsync(path, ct).ConfigureAwait(false);
            if (data.Flag("incompleteSearch") || !data.TryGetProperty("files", out var files)) throw new DriveException("Incomplete");
            foreach (var item in files.EnumerateArray())
            {
                Node child = Decode(item);
                if (child.ParentId != parent.Id || name != null && name != child.Name) throw new DriveException("Changed");
                list.Add(child);
            }
            next = data.Optional("nextPageToken");
            if (next != null && !pages.Add(next)) throw new DriveException("Incomplete");
        } while (next != null);
        return list;
    }

    private static void Supported(Node node)
    {
        if (node.Folder)
        {
            if (!node.CanList) throw new DriveException("Permission");
        }
        else if (node.Mime.StartsWith("application/vnd.google-apps.", StringComparison.Ordinal))
            throw new DriveException("NativeDocument");
        else if (!node.CanDownload) throw new DriveException("Permission");
    }

    private async Task<Node?> ResolveAsync(string path, CancellationToken ct, bool fresh = false)
    {
        var parent = await RootAsync(ct, fresh).ConfigureAwait(false);
        if (path.Length == 0) return parent;
        var current = "";
        foreach (var part in path.Split('/'))
        {
            current = Join(current, part);
            if (!fresh && paths.TryGetValue(current, out var cached) && cached.ParentId == parent.Id)
            {
                parent = cached;
                continue;
            }
            var found = await ChildrenAsync(parent, part, ct).ConfigureAwait(false);
            if (found.Count > 1) throw new DriveException("DuplicateName");
            if (found.Count == 0) { Forget(current); return null; }
            Supported(found[0]);
            parent = Remember(current, found[0]);
        }
        return parent;
    }

    private async Task<Node> FolderAsync(string path, CancellationToken ct, bool fresh = false)
    {
        var node = await ResolveAsync(path, ct, fresh).ConfigureAwait(false);
        if (node == null) throw new DirectoryNotFoundException();
        if (!node.CanList || !node.Folder) throw new DriveException("NotFolder");
        return node;
    }

    protected override async Task<CloudItem?> FindAsync(string path, CancellationToken ct)
    {
        var node = await ResolveAsync(path, ct, true).ConfigureAwait(false);
        observed[path] = new(node?.Id, node?.Version, node);
        return node?.Item(path);
    }

    protected override async Task<IReadOnlyList<CloudItem>> ListAsync(string folder, CancellationToken ct)
    {
        var parent = await FolderAsync(folder, ct).ConfigureAwait(false);
        var nodes = await ChildrenAsync(parent, null, ct).ConfigureAwait(false);
        var result = new List<CloudItem>(nodes.Count);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int omitted = 0;
        foreach (Node node in nodes)
        {
            if (!DrivePolicy.SafeComponent(node.Name)) { omitted++; continue; }
            if (node.Name.EndsWith(".cryptomator", StringComparison.OrdinalIgnoreCase)) throw new DriveException("Protected");
            string path = Join(folder, node.Name);
            if (filter.Excluded(path)) continue;
            if (!names.Add(node.Name)) throw new DriveException("DuplicateName");
            Supported(node);
            result.Add(node.Item(path));
        }
        RecordOmissions(folder, omitted);
        if (names.Count > 0) index?.RememberObjects(nodes.Where(n => names.Contains(n.Name)).Select(n => (Join(folder, n.Name), n.Id)));
        foreach (var node in nodes.Where(n => names.Contains(n.Name))) Remember(Join(folder, node.Name), node);
        return result;
    }

    // Only request IDs and parent links for the account-wide changes feed. No filenames outside the chosen subtree.
    public override async Task<bool> ChangedAsync(CancellationToken ct)
    {
        if (position == null)
        {
            position = (await api.GetAsync("changes/startPageToken?supportsAllDrives=true", ct).ConfigureAwait(false)).Required("startPageToken");
            return false;
        }
        string next = position;
        bool changed = false;
        int budget = 64;
        HashSet<string> pages = [];
        try
        {
            while (pages.Add(next))
            {
                var reply = await api.GetAsync("changes?supportsAllDrives=true&includeItemsFromAllDrives=true&pageSize=1000" +
                    "&fields=changes(fileId,removed,file(parents)),nextPageToken,newStartPageToken&pageToken=" + Uri.EscapeDataString(next), ct).ConfigureAwait(false);
                foreach (var change in reply.GetProperty("changes").EnumerateArray())
                {
                    if (index != null && budget-- > 0 && change.Optional("fileId") is { } id &&
                        index.PathForObject(id) is { } path)
                    {
                        lock (priority)
                            if (priority.Count < 64) priority.Add(Parent(path));
                    }
                    if (!changed && (Known(change.Optional("fileId") ?? "") ||
                        change.TryGetProperty("file", out var file) && file.TryGetProperty("parents", out var parents) &&
                        parents.EnumerateArray().Any(p => Known(p.GetString() ?? "")))) changed = true;
                }
                if (reply.Optional("nextPageToken") is not { } more)
                {
                    position = reply.Required("newStartPageToken");
                    if (changed) paths.Clear();
                    return changed;
                }
                next = more;
            }
            throw new DriveException("Incomplete");
        }
        catch (DriveException ex) when (ex.Code == "Expired")
        {
            position = null;
            paths.Clear();
            return true;
        }
    }
}
