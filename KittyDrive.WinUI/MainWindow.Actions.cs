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
        Message.Message = T(reason);
        if (reason == "Error")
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

    private async Task RunAsync(string title, Func<CancellationToken, Task> job, bool cancelable = false)
    {
        if (operation != null || closing || dialogOpen || (!test && !model.NoticeAccepted)) return;
        Message.IsOpen = false;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        operation = cancel;
        TopNote.Text = T(title);
        bool showTask = page != 0 || model.Session == null || title != "Checking";
        if (!showTask) TopNote.Text = "";
        Working.Visibility = Show(showTask);
        Working.IsActive = showTask && motion.Runs;
        TaskProgress.Visibility = Show(showTask && cancelable);
        TaskProgress.IsIndeterminate = showTask && cancelable && motion.Runs;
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
        await SampleAsync(true);
    });

    private Task ToggleAsync() => model.Session == null ? ResumeAsync() : RunAsync("PausedAction", async _ =>
    {
        await Task.Run(model.PauseAsync);
        downloadSpeed = 0;
        transfers = new([], transfers.Recent);
    });

    private Task ResumeAsync() => RunAsync("Starting", async ct =>
    {
        await Task.Run(() => model.ResumeAsync(ct));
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
        if (operation != null || !await ConfirmAsync(T("DetachTitle"), T("DetachInfo"), T("Detach"))) return;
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
            ClientGuide.IsExpanded = false;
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
        await model.Google.ConnectAsync(write, Chinese, ct, model.Profile?.AccountId);
        InvalidatePreview();
        BringToFront();
    }, cancelable: true);

    private async void LogoutClick(object sender, RoutedEventArgs e)
    {
        if (operation != null || model.Profile != null) return;
        await RunAsync("Working", _ =>
        {
            model.Google.SignOut();
            InvalidatePreview();
            return Task.CompletedTask;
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
        var list = data.Plan.Items.OrderByDescending(i => i.Kind is IntakeKind.Blocked or IntakeKind.Conflict)
            .ThenBy(i => i.Relative, StringComparer.OrdinalIgnoreCase)
            .Select(i => T(i.Kind == IntakeKind.Conflict ? "ConflictPlan" : i.Kind.ToString()) + "    " + i.Relative);
        await ConfirmAsync(PreviewTitle.Text, PreviewStats.Text, items: list);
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
