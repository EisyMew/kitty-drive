using System.Security.Cryptography;
using System.Text;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Storage;

namespace KittyDrive.Sync.Safety;

public sealed record PendingDeletion(string Key, bool OnServer, IReadOnlyList<string> Paths, string Scope, bool Protected = false, bool Renames = false, bool Overwrites = false);

/// <summary>Never authorize a future delete with a blanket "yes". Approval is for one exact plan.</summary>
public sealed partial class DrivePolicy : ISyncPolicy
{
    public const string Provider = "KittyDrive";
    public bool ChecksSmallUploadStamp => Server is Google.GoogleDrive;
    public ValueTask<IDisposable?> ReserveUploadAsync(string path, CancellationToken ct)
    {
        if (Server is not Google.GoogleDrive) return default;
        var info = new FileInfo(path);
        return BackgroundIo.ReserveUploadAsync(info.Exists && info.Length <= Google.GoogleDrive.MultipartLimit, ct);
    }
    public bool SourceChangedDuringUpload(IOException error) => error is DriveException { Code: "FileBusy" };
    public OpenCfDrive.Core.Models.CloudItem? ConfirmedBeforeEdit(IOException error) =>
        Server is Google.GoogleDrive && error is DriveException { Code: "FileBusy" } busy ? busy.ConfirmedUpload : null;
    private readonly string[] exclusions;
    private string? mounted;
    public Func<string, string>? Translate { get; init; }
    public string FormatItemState(string value, bool failure)
    {
        if (Translate == null) return value;
        return Translate(failure ? "Failed" : value switch
        {
            "Waiting to upload" => "ShellWaiting",
            "Open in another program" => "ShellBusy",
            "Conflict copy" => "Conflict",
            _ => "Syncing"
        });
    }
    private readonly object gate = new();
    private readonly Dictionary<string, PendingDeletion> pending = [];
    private readonly Dictionary<string, RemovalReview> approved = [];
    internal DriveBackend? Server { get; init; }
    private readonly Queue<DateTime> recent = new();
    private readonly int threshold;
    private readonly Action? afterRegister;
    private readonly TimeProvider clock;
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    public DrivePolicy(IEnumerable<string>? exclude = null, int threshold = 5, Action? afterRegister = null, TimeProvider? clock = null)
    {
        this.threshold = Math.Max(1, threshold);
        this.afterRegister = afterRegister;
        this.clock = clock ?? TimeProvider.System;
        exclusions = (exclude ?? []).Select(Normalize).Where(p => p.Length != 0).Distinct(Names).ToArray();
        foreach (var p in exclusions)
            if (p.Split('/').Any(part => !SafeComponent(part)))
                throw new ArgumentException("Invalid exclusion");
    }

    public static string Normalize(string path) => path.Replace('\\','/').Trim('/');
    // This check runs for every component on both sides of every walk.
    // Do not allocate a new invalid-character array or split each name.
    private static readonly System.Buffers.SearchValues<char> Invalid =
        System.Buffers.SearchValues.Create(Path.GetInvalidFileNameChars());

    public static bool SafeComponent(string name) => SafeComponent(name.AsSpan());
    private static bool SafeComponent(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty || name.Length > 255 || name[^1] is '.' or ' ' ||
            name.IsWhiteSpace() || name.ContainsAny(Invalid)) return false;
        int dot = name.IndexOf('.');
        var stem = (dot < 0 ? name : name[..dot]).TrimEnd();
        if (stem.Length is not (3 or 4 or 6 or 7)) return true;
        Span<char> upper = stackalloc char[7];
        int written = stem.ToUpperInvariant(upper);
        if (written < 0) return false;
        var key = (ReadOnlySpan<char>)upper[..written];
        return key is not ("CON" or "AUX" or "PRN" or "NUL" or "CONIN$" or "CONOUT$") &&
               !(key.Length == 4 && key[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(key[3]));
    }

    public static bool IsTemporary(string part) => IsTemporary(part.AsSpan());
    private static bool IsTemporary(ReadOnlySpan<char> part) =>
        part.Equals(".tmp.driveupload", StringComparison.OrdinalIgnoreCase) ||
        part.Equals(".tmp.drivedownload", StringComparison.OrdinalIgnoreCase) ||
        part.Equals(".dropbox.cache", StringComparison.OrdinalIgnoreCase) ||
        part.Equals(".stfolder", StringComparison.OrdinalIgnoreCase);

