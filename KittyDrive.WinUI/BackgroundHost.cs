using System.Diagnostics;
using System.Globalization;
using System.Resources;
using System.Security.Principal;
using KittyDrive.Sync;
using KittyDrive.Sync.Host;
using KittyDrive.Sync.Safety;
using KittyDrive.WinUI.Desktop;
using Microsoft.UI.Dispatching;
using Windows.Storage.Provider;

namespace KittyDrive.WinUI;

// Background launches skip XAML entirely. A process handoff never shares the
// SQLite writer, watcher, tray icon or Cloud Files connection with another owner.
internal static class BackgroundHost
{
    [STAThread]
    public static void Main(string[] args)
    {
        var index = Array.IndexOf(args, "--after");
        if (index >= 0 && index + 1 < args.Length && int.TryParse(args[index + 1], out var id))
        {
            try
            {
                using var parent = Process.GetProcessById(id);
                if (parent.ProcessName == Process.GetCurrentProcess().ProcessName && id != Environment.ProcessId)
                    parent.WaitForExit();
            }
            catch (ArgumentException) { }
        }
        if (!args.Contains("--background")) { XamlGeneratedProgram.XamlGeneratedMain(); return; }
        WinRT.ComWrappersSupport.InitializeComWrappers();
        try { Run(); }
        catch { StartAfterExit("--foreground"); }
    }

