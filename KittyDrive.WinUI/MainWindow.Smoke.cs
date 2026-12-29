#if DEBUG
using OpenCfDrive.Core.Control;
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using KittyDrive.Sync.Host;
using KittyDrive.Sync.Safety;
using KittyDrive.WinUI.Desktop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using static KittyDrive.WinUI.Words;

namespace KittyDrive.WinUI;

public sealed partial class MainWindow
{
    private void TraceTest(string line) => File.AppendAllText(Path.Combine(model.Home, "test.log"), line + Environment.NewLine);

    internal async void CheckWindow()
    {
        static void Check(bool value, string label)
        {
            if (!value) throw new InvalidOperationException(label);
        }
        async Task Settled(Button button)
        {
            var section = sections[button];
            for (int i = 0; section.Running != null && i < 75; ++i) await Task.Delay(20);
            Check(section.Running == null, $"Transition timeout for {section.Key} at {section.Rotation.Angle} degrees");
            section.Body.UpdateLayout();
        }
        try
        {
            for (int i = 0; i < 100 && (!loaded || Shell.ActualWidth == 0); i++) await Task.Delay(100);
            await Task.Delay(500);
            TraceTest("Loaded " + Shell.ActualWidth + "x" + Shell.ActualHeight + " system animations=" + motion.Allowed);
            var neutral = Texts.GetResourceSet(CultureInfo.InvariantCulture, true, false)!;
            var zh = Texts.GetResourceSet(CultureInfo.GetCultureInfo("zh-Hans"), true, false)!;
            foreach (System.Collections.DictionaryEntry entry in neutral)
            {
                var other = zh.GetString((string)entry.Key);
                Check(!string.IsNullOrWhiteSpace(other), "Missing " + entry.Key);
                Check(System.Text.CompositeFormat.Parse((string)entry.Value!).MinimumArgumentCount ==
                      System.Text.CompositeFormat.Parse(other!).MinimumArgumentCount, "Parameters " + entry.Key);
            }
            Check(Texts.GetString("Settings", CultureInfo.GetCultureInfo("fr-FR")) == "Settings", "Fallback");
            Languages.SelectedIndex = 1;
            Themes.SelectedIndex = 1;
            await appearanceTask;
            Navigation.IsPaneOpen = true;
            Check(TitleText.Text == "概览" && (string)HomeTab.Content == "概览", "Overview zh");
            await CheckOnboardingAsync();
            var background = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var waiting = RunAsync("Checking", ct => background.Task.WaitAsync(ct), cancelable: true, monitorTransfers: true);
            await Task.Delay(80);
            Check(CancelAction.Visibility == Visibility.Visible && (string)CancelAction.Content == T("StopWaiting"),
                "Manual sync offers a separate stop-wait action");
            var unblocked = System.Diagnostics.Stopwatch.StartNew();
            CancelClick(this, new RoutedEventArgs());
            await waiting.WaitAsync(TimeSpan.FromSeconds(5));
            Check(PageHost.IsHitTestVisible && Scroller.IsTabStop && operation == null &&
                CancelAction.Visibility == Visibility.Collapsed && !background.Task.IsCompleted, "Stop waiting releases controls");
            TraceTest($"Stop waiting released controls in {unblocked.Elapsed.TotalMilliseconds:F2} ms, background still running");
            background.SetResult();
            await CaptureAsync("welcome");
            Navigation.SelectedItem = DriveTab;
            await CaptureAsync("connection");
            Check(ReviewAll.IsChecked == true && LoginChoices.Visibility == Visibility.Collapsed, "Safe defaults");
            model.Google.ImportDesktop("""{"installed":{"client_id":"sample.apps.googleusercontent.com","client_secret":"test-only"}}""");
            InvalidatePreview();
            Check(LoginChoices.Visibility == Visibility.Visible && !InspectButton.IsEnabled, "Configured, not signed in");
            await CaptureAsync("client-ready");
            Check(GoogleCard.Visibility == Visibility.Visible, "Google card visible");
            Fold(ClientGuide, true);
            await Settled(ClientGuide);
            Fold(Permissions, true);
            await Settled(Permissions);
            Check(ClientGuideBody.ActualHeight > 0 && PermissionsBody.ActualHeight > 0, "Help panels expanded");
            Fold(ClientGuide, false);
            await Task.Delay(80);
            Fold(ClientGuide, true);
            await Settled(ClientGuide);
            Check(ClientGuideBody.ActualHeight > 0 && ClientGuideBody.Clip == null, "Interrupted expansion");
            Fold(ClientGuide, false);
            Fold(Permissions, false);
            // Leave while both sections are still animating.
            Navigation.SelectedItem = SettingsTab;
            foreach (var button in new[] { ClientGuide, Permissions })
            {
                var section = sections[button];
                Check(section.Running == null && section.Rotation.Angle == 0 && section.Body.Clip == null &&
                    section.Body.Visibility == Visibility.Collapsed && !section.Body.IsHitTestVisible,
                    "Navigation interrupted " + section.Key);
            }
            await CaptureAsync("settings");
            Languages.SelectedIndex = 2;
            Themes.SelectedIndex = 2;
            await appearanceTask;
            Check(TitleText.Text == "Settings" && (string)SafetyTab.Content == "Sync protection", "en-US");
            await CaptureAsync("settings-dark");
            Animations.IsOn = false;
            int fadesBefore = completedFades;
            Themes.SelectedIndex = 1;
            Check(WindowSurface.ActualTheme == ElementTheme.Light && Shell.ActualTheme == ElementTheme.Light &&
                  completedFades == fadesBefore, "No theme animation when disabled");
            int count = motion.Started;
            Navigation.SelectedItem = HomeTab;
            Navigation.SelectedItem = ActivityTab;
            Check(count == motion.Started, "Reduced motion");
            Animations.IsOn = true;
            Themes.SelectedIndex = 2;
            Backdrops.SelectedIndex = 0;
            Backdrops.SelectedIndex = 1;
            await appearanceTask;
            Check(WindowSurface.ActualTheme == ElementTheme.Dark && Shell.ActualTheme == ElementTheme.Dark && model.Settings.Backdrop == "mica" &&
                  PreviousFrame.Source == null && ThemeCover.Visibility == Visibility.Collapsed, "Latest appearance wins");
            if (motion.Allowed) Check(completedFades > fadesBefore, "Theme transition");
            Backdrops.SelectedIndex = 2;
            await appearanceTask;
            TraceTest("Theme fade, rapid material changes, cleanup and disabled effects OK");
            Navigation.SelectedItem = SafetyTab;
            if (motion.Allowed) Check(motion.Started > count, "Motion enabled");
            Languages.SelectedIndex = 0;
            Check(Culture.Name == CultureInfo.CurrentUICulture.Name, "Follow system");
            Languages.SelectedIndex = 1;
            Themes.SelectedIndex = 1;
            await appearanceTask;
            Navigation.SelectedItem = HomeTab;
            TraceTest("Strings, themes, motion and navigation OK");
            var persisted = new Workspace(model.Home);
            Check(persisted.Settings.Language == "zh-Hans" && persisted.Settings.Theme == "light", "Persisted");
            await persisted.DisposeAsync();
            if (Environment.GetCommandLineArgs().Contains("--check-tray"))
            {
                var clicked = new TaskCompletionSource<TrayAction>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var trayTest = new TrayIcon(handle, value => clicked.TrySetResult(value));
                TraceTest(trayTest.Active ? "Tray registration OK" : "Tray failed " + trayTest.Diagnostic);
                trayTest.Update("test", "1 GB", true, true, false);
                TraceTest("Tray update active=" + trayTest.Active);
                Check(trayTest.CheckMenuForTest(false), "Native tray menu when connected");
                trayTest.Update("test", "1 GB", true, false, false);
                Check(trayTest.CheckMenuForTest(true), "Native tray menu when paused");
                Check(trayTest.PostClickForTest() &&
                    await clicked.Task.WaitAsync(TimeSpan.FromSeconds(5)) == TrayAction.Show, "Native tray callback");
                TraceTest("Native HMENU captions, states and notification HWND callback OK");
            }
            await StartLabAsync();
            Check(model.Session != null && model.Profile!.Demo && DrivePolicy.Registered(model.Profile.Root), "Lab start");
            string root = model.Profile!.Root;
            var info = new System.Diagnostics.ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root
            };
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
                "$ErrorActionPreference='Stop'; $files=Get-ChildItem -File; $sample=$files | Where-Object Extension -eq '.bin' | Select-Object -First 1; [void][IO.File]::ReadAllBytes($sample.FullName)" })
                info.ArgumentList.Add(arg);
            using var outside = System.Diagnostics.Process.Start(info)!;
            await outside.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Check(outside.ExitCode == 0, "Hydration");
            await SyncAsync();
            await Task.Delay(650);
            await SampleAsync(true);
            Check(model.Session != null && model.Session.Engine.BytesFetched >= 4194304, "Read 4 MiB");
            Check(quota != null && SpaceBar.Value > 0, "Quota");
            Check(explorer.Registered, "COM registration");
            var statusSource = explorer.ActivateForTest(DrivePolicy.ShellId(root));
            var summary = statusSource.GetStatusUI();
            Check(summary.QuotaUI.QuotaTotalInBytes == (ulong)quota!.Total!.Value &&
                summary.QuotaUI.QuotaUsedInBytes == (ulong)quota.Used, "Explorer quota");
            Check(summary.ProviderPrimaryCommand.Label == T("Show"), "Explorer command");
            int changes = 0;
            statusSource.StatusUIChanged += (_, _) => changes++;
            var primary = ((ExplorerStatus.Source)explorer.GetStatusUISource(DrivePolicy.ShellId(root))).Current!;
            var extra = primary with { RootId = DrivePolicy.ShellId(Path.Combine(model.Home, "Second")),
                State = Windows.Storage.Provider.StorageProviderState.Paused, Label = "Second", Space = null };
            explorer.Update(primary, extra);
            var second = explorer.ActivateForTest(extra.RootId);
            Check(second.GetStatusUI().ProviderStateLabel == "Second" && second.GetStatusUI().QuotaUI == null,
                "Separate folder status");
            explorer.Update(extra with { State = Windows.Storage.Provider.StorageProviderState.InSync }, primary);
            Check(second.GetStatusUI().ProviderState == Windows.Storage.Provider.StorageProviderState.InSync &&
                changes == 0 && statusSource.GetStatusUI().QuotaUI != null, "Independent folder status");
            explorer.Update(primary);
            Check(second.GetStatusUI().ProviderState == Windows.Storage.Provider.StorageProviderState.Offline,
                "Removed folder reset");
            try { explorer.GetStatusUISource(extra.RootId); throw new InvalidOperationException("Stale root"); }
            catch (ArgumentException) { }
            TraceTest("Independent Explorer sources, reorder and detach OK");
            TraceTest("COM status source activation and quota OK");
            var companionRoot = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(model.Home)!,
                "Status-" + Guid.NewGuid().ToString("N"))).FullName;
            var review = await model.PreviewFolderAsync(companionRoot, default);
            using (review.Plan) await model.AddFolderAsync(review, default);
            var companion = model.Companions.Single(x => x.Root == companionRoot);
            var companionSession = companion.Session!;
            await companionSession.CheckNowAsync(default);
            Render(true);
            var localSource = explorer.ActivateForTest(DrivePolicy.ShellId(companionRoot));
            Check(localSource.GetStatusUI().QuotaUI == null && statusSource.GetStatusUI().QuotaUI != null,
                "Local companion cannot inherit primary quota");
            var previousQuota = quota;
            CapacityFailed(new System.Net.Http.HttpRequestException(), true);
            Render(true);
            Check(quota == null && SpaceDetail.Text == T("Unavailable") &&
                ProblemFor(model.Session) == null && currentLabel != T("Offline") &&
                statusSource.GetStatusUI().ProviderState != Windows.Storage.Provider.StorageProviderState.Offline &&
                statusSource.GetStatusUI().QuotaUI == null, "Quota failure isolated from lab sync");
            quota = previousQuota;
            Render(true);
            Check(localSource.GetStatusUI().QuotaUI == null && statusSource.GetStatusUI().QuotaUI != null,
                "Primary quota recovery remains scoped");
            TraceTest("Companion quota isolation and lab quota failure recovery OK");
            // Simulate a pending local removal without deleting a real file.
            Check(!companionSession.Policy.CanApplyDeletes(false, ["pending.txt"]), "Hold companion removal");
            Render(true);
            Check(StatusTitle.Text == T("ReviewNeeded") && currentLabel == T("ReviewNeeded"),
                "Overview and tray must include companion review");
            Check(statusSource.GetStatusUI().ProviderStateLabel != T("ReviewNeeded"),
                "Primary Explorer status stays independent");
            Check(companionSession.Policy.CanApplyDeletes(false, []), "Clear companion removal");
            Render(true);
            Check(StatusTitle.Text != T("ReviewNeeded"), "Overview review cleared");
            await model.DetachCompanionAsync(companion);
            TraceTest("Companion review visible on dashboard and tray, primary Explorer status independent OK");
            if (Environment.GetCommandLineArgs().Contains("--motion-preview")) await RecordPreviewAsync();
            await CaptureAsync("drive");
            Navigation.SelectedItem = ActivityTab;
            await CaptureAsync("activity");
            while (sampling) await Task.Delay(20);
            var saved = transfers;
            var savedBatch = uploadBatch;
            sampling = true;
            try
            {
                var examples = Enumerable.Range(0, 50).Select(i => new Transfer(i, i == 1 ? TransferKind.Download : TransferKind.Upload,
                    $"Demo/Music/Track {i}.mp3", 8000000, i < 2 ? TransferState.Active : TransferState.Done,
                    DateTimeOffset.Now, 1200000)).ToArray();
                transfers = new(examples[..2], examples[2..]);
                uploadBatch = new(1560, 12000, 9600000000, 10000000000);
                RenderTransfers(true);
                Check(ActivityBatch.Visibility == Visibility.Visible && ActivityBatch.Text == HomeBatch.Text
                    && ActivityBatch.Text.Contains(Bytes(9600000000)) && ActivityBatch.Text.Contains(12000.ToString("N0")),
                    "Confirmed files and bytes on both dashboards");
                var firstRow = activityRows[0];
                transfers = transfers with { Active = [examples[0] with { Bytes = 4600000 }, examples[1]] };
                RenderTransfers(false);
                Check(activityRows.Count == 50 && ReferenceEquals(firstRow.Detail, activityRows[0].Detail)
                    && firstRow.Detail.Text.Contains(Bytes(4600000)), "Transfer row reuse");
                await CaptureAsync("activity-load");
            }
            finally
            {
                transfers = saved;
                uploadBatch = savedBatch;
                sampling = false;
                RenderTransfers(true);
            }
            Navigation.SelectedItem = SafetyTab;
            await CaptureAsync("protection");
            await CheckReviewInWindowAsync();
            var safety = await Task.Run(() => model.InspectFilesAsync(default));
            Check(safety.Roots > 0 && safety.Checked > 0, "Recovery report");
            var audit = ShowAuditAsync(safety);
            await SelectDialogButtonAsync("Close", "audit");
            Check(!await audit && !dialogOpen, "Audit report dismissed");
            var picker = PickVersionAsync(model.Recovery);
            await SelectDialogButtonAsync("Close");
            Check(await picker == null && !dialogOpen, "History cancelled without a write");
            TraceTest("Integrity report and file history dialog OK");
            Navigation.SelectedItem = DriveTab;
            if (PeerButton.CornerRadius.TopLeft <= 0) throw new InvalidOperationException("Square secondary button");
            await CaptureAsync("drive-info");
            Check(DrivesToggle.Padding.Left >= 8 && FoldersToggle.Padding.Left == DrivesToggle.Padding.Left &&
                FoldersToggle.Padding.Right == FoldersToggle.Padding.Left, "Balanced hover padding");
            Fold(DrivesToggle, false);
            if (motion.Runs)
            {
                var closing = sections[DrivesToggle].Running!;
                Check(closing.Children.Count == 2, "Height and arrow share the transition");
                // Observe the live transition. Pausing and seeking the
                // mixed layout/compositor storyboard for a screenshot can
                // suppress Completed after Resume on some Windows builds.
                var arrow = (Microsoft.UI.Xaml.Media.Animation.DoubleAnimation)closing.Children[1];
                Check(arrow.From == 180 && arrow.To == 0 && arrow.Duration ==
                    ((Microsoft.UI.Xaml.Media.Animation.DoubleAnimation)closing.Children[0]).Duration,
                    "Arrow follows the closing panel");
                await Task.Delay(55);
                await CaptureAsync("arrow-mid", frame: true);
            }
            await Settled(DrivesToggle);
            Check(sections[DrivesToggle].Rotation.Angle == 0 && DrivesBody.Visibility == Visibility.Collapsed && ClientGuideBody.Visibility == Visibility.Collapsed,
                "Sections collapsed");
            Fold(DrivesToggle, true);
            await Settled(DrivesToggle);
            Check(sections[DrivesToggle].Rotation.Angle == 180 && sections[ClientGuide].Rotation.Angle == 0,
                "Section arrow endpoints");
            Navigation.SelectedItem = SettingsTab;
            ProxyChoices.SelectedIndex = 2;
            ProxyAddress.Text = "127.0.0.1:7890";
            await Task.Delay(300);
            ProxyCard.StartBringIntoView();
            await CaptureAsync("proxy");
            Check(ProxyFields.Visibility == Visibility.Visible && TitleText.Text == T("Settings"), "Manual proxy");
            SaveProxy(ProxySave, new RoutedEventArgs());
            Check(model.Settings.Proxy?.Address == "http://127.0.0.1:7890", "Proxy saved");
            ProxyChoices.SelectedIndex = 0;
            SaveProxy(ProxySave, new RoutedEventArgs());
            Navigation.SelectedItem = DriveTab;
            Check(AddDriveButton.Visibility == Visibility.Visible && AddFolderBar.Visibility == Visibility.Visible &&
                DriveHint.Text == T("DriveHint") && FolderHint.Text == T("FolderHint") &&
                DriveCards != FolderCards, "Separate sidebar drives and in-place folders");
            Navigation.SelectedItem = HomeTab;
            Themes.SelectedIndex = 2;
            await appearanceTask;
            await CaptureAsync("drive-dark");
            if (motion.Runs && ArtBox.Visibility == Visibility.Visible)
            {
                RefreshMascot(greet: true);
                Check(motion.Playing(ArtBox), "Mascot greeting");
                var greeting = motion.AnimationFor(ArtBox);
                greeting.Pause();
                greeting.SeekAlignedToLastTick(TimeSpan.FromMilliseconds(410));
                await Task.Delay(100);
                await CaptureAsync("mascot", frame: true);
                greeting.Resume();
                lastBadge = "Checking";
                RefreshMascot();
                var checking = motion.AnimationFor(ArtBox);
                checking.Pause();
                checking.SeekAlignedToLastTick(TimeSpan.FromMilliseconds(900));
                lastBadge = "Syncing";
                RefreshMascot();
                Check(checking == motion.AnimationFor(ArtBox), "Keep sync phase");
                lastBadge = "Ready";
                RefreshMascot();
                var landing = motion.AnimationFor(ArtBox);
                var rise = (Microsoft.UI.Xaml.Media.Animation.DoubleAnimation)landing.Children[0];
                Check(Math.Abs(rise.From.GetValueOrDefault() + 7) < .1 && rise.To == 0, "Land from sync peak");
                await Task.Delay(550);
                Check(!motion.Playing(ArtBox) && !motion.Playing(BusyIcon) && BusyBadge.Opacity == 0, "Landing complete");
            }
            Navigation.SelectedItem = SafetyTab;
            Check(!motion.Playing(ArtBox), "Off-page mascot stopped");
            foreach (int width in new[] { 1200, 1580, 850, 1048 })
            {
                double scale = GetDpiForWindow(handle) / 96.0;
                AppWindow.Resize(new Windows.Graphics.SizeInt32((int)(width * scale), (int)(760 * scale)));
                await CaptureAsync($"safety-{width}");
                double Left(FrameworkElement element) =>
                    element.TransformToVisual(Shell).TransformPoint(new Windows.Foundation.Point()).X;
                Check(Math.Abs(Left(SafetyPage) - Left(PageHeader)) < 2 &&
                    Math.Abs(SafetyPage.ActualWidth - PageHeader.ActualWidth) < 2 &&
                    Left(SafetyPage) + SafetyPage.ActualWidth <= Shell.ActualWidth - 30,
                    $"Safety page and header aligned at {width}");
            }
            var stateFile = model.Session!.Options.StateFile;
            var revisions = Path.Combine(root, "revision-example.txt");
            await File.WriteAllTextAsync(revisions, "initial draft");
            model.Session.Policy.SaveRevision(revisions);
            await File.WriteAllTextAsync(revisions, "latest draft");
            model.Session.Policy.SaveRevision(revisions);
            var damaged = Path.Combine(root, "damaged-example.txt");
            await File.WriteAllTextAsync(damaged, "keep this older copy");
            model.Session.Policy.SaveRevision(damaged);
            await File.WriteAllTextAsync(damaged, "content for the damaged copy");
            model.Session.Policy.SaveRevision(damaged);
            await SyncAsync();
            Navigation.SelectedItem = HomeTab;
            await ToggleAsync();
            Check(model.Session == null && model.Profile!.Paused && DrivePolicy.Registered(root), "Pause");
            Check(changes > 0 && statusSource.GetStatusUI().ProviderState == Windows.Storage.Provider.StorageProviderState.Paused,
                "Status change on pause");
            await CaptureAsync("pause");
            await CheckStorageInWindowAsync(stateFile, revisions, damaged);
            Navigation.SelectedItem = HomeTab;
            await ToggleAsync();
            Check(model.Session != null && !model.Profile!.Paused, "Resume");
            Languages.SelectedIndex = 2;
            await CaptureAsync("en");
            AppWindow.Resize(new Windows.Graphics.SizeInt32((int)(710 * GetDpiForWindow(handle) / 96),
                (int)(615 * GetDpiForWindow(handle) / 96)));
            Navigation.IsPaneOpen = false;
            await CaptureAsync("compact");
            Navigation.SelectedItem = SafetyTab;
            ManageRecoveryClick(ManageRecovery, new RoutedEventArgs());
            await ReadRecoveryUsageAsync();
            await CaptureAsync("storage-en-compact");
            TraceTest($"Lab, 4MiB hydration, quota, pause and resume OK. Storyboards started={motion.Started}");
            Check(!File.Exists(Path.Combine(model.Home, "action-failure.txt")), "No UI errors");
            Environment.ExitCode = 0;
        }
        catch (Exception e)
        {
            TraceTest(e.ToString());
            Environment.ExitCode = 2;
        }
        finally
        {
            try
            {
                var extraRoots = model.Companions.Select(c => c.Root).ToArray();
                await Task.Run(async () => await model.DisposeAsync());
                foreach (var extraRoot in extraRoots)
                    if (Path.GetFileName(extraRoot).StartsWith("Status-", StringComparison.Ordinal) &&
                        Path.GetDirectoryName(extraRoot) == Path.GetDirectoryName(model.Home))
                        DrivePolicy.Unregister(extraRoot);
                if (model.Profile is { Demo: true } demo && Intake.Under(demo.Root, model.Home))
                {
                    DrivePolicy.Unregister(demo.Root);
                    Check(!DrivePolicy.Registered(demo.Root), "Cleanup");
                }
                TraceTest("Test registration removed");
            }
            catch (Exception ex) { TraceTest(ex.ToString()); Environment.ExitCode = 4; }
            Close();
        }
    }

    private async Task CheckOnboardingAsync()
    {
        if (!test || model.NoticeAccepted || model.Google.Configured) throw new InvalidOperationException("Test isolation");
        async Task ClickDialog(string key)
        {
            for (int i = 0; i < 50; ++i)
            {
                await Task.Delay(80);
                var button = VisualTreeHelper.GetOpenPopupsForXamlRoot(Shell.XamlRoot)
                    .Where(p => p.Child != null).SelectMany(p => Descendants(p.Child)).OfType<Button>()
                    .FirstOrDefault(b => b.Content as string == T(key));
                if (button == null) continue;
                await Task.Delay(300);
                ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
                return;
            }
            throw new InvalidOperationException("Dialog button unavailable " + key);
        }
        foreach (bool accept in new[] { false, true })
        {
            var started = motion.Started;
            var result = NoticeAsync(true);
            await ClickDialog(accept ? "AcceptNotice" : "Quit");
            if (motion.Runs && motion.Started <= started) throw new InvalidOperationException("Missing dialog transition");
            if (await result != accept || model.NoticeAccepted) throw new InvalidOperationException("Notice decision");
        }
        Navigation.SelectedItem = DriveTab;
        if (ClientGuideBody.Visibility != Visibility.Visible) throw new InvalidOperationException("Missing onboarding");
        ManualClientClick(this, new RoutedEventArgs());
        await ClickDialog("Cancel");
        for (int i = 0; i < 50 && dialogOpen; i++) await Task.Delay(80);
        if (dialogOpen || model.Google.Configured) throw new InvalidOperationException("Unexpected credentials");
        Navigation.SelectedItem = HomeTab;
        TraceTest("Onboarding: reject, accept and cancel manual credentials");
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); ++i)
            foreach (var item in Descendants(VisualTreeHelper.GetChild(root, i))) yield return item;
    }

    // Use the WinUI automation providers in this hidden test window. Never touch a real account.
    private async Task CheckReviewInWindowAsync()
    {
        if (model.Profile is not { Demo: true } demo || model.LabCloud == null ||
            !Intake.Under(model.LabCloud, model.Home) || !Intake.Under(demo.Root, model.Home))
            throw new InvalidOperationException("Expected an isolated playground");
        const string name = "从这里开始.txt";
        string local = Path.Combine(demo.Root, name);
        File.Move(Path.Combine(model.LabCloud, name), Path.Combine(model.Home, name));
        for (int i = 0; i < 8 && model.Session!.Policy.Waiting.Length == 0; i++)
        {
            await SyncAsync();
            await Task.Delay(240);
        }
        if (!File.Exists(local) || model.Session!.Policy.Waiting.Single().OnServer)
            throw new InvalidOperationException("Expected a pending local removal");
        await CaptureAsync("review");
        static void Invoke(Button button)
        {
            var peer = new ButtonAutomationPeer(button);
            ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
        }
        foreach (bool accept in new[] { false, true })
        {
            var review = Descendants(PendingRows).OfType<Button>().Single(b => (string)b.Content == T("Review"));
            Invoke(review);
            Button? choice = null;
            for (int i = 0; i < 60 && choice == null; i++)
            {
                await Task.Delay(80);
                choice = VisualTreeHelper.GetOpenPopupsForXamlRoot(Shell.XamlRoot)
                    .Where(p => p.Child != null).SelectMany(p => Descendants(p.Child))
                    .OfType<Button>().FirstOrDefault(b => b.Content as string == T(accept ? "Approve" : "Cancel"));
            }
            if (choice == null) throw new InvalidOperationException("Confirmation not available");
            await Task.Delay(330);
            Invoke(choice);
            for (int i = 0; i < 100 && (dialogOpen || operation != null); ++i) await Task.Delay(80);
            if (accept)
            {
                for (int i = 0; i < 5 && File.Exists(local); ++i) { await Task.Delay(300); await SyncAsync(); }
            }
            if (File.Exists(local) == accept) throw new InvalidOperationException("Deletion choice not applied");
        }
        TraceTest("WinUI review dialog: cancel preserves file, approve removes only test placeholder");
    }

    private async Task CheckStorageInWindowAsync(string stateFile, string revisions, string damaged)
    {
        if (!Intake.Under(stateFile, model.Home) || !Intake.Under(damaged, model.Home) ||
            model.Session != null || model.Profile is not { Demo: true })
            throw new InvalidOperationException("Expected a stopped test root");
        Navigation.SelectedItem = SafetyTab;
        ManageRecoveryClick(ManageRecovery, new RoutedEventArgs());
        CleanupAge.SelectedIndex = HistoryDays.Length - 1;
        await ReadRecoveryUsageAsync();
        if (recoveryUsage is not { TotalCopies: >= 4, StoredBytes: > 0 } usage)
            throw new InvalidOperationException("Usage unavailable");
        // Exercise the exact boundary with the real small test copies.
        model.SetRecoveryReminder(usage.StoredBytes);
        Render();
        if (SafetyTab.InfoBadge == null || !RecoveryUsageText.Text.Contains(T("StorageReminderReached", Bytes(usage.StoredBytes))))
            throw new InvalidOperationException("Missing storage reminder at threshold");
        StorageThreshold.SelectedIndex = 2;
        if (model.Settings.RecoveryReminderBytes != 5L << 30 || SafetyTab.InfoBadge != null ||
            RecoveryUsageText.Text != T("RecoveryEstimate", usage.TotalCopies, Bytes(usage.StoredBytes)))
            throw new InvalidOperationException("Storage reminder did not clear below threshold");
        await CaptureAsync("storage");
        foreach (bool apply in new[] { false, true })
        {
            if (apply)
            {
                var latest = model.Recovery.List(kind: CopyKind.Revision).First(c => c.Original == damaged);
                File.WriteAllText(Path.Combine(model.Home, "Recovery", latest.Digest + ".bin"), "bad");
            }
            var cleanup = CleanupHistoryAsync();
            await SelectDialogButtonAsync(apply ? "CleanupApply" : "Cancel", apply ? null : "cleanup");
            if (apply)
            {
                await SelectDialogButtonAsync("PreviewRemaining", "cleanup-blocked");
                if (model.Recovery.List(kind: CopyKind.Revision).Count(c => c.Original == revisions) != 2)
                    throw new InvalidOperationException("Blocked batch removed a revision");
                await SelectDialogButtonAsync("CleanupApply", "cleanup-remaining");
                await SelectDialogButtonAsync("Close");
            }
            await cleanup;
            var versions = model.Recovery.List(kind: CopyKind.Revision).Where(c => c.Original == revisions).ToArray();
            if (versions.Length != (apply ? 1 : 2) || versions[0].Size != "latest draft".Length)
                throw new InvalidOperationException("Unexpected cleanup result");
        }
        if (model.Recovery.List(kind: CopyKind.Revision).Count(c => c.Original == damaged) != 2)
            throw new InvalidOperationException("Damaged path lost a revision");
        TraceTest("Storage reminder, cleanup cancellation, blocked path, fresh confirmation and latest copy OK");
        ManageRecoveryClick(ManageRecovery, new RoutedEventArgs());

        // This is the isolated demo database created by this test, never a user profile.
        File.WriteAllText(stateFile, "damaged");
        try { await Task.Run(() => model.ResumeAsync(default)); }
        catch (KittyDrive.Sync.DriveException ex) when (ex.Code == "IndexFailed") { }
        var problem = model.IndexProblems.Single();
        Render(force: true);
        if (currentLabel != T("NeedsHelp") || !Descendants(ProblemRows).OfType<Button>().Any(b => b.Content as string == T("CheckIndex")))
            throw new InvalidOperationException("Missing repair action");
        await CaptureAsync("index-failure");
        var cancel = RepairIndexAsync(problem);
        await SelectDialogButtonAsync("Cancel", "index-confirm");
        await cancel;
        if (File.ReadAllText(stateFile) != "damaged") throw new InvalidOperationException("Restore without approval");
        var restore = RepairIndexAsync(problem);
        await SelectDialogButtonAsync("RestoreIndex");
        await SelectDialogButtonAsync("Cancel");
        await restore;
        if (model.IndexProblems.Count != 0 || model.Session != null || model.Profile.Paused == false)
            throw new InvalidOperationException("Restore started a session");
        TraceTest("Index failure, explicit confirmation and manual resume boundary OK");
    }

    private async Task SelectDialogButtonAsync(string action, string? capture = null)
    {
        Button? choice = null;
        for (int i = 0; i < 75 && choice == null; ++i)
        {
            await Task.Delay(80);
            choice = VisualTreeHelper.GetOpenPopupsForXamlRoot(Shell.XamlRoot)
                .Where(p => p.Child != null).SelectMany(p => Descendants(p.Child))
                .OfType<Button>().FirstOrDefault(b => b.Content as string == T(action));
        }
        if (choice == null) throw new InvalidOperationException("Dialog action unavailable: " + action);
        await Task.Delay(350);
        if (capture != null)
        {
            var dialog = VisualTreeHelper.GetOpenPopupsForXamlRoot(Shell.XamlRoot)
                .Select(p => p.Child).First(p => p != null && Descendants(p).Contains(choice));
            await CaptureAsync(capture, target: dialog);
        }
        var closePeer = new ButtonAutomationPeer(choice);
        ((IInvokeProvider)closePeer.GetPattern(PatternInterface.Invoke)).Invoke();
    }

    private async Task CaptureAsync(string name, bool frame = false, UIElement? target = null)
    {
        Shell.Background = new SolidColorBrush(Shell.ActualTheme == ElementTheme.Dark
            ? Windows.UI.Color.FromArgb(255, 28, 30, 35) : Windows.UI.Color.FromArgb(255, 238, 242, 248));
        if (!frame) await Task.Delay(750);
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(target ?? Shell);
        var pixels = (await bitmap.GetPixelsAsync()).ToArray();
        string path = Path.Combine(model.Home, name + ".png");
        await using var output = File.Create(path);
        using var data = output.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, data);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
        await encoder.FlushAsync();
        if (!frame) TraceTest(name + " " + TitleText.Text + " " + StatusTitle.Text);
    }

    // Render the actual WinUI storyboards on a fixed test clock so that slow
    // screenshot encoding does not change their timing in the preview clip.
    private async Task RecordPreviewAsync()
    {
        if (!motion.Runs) { TraceTest("System animation effects disabled"); return; }
        var directory = Directory.CreateDirectory(Path.Combine(model.Home, "motion")).FullName;
        int frame = 0;
        var lines = new List<string> { "ffconcat version 1.0" };
        async Task Frames(int count, int hold)
        {
            await Task.Delay(120);
            for (int index = 0; index < count; ++index)
            {
                motion.Seek(index * 40);
                Shell.UpdateLayout();
                await Task.Delay(25);
                string file = "frame-" + (++frame).ToString("D4", CultureInfo.InvariantCulture);
                await CaptureAsync(Path.Combine("motion", file), frame: true);
                lines.Add("file '" + file + ".png'");
                var duration = (40 + (index + 1 == count ? hold : 0)) / 1000.0;
                lines.Add("duration " + duration.ToString("F3", CultureInfo.InvariantCulture));
            }
            motion.Reset();
        }
        try
        {
            motion.Reset();
            motion.ProbeHost = Shell;
            motion.Sampling = true;
            TraceTest("Starting native motion preview");
            motion.Enter(Hero);
            motion.Pop(Kitty);
            motion.Meter(SpaceBar, quota!.Ratio!.Value * 100, true);
            await Frames(15, 1050);
            await RunAsync("Checking", async ct =>
            {
                await Task.Run(model.Session!.Engine.SyncNowAsync, ct);
                await SampleAsync(true);
                await Frames(40, 0);
            });
            await Frames(11, 600);
            Navigation.SelectedItem = ActivityTab;
            await Frames(9, 680);
            Navigation.SelectedItem = SettingsTab;
            await Frames(9, 760);
            Themes.SelectedIndex = 2;
            await appearanceTask;
            await Frames(2, 580);
            Navigation.SelectedItem = HomeTab;
            await Frames(15, 950);
            lines.Add(lines[^2]);
            await File.WriteAllLinesAsync(Path.Combine(directory, "frames.ffconcat"), lines, new System.Text.UTF8Encoding(false));
            TraceTest("Recorded " + frame + " WinUI motion frames");
        }
        finally
        {
            motion.Sampling = false;
            motion.Reset();
            motion.ProbeHost = null;
            Themes.SelectedIndex = 1;
            await appearanceTask;
            Navigation.SelectedItem = HomeTab;
        }
    }
}
#endif
