using OpenCfDrive.Core.Control;
using System.Diagnostics;
using KittyDrive.Sync;
using KittyDrive.Sync.Host;
using KittyDrive.Sync.Safety;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using static KittyDrive.WinUI.Words;

namespace KittyDrive.WinUI;

public sealed partial class MainWindow
{
    private void Report(Exception ex)
    {
        if (closing) return;
        var reason = ex switch
        {
            DriveException d => d.Code,
            HttpRequestException => "Offline",
            OperationCanceledException or TimeoutException => "Timeout",
            _ => "Error"
        };
        Message.Title = T("FailedAction");
        Message.ActionButton = null;
        if (reason == "IndexFailed")
        {
            var show = new HyperlinkButton { Content = T("Safety") };
            show.Click += (_, _) =>
            {
                Message.IsOpen = false;
                Navigation.SelectedItem = SafetyTab;
                ProblemRows.StartBringIntoView();
            };
            Message.ActionButton = show;
        }
        Message.Message = ex is FolderOverlapException overlap ? T(overlap.Code, overlap.Existing) : T(reason);
        if (reason == "Error" && ex is not FolderOverlapException)
        {
            var origin = new System.Diagnostics.StackTrace(ex).GetFrames()
                .Select(frame => frame.GetMethod())
                .FirstOrDefault(method => method?.DeclaringType?.Namespace?.StartsWith("OpenCfDrive.", StringComparison.Ordinal) == true);
            Message.Message += $" ({ex.GetType().Name} 0x{ex.HResult:X8}{(origin == null ? "" : " · " + origin.DeclaringType!.Name + "." + origin.Name)})";
        }
        Message.Severity = InfoBarSeverity.Warning;
        Message.IsOpen = true;
        if (test) File.AppendAllText(Path.Combine(model.Home, "action-failure.txt"), ex.ToString());
    }

    private async Task RunAsync(string title, Func<CancellationToken, Task> job, bool cancelable = false, bool monitorTransfers = false)
    {
        if (operation != null || closing || dialogOpen || (!test && !model.NoticeAccepted)) return;
        Message.IsOpen = false;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        operation = cancel;
        monitoringTransfers = monitorTransfers;
        TopNote.Text = T(title);
        bool showTask = page != 0 || model.Session == null || title != "Checking";
        if (!showTask) TopNote.Text = "";
        Working.Visibility = Show(showTask);
        Working.IsActive = showTask && motion.Runs;
        TaskProgress.Visibility = Show(showTask && cancelable);
        TaskProgress.IsIndeterminate = showTask && cancelable && motion.Runs;
        CancelAction.Content = T(monitorTransfers ? "StopWaiting" : "Cancel");
        ToolTipService.SetToolTip(CancelAction, monitorTransfers ? T("StopWaitingHint") : null);
        CancelAction.Visibility = Show(cancelable);
        PageHost.IsHitTestVisible = false;
        Scroller.IsTabStop = false;
        Render();
        try
        {
            await job(cancel.Token);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception ex) { Report(ex); }
        finally
        {
            operation = null;
            monitoringTransfers = false;
            PageHost.IsHitTestVisible = true;
            Scroller.IsTabStop = true;
            CancelAction.Visibility = TaskProgress.Visibility = Working.Visibility = Visibility.Collapsed;
            Working.IsActive = TaskProgress.IsIndeterminate = false;
            Render(force: true);
        }
    }

    private void CancelClick(object sender, RoutedEventArgs e) => operation?.Cancel();

    private void InputChanged(object sender, TextChangedEventArgs e) => InvalidatePreview();
    private void ReviewRuleChanged(object sender, RoutedEventArgs e) => InvalidatePreview();
    private void InvalidatePreview()
    {
        if (updating) return;
        review?.Plan.Dispose();
        review = null;
        PreviewCard.Visibility = Visibility.Collapsed;
        RenderSetup();
    }

    private async void DemoClick(object sender, RoutedEventArgs e)
    {
        if (model.Profile != null || operation != null) return;
        bool preview = ReferenceEquals(sender, PreviewShell);
        if (!await ConfirmAsync(T("TryDemoTitle"), T(preview ? "PreviewInfo" : "DemoDescription"), T("DemoOpen"))) return;
        await StartLabAsync(preview);
    }

