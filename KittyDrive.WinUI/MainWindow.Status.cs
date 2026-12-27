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
    private async Task SampleAsync(bool refresh = false)
    {
        if (sampling || closing || operation != null && !refresh) return;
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
            transfers = await live.Engine.GetTransfersAsync(lifetime.Token);
            if (model.Session != live) return;
            var bytes = live.Backend.BytesFetched;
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
            quota = null;
            nextQuota = DateTimeOffset.Now.AddSeconds(30);
            problem = ex switch
            {
                DriveException d => d.Code,
                HttpRequestException => "Offline",
                OperationCanceledException or TimeoutException => "Timeout",
                _ => "DriveRequest"
            };
            if (manual) Report(ex);
        }
        Render();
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
        var activity = live?.Engine.Activity ?? SyncActivity.None;
        bool pending = live?.Policy.Waiting.Length > 0;
        bool busy = operation != null;
        bool working = live != null && (activity.Busy || activity.Looking || busy);
        var status = drive == null ? "Welcome"
            : live == null ? busy ? "Starting" : "Paused"
            : pending ? "ReviewNeeded"
            : issue == "RenewGrant" ? "NeedsHelp"
            : !live.Engine.IsOnline || issue == "Offline" ? "Offline"
            : activity.Conflicts + activity.Failing > 0 || issue != null ? "NeedsHelp"
            : activity.Busy || activity.Unsent ? "Syncing"
            : working ? "Checking" : "Ready";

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

        var providerState = status switch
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
                providerState, currentLabel, T("Show"), quota, storage);
            var snapshots = new List<ExplorerSnapshot> { main };
            var titles = new List<string>();
            foreach (var folder in model.Companions)
            {
                var root = folder.Root;
                var extra = folder.Session;
                var work = extra?.Engine.Activity ?? SyncActivity.None;
                var reviewPending = extra?.Policy.Waiting.Length > 0;
                var error = extra?.CheckError != null || extra?.HasSyncErrors == true || work.Failing + work.Conflicts > 0;
                var (state, label) = extra == null
                    ? live == null ? (StorageProviderState.Paused, "Paused") : (StorageProviderState.Error, "NeedsHelp")
                    : reviewPending ? (StorageProviderState.Warning, "ReviewNeeded")
                    : error ? (StorageProviderState.Error, "NeedsHelp")
                    : !extra.Engine.IsOnline ? (StorageProviderState.Offline, "Offline")
                    : work.Busy || work.Unsent || work.Looking ? (StorageProviderState.Syncing, "Syncing")
                    : (StorageProviderState.InSync, "Ready");
                snapshots.Add(main with { RootId = DrivePolicy.ShellId(root), State = state, Label = T(label) });
                titles.Add(root + "  ·  " + T(label));
                pending |= reviewPending || error;
            }
            explorer.Update(snapshots.ToArray());
            if (page == 2 || force) RenderFolders(titles);
        }
        tray?.Update(drive == null ? T("NotConnected") : currentLabel, SpaceFree.Text, drive != null, live != null, busy);
        bool skippedNames = live?.Backend is KittyDrive.Sync.DriveBackend { OmittedCount: > 0 } ||
            model.Companions.Any(f => f.Session?.Backend is KittyDrive.Sync.DriveBackend { OmittedCount: > 0 });
        SafetyTab.InfoBadge = skippedNames || pending || issue != null || activity.Conflicts + activity.Failing > 0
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

    private void RenderTransfers(bool force)
    {
        string key = page + "/" + string.Join("|", transfers.Active.Concat(transfers.Recent).Select(t => $"{t.Id}:{t.State}:{t.Bytes}"));
        var upload = transfers.Active.Where(t => t.Kind == TransferKind.Upload).Sum(t => t.Speed ?? 0);
        TransferTitle.Text = transfers.Active.Count == 0 ? T("History") : T("Active", transfers.Active.Count);
        TransferDetail.Text = T("Speeds", Bytes(upload), Bytes(downloadSpeed));
        if (!force && lastRender == key) return;
        lastRender = key;
        StackPanel panel = page == 0 ? RecentRows : TransferRows;
        panel.Children.Clear();
        foreach (var item in transfers.Active.Concat(transfers.Recent).Take(page == 0 ? 4 : 150))
        {
            bool up = item.Kind == TransferKind.Upload;
            string description = T(item.State switch
            {
                TransferState.Waiting => "PendingItem",
                TransferState.Failed => "Failed",
                TransferState.Active => up ? "Uploading" : "Downloading",
                _ => up ? "Uploaded" : "Downloaded"
            });
            string amount = item.Bytes is { } count && item.State == TransferState.Active
                ? $"{Bytes(count)} / {Bytes(item.Size)}" : Bytes(item.Size);
            Row(panel, up ? "\uE898" : "\uE896", item.Name, $"{description}  ·  {amount}",
                new TextBlock { Text = item.Time.LocalDateTime.ToString("t", Culture), Style = (Style)Application.Current.Resources["Muted"], VerticalAlignment = VerticalAlignment.Center },
                item.State == TransferState.Failed ? "StatusAmber" : up ? "StatusBlue" : "StatusGreen", item.Path);
        }
        if (panel.Children.Count == 0)
            Row(panel, "\uE8B1", T("NoActivity"), T(model.Profile == null ? "StartFirst" : "NoActivityText"));
    }
}
