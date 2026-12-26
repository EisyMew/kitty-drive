using KittyDrive.Sync.Safety;

namespace KittyDrive.Sync.Google;

public sealed partial class GoogleDrive
{
    protected override async Task CreateAsync(string path, CancellationToken ct)
    {
        var target = await BeforeWriteAsync(path, ct).ConfigureAwait(false);
        if (target is { Folder: true }) return;
        if (target != null) throw new DriveException("Changed");
        var parent = await FolderAsync(Parent(path), ct).ConfigureAwait(false);
        if (!parent.CanAdd) throw new DriveException("Permission");
        var data = await api.WriteAsync(HttpMethod.Post, "files?" + Query,
            new { name = Path.GetFileName(path), mimeType = FolderMime, parents = new[] { parent.Id } }, ct).ConfigureAwait(false);
        var created = Decode(data);
        if (!created.Folder || created.ParentId != parent.Id || created.Name != Path.GetFileName(path))
            throw new DriveException("Changed");
        Remember(path, created);
        observed[path] = new(created.Id, created.Version);
    }

    protected override async Task MoveAsync(string from, string to, bool directory, CancellationToken ct)
    {
        RequireWritable();
        var target = await BeforeWriteAsync(to, ct).ConfigureAwait(false);
        if (target != null) throw new DriveException("Changed");
        var source = await ResolveAsync(from, ct, true).ConfigureAwait(false) ?? throw new DriveException("RemoteMissing");
        if (source.Folder != directory || !source.CanRename) throw new DriveException("Permission");
        var parent = await FolderAsync(Parent(to), ct).ConfigureAwait(false);
        var options = Query;
        if (parent.Id != source.ParentId)
        {
            if (!parent.CanAdd || source.ParentId == null) throw new DriveException("Permission");
            options += "&addParents=" + parent.Id + "&removeParents=" + source.ParentId;
        }
        var result = Decode(await api.WriteAsync(HttpMethod.Patch, "files/" + source.Id + "?" + options,
            new { name = Path.GetFileName(to) }, ct).ConfigureAwait(false));
        if (source.Id != result.Id || result.Name != Path.GetFileName(to) || result.ParentId != parent.Id)
            throw new DriveException("Changed");
        Forget(from);
        Remember(to, result);
        observed[to] = new(result.Id, result.Version);
    }

    protected override async Task TrashAsync(string path, bool directory, bool onlyEmpty, CancellationToken ct)
    {
        var node = await BeforeWriteAsync(path, ct).ConfigureAwait(false);
        if (node == null) return;
        if (node.Folder != directory || !node.CanTrash || node.Id == folder) throw new DriveException("Permission");
        if (directory)
        {
            var children = await ChildrenAsync(node, null, ct).ConfigureAwait(false);
            if (children.Count > 0 && onlyEmpty) return;
            if (children.Any(n => filter.Excluded(Join(path, n.Name)))) throw new DriveException("Protected");
        }
        var result = await api.WriteAsync(HttpMethod.Patch, "files/" + node.Id + "?supportsAllDrives=true&fields=id,trashed",
            new { trashed = true }, ct).ConfigureAwait(false);
        if (result.Required("id") != node.Id || !result.Flag("trashed")) throw new DriveException("Incomplete");
        Forget(path);
    }
}
