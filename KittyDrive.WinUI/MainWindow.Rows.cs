using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Control;
using KittyDrive.Sync;
using KittyDrive.Sync.Host;
using KittyDrive.Sync.Safety;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static KittyDrive.WinUI.Words;

namespace KittyDrive.WinUI;

public sealed partial class MainWindow
{
    private static (FontIcon Icon, TextBlock Title, TextBlock? Detail) Row(StackPanel list, string glyph, string text, string? detail = null, FrameworkElement? end = null,
        string? color = null, string? hint = null)
    {
        var resources = Application.Current.Resources;
        if (list.Children.Count != 0)
            list.Children.Add(new Border { Height = 1, Background = (Brush)resources["DividerStrokeColorDefaultBrush"] });
        var row = new Grid { ColumnSpacing = 15, Padding = new Thickness(0, 13, 0, 13), MinHeight = 57 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var icon = new FontIcon { Glyph = glyph, Style = (Style)resources["Lead"] };
        if (color != null) icon.Foreground = (Brush)resources[color];
        row.Children.Add(icon);
        var body = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(body, 1);
        var title = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis };
        body.Children.Add(title);
        ToolTipService.SetToolTip(title, hint ?? text);
        TextBlock? subtitle = null;
        if (!string.IsNullOrEmpty(detail))
            body.Children.Add(subtitle = new TextBlock { Text = detail, Style = (Style)resources["Muted"], TextTrimming = TextTrimming.CharacterEllipsis });
        row.Children.Add(body);
        if (end != null)
        {
            Grid.SetColumn(end, 2);
            row.Children.Add(end);
        }
        list.Children.Add(row);
        return (icon, title, subtitle);
    }

