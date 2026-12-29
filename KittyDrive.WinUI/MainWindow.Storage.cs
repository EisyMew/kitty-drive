using KittyDrive.Sync;
using KittyDrive.Sync.Host;
using KittyDrive.Sync.Safety;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using static KittyDrive.WinUI.Words;

namespace KittyDrive.WinUI;

public sealed partial class MainWindow
{
    private static readonly int[] HistoryDays = [30, 90, 180, 365, 0];
    private static readonly long[] ReminderSizes = [0, 1L << 30, 5L << 30, 10L << 30, 20L << 30, 50L << 30, 100L << 30];
    private DateTimeOffset nextRecoveryRead;
    private int usageRequest;
    private RecoveryUsage? recoveryUsage;
    private bool usageFailed;

    private bool RecoveryReminderDue => model.Settings.RecoveryReminderBytes > 0 &&
        recoveryUsage?.StoredBytes >= model.Settings.RecoveryReminderBytes;

    private void SetStorageLabels()
    {
        int age = Math.Max(CleanupAge.SelectedIndex, 0);
        CleanupAge.ItemsSource = HistoryDays.Select(days => days == 0 ? T("AllOldVersions") : T("OlderThan", days)).ToArray();
        CleanupAge.SelectedIndex = age;
        StorageThreshold.ItemsSource = ReminderSizes.Select(size => size == 0 ? T("NoReminder") : Bytes(size)).ToArray();
        StorageThreshold.SelectedIndex = Array.IndexOf(ReminderSizes, model.Settings.RecoveryReminderBytes);
        AutomationProperties.SetName(CleanupAge, T("OldVersions"));
        AutomationProperties.SetName(StorageThreshold, T("StorageReminder"));
        UpdateStorageToggle();
    }

    private void UpdateStorageToggle()
    {
        bool open = StorageControls.Visibility == Visibility.Visible;
        StorageArrow.Glyph = open ? "\uE70E" : "\uE70D";
        AutomationProperties.SetName(ManageRecovery, T("ManageSpace") + " " + T(open ? "FoldClose" : "FoldOpen"));
    }

    private async void ManageRecoveryClick(object sender, RoutedEventArgs e)
    {
        bool show = StorageControls.Visibility != Visibility.Visible;
        StorageControls.Visibility = Show(show);
        UpdateStorageToggle();
        if (show) await ReadRecoveryUsageAsync();
    }

