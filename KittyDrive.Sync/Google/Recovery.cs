using KittyDrive.Sync.Safety;

namespace KittyDrive.Sync.Google;

public sealed partial class GoogleDrive
{
    private readonly SemaphoreSlim repairParents = new(1, 1);

    // Only for an upload of local bytes. A missing path, revoked access or a
    // moved object is not proof of deletion. Never restore the remote tree.
    private async Task<bool> RecoverUploadPathAsync(string path, CancellationToken ct)
    {
        var store = index!;
        await repairParents.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var parent = await RootAsync(ct, true).ConfigureAwait(false);
            string prefix = "";
            bool repaired = false;
            foreach (var part in Parent(path).Split('/'))
            {
                prefix = Checked(Join(prefix, part));
                var expected = store.ObjectAt(prefix);
                var live = await ResolveAsync(prefix, ct, true).ConfigureAwait(false);
                if (live != null)
                {
                    if (!live.Folder || live.ParentId != parent.Id || live.Id != expected) return false;
                    parent = live;
                    continue;
                }

                if (expected == null || !await InTrashAsync(expected, part, parent.Id, true).ConfigureAwait(false))
                    return false;
                // A file may have been moved out of a folder just before it was trashed.
                // Check its old parent before creating even an empty replacement folder.
                if (store.ObjectAt(path) is { } childId &&
                    (store.ObjectAt(Parent(path)) is not { } oldParent ||
                     !await InTrashAsync(childId, Path.GetFileName(path), oldParent, false).ConfigureAwait(false)))
                    return false;
                // Recheck after the ID lookup, including the ancestry of the destination.
                if (await ResolveAsync(prefix, ct, true).ConfigureAwait(false) != null ||
                    !paths.TryGetValue(Parent(prefix), out var latest) || latest.Id != parent.Id)
                    return false;
                parent = await CreateChildAsync(prefix, latest, ct).ConfigureAwait(false);
                // Preserve child bindings. Other edited siblings, even after restart,
                // must individually prove their old object is still in this trashed folder.
                store.SetConfig("KittyRestoredFrom:" + parent.Id, expected);
                store.RememberObjects([(prefix, parent.Id)], prefix);
                repaired = true;
            }

            var previous = store.GetConfig("KittyRestoredFrom:" + parent.Id);
            if (previous.Length == 0) return false;
            if (store.ObjectAt(path) is { } fileId)
            {
                if (!await InTrashAsync(fileId, Path.GetFileName(path), parent.Id, false).ConfigureAwait(false))
                    return false;
                if (await ResolveAsync(path, ct, true).ConfigureAwait(false) != null ||
                    !paths.TryGetValue(Parent(path), out var current) || current.Id != parent.Id)
                    return false;
                store.RememberObjects([], path);
            }
            else if (!repaired && await ResolveAsync(path, ct, true).ConfigureAwait(false) != null) return false;
            observed[path] = new(null, null);
            return true;

            async Task<bool> InTrashAsync(string id, string name, string parentId, bool isFolder)
            {
                var row = await api.GetAsync("files/" + ParseId(id) +
                    "?supportsAllDrives=true&fields=id,name,parents,mimeType,trashed", ct).ConfigureAwait(false);
                if (row.Required("id") != id || !row.Flag("trashed") || row.Required("name") != name ||
                    (row.Required("mimeType") == FolderMime) != isFolder ||
                    !row.TryGetProperty("parents", out var parents) || parents.GetArrayLength() != 1)
                    return false;
                var oldParent = parents[0].GetString();
                return oldParent == parentId || (!string.IsNullOrEmpty(oldParent) &&
                    oldParent == store.GetConfig("KittyRestoredFrom:" + parentId));
            }
        }
        finally { repairParents.Release(); }
    }
}
