using KittyDrive.Sync;
using KittyDrive.Sync.Host;
using KittyDrive.Sync.Safety;
using KittyDrive.WinUI.Desktop;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Composition.SystemBackdrops;
using OpenCfDrive.Core.Control;
using Windows.Graphics;
using static KittyDrive.WinUI.Words;

namespace KittyDrive.WinUI;

public sealed partial class MainWindow : Window
{
    private readonly Workspace model;
    private readonly bool test;
    private readonly nint handle;
    private readonly Motion motion = new();
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromMilliseconds(950) };
    private readonly CancellationTokenSource lifetime = new();
    private readonly FrameworkElement[] pages;
    private readonly NavigationViewItem[] tabs;
    private readonly string[] headings = ["Overview", "Activity", "Connection", "Safety", "Settings"];
    private readonly TrayIcon? tray;
    private readonly ExplorerStatus explorer;
    private CancellationTokenSource? operation;
    private bool loaded;
    private bool closing;
    private bool canClose;
    private bool updating = true;
    private bool sampling;
    private bool dialogOpen;
    private int page;
    private CloudCapacity? quota;
    private Review? review;
    private TransferList transfers = TransferList.Empty;
    private DateTimeOffset nextQuota, nextCount;
    private DateTimeOffset? lastSync;
    private int tracked;
    private bool monitoringTransfers;
    private string? lastBadge;
    private string? previousSafety;
    private string? problem;
    private string currentLabel = "";
    private long lastBytes;
    private DateTimeOffset previousPoll;
    private double downloadSpeed;

    public MainWindow(Workspace model, bool test)
    {
        this.model = model;
        model.Translate = key => T(key);
        this.test = test;
        InitializeComponent();
        ProductVersion.Text = "Kitty Drive  ·  " + typeof(MainWindow).Assembly.GetName().Version?.ToString(3);
        InitSections();
        explorer = new ExplorerStatus(() => DispatcherQueue.TryEnqueue(BringToFront));
        handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Kitty.ico"));
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var scale = GetDpiForWindow(handle) / 96.0;
        var width = Math.Min((int)(1060 * scale), area.Width);
        var height = Math.Min((int)(784 * scale), area.Height);
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = Math.Min((int)(685 * scale), area.Width);
            presenter.PreferredMinimumHeight = Math.Min((int)(510 * scale), area.Height);
        }
        pages = [OverviewPage, ActivityPage, ConnectionPage, SafetyPage, SettingsPage];
        tabs = [HomeTab, ActivityTab, DriveTab, SafetyTab, SettingsTab];
        var options = model.Settings;
        LoadProxy();
        Navigation.SelectedItem = HomeTab;
        Languages.SelectedIndex = options.Language switch { "zh-Hans" => 1, "en" => 2, _ => 0 };
        Backdrops.SelectedIndex = options.Backdrop switch { "acrylic" => 0, "mica" => 1, _ => 2 };
        Themes.SelectedIndex = options.Theme switch { "light" => 1, "dark" => 2, _ => 0 };
        Animations.IsOn = options.Motion;
        TrayToggle.IsOn = options.ToTray;
        StartupToggle.IsOn = !test && Startup.Enabled();
        if (!test) tray = new TrayIcon(handle, command => DispatcherQueue.TryEnqueue(() => TrayCommand(command)));
        poll.Tick += async (_, _) =>
        {
            tray?.Check();
            TrayHelp.Text = T(tray is { Active: false } ? "TrayUnavailable" : "TrayHelp");
            if (!closing && tray is { Active: false } && !AppWindow.IsVisible) BringToFront();
            if (handoffPending && TryBackground()) return;
            if ((page == 3 || model.Settings.RecoveryReminderBytes > 0) && DateTimeOffset.Now >= nextRecoveryRead)
                _ = ReadRecoveryUsageAsync();
            await SampleAsync();
        };
        AppWindow.Changed += (_, change) =>
        {
            if (change.DidVisibilityChange || change.DidPresenterChange || change.DidSizeChange) RefreshMascot();
        };
        AppWindow.Closing += Closing;
        Closed += (_, _) => { motion.Reset(); tray?.Dispose(); explorer.Dispose(); lifetime.Cancel(); poll.Stop(); };
        Shell.Loaded += (_, _) =>
        {
            if (loaded) return;
            loaded = true;
            motion.Enter(Hero);
            RefreshMascot();
        };
        updating = false;
        ApplySettings(false);
        // ApplySettings renders the initial snapshots for every configured root.
        try { explorer.Register(); }
        catch (Exception) when (!test) { /* A portable copy can run without the package extension. */ }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint handle);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetWindowDpiAwarenessContext(nint window);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AreDpiAwarenessContextsEqual(nint first, nint second);

    private async void SelfCheck()
    {
        try
        {
            for (int i = 0; i < 100 && (!loaded || Shell.ActualWidth == 0); i++) await Task.Delay(100);
            var dpi = GetDpiForWindow(handle);
            var scale = Shell.XamlRoot.RasterizationScale;
            bool perMonitor = AreDpiAwarenessContextsEqual(GetWindowDpiAwarenessContext(handle), -4);
            File.WriteAllText(Path.Combine(model.Home, "dpi.txt"), $"PMv2={perMonitor} DPI={dpi} XAML={scale}");
            Languages.SelectedIndex = 1;
            Navigation.SelectedItem = DriveTab;
            bool valid = perMonitor && dpi > 0 && Math.Abs(scale * 96 - dpi) < .1 && TitleText.Text == "连接" && (string)HomeTab.Content == "概览" && loaded;
            Languages.SelectedIndex = 2;
            Navigation.SelectedItem = SettingsTab;
            valid &= TitleText.Text == "Settings" && (string)HomeTab.Content == "Overview";
            valid &= SystemBackdrop is MicaBackdrop { Kind: MicaKind.BaseAlt };
            Themes.SelectedIndex = 1;
            await appearanceTask;
            valid &= WindowSurface.ActualTheme == ElementTheme.Light && Shell.ActualTheme == ElementTheme.Light &&
                AppWindow.TitleBar.PreferredTheme == TitleBarTheme.Light;
            Themes.SelectedIndex = 2;
            await appearanceTask;
            valid &= WindowSurface.ActualTheme == ElementTheme.Dark && Shell.ActualTheme == ElementTheme.Dark &&
                AppWindow.TitleBar.PreferredTheme == TitleBarTheme.Dark && PreviousFrame.Source == null;
            if (motion.Runs) valid &= completedFades > 0;
            Backdrops.SelectedIndex = 0;
            await appearanceTask;
            valid &= SystemBackdrop is DesktopAcrylicBackdrop;
            await using (var saved = new Workspace(model.Home))
                valid &= saved.Settings.Backdrop == "acrylic";
            Backdrops.SelectedIndex = 1;
            await appearanceTask;
            valid &= SystemBackdrop is MicaBackdrop { Kind: MicaKind.Base };
            Backdrops.SelectedIndex = 2;
            await appearanceTask;
            valid &= SystemBackdrop is MicaBackdrop { Kind: MicaKind.BaseAlt };
            valid &= File.Exists(Path.Combine(AppContext.BaseDirectory, "Assets", "Cloud.svg"));
            await Task.Run(async () => await model.DisposeAsync());
            Environment.ExitCode = valid ? 0 : 2;
        }
        catch { Environment.ExitCode = 2; }
        finally { Close(); }
    }

    internal void Begin(bool background)
    {
        if (test && Environment.GetCommandLineArgs().Contains("--self-check"))
        {
            AppWindow.Move(new PointInt32(-13000, 100));
            Activate();
            DispatcherQueue.TryEnqueue(SelfCheck);
            return;
        }
#if DEBUG
        if (test)
        {
            AppWindow.Move(new PointInt32(-13000, 100));
            Activate();
            DispatcherQueue.TryEnqueue(CheckWindow);
            return;
        }
#endif
        if (!model.NoticeAccepted)
        {
            Navigation.IsEnabled = false;
            if (loaded) DispatcherQueue.TryEnqueue(FirstNotice);
            else Shell.Loaded += (_, _) => DispatcherQueue.TryEnqueue(FirstNotice);
            Activate();
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--settings")) Navigation.SelectedItem = SettingsTab;
        if (background && tray is { Active: true }) AppWindow.Hide();
        else Activate();
        StartSession();
    }

    private void StartSession()
    {
        poll.Start();
        if (model.Profile is { Paused: false }) DispatcherQueue.TryEnqueue(async () => await StartConnectionsAsync(model.ResumeOnLaunchAsync));
    }

    private bool handoffPending;

    private bool TryBackground()
    {
        if (closing || operation != null || dialogOpen || sampling || review != null || !model.NoticeAccepted) return false;
        var sessions = model.Companions.Select(f => f.Session).Prepend(model.Session).OfType<DriveSession>();
        foreach (var session in sessions)
        {
            var work = session.Engine.DisplayActivity;
            if (work.Looking || DashboardStatus.IsSyncing(work) || !session.Policy.CanHandOff) return false;
        }
        handoffPending = false;
        if (!BackgroundHost.StartAfterExit("--background")) return false;
        _ = QuitAsync();
        return true;
    }

    internal void BringToFront()
    {
        handoffPending = false;
        if (closing) return;
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        AppWindow.Show();
        Activate();
        TrayIcon.SetForegroundWindow(handle);
        Render();
    }

    private void Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (canClose || test) return;
        args.Cancel = true;
        if (closing) return;
        if (!model.NoticeAccepted || !model.Settings.ToTray) _ = QuitAsync();
        else if (tray is { Active: true })
        {
            AppWindow.Hide();
            handoffPending = true;
            TryBackground();
        }
        else DispatcherQueue.TryEnqueue(OfferMinimize);
    }

    private async void OfferMinimize()
    {
        if (dialogOpen || closing) return;
        dialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = Shell.XamlRoot, RequestedTheme = Shell.ActualTheme, Title = T("UnavailableClose"),
                Content = T("UnavailableDetail"), PrimaryButtonText = T("Minimize"),
                SecondaryButtonText = T("Quit"), CloseButtonText = T("Cancel"), DefaultButton = ContentDialogButton.Primary
            };
            var action = await dialog.ShowAsync();
            if (action == ContentDialogResult.Primary && AppWindow.Presenter is OverlappedPresenter presenter) presenter.Minimize();
            else if (action == ContentDialogResult.Secondary) await QuitAsync();
        }
        finally { dialogOpen = false; }
    }

    private async Task QuitAsync()
    {
        if (closing) return;
        closing = true;
        lifetime.Cancel();
        operation?.Cancel();
        poll.Stop();
        while (operation != null || sampling) await Task.Delay(40);
        try { await Task.Run(async () => await model.DisposeAsync()); }
        finally { tray?.Dispose(); canClose = true; Close(); }
    }

    private void TrayCommand(TrayAction action)
    {
        if (closing) return;
        if (!model.NoticeAccepted && action != TrayAction.Exit) { BringToFront(); return; }
        switch (action)
        {
            case TrayAction.Show: BringToFront(); break;
            case TrayAction.Folder: OpenFolder(); break;
            case TrayAction.Sync: _ = SyncAsync(); break;
            case TrayAction.Pause: _ = ToggleAsync(); break;
            case TrayAction.Settings: BringToFront(); Navigation.SelectedItem = SettingsTab; break;
            case TrayAction.Exit: _ = QuitAsync(); break;
        }
    }

    private void Navigate(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (updating || args.SelectedItem is not NavigationViewItem next) return;
        int index = Array.IndexOf(tabs, next);
        if (index < 0 || index == page) return;
        var direction = index > page ? 1 : -1;
        if (page == 2)
        {
            foreach (var section in sections.Values)
                if (section.Running != null) FinishSection(section);
        }
        pages[page].Visibility = Visibility.Collapsed;
        page = index;
        if (page == 4) ReadMenuPreference();
        pages[page].Visibility = Visibility.Visible;
        Scroller.ChangeView(null, 0, null, true);
        Render(force: true);
        motion.Enter(pages[page], false, direction);
        if (page == 3) _ = ReadRecoveryUsageAsync();
        if (page == 2 && !test) _ = LoadLegacyAsync();
        if (page == 0 && quota?.Ratio != null) motion.Meter(SpaceBar, quota.Ratio.Value * 100, true);
    }

    private void GoConnect(object sender, RoutedEventArgs e) => Navigation.SelectedItem = DriveTab;
    private void GoActivity(object sender, RoutedEventArgs e) => Navigation.SelectedItem = ActivityTab;

    private void SizeChangedPage(object sender, SizeChangedEventArgs e)
    {
        double width = e.NewSize.Width;
        AdaptHero(width);
    }

    private void AdaptHero(double width)
    {
        ArtBox.Visibility = Show(width > (Chinese ? 605 : 710));
        ArtBox.Width = width < 780 ? 165 : 215;
        RefreshMascot();
        Hero.Padding = new Thickness(width < 610 ? 15 : 25, 20, width < 610 ? 15 : 25, 20);
        SyncLabel.Visibility = Show(width > 580);
    }

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void PreferenceChanged(object sender, RoutedEventArgs e)
    {
        if (updating) return;
        appearancePending = true;
        if (changingAppearance) return;
        if (loaded && motion.Runs && (ReferenceEquals(sender, Themes) || ReferenceEquals(sender, Backdrops)))
        {
            appearanceTask = TransitionAppearanceAsync();
            return;
        }
        ApplySettings(true);
    }

    private void ApplySettings(bool persist)
    {
        updating = true;
        var language = Languages.SelectedIndex switch { 1 => "zh-Hans", 2 => "en", _ => "system" };
        var theme = Themes.SelectedIndex switch { 1 => "light", 2 => "dark", _ => "system" };
        Change(language);
        SetStorageLabels();
        Navigation.OpenPaneLength = Chinese ? 148 : 182;
        ProxyAddress.Header = T("ProxyAddressLabel");
        AutomationProperties.SetName(ProxyChoices, T("ProxyModeTitle"));
        ProxyResult.Visibility = Visibility.Collapsed;
        foreach (var pair in sections) LabelSection(pair.Key);
        Shell.Language = Chinese ? "zh-CN" : "en-US";
        appearancePending = false;
        // Mica follows the window content root. The caption buttons are drawn outside XAML.
        WindowSurface.RequestedTheme = theme switch { "light" => ElementTheme.Light, "dark" => ElementTheme.Dark, _ => ElementTheme.Default };
        AppWindow.TitleBar.PreferredTheme = WindowSurface.RequestedTheme switch
        {
            ElementTheme.Light => TitleBarTheme.Light,
            ElementTheme.Dark => TitleBarTheme.Dark,
            _ => TitleBarTheme.UseDefaultAppMode
        };
        var backdrop = Backdrops.SelectedIndex switch { 0 => "acrylic", 1 => "mica", _ => "mica-alt" };
        if (backdrop == "acrylic")
        {
            if (SystemBackdrop is not DesktopAcrylicBackdrop) SystemBackdrop = new DesktopAcrylicBackdrop();
        }
        else
        {
            var kind = backdrop == "mica" ? MicaKind.Base : MicaKind.BaseAlt;
            if (SystemBackdrop is not MicaBackdrop mica || mica.Kind != kind)
                SystemBackdrop = new MicaBackdrop { Kind = kind };
        }
        motion.Enabled = Animations.IsOn;
        if (!motion.Runs) motion.Reset();
        if (persist)
        {
            try { model.SetPreferences(language, theme, Animations.IsOn, TrayToggle.IsOn, backdrop); }
            catch (Exception ex) { Report(ex); }
        }
        foreach (var (control, key) in new (DependencyObject, string)[] {
            (ReloadSpace, "ReloadSpace"), (Languages, "Language"), (Themes, "Theme"), (Backdrops, "Backdrop"), (Animations, "Motion"),
            (StartupToggle, "Startup"), (TrayToggle, "Tray"), (SyncButton, "SyncNow"), (ExcludeBox, "Ignored") })
        {
            AutomationProperties.SetName(control, T(key));
            ToolTipService.SetToolTip(control, T(key));
        }
        MotionHelp.Text = T(motion.Allowed ? "MotionText" : "MotionOff");
        CloudBox.Header = T("CloudFolder");
        CloudBox.PlaceholderText = T("CloudHint");
        PathBox.Header = T("LocalFolder");
        PathBox.PlaceholderText = @"D:\Kitty Drive";
        ExcludeBox.PlaceholderText = Chinese ? "工作/临时文件\n保险库" : "Work/Temp\nVault";
        updating = false;
        if (PageHost.ActualWidth > 0) AdaptHero(PageHost.ActualWidth);
        Render(force: true);
        if (review != null) RenderPlan(review);
    }

    private void StartupChanged(object sender, RoutedEventArgs e)
    {
        if (updating || test) return;
        try { Startup.Set(StartupToggle.IsOn); }
        catch (Exception ex)
        {
            updating = true;
            StartupToggle.IsOn = Startup.Enabled();
            updating = false;
            Report(ex);
        }
    }
}
