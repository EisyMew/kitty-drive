using KittyDrive.Sync.Safety;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Models;

namespace KittyDrive.Sync.Google;

public sealed partial class GoogleDrive : IMoveReceipt
{
    void IMoveReceipt.ConfirmExistingMove(string from, string to, CloudItem destination)
    {
        if (index == null) return;
        // Content alone cannot prove that the object at the destination is
        // the one we moved. A crash can also have left the binding at either
        // name: the ID transfer and the Files row are separate transactions.
        var source = index.ObjectAt(from);
        var target = index.ObjectAt(to);
        if (destination.ObjectId is not { } id || (source ?? target) != id || target != null && target != id)
            throw new DriveException("MovedElsewhere");
        if (source != null) index.RememberObjects([(to, id)], from, destination.IsDirectory ? to : null);
    }

    protected override async Task CreateAsync(string path, CancellationToken ct)
    {
        var target = await BeforeWriteAsync(path, ct).ConfigureAwait(false);
        if (target is { Folder: true }) return;
        if (target != null) throw new DriveException("Changed");
        var parent = await FolderAsync(Parent(path), ct).ConfigureAwait(false);
        await CreateChildAsync(path, parent, ct).ConfigureAwait(false);
    }

    private async Task<Node> CreateChildAsync(string path, Node parent, CancellationToken ct)
    {
        if (!parent.CanAdd) throw new DriveException("Permission");
        var data = await api.WriteAsync(HttpMethod.Post, "files?" + Query,
            new { name = Path.GetFileName(path), mimeType = FolderMime, parents = new[] { parent.Id } }, ct).ConfigureAwait(false);
        var created = Decode(data);
        if (!created.Folder || created.ParentId != parent.Id || created.Name != Path.GetFileName(path))
            throw new DriveException("Changed");
        index?.RememberObjects([(path, created.Id)]);
        Remember(path, created);
        observed[path] = new(created.Id, created.Version);
        return created;
    }

    protected override async Task MoveAsync(string from, string to, bool directory, CancellationToken ct)
    {
        RequireWritable();
        var target = await BeforeWriteAsync(to, ct).ConfigureAwait(false);
        if (target != null) throw new DriveException("Changed");
        var source = await BeforeWriteAsync(from, ct, renameSource: !directory).ConfigureAwait(false) ?? throw new DriveException("RemoteMissing");
        if (source.Folder != directory || !source.CanRename) throw new DriveException("Permission");
        if (directory)
        {
            await InspectTreeAsync(source, from, ct).ConfigureAwait(false);
            await VerifyBeforeCommitAsync(from, source, ct).ConfigureAwait(false);
            await VerifyBeforeCommitAsync(to, null, ct).ConfigureAwait(false);
        }
        var parent = await FolderAsync(Parent(to), ct).ConfigureAwait(false);
        var options = Query;
        if (parent.Id != source.ParentId)
        {
            if (!parent.CanAdd || source.ParentId == null) throw new DriveException("Permission");
            options += "&addParents=" + parent.Id + "&removeParents=" + source.ParentId;
        }
        if (!directory)
        {
            await VerifyBeforeCommitAsync(from, source, ct).ConfigureAwait(false);
            await VerifyBeforeCommitAsync(to, null, ct).ConfigureAwait(false);
            if (!paths.TryGetValue(Parent(to), out var latest) || latest.Id != parent.Id)
                throw new DriveException("MovedElsewhere");
        }
        Node result;
        try
        {
            result = Decode(await api.WriteAsync(HttpMethod.Patch, "files/" + source.Id + "?" + options,
                new { name = Path.GetFileName(to) }, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not DriveException &&
            ex is HttpRequestException or IOException or OperationCanceledException or System.Text.Json.JsonException)
        {
            // A proxy can lose the reply after Drive has committed the PATCH.
            // Do not replay it or accept a different file with identical bytes.
            result = await ByIdAsync(source.Id, ct).ConfigureAwait(false);
            if (result.ParentId != parent.Id || result.Name != Path.GetFileName(to)) throw;
            await VerifyBeforeCommitAsync(to, result, ct).ConfigureAwait(false);
            await VerifyBeforeCommitAsync(from, null, ct).ConfigureAwait(false);
        }
        if (source.Id != result.Id || result.Name != Path.GetFileName(to) || result.ParentId != parent.Id ||
            result.Folder != directory || !directory && (source.Size != result.Size ||
                source.Sha256 != null && !string.Equals(source.Sha256, result.Sha256, StringComparison.OrdinalIgnoreCase)))
            throw new DriveException("Changed");
        index?.RememberObjects([(to, result.Id)], from, directory ? to : null);
        Forget(from);
        Remember(to, result);
        observed[to] = new(result.Id, result.Version, result);
    }

    // A single Drive API call affects every child, including branches never expanded in Explorer.
    // Read unfiltered names and capabilities, stop before descending into any protected subtree.
    internal override async Task<RemovalEntry[]> InspectRemovalAsync(string path, CancellationToken ct)
    {
        var root = await ResolveAsync(Checked(path), ct, true).ConfigureAwait(false);
        if (root is not { Folder: true }) throw new DriveException("Changed");
        return await InspectTreeAsync(root, path, ct).ConfigureAwait(false);
    }

    private async Task<RemovalEntry[]> InspectTreeAsync(Node root, string path, CancellationToken ct)
    {
        static RemovalEntry Entry(string name, Node node) => new(name + (node.Folder ? "/" : ""), node.Id + "/" + node.Version);
        var result = new List<RemovalEntry> { Entry(path, root) };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var folders = new Stack<(Node Folder, string Path)>();
        folders.Push((root, path));
        while (folders.TryPop(out var item))
        {
            ct.ThrowIfCancellationRequested();
            if (!seen.Add(item.Folder.Id)) throw new DriveException("Incomplete");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var child in await ChildrenAsync(item.Folder, null, ct).ConfigureAwait(false))
            {
                string relative = Join(item.Path, child.Name);
                if (!DrivePolicy.SafeComponent(child.Name) || filter.Excluded(relative))
                    throw new DriveException("Protected");
                if (!names.Add(child.Name)) throw new DriveException("DuplicateName");
                Supported(child);
                result.Add(Entry(relative, child));
                if (child.Folder) folders.Push((child, relative));
            }
        }
        return result.OrderBy(r => r.Path, StringComparer.Ordinal).ToArray();
    }

    protected override async Task TrashAsync(string path, bool directory, bool onlyEmpty, CancellationToken ct)
    {
        var node = await BeforeWriteAsync(path, ct).ConfigureAwait(false);
        if (node == null) return;
        if (node.Folder != directory || !node.CanTrash || node.Id == folder) throw new DriveException("Permission");
        if (directory)
        {
            if (onlyEmpty)
            {
                if ((await ChildrenAsync(node, null, ct).ConfigureAwait(false)).Count != 0) return;
            }
            else VerifyRemoval(path, await InspectTreeAsync(node, path, ct).ConfigureAwait(false));
            await VerifyBeforeCommitAsync(path, node, ct).ConfigureAwait(false);
        }
        var result = await api.WriteAsync(HttpMethod.Patch, "files/" + node.Id + "?supportsAllDrives=true&fields=id,trashed",
            new { trashed = true }, ct).ConfigureAwait(false);
        if (result.Required("id") != node.Id || !result.Flag("trashed")) throw new DriveException("Incomplete");
        index?.RememberObjects([], path, directory ? "" : null);
        Forget(path);
    }
}
