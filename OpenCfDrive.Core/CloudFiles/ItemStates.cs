using Windows.Storage;
using Windows.Storage.Provider;

namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// One state Explorer shows for a file: the text of the custom state column and
/// the stock icon shown in the Status column.
/// </summary>
/// <param name="Failure">A sync step failed for the file.</param>
internal sealed record ItemState(string Value, string IconResource, bool Failure = false)
{
    public static ItemState WaitingToUpload { get; } =
        new("Waiting to upload", StockIcon("shell32.dll", 238));

    /// <summary>It waits too, but for a program to let go of it.</summary>
    public static ItemState OpenElsewhere { get; } =
        new("Open in another program", StockIcon("shell32.dll", 238));

    public static ItemState ConflictCopy { get; } =
        new("Conflict copy", StockIcon("imageres.dll", 79));

    public static ItemState CouldNotSync(string reason) =>
        new(reason, StockIcon("imageres.dll", 89), Failure: true);

    /// <summary>A Windows icon, in the "path,index" form the shell takes.</summary>
    private static string StockIcon(string module, int index) =>
        Path.Combine(Environment.SystemDirectory, module) + "," + index;
}

/// <summary>How a state is written to the shell; replaced in tests.</summary>
internal interface IItemStateWriter
{
    /// <summary>Sets <paramref name="state"/>, or clears it when null.</summary>
    Task ApplyAsync(string localPath, ItemState? state, CancellationToken cancellationToken);
}

/// <summary>
/// The per-file states Explorer shows in its Status column. Requests are
/// applied on a background task, so a sync step (which must not wait on the
/// shell) only records what the file's state should be; requests made while
/// it writes are merged per path, so a burst for one file is written once.
/// A conflict copy is told by its name (<see cref="ConflictCopies"/>) and is
/// shown as one until it is renamed or deleted, across restarts too. A state
/// that cannot be applied is logged once per path; it never fails a sync step.
/// The files marked as not synced are counted too, for the app's icon.
/// </summary>
public sealed class ItemStates : IDisposable
{
    private readonly IItemStateWriter _writer;
    private readonly Action<string>? _log;

    private readonly object _gate = new();
    // Read the latest value at dispatch, never a snapshot of the entire backlog.
    // At most one worker may touch a given path, even if a clear arrives mid-write.
    private sealed class RequestEntry(ItemState? state)
    {
        internal ItemState? State = state;
        internal LinkedListNode<string>? Node;
        internal bool Dirty;
        internal bool FirstWait;
        internal TaskCompletionSource? Written;
    }
    private readonly Dictionary<string, RequestEntry> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _ready = new();
    private readonly LinkedList<string> _urgent = new();
    private readonly LinkedList<string> _edits = new();
    // Bounded history only for duplicate notifications from placeholder conversion.
    // Ordinary clears (including files moved in under an old name) always go through.
    private HashSet<string> _cleared = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _previous = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _reportedFailures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Failure> _failing = new(StringComparer.OrdinalIgnoreCase);
    private long _failures;
    private int _knownFailures;
    internal int KnownFailures => Volatile.Read(ref _knownFailures);
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private readonly bool _paceHints;
    private long _deferFirstUntil;
    private bool _bulkSending;
    private long _nextBulkHint;

    // File properties set by Explorer change the NTFS change stamp. Never
    // write them into a file while using that stamp to validate a multi-block
    // copy. Hold only this path; unrelated markers keep moving. In the rare
    // case where its property write has already started, wait for just that
    // write, with a bound and the same cancellation token as the transfer.
    private readonly LinkedList<string> _deferred = new();
    private readonly Dictionary<string, int> _reading = new(StringComparer.OrdinalIgnoreCase);