    public bool Excluded(string relative)
    {
        if (relative is "" or ".") return false;
        if (Path.IsPathRooted(relative)) return true;
        var path = Normalize(relative).AsSpan();
        foreach (var range in path.Split('/'))
        {
            var part = path[range];
            if (IsTemporary(part) || !SafeComponent(part) ||
                part.EndsWith(".cryptomator", StringComparison.OrdinalIgnoreCase)) return true;
        }
        foreach (var excluded in exclusions)
            if (path.StartsWith(excluded, StringComparison.OrdinalIgnoreCase) &&
                (path.Length == excluded.Length || path[excluded.Length] == '/')) return true;
        return false;
    }

    // Discovery stops at the explicit boundary. Windows does not apply the
    // folder marker retroactively to existing files inside it.
    public bool IsExclusionRoot(string relative)
    {
        if (!exclusions.Contains(relative, Names)) return false;
        int end = relative.LastIndexOf('/');
        return (end < 0 || !LocalProtected(relative[..end])) &&
               !IsTemporary(relative[(end + 1)..]) && !relative.EndsWith(".cryptomator", StringComparison.OrdinalIgnoreCase);
    }

    internal void MarkVisibleLocalItems(string folder, string relative, CancellationToken stop, Action<string>? log)
    {
        if (mounted == null || !exclusions.Any(p => Names.Equals(relative, p) ||
            relative.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase))) return;

        var path = mounted;
        foreach (string part in relative.Split('/'))
        {
            if (!SafeComponent(part) || IsTemporary(part) || part.EndsWith(".cryptomator", StringComparison.OrdinalIgnoreCase)) return;
            path = Path.Combine(path, part);
            if (CloudPlaceholderService.IsLink(path) || Vault(path)) return;
        }
        if (!Names.Equals(path, folder)) return;

        // Only the level the user opened, never a recursive pin operation.
        foreach (var entry in Discovery.Read(folder, stop))
        {
            var name = Path.GetFileName(entry.Path);
            if (IsTemporary(name) || name.EndsWith(".cryptomator", StringComparison.OrdinalIgnoreCase) ||
                (entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0) continue;
            var hr = CloudPlaceholderService.MarkExcluded(entry.Path);
            if (hr < 0) log?.Invoke($"Explorer exclusion marker failed (0x{hr:X8}).");
        }
    }

    public bool CanQueuePlainFiles => true;
    public bool LocalProtected(string relative)
    {
        if (Excluded(relative)) return true;
        if (mounted == null || relative is "" or ".") return false;
        string path = mounted;
        foreach (var component in Normalize(relative).Split('/'))
        {
            if (CloudPlaceholderService.IsLink(path) || Vault(path)) return true;
            path = Path.Combine(path, component);
        }
        return CloudPlaceholderService.IsLink(path) || (Directory.Exists(path) && Vault(path));
    }

    internal static bool Vault(string folder) => File.Exists(Path.Combine(folder, "vault.cryptomator")) ||
        File.Exists(Path.Combine(folder, "masterkey.cryptomator"));