    private Task StartLabAsync(bool preview = false) => RunAsync("Starting", async ct =>
    {
        await Task.Run(() => model.StartLabAsync(Chinese, ct, preview));
        await StartedAsync();
    });

    private async Task StartedAsync()
    {
        problem = null;
        lastBytes = 0;
        previousPoll = default;
        sampledRoots = [];
        currentTransfers = sendingSteps = waitingSteps = 0;
        uploadBatch = default;
        uploadSpeed = 0;
        Navigation.SelectedItem = HomeTab;
        InvalidatePreview();
        await SampleAsync(refresh: true);
        motion.Enter(Hero);
    }

    private async void SyncClick(object sender, RoutedEventArgs e) => await SyncAsync();
    private async void PauseClick(object sender, RoutedEventArgs e) => await ToggleAsync();
    private async void CapacityClick(object sender, RoutedEventArgs e) => await RunAsync("Checking", _ => SampleAsync(true));
    private Task SyncAsync() => RunAsync("Checking", async ct =>
    {
        if (model.Session is not { } live) return;
        await Task.Run(() => live.CheckNowAsync(ct), ct);
        foreach (var folder in model.Companions)
            if (folder.Session is { } extra) await Task.Run(() => extra.CheckNowAsync(ct), ct);
        await SampleAsync();
    }, cancelable: true, monitorTransfers: true);

    private Task ToggleAsync() => model.Session == null ? StartConnectionsAsync(model.ResumeAsync) : RunAsync("PausedAction", async _ =>
    {
        await Task.Run(model.PauseAsync);
        downloadSpeed = 0;
        transfers = new([], transfers.Recent);
    });

    private Task StartConnectionsAsync(Func<CancellationToken, Task> start) => RunAsync("Starting", async ct =>
    {
        await Task.Run(() => start(ct));
        await StartedAsync();
    });

    private void OpenClick(object sender, RoutedEventArgs e) => OpenFolder();
    private void OpenFolder()
    {
        if (model.Profile is { } p) Open(p.Root);
        else Navigation.SelectedItem = DriveTab;
    }

    private void Open(string path)
    {
        if (test) return;
        try
        {
            if (!Directory.Exists(path) && !path.StartsWith("https://drive.google.com/drive/folders/", StringComparison.Ordinal))
                throw new DriveException("RemoteMissing");
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) { Report(ex); }
    }

    private void PeerClick(object sender, RoutedEventArgs e)
    {
        if (model.Profile is not { } p) return;
        Open(p.Demo ? model.LabCloud! : "https://drive.google.com/drive/folders/" + Uri.EscapeDataString(p.FolderId));
    }

    private async void DetachClick(object sender, RoutedEventArgs e)
    {
        if (model.Companions.Count != 0) { Report(new DriveException("DetachCompanionFirst")); return; }
        if (operation != null || !await ConfirmAsync(T("DetachDriveTitle"), T("DetachInfo"), T("Detach"))) return;
        await RunAsync("Working", async _ =>
        {
            await Task.Run(model.DetachAsync);
            transfers = TransferList.Empty;
            quota = null;
            lastSync = null;
            tracked = 0;
            problem = null;
            InvalidatePreview();
            Navigation.SelectedItem = HomeTab;
        });
    }

    private async void ImportClick(object sender, RoutedEventArgs e)
    {
        if (test || operation != null) return;
        await RunAsync("Working", async ct =>
        {
            var pick = new FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(pick, handle);
            pick.FileTypeFilter.Add(".json");
            var source = await pick.PickSingleFileAsync();
            if (source == null) return;
            if (new FileInfo(source.Path).Length > 65536) throw new DriveException("Credentials");
            model.Google.ImportDesktop(await File.ReadAllTextAsync(source.Path, ct));
            Fold(ClientGuide, false);
            InvalidatePreview();
        });
    }

    private async void BrowseClick(object sender, RoutedEventArgs e)
    {
        if (test || operation != null) return;
        await RunAsync("Working", async _ =>
        {
            var pick = new FolderPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(pick, handle);
            pick.FileTypeFilter.Add("*");
            if (await pick.PickSingleFolderAsync() is { } folder) PathBox.Text = folder.Path;
        });
    }

