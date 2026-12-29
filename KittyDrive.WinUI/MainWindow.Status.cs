using KittyDrive.Sync;
using KittyDrive.Sync.Host;
using KittyDrive.Sync.Safety;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OpenCfDrive.Core.Control;
using static KittyDrive.WinUI.Words;
using Windows.Storage.Provider;
using KittyDrive.WinUI.Desktop;

namespace KittyDrive.WinUI;

public sealed partial class MainWindow
{
    private long currentTransfers, sendingSteps, waitingSteps;
    private OpenCfDrive.Core.CloudFiles.UploadProgress uploadBatch;
    private double uploadSpeed;
    private DriveSession[] sampledRoots = [];

    private async Task SampleAsync(bool refresh = false)
    {
        if (sampling || closing || operation != null && !refresh && !monitoringTransfers) return;
        if (motion.Runs == false) motion.Reset();
        sampling = true;
        try
        {
            var live = model.Session;
            if (live == null) return;
            var now = DateTimeOffset.Now;
            if (refresh || now >= nextCount)
            {
                nextCount = now.AddSeconds(12);
                tracked = await Task.Run(() => live.Tracked);
            }
            if (model.Session != live) return;
            var roots = model.Companions.Select(f => f.Session).Prepend(live).OfType<DriveSession>().ToArray();
            var token = lifetime.Token;
            var snapshot = await Task.Run(async () =>
            {
                var lists = await Task.WhenAll(roots.Select(async s =>
                    (s.Options.Label, await s.Engine.GetTransfersAsync(token))));
                return (Rows: TransferDashboard.Merge(lists),
                    Count: lists.Sum(s => (long)s.Item2.Active.Count),
                    Speed: lists.Sum(s => s.Item2.Active.Where(t => t.Kind == TransferKind.Upload).Sum(t => t.Speed ?? 0)));
            }, token);
            if (closing || model.Session != live || !roots.SequenceEqual(
                model.Companions.Select(f => f.Session).Prepend(live).OfType<DriveSession>())) return;
            transfers = snapshot.Rows;
            currentTransfers = snapshot.Count;
            uploadSpeed = snapshot.Speed;
            var states = roots.Select(s => s.DisplayActivity).ToArray();
            var batches = roots.Select(s => s.Engine.Uploads).ToArray();
            uploadBatch = new(batches.Sum(b => b.Files), batches.Sum(b => b.TotalFiles),
                batches.Sum(b => b.Bytes), batches.Sum(b => b.TotalBytes));
            sendingSteps = states.Sum(a => (long)a.Sending);
            waitingSteps = states.Sum(a => (long)a.Waiting);
            if (!roots.SequenceEqual(sampledRoots)) previousPoll = default;
            sampledRoots = roots;
            var bytes = roots.Sum(s => s.Backend.BytesFetched);
            var interval = TimeSpan.FromMilliseconds(monitoringTransfers || currentTransfers > 0 || sendingSteps > 0 ? 400 : 950);
            if (poll.Interval != interval) poll.Interval = interval;
            downloadSpeed = previousPoll == default ? 0 : Math.Max(0, bytes - lastBytes) / Math.Max(.05, (now - previousPoll).TotalSeconds);
            previousPoll = now;
            lastBytes = bytes;
            lastSync = live.LastCheck ?? lastSync;
            Render();
            if (refresh || now >= nextQuota)
            {
                nextQuota = now.AddMinutes(2);
                if (refresh) await ReadCapacityAsync(live, true);
                else _ = ReadCapacityAsync(live, false);
            }
        }
        catch (Exception ex) { if (refresh && !closing) Report(ex); }
        finally { sampling = false; }
    }

