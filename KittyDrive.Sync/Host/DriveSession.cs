using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using KittyDrive.Sync.Safety;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Storage;

namespace KittyDrive.Sync.Host;

public sealed record SessionOptions(string Folder, string Label, string DataDirectory, string[] Exclusions, int DeleteThreshold = 5)
{
    public Func<string, string>? Translate { get; init; }
    public string? RecoveryHome { get; init; }
    public string StateFile => Path.Combine(DataDirectory, "state", SyncStatePaths.NameOf(Folder) + ".db");
    internal string RuleKey => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Join('\0', Exclusions.Select(DrivePolicy.Normalize).Order(StringComparer.OrdinalIgnoreCase)))));
}

public sealed class DriveSession : IAsyncDisposable
{
    private readonly FileStream singleton;
    private readonly ConcurrentQueue<string> errors = new();
    private readonly CancellationTokenSource stop = new();
    private readonly ChangeMonitor monitor;
    private readonly ProblemPreviewCache problems;
    private Task? changeReader;
    private int disposed;
    private int checks;
    private volatile string? protectionError;
    private readonly Lazy<Task> shutdown;
    public SessionOptions Options { get; }
    public IKittyBackend Backend { get; }
    public CloudSyncEngine Engine { get; }
    public DrivePolicy Policy { get; }
    public string[] RecentErrors => errors.ToArray();
    public DateTimeOffset? LastCheck => monitor.State.LastSuccess;
    // Before discovery publishes the first plan, an empty queue proves nothing.
    internal bool CanDetach => Engine.Activity is
        { Looking: false, Busy: false, Waiting: 0, HeldOpen: 0, Unsent: false, Failing: 0, Conflicts: 0 } &&
        !Engine.HasPendingLocalWork &&
        CheckError == null && Policy.Waiting.Length == 0;

    public string? CheckError => protectionError ?? monitor.State.Error;
    public bool HasSyncErrors => monitor.HasSyncErrors;
    public Task CheckNowAsync(CancellationToken ct) => CheckProtectedAsync(true, ct);

    private async Task CheckProtectedAsync(bool manual, CancellationToken ct)
    {
        Interlocked.Increment(ref checks);
        try
        {
            if (Volatile.Read(ref disposed) == 0)
                await CheckConnectionAsync(manual, ct).ConfigureAwait(false);
        }
        finally { Interlocked.Decrement(ref checks); }
    }

    private async Task CheckConnectionAsync(bool manual, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (protectionError != null) return;
        try
        {
            OtherProviders.Check(Options.Folder, true);
            if (!DrivePolicy.Registered(Options.Folder) || !SyncRootRegistrar.IsSyncRoot(Options.Folder))
                throw new DriveException("ForeignRoot");
        }
        catch (DriveException ex)
        {
            protectionError = ex.Code;
            await shutdown.Value.ConfigureAwait(false);
            return;
        }
        await monitor.CheckAsync(manual, ct).ConfigureAwait(false);
    }
    public int Tracked => Engine.TrackedCount();
    public SyncActivity DisplayActivity
    {
        get
        {
            var activity = Engine.DisplayActivity;
            problems.Read(activity);
            return activity;
        }
    }
    public ProblemPreview DisplayProblems => problems.Read(Engine.DisplayActivity);

    private DriveSession(SessionOptions options, IKittyBackend backend, FileStream lease, DrivePolicy policy, Action<string>? log)
    {
        Options = options;
        Policy = policy;
        Backend = backend;
        singleton = lease;
        Engine = new CloudSyncEngine(options.Folder, backend.RemoteKey, null, options.StateFile, log, driveName: options.Label,
            windows: new ExplorerView(options.Folder, policy, stop.Token, log), reads: new FolderReads(log), backend: backend, policy: policy);
        problems = new(ct => new(Engine.Conflicts(ConflictItem.Most, ct), Engine.NotSynced(NotSyncedItem.Most, ct)), stop.Token);
        shutdown = new(() => Engine.DisposeAsync().AsTask());
        var journal = new SqliteMetadataStore(options.StateFile);
        if (backend is Google.GoogleDrive drive) drive.Bind(journal);
        monitor = new ChangeMonitor(backend, async (manual, wait) =>
        {
            await Engine.SyncChangesAsync(manual, wait).ConfigureAwait(false);
            // A scheduler pass can return normally after the server went offline.
            if (!Engine.IsOnline) throw new DriveException("Offline");
        }, journal);
        Engine.ProblemReported += message =>
        {
            monitor.ReportSyncIssue();
            errors.Enqueue(message);
            while (errors.Count > 12) errors.TryDequeue(out _);
        };
    }