    private void StorageThresholdChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updating || StorageThreshold.SelectedIndex < 0) return;
        var size = ReminderSizes[StorageThreshold.SelectedIndex];
        if (size == model.Settings.RecoveryReminderBytes) return;
        try { model.SetRecoveryReminder(size); }
        catch (Exception ex)
        {
            StorageThreshold.SelectedIndex = Array.IndexOf(ReminderSizes, model.Settings.RecoveryReminderBytes);
            Report(ex);
        }
        Render();
    }

    private async Task ReadRecoveryUsageAsync()
    {
        if (closing) return;
        int request = ++usageRequest;
        nextRecoveryRead = DateTimeOffset.Now.AddMinutes(2);
        var ct = lifetime.Token;
        try
        {
            var usage = await Task.Run(() => model.Recovery.GetUsage(ct), ct);
            if (closing || request != usageRequest) return;
            recoveryUsage = usage;
            usageFailed = false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or InvalidDataException or OverflowException)
        {
            if (closing || request != usageRequest) return;
            usageFailed = true;
            recoveryUsage = null;
        }
        Render();
    }

    private void RenderRecoveryUsage()
    {
        string label = recoveryUsage is { } data
            ? T("RecoveryEstimate", data.TotalCopies, Bytes(data.StoredBytes))
            : T(usageFailed ? "StorageUnavailable" : "CheckingRecovery");
        if (RecoveryReminderDue) label += "  ·  " + T("StorageReminderReached", Bytes(model.Settings.RecoveryReminderBytes));
        if (RecoveryUsageText.Text == label) return;
        RecoveryUsageText.Text = label;
        if (RecoveryReminderDue)
            RecoveryUsageText.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["StatusAmber"];
        else RecoveryUsageText.ClearValue(TextBlock.ForegroundProperty);
    }

    private async void CleanupClick(object sender, RoutedEventArgs e)
    {
        try { await CleanupHistoryAsync(); }
        catch (Exception ex) { Report(ex); }
    }

    private async Task CleanupHistoryAsync()
    {
        if (closing || dialogOpen || operation != null || CleanupAge.SelectedIndex < 0) return;
        var cutoff = DateTime.UtcNow.AddDays(-HistoryDays[CleanupAge.SelectedIndex]);
        var store = model.Recovery;
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (!closing)
        {
            var preview = await RunCleanupStepAsync("CheckingRecovery", ct => store.PreviewCleanup(cutoff, ct, excluded));
            if (preview == null || closing) return;
            bool empty = preview.Candidates.Count == 0 && preview.PendingFiles == 0;
            if (excluded.Count > 0)
            {
                string reason = T("CleanupBlocked");
                if (preview.SkippedPathCount > 0) reason += "\n" + T("CleanupSkipped", preview.SkippedPathCount);
                if (preview.SkippedPathCount > preview.SkippedPaths.Count) reason += " " + T("FirstPaths", preview.SkippedPaths.Count);
                if (preview.SkippedPendingFiles > 0) reason += "\n" + T("CleanupSkippedPending", preview.SkippedPendingFiles);
                if (empty) reason += "\n\n" + T("NothingToClean");
                if (!await ConfirmAsync(T("CleanupStopped"), reason, empty ? null : T("PreviewRemaining"),
                        preview.SkippedPaths.Count == 0 ? null : preview.SkippedPaths)) return;
            }
            if (empty)
            {
                await ConfirmAsync(T("OldVersions"), T("NothingToClean"));
                return;
            }
            if (!await ConfirmCleanupAsync(preview)) return;

            string? blocked = null;
            var result = await RunCleanupStepAsync("CleanupWorking", ct =>
            {
                try { return store.ApplyCleanup(preview, ct); }
                catch (DriveException ex) when (RecoveryStore.BlockedDigest(ex) is { } digest && !excluded.Contains(digest))
                {
                    // Never narrow an approved batch. Start over with a fresh list.
                    blocked = digest;
                    return null;
                }
            });
            if (blocked != null)
            {
                excluded.Add(blocked);
                continue;
            }
            await ReadRecoveryUsageAsync();
            if (result == null || closing) return;
            string message = T("CleanupDone", result.RemovedCopies, Bytes(result.ReclaimedBytes));
            if (result.PendingFiles > 0) message += "\n" + T("CleanupLeft", result.PendingFiles);
            await ConfirmAsync(T("OldVersions"), message);
            return;
        }
    }

    private async Task<TValue?> RunCleanupStepAsync<TValue>(string title, Func<CancellationToken, TValue?> action)
        where TValue : class
    {
        TValue? result = null;
        await RunAsync(title, async ct =>
        {
            try { result = await Task.Run(() => action(ct), ct); }
            catch (Exception ex) when (ex is IOException and not DriveException or UnauthorizedAccessException
                or Microsoft.Data.Sqlite.SqliteException or InvalidDataException or OverflowException)
            {
                throw new DriveException("CleanupUnavailable", ex);
            }
        }, cancelable: true);
        return result;
    }

    private Task<bool> ConfirmCleanupAsync(RecoveryCleanupPlan preview)
    {
        string detail = T("RecoveryUsage", preview.TotalCopies, Bytes(preview.StoredBytes)) + "\n" +
            T("CleanupSummary", preview.Candidates.Count, Bytes(preview.ReclaimableBytes));
        if (preview.EligibleCopies > preview.Candidates.Count)
            detail += "\n" + T("CleanupMore", preview.EligibleCopies);
        if (preview.PendingFiles != 0) detail += "\n" + T("CleanupPending", preview.PendingFiles);
        detail += "\n\n" + T("CleanupConfirm");
        var paths = preview.Candidates.Select(c =>
            $"{Path.GetFileName(c.Original)}  ·  {c.Utc.ToLocalTime():G}  ·  {Bytes(c.Size)}\n{c.Original}");
        return ConfirmAsync(T("CleanupTitle"), detail, T("CleanupApply"),
            preview.Candidates.Count == 0 ? null : paths);
    }

    private async Task RepairIndexAsync(IndexProblem problem)
    {
        if (closing || dialogOpen || operation != null) return;
        IndexRepair? repair = null;
        await RunAsync("CheckingIndex", async ct =>
            repair = await Task.Run(() => model.PreviewIndexRepairAsync(problem, ct), ct), cancelable: true);
        if (repair == null || !await ConfirmAsync(T("RestoreIndex"), T("IndexConfirm", repair.Root), T("RestoreIndex"))) return;
        string? archive = null;
        await RunAsync("RepairingIndex", async ct =>
            archive = await Task.Run(() => model.RestoreIndexAsync(repair, ct), ct));
        if (archive == null || !await ConfirmAsync(T("IndexRestored"), T("IndexRestoredInfo", archive), T("Resume"))) return;
        if (model.Session == null) await StartConnectionsAsync(model.ResumeAsync);
        else if (model.Companions.FirstOrDefault(f => f.Root == problem.Root) is { } folder)
            await StartConnectionsAsync(ct => model.ResumeCompanionAsync(folder, ct));
    }
}