    internal async ValueTask<IDisposable?> BeginReadAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Task? active = null;
        lock (_gate)
        {
            if (_disposed || !_paceHints) return null;
            _reading[path] = _reading.GetValueOrDefault(path) + 1;
            if (_pending.TryGetValue(path, out var entry))
            {
                if (entry.Node == null)
                    active = (entry.Written ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                else if (entry.Node.List != _deferred)
                {
                    _signal.Wait(0);
                    entry.Node.List!.Remove(entry.Node);
                    _deferred.AddLast(entry.Node);
                }
            }
        }

        try
        {
            if (active != null)
            {
                // A cold Explorer property write can exceed 500 ms. Give
                // just that write time to finish before opening the source.
                // There is no file handle or worker thread held by this wait.
                try { await active.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false); }
                catch (TimeoutException) { } // validation still rejects any overlapping change
            }
            return new Reading(this, path);
        }
        catch { EndRead(path); throw; }
    }

    private sealed class Reading(ItemStates owner, string path) : IDisposable
    {
        private ItemStates? current = owner;
        public void Dispose() => Interlocked.Exchange(ref current, null)?.EndRead(path);
    }

    private void EndRead(string path)
    {
        lock (_gate)
        {
            if (--_reading[path] != 0) return;
            _reading.Remove(path);
            if (!_pending.TryGetValue(path, out var entry) || entry.Node?.List != _deferred) return;
            _deferred.Remove(entry.Node);
            Enqueue(path, entry);
        }
    }

    // A long video can leave a gap of many seconds between conversions.
    // Do not spend that whole time writing status properties for thousands
    // of files which may finish before Explorer next looks at them.
    internal void BulkSending(bool active)
    {
        lock (_gate)
        {
            _bulkSending = active && _paceHints;
            _nextBulkHint = 0;
        }
    }
    private TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _disposed;

    /// <param name="log">Told each state shown, and what could not be.</param>
    /// <param name="listing">Called with a folder before the shell lists it, to find a file in it; what it gives is disposed once that is over.</param>
    public ItemStates(Action<string>? log = null, Func<string, IDisposable?>? listing = null, ISyncPolicy? policy = null)
        : this(new ShellItemStateWriter(listing: listing, policy: policy), log, policy == null ? 1 : 2, paceHints: policy != null)
    {
    }

    internal ItemStates(IItemStateWriter writer, Action<string>? log = null, int workers = 1, bool paceHints = false)
    {
        _writer = writer;
        _paceHints = paceHints;
        _log = log;
        _idle.SetResult(); // nothing to apply yet
        _worker = Task.WhenAll(Enumerable.Range(0, workers).Select(_ => Task.Run(RunAsync)));
    }

    /// <summary>The file has a local change that the server does not have yet.</summary>
    public void WaitingToUpload(string localPath)
    {
        // A conflict copy says more; an edit to it does not make it an
        // ordinary upload.
        Set(localPath, IsConflictCopy(localPath) ? ItemState.ConflictCopy : ItemState.WaitingToUpload);
    }

    // Only initial discovery can nominate a first wait. A normal requeue (even
    // of the same path) must clear a previously published or failed state.
    internal void FirstWait(string path) =>
        Set(path, IsConflictCopy(path) ? ItemState.ConflictCopy : ItemState.WaitingToUpload, firstWait: true);

    // A folder conversion is followed by the normal StepAsync clear. Only
    // retire a speculative hint here. Published states and edits still go
    // through the normal clear, including its pending-change checks.
    internal void ConvertedNewFolder(string path) =>
        Set(path, null, converted: true, firstOnly: true);

    internal void ConvertedNewFile(string path) =>
        Set(path, IsConflictCopy(path) ? ItemState.ConflictCopy : null, converted: true);

    /// <summary>The file has a local change, and another program holds it open: it is sent once that is closed.</summary>
    public void OpenElsewhere(string localPath) => Set(localPath, ItemState.OpenElsewhere);

    /// <summary>The file was kept as a conflict copy of a server version.</summary>
    public void ConflictCopy(string localPath) => Set(localPath, ItemState.ConflictCopy);

    /// <summary>A sync step failed for the file; <paramref name="reason"/> is shown as the state.</summary>
    /// <param name="problem">What went wrong, for the app's list (see <see cref="NotSynced"/>); the reason when not given.</param>
    public void CouldNotSync(string localPath, string reason, string? problem = null) =>
        Set(localPath, ItemState.CouldNotSync(reason), problem ?? reason);

    /// <summary>
    /// The file reached the server, or has nothing to send: no state is shown
    /// for it, but a conflict copy stays one until it is renamed or deleted
    /// (its rename clears it under the new name).
    /// </summary>
    public void Clear(string localPath) => Set(localPath, IsConflictCopy(localPath) ? ItemState.ConflictCopy : null);
    internal void ClearEcho(string localPath) =>
        Set(localPath, IsConflictCopy(localPath) ? ItemState.ConflictCopy : null, echo: true);

    private static bool IsConflictCopy(string localPath) => ConflictCopies.IsConflictCopy(Path.GetFileName(localPath));

    /// <summary>Raised when a file is marked as not synced, or no longer is.</summary>
    public event Action? FailingChanged;

    /// <summary>
    /// The files marked as not synced that are still there: one deleted or
    /// renamed since is no longer counted (a rename is a change, sent anew).
    /// </summary>
    public int Failing
    {
        get
        {
            ForgetGone(default);
            return KnownFailures;
        }
    }

    /// <summary>A file marked as not synced: what went wrong, and when.</summary>
    public sealed record FailingItem(string LocalPath, string Problem, DateTimeOffset Time);

    /// <summary>The files <see cref="Failing"/> counts, newest first: at most <paramref name="most"/>.</summary>
    public IReadOnlyList<FailingItem> NotSynced(int most, CancellationToken ct = default)
    {
        ForgetGone(ct);
        lock (_gate)
        {
            return _failing
                .OrderByDescending(pair => pair.Value.Order)
                .Take(most)
                .Select(pair => new FailingItem(pair.Key, pair.Value.Problem, pair.Value.Time))
                .ToList();
        }
    }

    // File probes may block. Never hold the state writer's lock across them.
    // Only retire the same failure we probed, never a concurrent replacement.
    private void ForgetGone(CancellationToken ct)
    {
        if (KnownFailures == 0) return;
        KeyValuePair<string, Failure>[] recorded;
        lock (_gate) recorded = _failing.ToArray();
        foreach (var (path, failure) in recorded)
        {
            ct.ThrowIfCancellationRequested();
            if (File.Exists(path) || Directory.Exists(path)) continue;
            lock (_gate)
            {
                if (!ReferenceEquals(_failing.GetValueOrDefault(path), failure)) continue;
                _failing.Remove(path);
                Volatile.Write(ref _knownFailures, _failing.Count);
            }
        }
    }

    private sealed record Failure(string Problem, DateTimeOffset Time, long Order);

    private void Set(string localPath, ItemState? state, string? problem = null, bool echo = false,
        bool firstWait = false, bool converted = false, bool firstOnly = false)
    {
        if (_disposed || string.IsNullOrEmpty(localPath))
        {
            return;
        }

        bool changed;
        lock (_gate)
        {
            // During rapid initial conversion the waiting writer can chase the
            // uploader and publish a hint just as the same file finishes. Defer
            // speculative first hints until a quiet gap. Never defer errors,
            // clears or subsequent edits, and don't start a timer while idle.
            if ((converted || firstWait) && _paceHints)
            {
                long now = Environment.TickCount64;
                // Coalesce the very first burst too, before workers can
                // flood a newly opened Explorer view with individual hints.
                // A lone file gets at most 120 ms of extra delay.
                if (_ready.Count > 256 || (_ready.Count > 0 && _deferFirstUntil - now > 120))
                    _deferFirstUntil = now + 1500;
                else if (firstWait && _ready.Count == 0 && now >= _deferFirstUntil)
                    _deferFirstUntil = now + 120;
            }
            // The ordinary file has just become a new, in-sync placeholder.
            // Cancel an unpublished first hint and its clear as a pair. A
            // worker may have claimed a permit without dequeuing a path yet.
            if (converted && state == null && _pending.TryGetValue(localPath, out var waiting) &&
                waiting.FirstWait && waiting.Node != null && waiting.State == ItemState.WaitingToUpload)
            {
                if (waiting.Node.List != _deferred) _signal.Wait(0);
                waiting.Node.List!.Remove(waiting.Node);
                _pending.Remove(localPath);
                RememberClear(localPath);
                if (_pending.Count == 0) _idle.TrySetResult();
                return;
            }
            if (firstOnly) return;
            if (echo && state == null && (_cleared.Contains(localPath) || _previous.Contains(localPath))) return;
            _cleared.Remove(localPath);
            _previous.Remove(localPath);
            if (state is { Failure: true })
            {
                // A file that fails again says why this time.
                changed = !_failing.ContainsKey(localPath);
                _failing[localPath] = new Failure(problem ?? state.Value, DateTimeOffset.UtcNow, ++_failures);
            }
            else
            {
                changed = _failing.Remove(localPath);
            }
            if (changed) Volatile.Write(ref _knownFailures, _failing.Count);
            if (_idle.Task.IsCompleted)
                _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_pending.TryGetValue(localPath, out var entry))
            {
                _pending.Add(localPath, entry = new(state) { FirstWait = firstWait && !changed && !_reportedFailures.Contains(localPath) });
                Enqueue(localPath, entry);
            }
            else if (entry.State != state)
            {
                entry.FirstWait = false;
                entry.State = state;
                if (entry.Node == null) entry.Dirty = true;
                else if (entry.Node.List != _deferred)
                {
                    var queue = QueueFor(entry);
                    if (entry.Node.List != queue)
                    {
                        entry.Node.List!.Remove(entry.Node);
                        queue.AddLast(entry.Node);
                    }
                }
            }
        }
        if (changed) FailingChanged?.Invoke();
    }

    // FIFO within a priority so an older clear is never starved by newer clears.
    private LinkedList<string> QueueFor(RequestEntry entry) =>
        entry.State != ItemState.WaitingToUpload ? _urgent : entry.FirstWait ? _ready : _edits;

    private void Enqueue(string path, RequestEntry entry)
    {
        var queue = _reading.ContainsKey(path) ? _deferred : QueueFor(entry);
        entry.Node = queue.AddLast(path);
        if (queue != _deferred) _signal.Release();
    }

    private void RememberClear(string path)
    {
        if (_cleared.Count >= 16384)
        {
            _previous.Clear();
            (_previous, _cleared) = (_cleared, _previous);
        }
        _cleared.Add(path);
    }

    private async Task RunAsync()
    {
        try
        {
            while (true)
            {
                await _signal.WaitAsync(_stop.Token).ConfigureAwait(false);
                string? localPath = null;
                ItemState? state = null;
                RequestEntry? entry = null;
                bool pace = false;
                lock (_gate)
                {
                    var queue = _urgent.Count != 0 ? _urgent : _edits.Count != 0 ? _edits : _ready;
                    // The last hint can be retired between WaitAsync and this lock.
                    if (queue.Count == 0) continue;
                    long now = Environment.TickCount64;
                    bool bulkHint = _bulkSending && queue == _ready && _ready.Count > 256;
                    if (queue == _ready && (now < _deferFirstUntil || (bulkHint && now < _nextBulkHint)))
                        _signal.Release();
                    else
                    {
                        if (bulkHint) _nextBulkHint = now + 200;
                        localPath = queue.First!.Value;
                        queue.RemoveFirst();
                        entry = _pending[localPath];
                        entry.Node = null;
                        entry.FirstWait = false;
                        state = entry.State;
                        pace = _paceHints && queue == _ready && _ready.Count > 256;
                    }
                }
                if (entry == null || localPath == null)
                {
                    await Task.Delay(20, _stop.Token).ConfigureAwait(false);
                    continue;
                }
                try
                {
                    await _writer.ApplyAsync(localPath, state, _stop.Token).ConfigureAwait(false);
                    _log?.Invoke(state is null
                        ? $"Cleared Explorer state for '{localPath}'."
                        : $"Explorer state for '{localPath}': {state.Value}.");
                    lock (_gate)
                    {
                        _reportedFailures.Remove(localPath);
                        if (state == null && !entry.Dirty) RememberClear(localPath);
                    }
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    bool first;
                    lock (_gate) first = _reportedFailures.Add(localPath);
                    if (first) _log?.Invoke($"Could not show the sync state of '{localPath}': {ex.Message}");
                }

                lock (_gate)
                {
                    entry.Written?.TrySetResult();
                    entry.Written = null;
                    if (entry.Dirty)
                    {
                        entry.Dirty = false;
                        Enqueue(localPath, entry);
                    }
                    else _pending.Remove(localPath);
                    if (_pending.Count == 0) _idle.TrySetResult();
                }
                // Yield between bulk cosmetic hints only. The next dispatch
                // rechecks priority and takes the latest value for the path.
                if (pace) await Task.Delay(20, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Disposal.
        }
        finally
        {
            _idle.TrySetResult();
        }
    }

    /// <summary>The number of paths with a state still to apply, one entry per path.</summary>
    internal int PendingCount
    {
        get
        {
            lock (_gate)
            {
                return _ready.Count + _urgent.Count + _edits.Count + _deferred.Count;
            }
        }
    }

    /// <summary>Waits until everything recorded so far has been applied; for tests.</summary>
    internal async Task WhenIdleAsync(TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (true)
        {
            Task idle;
            lock (_gate)
            {
                idle = _idle.Task;
            }

            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException("The item states were not applied in time.");
            }

            var finished = await Task.WhenAny(idle, Task.Delay(remaining)).ConfigureAwait(false);
            if (finished == idle)
            {
                return;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stop.Cancel();
        try
        {
            _worker.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // Best effort: a writer that ignores cancellation must not hang shutdown.
        }
    }
}

/// <summary>
/// Writes a state through the Cloud Files item-property API, and tells
/// Explorer of it, as Microsoft's CloudMirror sample does: the API raises no
/// change Explorer sees, so a state cleared just after it had looked at the
/// item stayed on show until a refresh (seen on a new, empty folder).
/// </summary>
/// <param name="itemChanged">Told the item's path once its state is written (default <see cref="ShellNotify.ItemChanged"/>).</param>
/// <param name="listing">See <see cref="ItemStates"/>: the shell lists the folder an item is in to find it, as a program would.</param>
internal sealed class ShellItemStateWriter(Action<string>? itemChanged = null, Func<string, IDisposable?>? listing = null, ISyncPolicy? policy = null) : IItemStateWriter
{
    private readonly Action<string> _itemChanged = itemChanged ?? ShellNotify.ItemChanged;

    public async Task ApplyAsync(string localPath, ItemState? state, CancellationToken cancellationToken)
    {
        // Renamed, deleted or freed between recording and applying.
        if (!File.Exists(localPath) && !Directory.Exists(localPath))
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();

        using var listed = Path.GetDirectoryName(localPath) is { } folder ? listing?.Invoke(folder) : null;
        IStorageItem item = File.Exists(localPath)
            ? await StorageFile.GetFileFromPathAsync(localPath)
            : await StorageFolder.GetFolderFromPathAsync(localPath);

        IEnumerable<StorageProviderItemProperty> properties = state is null
            ? []
            :
            [
                new StorageProviderItemProperty
                {
                    Id = SyncRootRegistrar.StatePropertyId,
                    Value = policy?.FormatItemState(state.Value, state.Failure) ?? state.Value,
                    IconResource = state.IconResource,
                },
            ];

        await StorageProviderItemProperties.SetAsync(item, properties);
        _itemChanged(localPath);
    }
}