    private int quotaRequest;
    private async Task ReadCapacityAsync(DriveSession live, bool manual)
    {
        int request = ++quotaRequest;
        using var time = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        time.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            CloudCapacity? capacity;
            if (model.UsePreviewQuota && model.Profile is { } preview)
            {
                if (model.Google.Account?.Id != preview.AccountId) throw new DriveException("WrongAccount");
                capacity = await model.Google.ReadCapacityAsync(time.Token);
            }
            else capacity = await Task.Run(() => live.Backend.CapacityAsync(time.Token));
            if (model.Session != live || closing || request != quotaRequest) return;
            bool first = quota == null;
            quota = capacity;
            if (first) motion.Meter(SpaceBar, (quota?.Ratio ?? 0) * 100, true);
            problem = null;
        }
        catch (Exception ex)
        {
            if (model.Session != live || closing || request != quotaRequest) return;
            CapacityFailed(ex, manual);
        }
        Render();
    }

    private void CapacityFailed(Exception ex, bool manual)
    {
        quota = null;
        nextQuota = DateTimeOffset.Now.AddSeconds(30);
        // A lab account preview is optional. Report its failure only in the
        // capacity card. The local session still reports its own sync errors.
        if (model.Profile is { Demo: true }) return;
        problem = ex switch
        {
            DriveException d => d.Code,
            HttpRequestException => "Offline",
            OperationCanceledException or TimeoutException => "Timeout",
            _ => "DriveRequest"
        };
        if (manual) Report(ex);
    }

    private string? ProblemFor(DriveSession? live)
    {
        if (live == null) return null;
        if (live.CheckError == "SignIn" || problem == "SignIn") return "RenewGrant";
        return live.CheckError ?? problem ?? (live.HasSyncErrors ? "SyncWarning" : null);
    }

    private void Render(bool force = false)
    {
        if (updating || closing) return;
        var drive = model.Profile;
        var live = model.Session;
        var issue = ProblemFor(live);
        var activity = live?.DisplayActivity ?? SyncActivity.None;
        bool pending = live?.Policy.DisplayWaiting.Count > 0;
        bool busy = operation != null;
        bool working = live != null && (activity.Busy || activity.Looking || busy);
        var primaryStatus = drive == null ? "Welcome"
            : live == null ? busy ? "Starting" : model.IndexProblems.Any(p => p.Root == drive.Root) ? "NeedsHelp" : "Paused"
            : pending ? "ReviewNeeded"
            : issue == "RenewGrant" ? "NeedsHelp"
            : !live.Engine.IsOnline || issue == "Offline" ? "Offline"
            : activity.Conflicts + activity.Failing > 0 || issue != null ? "NeedsHelp"
            : DashboardStatus.IsSyncing(activity) ? "Syncing"
            : working ? "Checking" : "Ready";
        var status = DashboardStatus.Overall(primaryStatus, model.Companions);

        TitleText.Text = T(headings[page]);
        if (!busy) TopNote.Text = drive != null && lastSync is { } time ? T("Checked", time.LocalDateTime) : "";
        currentLabel = T(status);
        if (force || status != lastBadge)
        {
            StatusTitle.Text = currentLabel;
            if (loaded && status != lastBadge)
            {
                if (!BusyPose(lastBadge) && !BusyPose(status))
                {
                    motion.Enter(StatusTitle);
                    motion.Pop(RoundBadge);
                }
            }
            lastBadge = status;
        }
        bool warning = status is "NeedsHelp" or "ReviewNeeded" or "Offline";
        if (!BusyPose(status))
        {
            RoundBadge.Background = new SolidColorBrush(warning ? Windows.UI.Color.FromArgb(255, 209, 118, 15)
                : status == "Paused" ? Windows.UI.Color.FromArgb(255, 54, 117, 224) : Windows.UI.Color.FromArgb(255, 14, 165, 113));
            RoundIcon.Glyph = warning ? "\uE7BA" : status == "Paused" ? "\uE769" : "\uE73E";
        }
        RefreshMascot();
        motion.Spin(SyncIcon, working && page == 0);

        StatusKicker.Text = drive == null ? T("OnDemand") : drive.Demo ? T("Demo") : "Google Drive";
        StatusIcon.Glyph = drive?.Demo == true ? "\uE7F8" : "\uE753";
        StatusText.Text = drive == null ? T("WelcomeText") : status switch
        {
            "Offline" => T("OfflineHelp"), "Paused" => T("PausedHelp"),
            "NeedsHelp" when model.IndexProblems.Count > 0 => T("IndexFailed"),
            "NeedsHelp" when issue != null => T(issue),
            "NeedsHelp" or "ReviewNeeded" => T("OpenProtection"),
            _ => T("DriveDetails", drive.Demo ? "Kitty Drive" : drive.Label, tracked)
        };
        GettingStarted.Visibility = WelcomeActions.Visibility = Show(drive == null);
        RunningActions.Visibility = DriveOverview.Visibility = Show(drive != null);
        SyncButton.IsEnabled = RefreshActivity.IsEnabled = live != null && !busy;
        PauseButton.IsEnabled = drive != null && !busy;
        PauseIcon.Glyph = live == null ? "\uE768" : "\uE769";
        PauseLabel.Text = T(live == null ? "Resume" : "Pause");
        ReloadSpace.IsEnabled = live != null && !busy;
        SpaceHeading.Text = T(model.UsePreviewQuota ? "PreviewLabel" : drive?.Demo == true ? "LabQuota" : "GoogleQuota");
        SpaceBar.Visibility = Show(quota?.Ratio != null);
        if (quota?.Ratio is { } ratio)
        {
            if (Math.Abs(SpaceBar.Value - ratio * 100) > .001 && !meterPlaying)
                AnimateSpace(ratio);
            SpaceDetail.Text = T("Used", Bytes(quota.Used), Bytes(quota.Total!.Value), ratio);
            SpaceFree.Text = T("Left", Bytes(quota.Remaining!.Value));
        }
        else
        {
            SpaceDetail.Text = quota == null ? T("Unavailable") : T("UsedOnly", Bytes(quota.Used));
            SpaceFree.Text = quota == null ? "" : T("NoLimit");
        }

        var providerState = primaryStatus switch
        {
            "Paused" => StorageProviderState.Paused, "Offline" => StorageProviderState.Offline,
            "ReviewNeeded" => StorageProviderState.Warning, "NeedsHelp" => StorageProviderState.Error,
            "Ready" => StorageProviderState.InSync, _ => StorageProviderState.Syncing
        };
        // Explorer sizes the flyout to its longest label. Leave the detailed breakdown in the app.
        var storage = quota is { Total: > 0 } space
            ? T(model.UsePreviewQuota ? "ExplorerPreviewQuota" : "ExplorerQuota",
                Bytes(space.Used), Bytes(space.Total.Value), Bytes(space.Remaining!.Value))
            : SpaceDetail.Text;
        if (drive == null) explorer.Update();
        else
        {
            var main = new ExplorerSnapshot(DrivePolicy.ShellId(drive.Root),
                providerState, T(primaryStatus), T("Show"), quota, storage);
            var snapshots = new List<ExplorerSnapshot> { main };
            var titles = new List<string>();
            foreach (var folder in model.Companions)
            {
                var root = folder.Root;
                var extra = folder.Session;
                var work = extra?.DisplayActivity ?? SyncActivity.None;
                var reviewPending = extra?.Policy.DisplayWaiting.Count > 0;
                var error = extra?.CheckError != null || extra?.HasSyncErrors == true || work.Failing + work.Conflicts > 0;
                var (state, label) = extra == null
                    ? live == null ? (StorageProviderState.Paused, "Paused") : (StorageProviderState.Error, "NeedsHelp")
                    : reviewPending ? (StorageProviderState.Warning, "ReviewNeeded")
                    : error ? (StorageProviderState.Error, "NeedsHelp")
                    : !extra.Engine.IsOnline ? (StorageProviderState.Offline, "Offline")
                    : DashboardStatus.IsSyncing(work) || work.Looking ? (StorageProviderState.Syncing, "Syncing")
                    : (StorageProviderState.InSync, "Ready");
                snapshots.Add(ExplorerSnapshot.LocalFolder(DrivePolicy.ShellId(root), state, T(label), main.ActionLabel));
                var reason = extra?.CheckError is "ForeignRoot" or "ProviderMarker" or "RootCheckFailed"
                    ? T(extra.CheckError) : T(label);
                titles.Add(root + "  ·  " + reason);
                pending |= reviewPending || error;
            }
            explorer.Update(snapshots.ToArray());
            if (page == 2 || force) RenderFolders(titles);
        }
        tray?.Update(drive == null ? T("NotConnected") : currentLabel, SpaceFree.Text, drive != null, live != null, busy);
        bool skippedNames = live?.Backend is KittyDrive.Sync.DriveBackend { OmittedCount: > 0 } ||
            model.Companions.Any(f => f.Session?.Backend is KittyDrive.Sync.DriveBackend { OmittedCount: > 0 });
        SafetyTab.InfoBadge = skippedNames || status == "ReviewNeeded" || model.IndexProblems.Count > 0 ||
            (live != null && model.Companions.Any(f => f.Session == null)) ||
            RecoveryReminderDue || issue != null || activity.Conflicts + activity.Failing > 0
            ? SafetyTab.InfoBadge ?? new InfoBadge() : null;
        if (force)
        {
            GuideRows.Children.Clear();
            Row(GuideRows, "\uE753", T("OnlineOnly"), T("OnlineHelp"), color: "StatusBlue");
            Row(GuideRows, "\uE930", T("Local"), T("LocalHelp"), color: "StatusGreen");
            Row(GuideRows, "\uE840", T("Pinned"), T("PinHelp"), color: "StatusGreen");
        }
        if (page == 0 || page == 1) RenderTransfers(force);
        if (page == 3) RenderProtection(live, force);
        if (page == 2 || force) RenderSetup();
    }

    private bool meterPlaying;
    private async void AnimateSpace(double ratio)
    {
        meterPlaying = true;
        motion.Meter(SpaceBar, ratio * 100, false);
        await Task.Delay(580);
        meterPlaying = false;
    }

    private sealed record TransferView(FontIcon Icon, TextBlock Title, TextBlock Detail, TextBlock Time, Transfer Item);
    private readonly List<TransferView> homeRows = [], activityRows = [];

    private void RenderTransfers(bool force)
    {
        var count = transfers.Active.Count == 0 ? 0 : Math.Max(currentTransfers, transfers.Active.Count);
        var title = count == 0 ? null : T("Active", count);
        var summary = model.Session != null && (sendingSteps > 0 || waitingSteps > 0)
            ? T("TransferWork", sendingSteps, waitingSteps) : null;
        TransferTitle.Text = title != null && summary != null ? $"{title}  ·  {summary}" : title ?? summary ?? T("History");
        var hasBatch = model.Session != null && uploadBatch.TotalFiles > 0;
        HomeBatch.Visibility = ActivityBatch.Visibility = Show(hasBatch);
        HomeBatch.Text = ActivityBatch.Text = hasBatch
            ? T("UploadBatch", uploadBatch.Files, uploadBatch.TotalFiles, Bytes(uploadBatch.Bytes), Bytes(uploadBatch.TotalBytes))
            : "";
        RecentHeading.Text = title ?? T("Recent");
        TransferDetail.Text = T("Speeds", Bytes(count > 0 ? uploadSpeed : 0), Bytes(downloadSpeed));
        var panel = page == 0 ? RecentRows : TransferRows;
        var views = page == 0 ? homeRows : activityRows;
        int i = 0;
        foreach (var item in transfers.Active.Concat(transfers.Recent).Take(page == 0 ? 4 : TransferLog.Capacity))
        {
            int index = i++;
            if (!force && index < views.Count && views[index].Item == item) continue;
            bool up = item.Kind == TransferKind.Upload;
            string description = T(item.State switch
            {
                TransferState.Waiting => "PendingItem",
                TransferState.Failed => "Failed",
                TransferState.Active => up ? "Uploading" : "Downloading",
                _ => up ? "Uploaded" : "Downloaded"
            });
            string amount = item.Bytes is { } transferred && item.State == TransferState.Active
                ? $"{Bytes(transferred)} / {Bytes(item.Size)}" : Bytes(item.Size);
            var glyph = up ? "\uE898" : "\uE896";
            var color = item.State == TransferState.Failed ? "StatusAmber" : up ? "StatusBlue" : "StatusGreen";
            var detail = $"{description}  ·  {amount}";
            if (page == 1 && item.Folder.Length > 0) detail += "  ·  " + item.Folder;
            var time = item.Time.LocalDateTime.ToString("t", Culture);
            if (index == views.Count)
            {
                if (index == 0) panel.Children.Clear();
                var end = new TextBlock { Text = time, Style = (Style)Application.Current.Resources["Muted"], VerticalAlignment = VerticalAlignment.Center };
                var row = Row(panel, glyph, item.Name, detail, end, color, item.Path);
                views.Add(new(row.Icon, row.Title, row.Detail!, end, item));
                continue;
            }
            var view = views[index];
            if (view.Item.Path != item.Path)
            {
                view.Title.Text = item.Name;
                ToolTipService.SetToolTip(view.Title, item.Path);
            }
            if (view.Item.Kind != item.Kind || view.Item.State != item.State)
            {
                view.Icon.Glyph = glyph;
                view.Icon.Foreground = (Brush)Application.Current.Resources[color];
            }
            if (view.Detail.Text != detail) view.Detail.Text = detail;
            if (view.Time.Text != time) view.Time.Text = time;
            views[index] = view with { Item = item };
        }
        while (views.Count > i)
        {
            views.RemoveAt(views.Count - 1);
            panel.Children.RemoveAt(panel.Children.Count - 1);
            if (views.Count > 0) panel.Children.RemoveAt(panel.Children.Count - 1);
        }
        if (i == 0 && (force || panel.Children.Count == 0))
        {
            panel.Children.Clear();
            Row(panel, "\uE8B1", T("NoActivity"), T(model.Profile == null ? "StartFirst" : "NoActivityText"));
        }
    }
}