    private async void LoginClick(object sender, RoutedEventArgs e) => await LoginAsync(false);
    private async void GrantClick(object sender, RoutedEventArgs e) => await LoginAsync(true);
    private Task LoginAsync(bool write) => RunAsync("Browser", async ct =>
    {
        if (test) return;
        await model.Google.ConnectAsync(write, Chinese, ct, model.Profile is { AccountId.Length: > 0 } p ? p.AccountId : null);
        if (model.UsePreviewQuota && model.Session is { } live)
        {
            quota = null;
            await ReadCapacityAsync(live, false);
        }
        InvalidatePreview();
        BringToFront();
    }, cancelable: true);

    private async void LogoutClick(object sender, RoutedEventArgs e)
    {
        if (operation != null || model.Google.Account is not { } account) return;
        var detail = model.Profile switch
        {
            { Demo: false } => "LogoutDrive",
            { Demo: true } => "LogoutDemo",
            _ => "LogoutLocal"
        };
        if (!await ConfirmAsync(T("LogoutTitle"), account.Address + "\n\n" + T(detail) + "\n\n" + T("LogoutKeys"), T("Logout"))) return;
        await RunAsync("Working", async _ =>
        {
            DriveException? warning = null;
            try { await Task.Run(model.SignOutAsync); }
            catch (DriveException ex) when (ex.Code == "LogoutRecoveryError") { warning = ex; }
            quotaRequest++;
            accountRequest++;
            accountSpace = quota = null;
            AccountUsage.Text = "";
            problem = null;
            if (model.Profile is { Demo: false })
            {
                downloadSpeed = 0;
                transfers = TransferList.Empty;
            }
            InvalidatePreview();
            Fold(ClientGuide, true);
            if (warning != null) Report(warning);
            if (model.Session is { } live) await ReadCapacityAsync(live, false);
        });
    }

    private async void InspectClick(object sender, RoutedEventArgs e)
    {
        if (operation != null) return;
        InvalidatePreview();
        await RunAsync("Processing", async ct =>
        {
            var report = new Progress<int>(n => { if (operation?.Token == ct) TopNote.Text = T("Inspecting", n); });
            var (local, remote, exclude) = (PathBox.Text.Trim(), CloudBox.Text.Trim(), ExcludeBox.Text);
            bool write = model.Google.Account?.Writable == true;
            int threshold = ReviewAll.IsChecked == true ? 1 : 5;
            var data = await Task.Run(() => model.PreviewAsync(local, remote, exclude, write, threshold, report, ct));
            if (PathBox.Text.Trim() != local || CloudBox.Text.Trim() != remote || ExcludeBox.Text != exclude ||
                (ReviewAll.IsChecked == true ? 1 : 5) != threshold) throw new DriveException("ReviewAgain");
            review = data;
            RenderPlan(data);
            PreviewCard.UpdateLayout();
            PreviewCard.StartBringIntoView();
            motion.Enter(PreviewCard);
        }, cancelable: true);
    }

    private async void ViewPlanClick(object sender, RoutedEventArgs e)
    {
        if (review is not { } data) return;
        const int limit = 500;
        var items = data.Plan.Items;
        var list = await Task.Run(() => items.Where(i => i.Kind is IntakeKind.Blocked or IntakeKind.Conflict)
            .Concat(items.Where(i => i.Kind is not (IntakeKind.Blocked or IntakeKind.Conflict))).Take(limit).ToArray());
        if (review != data || closing) return;
        var detail = PreviewStats.Text + (items.Count > limit ? "\n" + T("PreviewLimit", limit, items.Count) : "");
        await ConfirmAsync(PreviewTitle.Text, detail, items: list.Select(i =>
            i.RelatedPath != null ? T(i.SimilarAudio ? "SimilarAudio" : "PossibleRename", i.Relative, i.RelatedPath) :
            T(i.Kind == IntakeKind.Conflict ? "ConflictPlan" : i.Kind.ToString()) + "    " + i.Relative));
    }

    private async void AttachClick(object sender, RoutedEventArgs e)
    {
        if (operation != null || review is not { } data || !data.Plan.CanAttach) return;
        if (!await ConfirmAsync(T("ConfirmDrive"), T("ConfirmMessage", data.Profile.Root, data.Profile.Label) + "\n\n" +
                PreviewStats.Text, T("StartDrive"))) return;
        if (review != data) return;
        await RunAsync("Starting", async ct =>
        {
            await Task.Run(() => model.AttachAsync(data, ct));
            await StartedAsync();
        });
    }
}
