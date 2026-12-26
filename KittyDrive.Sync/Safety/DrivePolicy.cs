using System.Security.Cryptography;
using System.Text;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Storage;
using Windows.Storage.Provider;

namespace KittyDrive.Sync.Safety;

public sealed record PendingDeletion(string Key, bool OnServer, IReadOnlyList<string> Paths, string Scope);

/// <summary>Never authorize a future delete with a blanket "yes". Approval is for one exact plan.</summary>
public sealed class DrivePolicy : ISyncPolicy
{
    public const string Provider = "KittyDrive";
    private readonly string[] exclusions;
    private readonly object gate = new();
    private readonly Dictionary<string, PendingDeletion> pending = [];
    private readonly HashSet<string> approved = [];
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
    public static bool SafeComponent(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.EndsWith('.') || name.EndsWith(' ') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "AUX" or "PRN" or "NUL" or "CONIN$" or "CONOUT$") &&
               !(stem.Length == 4 && stem[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(stem[3]));
    }

    public static bool IsTemporary(string part) =>
        Names.Equals(part, ".tmp.driveupload") || Names.Equals(part, ".tmp.drivedownload");

    public bool Excluded(string relative)
    {
        if (relative is "" or ".") return false;
        var path = Normalize(relative);
        if (Path.IsPathRooted(relative) || path.Split('/').Any(p => IsTemporary(p) || !SafeComponent(p) ||
            p.EndsWith(".cryptomator", StringComparison.OrdinalIgnoreCase))) return true;
        return exclusions.Any(x => Names.Equals(x, path) || path.StartsWith(x + "/", StringComparison.OrdinalIgnoreCase));
    }

    public bool ContainsExclusion(string relative) =>
        exclusions.Any(x => x.StartsWith(Normalize(relative) + "/", StringComparison.OrdinalIgnoreCase));

    public PendingDeletion[] Waiting { get { lock (gate) return pending.Values.ToArray(); } }

    public bool Approve(string key)
    {
        lock (gate) return pending.ContainsKey(key) && approved.Add(key);
    }

    public bool CanApplyDeletes(bool onServer, IReadOnlyList<string> paths, string scope = "")
    {
        lock (gate)
        {
            // A local plan is a complete snapshot; upstream listings describe just one directory.
            if (paths.Count == 0)
            {
                RemoveStale(onServer, scope, null);
                return true;
            }
            if (paths.Any(Excluded) || paths.Any(ContainsExclusion)) return false;
            var names = paths.Order(StringComparer.Ordinal).ToArray();
            var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                (onServer ? "server" : "local") + "\0" + string.Join('\0', names))));
            RemoveStale(onServer, scope, id);
            if (approved.Remove(id))
            {
                pending.Remove(id);
                return true;
            }
            if (pending.ContainsKey(id)) return false;
            var now = clock.GetUtcNow().UtcDateTime;
            while (recent.TryPeek(out var at) && now - at > TimeSpan.FromSeconds(60)) recent.Dequeue();
            if (names.Length + recent.Count >= threshold || names.Any(p => p.EndsWith('/')))
            {
                pending[id] = new(id, onServer, names, scope);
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
            pending.Remove(key);
            approved.Remove(key);
        }
    }

    public static string ShellId(string root) => Provider + SyncRootRegistrar.ShellSyncRootId(root)[SyncRootRegistrar.ProviderName.Length..];
    public static bool Registered(string root) => SyncRootRegistrar.IsShellRegistered(ShellId(root));

    public SyncRootRegistrar.RegistrationResult Register(string path, Guid rootId, Guid providerId, string? label)
    {
        if (SyncRootRegistrar.IsSyncRoot(path) && !Registered(path))
            throw new InvalidOperationException("Foreign sync root");
        var name = string.IsNullOrWhiteSpace(label) ? "Kitty Drive" : label;
        SyncRootRegistrar.RegisterWithShell(path, ShellId(path), name, [..rootId.ToByteArray(), ..providerId.ToByteArray()]);
        afterRegister?.Invoke();
        return new(true, "Kitty Drive registered.", true);
    }

    public static void Unregister(string root)
    {
        if (Registered(root)) StorageProviderSyncRootManager.Unregister(ShellId(root));
        if (Registered(root)) throw new IOException("Explorer still owns the drive");
    }
}