    public static async Task<DriveSession> StartAsync(SessionOptions options, IKittyBackend backend, IntakePlan? approved = null,
        Action<string>? log = null, CancellationToken ct = default)
    {
        // New roots require an approved plan, including empty roots. Reconnect only to a registration we own.
        if (!backend.Writable) throw new DriveException("ReadOnly");
        Intake.ExposePlaceholders();
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.Folder));
        if (options.RecoveryHome is { } recovery && OtherProviders.Overlaps(root, recovery) ||
            Intake.Under(options.DataDirectory, root) || Intake.Under(root, options.DataDirectory))
            throw new DriveException("BadRoot");
        var existing = DrivePolicy.Registered(root);
        if (existing != (approved == null)) throw new DriveException("ReviewAgain");
        if (existing) OtherProviders.Check(root, true);
        if (existing && (!Directory.Exists(root) || !SyncRootRegistrar.IsSyncRoot(root)))
            throw new DriveException("ForeignRoot");

        var rules = new DrivePolicy(options.Exclusions, options.DeleteThreshold);
        if (approved is not null)
        {
            if (!approved.CanAttach || approved.Remote != backend.RemoteKey) throw new DriveException("ReviewAgain");
            using var check = await Intake.InspectAsync(root, backend, rules, ct: ct, previous: approved).ConfigureAwait(false);
            if (!approved.SameContents(check))
                throw new DriveException("ReviewAgain");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(options.StateFile)!);
        var lease = new FileStream(options.StateFile + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        DriveSession? running = null;
        bool attached = false;
        try
        {
            if (existing != DrivePolicy.Registered(root)) throw new DriveException("ReviewAgain");
            if (!existing && File.Exists(options.StateFile)) throw new DriveException("OldState");
            await Task.Run(() => IndexRecovery.BeforeOpen(options, backend.RemoteKey, existing, ct), ct)
                .ConfigureAwait(false);
            var store = SqliteMetadataStore.Open(options.StateFile, existing, backend.RemoteKey);
            if (existing && (store.GetConfig("KittyRules") != options.RuleKey || store.GetConfig("KittyReady") != "yes"))
                throw new DriveException("OldState");
            var policy = new DrivePolicy(options.Exclusions, options.DeleteThreshold, () =>
            {
                if (approved == null) return;
                Intake.Attach(approved, store, ct);
                // A freshly approved directory had no placeholders and every
                // conversion just passed readback. Only old roots need repair.
                store.SetConfig(UnreadableItemsCleanup.Marker, "done");
                store.SetConfig("KittyRules", options.RuleKey);
                store.SetConfig("KittyReady", "yes");
                attached = true;
            }) { ExpectedRegistration = existing, Translate = options.Translate, Server = backend as DriveBackend,
                Recovery = new RecoveryStore(options.RecoveryHome ?? Path.Combine(options.DataDirectory, "Recovery")) };
            policy.RestoreReviewGuards(store);
            if (backend is DriveBackend storage) storage.Recovery = policy.Recovery;
            running = new DriveSession(options, backend, lease, policy, log);
            var initialized = await running.Engine.InitializeAsync(ct).ConfigureAwait(false);
            if (!initialized.Connected || !initialized.Registered) throw new DriveException("RegistrationFailed");
            running.Engine.StartWatcher();
            running.Engine.StartBackgroundSync();
            running.changeReader = Task.Run(running.WatchChangesAsync);
            return running;
        }
        catch
        {
            if (running != null) await running.DisposeAsync().ConfigureAwait(false);
            else lease.Dispose();
            // No downloads, deletes or uploads have been issued during adoption.
            if (!existing && !attached && approved != null && running != null)
            {
                if (running.Policy.RegistrationAttempted) DrivePolicy.Unregister(root);
                SqliteMetadataStore.Delete(options.StateFile);
            }
            throw;
        }
    }

    private async Task WatchChangesAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            do
            {
                await CheckProtectedAsync(false, stop.Token).ConfigureAwait(false);
                if (protectionError != null) return;
            } while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stop.Cancel();
        bool closed = false;
        try
        {
            // A blocked path probe owns no backend handles and must not hold up shutdown.
            try { await problems.Pending.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (TimeoutException) { }
            if (changeReader != null)
                try { await changeReader.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                catch (Exception) { /* A failed poll must not leave a Cloud Files connection behind. */ }
            await shutdown.Value.ConfigureAwait(false);
            closed = true;
        }
        finally
        {
            try
            {
                SqliteMetadataStore.ReleasePool(Options.StateFile);
                if (closed && protectionError == null && changeReader is { IsCompletedSuccessfully: true } &&
                    Volatile.Read(ref checks) == 0)
                    await Task.Run(() => IndexRecovery.Save(Options, Backend.RemoteKey)).ConfigureAwait(false);
            }
            finally
            {
                singleton.Dispose();
                stop.Dispose();
            }
        }
    }
}