    private void RenderProtection(DriveSession? live, bool force)
    {
        var drive = model.Profile;
        var issue = ProblemFor(live);
        var pending = model.Companions.Select(f => f.Session).Prepend(live).OfType<DriveSession>()
            .SelectMany(owner => owner.Policy.DisplayWaiting.Select(item => (owner, item))).ToArray();
        var omissions = model.Companions.Select(f => f.Session).Prepend(live).OfType<DriveSession>()
            .Where(s => s.Backend is KittyDrive.Sync.DriveBackend { OmittedCount: > 0 })
            .Select(s => (s.Options.Label, Server: (KittyDrive.Sync.DriveBackend)s.Backend))
            .Select(x => (x.Label, Count: x.Server.OmittedCount, Folders: string.Join(" · ", x.Server.AffectedFolders))).ToArray();
        var roots = model.Companions.Select(f => f.Session).Prepend(live).OfType<DriveSession>()
            .Select(s => (s.Options.Folder, Issues: s.DisplayProblems)).ToArray();
        var loading = roots.Any(s => s.Issues.Loading);
        var conflicts = roots.SelectMany(s => s.Issues.Conflicts.Select(c => c with { Path = Path.Combine(s.Folder, c.Path) })).ToArray();
        var failed = roots.SelectMany(s => s.Issues.Failed.Select(c => c with { Path = Path.Combine(s.Folder, c.Path) })).ToArray();
        AuditFiles.IsEnabled = ProtectFiles.IsEnabled = live != null;
        RenderRecoveryUsage();
        var stopped = live == null ? [] : model.Companions.Where(f => f.Session == null).ToArray();
        var key = string.Join('|', pending.Select(pair => pair.owner.Options.Folder + pair.item.Key + pair.item.Protected)) + string.Join('|', conflicts.Select(item => item.Path))
            + string.Join('|', failed.Select(item => item.Path + item.Time)) + issue + loading + (live != null) + string.Join("|", omissions)
            + string.Join('|', model.IndexProblems.Select(p => p.Root)) + string.Join('|', stopped.Select(f => f.Root));
        if (!force && previousSafety == key) return;
        previousSafety = key;
        PendingRows.Children.Clear();
        ProblemRows.Children.Clear();
        foreach (var (owner, item) in pending)
        {
            var reviewButton = new Button { Content = T("Review"), Style = (Style)Application.Current.Resources["Touch"] };
            reviewButton.IsEnabled = !item.Protected;
            reviewButton.Click += async (_, _) => await ApproveAsync(item, owner);
            Row(PendingRows, item.Overwrites ? "\uE7BA" : item.Renames ? "\uE8AC" : "\uE74D", T(item.Overwrites ? "BulkWrites" : item.Renames ? "BulkMoves" : item.OnServer ? "RemoteDelete" : "LocalDelete", item.Paths.Count),
                (model.Companions.Count == 0 ? "" : owner.Options.Folder + " · ") +
                (item.Protected ? T("Protected") + " " : "") + string.Join("  ·  ", item.Paths.Take(2)), reviewButton, "StatusAmber");
        }
        if (pending.Length == 0)
            Row(PendingRows, "\uE73E", T(live == null ? drive == null ? "StartFirst" : "Paused" : "NothingPending"), color: "StatusGreen");
        foreach (var problem in model.IndexProblems)
        {
            var check = new Button { Content = T("CheckIndex"), Style = (Style)Application.Current.Resources["Touch"] };
            check.Click += async (_, _) => await RepairIndexAsync(problem);
            Row(ProblemRows, "\uE7BA", T("IndexProblem"), problem.Root, check, "StatusAmber", problem.Root);
        }
        foreach (var folder in stopped.Where(f => !model.IndexProblems.Any(p => p.Root == f.Root)))
        {
            var retry = new Button { Content = T("Resume"), Style = (Style)Application.Current.Resources["Touch"] };
            retry.Click += async (_, _) => await StartConnectionsAsync(ct => model.ResumeCompanionAsync(folder, ct));
            Row(ProblemRows, "\uE7BA", T("FolderStopped"), folder.Root, retry, "StatusAmber", folder.Root);
        }
        foreach (var item in omissions)
            Row(ProblemRows, "\uE7BA", T("InvalidNames", item.Count), item.Label + " · " + item.Folders, color: "StatusAmber");
        foreach (var file in conflicts) Row(ProblemRows, "\uE8C8", file.Path, T("Conflict"), color: "StatusAmber");
        foreach (var file in failed) Row(ProblemRows, "\uE7BA", file.Path, T("PendingItem"), color: "StatusAmber");
        if (issue != null) Row(ProblemRows, "\uE7BA", T(issue), color: "StatusAmber");
        if (loading) Row(ProblemRows, "\uE895", T("Checking"));
        if (ProblemRows.Children.Count == 0) Row(ProblemRows, "\uE73E", T("NoIssues"), color: "StatusGreen");
        RulesText.Text = T("Rules") + (drive == null ? "" : "\n\n" + T(drive.DeleteThreshold <= 1 ? "DeleteStrict" : "DeleteThreshold")
            + (drive.Exclusions.Length > 0 ? "\n\n" + string.Join("\n", drive.Exclusions) : ""));
    }

    private int legacyRequest;
    private async void RefreshLegacy(object sender, RoutedEventArgs e) => await LoadLegacyAsync();

