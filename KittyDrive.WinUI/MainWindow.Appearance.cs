using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;

namespace KittyDrive.WinUI;

public sealed partial class MainWindow
{
    private Task appearanceTask = Task.CompletedTask;
    private bool changingAppearance;
    private int completedFades;

    private async Task TransitionAppearanceAsync()
    {
        changingAppearance = true;
        try
        {
            do
            {
                var previous = new RenderTargetBitmap();
                try
                {
                    // Only the XAML surface is captured. The desktop and other windows stay out.
                    await previous.RenderAsync(Shell);
                    if (closing || lifetime.IsCancellationRequested) return;
                    if (!motion.Runs || !Animations.IsOn || previous.PixelWidth == 0) break;
                    var color = Shell.ActualTheme == ElementTheme.Dark
                        ? Windows.UI.Color.FromArgb(255, 32, 32, 32)
                        : Windows.UI.Color.FromArgb(255, 243, 243, 243);
                    ThemeCover.Background = new SolidColorBrush(color);
                    PreviousFrame.Source = previous;
                    ThemeCover.Visibility = Visibility.Visible;
                    await FadeCoverAsync(0, 1, 85);
                    if (closing || lifetime.IsCancellationRequested) return;
                    ApplySettings(true);
                    Shell.UpdateLayout();
                    await FadeCoverAsync(1, 0, 275);
                    completedFades++;
                }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ArgumentException)
                {
                    // A minimized or disconnected surface may not be available for capture.
                    break;
                }
                finally
                {
                    ThemeCover.Visibility = Visibility.Collapsed;
                    PreviousFrame.Source = null;
                    ThemeCover.Background = null;
                }
            } while (appearancePending && motion.Runs && Animations.IsOn && !closing && !lifetime.IsCancellationRequested);
        }
        finally
        {
            changingAppearance = false;
            if (appearancePending && !closing && !lifetime.IsCancellationRequested) ApplySettings(true);
        }
    }

    private bool appearancePending;
    private async Task FadeCoverAsync(double from, double to, int milliseconds)
    {
        var step = new DoubleAnimation
        {
            From = from, To = to, Duration = TimeSpan.FromMilliseconds(milliseconds),
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(step, ThemeCover);
        Storyboard.SetTargetProperty(step, "Opacity");
        var animation = new Storyboard();
        animation.Children.Add(step);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        animation.Completed += (_, _) => done.TrySetResult(true);
        try
        {
            animation.Begin();
            await Task.WhenAny(done.Task, Task.Delay(milliseconds + 250, lifetime.Token));
        }
        finally
        {
            ThemeCover.Opacity = to;
            animation.Stop();
        }
    }
}
