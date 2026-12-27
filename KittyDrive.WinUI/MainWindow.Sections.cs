using KittyDrive.Sync;
using KittyDrive.Sync.Google;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using static KittyDrive.WinUI.Words;

namespace KittyDrive.WinUI;

public sealed partial class MainWindow
{
    private sealed class Section(Grid body, FontIcon arrow, string key)
    {
        public Grid Body => body;
        public FontIcon Arrow => arrow;
        public RotateTransform Rotation { get; } = new();
        public string Key => key;
        public bool Open;
        public Storyboard? Running;
    }
    private readonly Dictionary<Button, Section> sections = [];

    private void InitSections()
    {
        sections.Add(DrivesToggle, new(DrivesBody, DrivesArrow, "DedicatedDrives"));
        sections.Add(FoldersToggle, new(FoldersBody, FoldersArrow, "LocalFolders"));
        sections.Add(ClientGuide, new(ClientGuideBody, ClientGuideArrow, "ClientSetup"));
        sections.Add(Permissions, new(PermissionsBody, PermissionsArrow, "PermissionTitle"));
        foreach (var section in sections.Values)
        {
            section.Arrow.RenderTransformOrigin = new Point(0.5, 0.5);
            section.Arrow.RenderTransform = section.Rotation;
            section.Body.SizeChanged += (_, e) =>
            {
                if (section.Running != null)
                    section.Body.Clip = new RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
            };
        }
        Fold(ClientGuide, !model.Google.Configured);
        Fold(Permissions, false);
        Fold(DrivesToggle, model.Companions.Count(f => f.InSidebar) < 3);
        Fold(FoldersToggle, model.Companions.Count(f => !f.InSidebar) < 4);
        UpdateCounts();
    }

    private void UpdateCounts()
    {
        int drives = model.Companions.Count(f => f.InSidebar);
        int folders = model.Companions.Count - drives;
        var total = (drives + (model.Profile != null ? 1 : 0)).ToString();
        if (DrivesCount.Text != total) DrivesCount.Text = total;
        if (FoldersCount.Text != folders.ToString()) FoldersCount.Text = folders.ToString();
        FoldersToggle.IsEnabled = folders > 0;
        FoldersArrow.Visibility = Show(folders > 0);
    }

    private void LabelSection(Button button)
    {
        var section = sections[button];
        AutomationProperties.SetName(button, T(section.Key) + " " + T(section.Open ? "FoldClose" : "FoldOpen"));
    }

    private void ToggleSection(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        Fold(button, !sections[button].Open);
    }

    // An off-screen page may stop receiving animation ticks. Commit its
    // requested end state before hiding it, including interrupted turns.
    private static void FinishSection(Section section)
    {
        var running = section.Running;
        section.Running = null;
        running?.Stop();
        section.Rotation.Angle = section.Open ? 180 : 0;
        section.Body.Visibility = Show(section.Open);
        section.Body.Height = double.NaN;
        section.Body.Clip = null;
        section.Body.IsHitTestVisible = section.Open;
    }

    // Animate the actual space reserved for a section. The next header moves
    // in the same layout pass and cannot overlap the outgoing content.
    private void Fold(Button button, bool expand)
    {
        var section = sections[button];
        var body = section.Body;
        double from = body.Visibility == Visibility.Visible ? body.ActualHeight : 0;
        // Capture the current angle before Stop restores the base value.
        double angle = section.Rotation.Angle;
        double target = expand ? 180 : 0;
        var previous = section.Running;
        section.Running = null;
        previous?.Stop();
        section.Open = expand;
        section.Rotation.Angle = angle;
        LabelSection(button);
        if (!loaded || !motion.Runs || page != 2 || button.ActualWidth == 0) { FinishSection(section); return; }
        body.Visibility = Visibility.Visible;
        body.IsHitTestVisible = false;
        var child = (FrameworkElement)body.Children[0];
        double width = ((FrameworkElement)body.Parent).ActualWidth;
        child.Measure(new Size(width, double.PositiveInfinity));
        var to = expand ? child.DesiredSize.Height : 0;
        if (Math.Abs(from - to) < 1 || width < 1) { FinishSection(section); return; }
        body.Height = from;
        body.Clip = new RectangleGeometry { Rect = new Rect(0, 0, width, from) };
        var story = new Storyboard();
        section.Running = story;
        var slide = new DoubleAnimation
        {
            From = from, To = to, EnableDependentAnimation = true,
            Duration = TimeSpan.FromMilliseconds(expand ? 240 : 190),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(slide, body);
        Storyboard.SetTargetProperty(slide, "Height");
        story.Children.Add(slide);
        var turn = new DoubleAnimation
        {
            From = angle, To = target, Duration = slide.Duration,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(turn, section.Rotation);
        Storyboard.SetTargetProperty(turn, "Angle");
        story.Children.Add(turn);
        story.Completed += (_, _) =>
        {
            if (section.Running == story) FinishSection(section);
        };
        story.Begin();
    }

    private void LoadProxy()
    {
        var settings = model.Settings.Proxy ?? new ProxySettings();
        ProxyChoices.SelectedIndex = (int)settings.Mode;
        ProxyAddress.Text = settings.Address;
        ProxyFields.Visibility = Show(settings.Mode == ProxyMode.Manual);
        ProxyResult.Visibility = Visibility.Collapsed;
    }
    private void ProxyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProxyFields == null) return;
        ProxyFields.Visibility = Show(ProxyChoices.SelectedIndex == (int)ProxyMode.Manual);
        ProxyResult.Visibility = Visibility.Collapsed;
    }
    private void ProxyEdited(object sender, TextChangedEventArgs e)
    {
        if (ProxyResult != null) ProxyResult.Visibility = Visibility.Collapsed;
    }
    private void ResetProxy(object sender, RoutedEventArgs e) => LoadProxy();

    private void SaveProxy(object sender, RoutedEventArgs e)
    {
        if (ProxyChoices.SelectedIndex < 0) return;
        var mode = (ProxyMode)ProxyChoices.SelectedIndex;
        try
        {
            model.SetProxy(new(mode, mode == ProxyMode.Manual ? ProxyAddress.Text : model.Settings.Proxy?.Address ?? ""));
            LoadProxy();
            ProxyResult.Text = T("ProxySaved");
        }
        catch (DriveException) { ProxyResult.Text = T("InvalidProxy"); }
        catch (Exception ex) { Report(ex); return; }
        ProxyResult.Visibility = Visibility.Visible;
    }
}
