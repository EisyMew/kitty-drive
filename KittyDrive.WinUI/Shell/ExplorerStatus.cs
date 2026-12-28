using System.Runtime.InteropServices;
using KittyDrive.Sync;
using Windows.Foundation;
using Windows.Storage.Provider;
using WinRT;

namespace KittyDrive.WinUI.Desktop;

internal sealed record ExplorerSnapshot(string RootId, StorageProviderState State, string Label, string ActionLabel,
    CloudCapacity? Space, string SpaceText)
{
    // Companion simulators do not share the primary account's storage quota.
    internal static ExplorerSnapshot LocalFolder(string id, StorageProviderState state, string label, string action) =>
        new(id, state, label, action, null, "");
}

/// <summary>Registered with the packaged cloudFiles extension. Explorer receives an immutable copy and never waits for Google.</summary>
public sealed partial class ExplorerStatus(Action open) : IStorageProviderStatusUISourceFactory, IDisposable
{
    public const string ClassId = "23FD7BDD-7A39-4121-A253-BAD4058F4650";
#if DEBUG
    // A running desktop client owns the production CLSID and knows only its own sync root.
    private readonly Guid registrationId = Environment.GetCommandLineArgs().Contains("--smoke-test")
        ? Guid.NewGuid() : new Guid(ClassId);
#else
    private static readonly Guid registrationId = new(ClassId);
#endif
    private readonly Factory factory = new();
    // The UI thread publishes the complete set. Explorer may query it from COM worker threads.
    private volatile Dictionary<string, Source> sources = new(StringComparer.Ordinal);
    private uint cookie;
    public bool Registered => cookie != 0;

    public void Register()
    {
        if (cookie != 0) return;
        factory.Target = this;
        var key = registrationId;
        nint pointer = Marshal.GetComInterfaceForObject<Factory, IFactory>(factory);
        try
        {
            int result = CoRegisterClassObject(ref key, pointer, 4, 1, out cookie);
            Marshal.ThrowExceptionForHR(result);
        }
        finally { Marshal.Release(pointer); }
    }

    public IStorageProviderStatusUISource GetStatusUISource(string syncRootId)
    {
        if (string.IsNullOrEmpty(syncRootId) || !sources.TryGetValue(syncRootId, out var source))
            throw new ArgumentException("Unknown sync root", nameof(syncRootId));
        return source;
    }

    internal void Update(params ExplorerSnapshot[] roots)
    {
        var previous = sources;
        if (previous.Count == 1 && roots.Length == 1 && previous.TryGetValue(roots[0].RootId, out var existing))
        {
            existing.Publish(roots[0]);
            return;
        }
        if (previous.Count == 0 && roots.Length == 0) return;
        var next = new Dictionary<string, Source>(StringComparer.Ordinal);
        foreach (var root in roots)
            next.Add(root.RootId, previous.GetValueOrDefault(root.RootId) ?? new Source(open) { Current = root });
        sources = next;
        // Notify after swapping so a callback can immediately look up the new set.
        foreach (var root in roots) next[root.RootId].Publish(root);
        foreach (var (id, removed) in previous)
            if (!next.ContainsKey(id)) removed.Publish(null);
    }

    public void Dispose()
    {
        if (cookie != 0) CoRevokeClassObject(cookie);
        cookie = 0;
        factory.Target = null;
        Update();
    }

    internal sealed partial class Source(Action open) : IStorageProviderStatusUISource
    {
        internal volatile ExplorerSnapshot? Current;
        public event TypedEventHandler<IStorageProviderStatusUISource, object>? StatusUIChanged;
        public void Publish(ExplorerSnapshot? snapshot)
        {
            if (Current == snapshot) return;
            Current = snapshot;
            if (StatusUIChanged is not { } handlers) return;
            foreach (TypedEventHandler<IStorageProviderStatusUISource, object> listener in handlers.GetInvocationList())
            {
                try { listener(this, null!); }
                catch (COMException) { StatusUIChanged -= listener; }
            }
        }

        public StorageProviderStatusUI GetStatusUI()
        {
            var result = new StorageProviderStatusUI();
            var item = Current;
            if (item == null) { result.ProviderState = StorageProviderState.Offline; result.ProviderStateLabel = "Kitty Drive"; return result; }
            result.ProviderState = item.State;
            result.ProviderStateLabel = item.Label;
            result.ProviderStateIcon = Mark;
            result.SyncStatusCommand = new Command(item.Label, item.Label, open);
            result.ProviderPrimaryCommand = new Command(item.ActionLabel, "Kitty Drive", open);
            if (item.Space is { Total: > 0 } capacity)
            {
                result.QuotaUI = new StorageProviderQuotaUI
                {
                    QuotaUsedInBytes = (ulong)Math.Max(0, capacity.Used),
                    QuotaTotalInBytes = (ulong)capacity.Total.Value,
                    QuotaUsedLabel = item.SpaceText,
                    QuotaUsedColor = capacity.Ratio > .95 ? Windows.UI.Color.FromArgb(255, 214, 116, 22) :
                        Windows.UI.Color.FromArgb(255, 53, 128, 236)
                };
            }
            return result;
        }
    }

    private static Uri Mark => new(Path.Combine(AppContext.BaseDirectory, "Assets", "Cloud.svg"));
    private sealed partial class Command(string label, string detail, Action callback) : IStorageProviderUICommand
    {
        public string Label => label;
        public string Description => detail;
        public StorageProviderUICommandState State => StorageProviderUICommandState.Enabled;
        public Uri Icon => Mark;
        public void Invoke() => callback();
    }

    [ComVisible(true), Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IFactory
    {
        [PreserveSig] int CreateInstance(nint outer, ref Guid iid, out nint instance);
        [PreserveSig] int LockServer([MarshalAs(UnmanagedType.Bool)] bool value);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class Factory : IFactory
    {
        internal ExplorerStatus? Target { get; set; }
        public int CreateInstance(nint outer, ref Guid iid, out nint instance)
        {
            instance = 0;
            if (outer != 0) return unchecked((int)0x80040110);
            if (Target is not { } target) return unchecked((int)0x80040111);
            try
            {
                var pointer = MarshalInterface<IStorageProviderStatusUISourceFactory>.FromManaged(target);
                try { return Marshal.QueryInterface(pointer, in iid, out instance); }
                finally { MarshalInterface<IStorageProviderStatusUISourceFactory>.DisposeAbi(pointer); }
            }
            catch (Exception ex) { return ex.HResult; }
        }

        public int LockServer(bool value) => 0;
    }

    [DllImport("ole32.dll")] private static extern int CoRegisterClassObject(ref Guid clsid, nint factory, uint context, uint flags, out uint cookie);
    [DllImport("ole32.dll")] private static extern int CoRevokeClassObject(uint cookie);

#if DEBUG
    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, nint outer, uint context, ref Guid iid, out nint value);

    internal IStorageProviderStatusUISource ActivateForTest(string id)
    {
        var key = registrationId;
        var iid = typeof(IStorageProviderStatusUISourceFactory).GUID;
        Marshal.ThrowExceptionForHR(CoCreateInstance(ref key, 0, 4, ref iid, out var ptr));
        try { return MarshalInterface<IStorageProviderStatusUISourceFactory>.FromAbi(ptr).GetStatusUISource(id); }
        finally { Marshal.Release(ptr); }
    }
#endif
}