    internal static bool StartAfterExit(string mode)
    {
        try
        {
            using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false,
                ArgumentList = { mode, "--after", Environment.ProcessId.ToString() }
            });
            return child != null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }

    private static void Run()
    {
        var key = @"Local\KittyDrive." + WindowsIdentity.GetCurrent().User?.Value;
        using var instance = new Mutex(false, key, out var first);
        if (!first) return;
        using var wake = new EventWaitHandle(false, EventResetMode.AutoReset, key + ".Show");
        var model = new Workspace(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KittyDrive"));
        if (!model.NoticeAccepted || !model.Settings.ToTray) { StartAfterExit("--foreground"); return; }
        var culture = model.Settings.Language == "system" ? CultureInfo.CurrentUICulture : CultureInfo.GetCultureInfo(model.Settings.Language);
        var resources = new ResourceManager("KittyDrive.WinUI.Strings", typeof(BackgroundHost).Assembly);
        string T(string name) => resources.GetString(name, culture.TwoLetterISOLanguageName == "zh"
            ? CultureInfo.GetCultureInfo("zh-Hans") : culture) ?? name;
        model.Translate = T;
        var controller = DispatcherQueueController.CreateOnCurrentThread();
        var queue = controller.DispatcherQueue;
        SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(queue));
        using var stop = new CancellationTokenSource();
        bool resumeOnLaunch = model.Profile is { Paused: false };
        bool busy = resumeOnLaunch, closing = false, readingSpace = false, failed = false;
        TrayAction? pending = null;
        var next = DateTimeOffset.MinValue;
        CloudCapacity? space = null;
        Action<TrayAction>? dispatch = null;
        void Command(TrayAction action) => queue.TryEnqueue(() => dispatch?.Invoke(action));
        using var tray = new TrayIcon(0, Command, T);
        if (!tray.Active) { StartAfterExit("--foreground"); return; }
        using var explorer = new ExplorerStatus(() => Command(TrayAction.Show));
        // Explorer can ask for any root as soon as COM registration succeeds.
        // Publish the local snapshots before starting the asynchronous reconnect.
        Refresh();
        busy = false;
        explorer.Register();
        var watch = ThreadPool.RegisterWaitForSingleObject(wake, (_, _) => Command(TrayAction.Show), null, Timeout.Infinite, false);
        var timer = queue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(2);
        timer.Tick += (_, _) => Refresh();
        timer.Start();

        async Task Capacity(DriveSession live)
        {
            readingSpace = true;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                var value = model.UsePreviewQuota && model.Profile is { } preview
                    ? model.Google.Account?.Id == preview.AccountId ? await model.Google.ReadCapacityAsync(timeout.Token) : null
                    : await live.Backend.CapacityAsync(timeout.Token);
                if (model.Session == live) space = value;
            }
            catch
            {
                if (model.Session == live) space = null;
                next = DateTimeOffset.Now.AddSeconds(30);
            }
            finally { readingSpace = false; }
        }
        void Refresh()
        {
            if (closing) return;
            if (model.Session is { } live && !readingSpace && !busy && DateTimeOffset.Now >= next)
            {
                next = DateTimeOffset.Now.AddMinutes(2);
                _ = Capacity(live);
            }
            string Bytes(long n)
            {
                double value = n;
                int i = 0;
                while (value >= 1024 && i < 5) { value /= 1024; i++; }
                return value.ToString("0.##", culture) + " " + new[] { "B", "KB", "MB", "GB", "TB", "PB" }[i];
            }
            string detail = space is { Total: > 0 } q ? string.Format(culture,
                T(model.UsePreviewQuota ? "ExplorerPreviewQuota" : "ExplorerQuota"),
                Bytes(q.Used), Bytes(q.Total.Value), Bytes(q.Remaining!.Value)) : "";
            string primary = "NotConnected";
            ExplorerSnapshot Snapshot(string root, DriveSession? session, bool primaryRoot)
            {
                var a = session?.DisplayActivity;
                var (state, label) = session == null
                    ? failed ? (StorageProviderState.Error, "NeedsHelp") :
                        busy ? (StorageProviderState.Syncing, "Starting") : (StorageProviderState.Paused, "Paused")
                    : session.Policy.DisplayWaiting.Count > 0 ? (StorageProviderState.Warning, "ReviewNeeded")
                    : !session.Engine.IsOnline ? (StorageProviderState.Offline, "Offline")
                    : session.HasSyncErrors || session.CheckError != null || a!.Failing + a.Conflicts > 0 ? (StorageProviderState.Error, "NeedsHelp")
                    : DashboardStatus.IsSyncing(a) || a.Looking || busy ? (StorageProviderState.Syncing, "Syncing")
                    : (StorageProviderState.InSync, "Ready");
                if (root == model.Profile?.Root) primary = label;
                var id = DrivePolicy.ShellId(root);
                return primaryRoot ? new(id, state, T(label), T("Show"), space, detail)
                    : ExplorerSnapshot.LocalFolder(id, state, T(label), T("Show"));
            }
            var snapshots = new List<ExplorerSnapshot>();
            if (model.Profile != null) snapshots.Add(Snapshot(model.Profile.Root, model.Session, true));
            foreach (var folder in model.Companions) snapshots.Add(Snapshot(folder.Root, folder.Session, false));
            explorer.Update(snapshots.ToArray());
            var overall = DashboardStatus.Overall(primary, model.Companions);
            tray.Update(T(overall), detail, model.Profile != null, model.Session != null, busy);
        }
        async void Execute(TrayAction action, bool onLaunch = false)
        {
            if (closing) return;
            if (busy)
            {
                if (action is TrayAction.Show or TrayAction.Settings or TrayAction.Exit) pending = action;
                return;
            }
            busy = true;
            try
            {
                if (action is TrayAction.Show or TrayAction.Settings or TrayAction.Exit)
                {
                    if (action != TrayAction.Exit && !StartAfterExit(action == TrayAction.Settings ? "--settings" : "--foreground")) return;
                    closing = true;
                    timer.Stop();
                    stop.Cancel();
                    await Task.Run(async () => await model.DisposeAsync());
                    return;
                }
                if (action == TrayAction.Folder && model.Profile != null)
                    Process.Start(new ProcessStartInfo(model.Profile.Root) { UseShellExecute = true })?.Dispose();
                if (action == TrayAction.Sync)
                    foreach (var s in model.Companions.Select(f => f.Session).Prepend(model.Session).OfType<DriveSession>())
                        await Task.Run(() => s.CheckNowAsync(stop.Token));
                if (action == TrayAction.Pause)
                {
                    failed = false;
                    if (onLaunch) await Task.Run(() => model.ResumeOnLaunchAsync(stop.Token));
                    else if (model.Session == null) await Task.Run(() => model.ResumeAsync(stop.Token));
                    else await Task.Run(model.PauseAsync);
                }
            }
            catch { failed = true; }
            finally
            {
                busy = false;
                if (closing) queue.EnqueueEventLoopExit();
                else
                {
                    Refresh();
                    if (pending is { } request) { pending = null; Command(request); }
                }
            }
        }
        dispatch = action => Execute(action);
        if (resumeOnLaunch) queue.TryEnqueue(() => Execute(TrayAction.Pause, onLaunch: true));
        queue.RunEventLoop();
        watch.Unregister(null);
    }
}