    private async Task LoadLegacyAsync()
    {
        int request = ++legacyRequest;
        try
        {
            var drives = await Task.Run(() => DriveSettingsFile.ResolveDrives(DriveSettingsFile.Load())
                .Where(d => d.HasRemote).ToArray());
            if (request != legacyRequest || closing) return;
            LegacySection.Visibility = Show(drives.Length > 0);
            LegacyRows.Children.Clear();
            foreach (var entry in drives)
            {
                var path = entry.SyncRoot.Value;
                var status = await ServiceControl.GetStatusAsync(path, TimeSpan.FromSeconds(2));
                if (request != legacyRequest || closing) return;
                var state = status?.State.ToString() ?? (ServiceControl.IsRunning(path) ? "Error" : "Stopped");
                Row(LegacyRows, "\uE753", entry.DisplayName, path + "\n" + (status == null
                    ? T("Legacy" + state) : T("LegacyCounts", T("Legacy" + state), status.ItemsTracked, status.ProblemsReported)));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or TimeoutException or OperationCanceledException or System.Text.Json.JsonException or InvalidDataException)
        {
            if (request != legacyRequest || closing) return;
            LegacySection.Visibility = Visibility.Visible;
            Row(LegacyRows, "\uE7BA", T("LegacyError"), color: "StatusAmber");
        }
    }

    private int accountRequest;
    private string? displayedAccount;
    private CloudCapacity? accountSpace;
    private string quotaMessage = "Checking";

    private void RefreshAccount(object sender, RoutedEventArgs e) => ReadAccountSpace();

    private async void ReadAccountSpace()
    {
        if (test || model.Google.Account is not { } account || closing) return;
        int request = ++accountRequest;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        AccountUsage.Text = T("Checking");
        try
        {
            var result = await model.Google.ReadCapacityAsync(timeout.Token);
            if (request != accountRequest || account != model.Google.Account || closing) return;
            accountSpace = result;
        }
        catch (Exception ex)
        {
            if (request != accountRequest || account != model.Google.Account || closing) return;
            accountSpace = null;
            quotaMessage = ex is DriveException error ? error.Code : "Unavailable";
        }
        ShowAccountSpace();
    }

    private void ShowAccountSpace()
    {
        AccountMeter.Visibility = Show(accountSpace?.Ratio != null);
        AccountUsage.Text = accountSpace is not { } space ? T(quotaMessage)
            : space.Ratio is { } ratio ? T("Used", Bytes(space.Used), Bytes(space.Total!.Value), ratio)
                + "    ·    " + T("Left", Bytes(space.Remaining!.Value))
            : T("UsedOnly", Bytes(space.Used));
        if (accountSpace?.Ratio is { } fraction) motion.Meter(AccountMeter, fraction * 100, false);
    }

    private void RenderSetup()
    {
        var drive = model.Profile;
        var account = model.Google.Account;
        LinkedSection.Visibility = Show(drive != null);
        if (drive != null) UpdateCounts();
        AddFolderBar.Visibility = Show(drive?.Demo == true);
        AddDriveButton.Visibility = AddFolderBar.Visibility;
        AddDriveButton.IsEnabled = AddFolderButton.IsEnabled = model.Session != null && operation == null;
        DriveHint.Text = T(drive?.Demo == true ? "DriveHint" : "DriveLocation");
        FolderHint.Text = T(model.Session == null ? "ResumeFolders" : "FolderHint");
        GoogleCard.Visibility = Visibility.Visible;
        SetupSection.Visibility = Show(drive == null);
        if (drive != null)
        {
            LinkedTitle.Text = drive.Demo ? T("Demo") : drive.Label;
            LinkedPath.Text = drive.Root;
            LinkedNote.Text = drive.Demo ? T(model.UsePreviewQuota ? "PreviewInfo" : "LinkedLab") : account == null ? T("ReconnectDrive") : drive.Label + "  ·  " + account.Address;
            PeerButton.Content = T(drive.Demo ? "OpenLab" : "OpenCloud");
        }
        AccountStorage.Visibility = Show(account != null && drive == null);
        if (displayedAccount != account?.Id)
        {
            displayedAccount = account?.Id;
            accountSpace = null;
            accountRequest++;
            quotaMessage = "Checking";
            AccountMeter.Value = 0;
        }
        if (account != null && drive == null && page == 2)
        {
            ShowAccountSpace();
            if (!test && accountSpace == null && quotaMessage == "Checking")
            {
                quotaMessage = "Working";
                ReadAccountSpace();
            }
        }
        AccountTitle.Text = account == null ? "Google Drive" : account.Address;
        AccountDetail.Text = account == null ? T(model.Google.Configured ? "ClientReady" : "ClientMissing")
            : T(account.Writable ? "WriteGranted" : "ReadGranted");
        LogoutButton.Visibility = Show(account != null);
        ClientButton.Visibility = ManualClient.Visibility = Show(account == null);
        GoogleButton.Visibility = Show(drive?.Demo != false && account == null);
        AuthorizeButton.Visibility = Show(drive?.Demo != true);
        LoginChoices.Visibility = Show(model.Google.Configured && (drive?.Demo == true ? account == null : model.Session == null));
        AuthorizeButton.Content = T(account?.Writable == true ? "Reauthorize" : "SignInWrite");
        PermissionNote.Visibility = Show(model.Google.Configured && drive == null);
        InspectButton.IsEnabled = operation == null && account != null && !string.IsNullOrWhiteSpace(CloudBox.Text)
            && !string.IsNullOrWhiteSpace(PathBox.Text);
    }

    private void RenderPlan(Review data)
    {
        var plan = data.Plan;
        PreviewCard.Visibility = Visibility.Visible;
        PreviewTitle.Text = T("Preview", data.Profile.Label);
        PreviewStats.Text = T("PlanCounts", plan.Count(IntakeKind.Match), plan.Count(IntakeKind.Online),
            plan.Count(IntakeKind.Upload), Bytes(plan.UploadBytes), plan.Count(IntakeKind.Skip));
        int issues = plan.Count(IntakeKind.Blocked) + plan.Count(IntakeKind.Conflict);
        var remaining = data.Capacity?.Remaining;
        var warnings = new List<string>();
        if (plan.AudioLimitReached) warnings.Add(T("AudioLimit"));
        if (issues > 0) warnings.Add(T("PlanProblem", issues));
        if (remaining < plan.UploadBytes) warnings.Add(T("QuotaTooSmall"));
        if (plan.ReadOnly || model.Google.Account?.Writable != true) warnings.Add(T("NeedWrite"));
        AttachButton.IsEnabled = warnings.Count == 0;
        if (plan.OmittedCount > 0) warnings.Add(T("InvalidNames", plan.OmittedCount));
        var message = string.Join("\n", warnings);
        PreviewProblems.Text = message;
        PreviewProblems.Visibility = Show(message != "");
    }

    private async Task<bool> ConfirmAsync(string title, string text, string? action = null, IEnumerable<string>? items = null)
    {
        if (dialogOpen || closing) return false;
        dialogOpen = true;
        try
        {
            var stack = new StackPanel { Spacing = 12 };
            stack.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            if (items != null)
            {
                var list = new ListView { ItemsSource = items.ToArray(), SelectionMode = ListViewSelectionMode.None,
                    ItemTemplate = (DataTemplate)Application.Current.Resources["ReviewLine"],
                    MaxHeight = Math.Clamp(Shell.ActualHeight - 370, 120, 320), MaxWidth = 475 };
                stack.Children.Add(list);
            }
            var dialog = new ContentDialog
            {
                XamlRoot = Shell.XamlRoot, RequestedTheme = Shell.ActualTheme,
                Title = title, Content = stack, PrimaryButtonText = action ?? "",
                CloseButtonText = T(action == null ? "Close" : "Cancel"), DefaultButton = ContentDialogButton.Close
            };
            motion.OnDialogLoad(stack);
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally { dialogOpen = false; }
    }

    private async Task ApproveAsync(PendingDeletion item, DriveSession? owner = null)
    {
        if (operation != null || (owner ?? model.Session) is not { } live) return;
        bool Active() => live == model.Session || model.Companions.Any(f => f.Session == live);
        if (!Active()) return;
        RemovalReview? removal = null;
        await RunAsync("ReviewingRemoval", async ct =>
        {
            removal = await Task.Run(() => live.Policy.ReviewAsync(item, ct), ct);
        }, cancelable: true);
        if (removal == null || !Active() || closing) return;
        if (!await ConfirmAsync(T(item.Overwrites ? "BulkWrites" : item.Renames ? "BulkMoves" : item.OnServer ? "RemoteDelete" : "LocalDelete", removal.Paths.Count), live.Options.Folder + "\n" + T(item.Overwrites ? "WriteWarning" : item.Renames ? "MoveWarning" : "DeletionWarning"),
                T("Approve"), removal.Paths)) return;
        if (!Active() || !live.Policy.Approve(removal)) { Report(new DriveException("ReviewExpired")); return; }
        await SyncAsync();
    }
}