    // The engine's recursive folder removal is safe only when it owns every item.
    // Inspect names first and never follow a reparse point to a different tree.
    public bool ProtectedTree(string relative)
    {
        if (ContainsExclusion(relative) || LocalProtected(relative)) return true;
        if (mounted == null) return false;
        var start = Path.Combine(mounted, Normalize(relative).Replace('/', '\\'));
        if (!Directory.Exists(start)) return false;
        var pending = new Stack<string>();
        pending.Push(start);
        try
        {
            while (pending.TryPop(out var folder))
            {
                if (CloudPlaceholderService.IsLink(folder) || Vault(folder)) return true;
                foreach (var path in Directory.EnumerateFileSystemEntries(folder))
                {
                    if (Excluded(Path.GetRelativePath(mounted, path)) || CloudPlaceholderService.IsLink(path)) return true;
                    if (Directory.Exists(path)) pending.Push(path);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
        return false;
    }

    public bool ContainsExclusion(string relative) =>
        exclusions.Any(x => x.StartsWith(Normalize(relative) + "/", StringComparison.OrdinalIgnoreCase));

    public PendingDeletion[] Waiting { get { lock (gate) return pending.Values.ToArray(); } }

    // A review can recheck a whole directory under gate. Presentation may
    // reuse the previous list, but neither approval nor handoff may assume
    // that list is authoritative while the review is in progress.
    private IReadOnlyList<PendingDeletion> preview = Array.Empty<PendingDeletion>();
    private bool previewDirty;
    public IReadOnlyList<PendingDeletion> DisplayWaiting
    {
        get
        {
            if (!Monitor.TryEnter(gate)) return Volatile.Read(ref preview);
            try
            {
                if (previewDirty)
                {
                    Volatile.Write(ref preview, Array.AsReadOnly(pending.Values.ToArray()));
                    previewDirty = false;
                }
                return preview;
            }
            finally { Monitor.Exit(gate); }
        }
    }

    public bool CanHandOff
    {
        get
        {
            if (!Monitor.TryEnter(gate)) return false;
            try { return pending.Count == 0; }
            finally { Monitor.Exit(gate); }
        }
    }

    private void SetPending(PendingDeletion item)
    {
        pending[item.Key] = item;
        previewDirty = true;
    }

    private void RemovePending(string key)
    {
        if (pending.Remove(key)) previewDirty = true;
    }

    public async Task<RemovalReview> ReviewAsync(PendingDeletion batch, CancellationToken ct = default)
    {
        lock (gate)
        {
            if (!pending.TryGetValue(batch.Key, out var current) || !ReferenceEquals(current, batch))
                throw new DriveException("Changed");
            if (batch.Protected) throw new DriveException("Protected");
        }

        if (batch.Renames || batch.Overwrites) return new RemovalReview(batch, new());
        var trees = new Dictionary<string, RemovalEntry[]>(StringComparer.Ordinal);
        foreach (var name in batch.Paths.Where(n => n.EndsWith('/')))
        {
            string path = Normalize(name);
            if (batch.OnServer && Server != null)
                trees[path] = await Server.InspectRemovalAsync(path, ct).ConfigureAwait(false);
            else if (!batch.OnServer && mounted != null)
                trees[path] = RemovalReview.OnDisk(mounted, path, this, ct);
            else throw new DriveException("ReviewAgain");
        }
        return new RemovalReview(batch, trees);
    }

    public bool Approve(RemovalReview review)
    {
        var batch = review.Batch;
        lock (gate) return pending.TryGetValue(batch.Key, out var item) && ReferenceEquals(item, batch) &&
            !item.Protected && approved.TryAdd(batch.Key, review);
    }

    internal bool Approve(string key)
    {
        lock (gate) return pending.TryGetValue(key, out var batch) && !batch.Paths.Any(n => n.EndsWith('/')) &&
            Approve(new RemovalReview(batch, new()));
    }

    private readonly Queue<(DateTime At, bool Folder, bool Extension)> recentMoves = new();
    public bool CanSendChanges(IReadOnlyList<string> deletes, IReadOnlyList<(string From, string To)> moves)
    {
        const string scope = "moves";
        var now = clock.GetUtcNow().UtcDateTime;
        static bool Extension((string From, string To) m) => !m.From.EndsWith('/') &&
            !Names.Equals(Path.GetExtension(m.From), Path.GetExtension(m.To));
        lock (gate)
        {
            while (recentMoves.TryPeek(out var item) && now - item.At > TimeSpan.FromMinutes(1)) recentMoves.Dequeue();
            bool held = pending.Values.Any(x => x.Renames);
            string? key = null;
            if (moves.Count > 0 && (held || moves.Count + recentMoves.Count >= 32 ||
                moves.Count(x => x.From.EndsWith('/')) + recentMoves.Count(x => x.Folder) >= 5 ||
                moves.Count(Extension) + recentMoves.Count(x => x.Extension) >= 8))
            {
                // The exact order matters for move chains. Never approve a changed destination.
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                foreach (var (from, to) in moves) hash.AppendData(Encoding.UTF8.GetBytes(from + "\0" + to + "\0"));
                key = "moves-" + Convert.ToHexString(hash.GetHashAndReset());
                RemoveStale(true, scope, key);
                if (!approved.ContainsKey(key))
                {
                    if (!pending.ContainsKey(key))
                        SetPending(new(key, true, moves.Select(m => m.From + " → " + m.To).ToArray(), scope, Renames: true));
                    return false;
                }
            }
            else RemoveStale(true, scope, null);
            if (!CanApplyDeletes(true, deletes)) return false;
            if (key != null)
            {
                RemovePending(key);
                approved.Remove(key);
            }
            else foreach (var move in moves) recentMoves.Enqueue((now, move.From.EndsWith('/'), Extension(move)));
            return true;
        }
    }

    // Remember the need for a review, never the user's consent. A partial
    // listing or restart must not turn a held batch into a small automatic delete.
    private const string ReviewPrefix = "KittyDeleteReview:";
    private SqliteMetadataStore? reviewStore;
    private HashSet<string> heldScopes = new(StringComparer.Ordinal);

    internal void RestoreReviewGuards(SqliteMetadataStore store)
    {
        reviewStore = store;
        RestoreWriteGuard(store);
        if (threshold <= 1) return;
        heldScopes = store.ConfigKeysWithPrefix(ReviewPrefix);
    }

    private void HoldScope(string key)
    {
        if (threshold <= 1 || heldScopes.Contains(key)) return;
        reviewStore?.SetConfig(key, "1");
        heldScopes.Add(key);
    }

    private void ReleaseScope(string key)
    {
        if (!heldScopes.Contains(key)) return;
        reviewStore?.RemoveConfigKey(key);
        heldScopes.Remove(key);
    }

    public void IncompleteListing(string scope)
    {
        lock (gate) RemoveStale(false, scope, null);
    }

    public bool CanApplyDeletes(bool onServer, IReadOnlyList<string> paths, string scope = "")
    {
        bool blocked = paths.Any(p => p.EndsWith('/') ? ProtectedTree(p) : LocalProtected(p));
        lock (gate)
        {
            string guard = ReviewPrefix + (onServer ? "S:" : "L:") + scope;
            // A local plan is a complete snapshot; upstream listings describe just one directory.
            if (paths.Count == 0)
            {
                ReleaseScope(guard);
                RemoveStale(onServer, scope, null);
                return true;
            }
            var names = paths.Order(StringComparer.Ordinal).ToArray();
            var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                (onServer ? "server" : "local") + "\0" + string.Join('\0', names))));
            RemoveStale(onServer, scope, id);
            if (blocked)
            {
                HoldScope(guard);
                approved.Remove(id);
                SetPending(new(id, onServer, names, scope, true));
                return false;
            }
            if (pending.TryGetValue(id, out var previous) && previous.Protected) RemovePending(id);
            if (approved.Remove(id, out var confirmation))
            {
                if (onServer) Server?.SetRemovalReview(confirmation);
                else
                {
                    try
                    {
                        foreach (var (path, snapshot) in confirmation.Trees)
                            if (mounted == null || !snapshot.SequenceEqual(RemovalReview.OnDisk(mounted, path, this, default)))
                                return false;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
                }
                // The file operation can still fail after approval. Only a
                // complete empty diff proves there are no outstanding removals.
                RemovePending(id);
                return true;
            }
            if (pending.ContainsKey(id)) return false;
            var now = clock.GetUtcNow().UtcDateTime;
            while (recent.TryPeek(out var at) && now - at > TimeSpan.FromSeconds(60)) recent.Dequeue();
            if (heldScopes.Contains(guard) || names.Length + recent.Count >= threshold || names.Any(p => p.EndsWith('/')))
            {
                HoldScope(guard);
                SetPending(new(id, onServer, names, scope));
                return false;
            }
            foreach (var _ in names) recent.Enqueue(now);
            return true;
        }
    }

    private void RemoveStale(bool server, string scope, string? keep)
    {
        foreach (var (key, plan) in pending.ToArray())
        {
            if (plan.OnServer != server || plan.Scope != scope || key == keep) continue;
            RemovePending(key);
            approved.Remove(key);
        }
    }

    public static string ShellId(string root) => Provider + SyncRootRegistrar.ShellSyncRootId(root)[SyncRootRegistrar.ProviderName.Length..];
    public static bool Registered(string root) => ShellRoots.Registered(root);

    public SyncRootRegistrar.RegistrationResult Register(string path, Guid rootId, Guid providerId, string? label)
    {
        var name = string.IsNullOrWhiteSpace(label) ? "Kitty Drive" : label;
        var state = Translate?.Invoke("ShellState") ?? "Kitty Drive";
        ShellRoots.Serialize(() =>
        {
            var existing = Registered(path);
            if (ExpectedRegistration is bool expected && expected != existing) throw new DriveException("ReviewAgain");
            OtherProviders.Check(path, existing);
            if (!existing && SyncRootRegistrar.IsSyncRoot(path))
                throw new InvalidOperationException("Foreign sync root");
            mounted = Path.GetFullPath(path);
            RegistrationAttempted = true;
            SyncRootRegistrar.RegisterWithShell(path, ShellId(path), name, [..rootId.ToByteArray(), ..providerId.ToByteArray()], state);
            if (!Registered(path)) throw new DriveException("RegistrationFailed");
        });
        afterRegister?.Invoke();
        return new(true, "Kitty Drive registered.", true);
    }

    internal bool? ExpectedRegistration { get; init; }
    internal bool RegistrationAttempted { get; private set; }

    public static void Unregister(string root) => ShellRoots.Unregister(root);
}
