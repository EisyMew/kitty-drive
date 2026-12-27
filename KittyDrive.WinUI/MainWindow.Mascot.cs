using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Animation;

namespace KittyDrive.WinUI;

public sealed partial class MainWindow
{
    private string? mascotState;
    private static bool BusyPose(string? state) => state is "Starting" or "Checking" or "Syncing";

    private void Greet(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args) =>
        RefreshMascot(greet: true);

    private void RefreshMascot(bool greet = false)
    {
        if (!loaded || closing) return;
        var state = page == 0 && ArtBox.Visibility == Visibility.Visible && motion.Runs &&
            AppWindow.IsVisible && AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized }
            ? lastBadge : null;
        bool busy = BusyPose(state);
        motion.BusyIndicator(BusyBadge, BusyIcon, BusyPose(lastBadge), state != null);
        if (busy && BusyPose(mascotState) && motion.Playing(ArtBox)) return;
        if (state == mascotState && !(greet && state is ("Ready" or "Welcome") && !motion.Playing(ArtBox))) return;
        mascotState = state;
        motion.Mascot(ArtBox, Kitty, FileBadge, KittyShadow, Glow, LeftStar, TopStar, state, busy);
    }
}

internal sealed partial class Motion
{
    internal bool Playing(FrameworkElement target) => playing.ContainsKey(target);

    internal void BusyIndicator(FrameworkElement badge, FrameworkElement icon, bool busy, bool visible)
    {
        double target = busy ? 1 : 0;
        if (!visible || !Runs)
        {
            Stop(badge);
            Stop(icon);
            badge.Opacity = target;
            return;
        }
        if (busy) Spin(icon, true);
        if ((double)badge.GetAnimationBaseValue(UIElement.OpacityProperty) == target) return;
        double from = badge.Opacity;
        Stop(badge);
        badge.Opacity = target;
        Run(badge, To(badge, "Opacity", from, target, busy ? 140 : 240));
        if (!busy) playing[badge].Completed += (_, _) =>
        {
            if (badge.Opacity == 0 && !Playing(badge)) Stop(icon);
        };
    }

    // Sample the compositor timeline before replacing it. Reading the XAML
    // transform alone can return its unanimated value for independent animations.
    private readonly List<(FrameworkElement layer, string property, DoubleAnimationUsingKeyFrames track)> mascotTracks = [];

    private static double PoseAt(DoubleAnimationUsingKeyFrames track, double ms)
    {
        var previous = track.KeyFrames[0];
        foreach (EasingDoubleKeyFrame next in track.KeyFrames.Skip(1))
        {
            double start = previous.KeyTime.TimeSpan.TotalMilliseconds;
            double end = next.KeyTime.TimeSpan.TotalMilliseconds;
            if (ms <= end)
            {
                double t = (ms - start) / (end - start);
                return previous.Value + (next.Value - previous.Value) * (1 - Math.Cos(Math.PI * t)) / 2;
            }
            previous = next;
        }
        return previous.Value;
    }

    internal void Mascot(FrameworkElement host, FrameworkElement cat, FrameworkElement file,
        FrameworkElement shadow, FrameworkElement glow, FrameworkElement left, FrameworkElement top,
        string? state, bool busy)
    {
        if (Runs && state == "Ready" && playing.TryGetValue(host, out var loop) &&
            mascotTracks.Count > 0)
        {
            double ms = loop.GetCurrentTime().TotalMilliseconds % 1800;
            var landing = new List<Timeline>();
            foreach (var (layer, property, track) in mascotTracks)
            {
                double from = PoseAt(track, ms);
                double rest = track.KeyFrames[0].Value;
                // Four-point stars look identical every quarter turn.
                if (property == "Rotation" && (layer == left || layer == top))
                    rest = Math.Round(from / 90) * 90;
                var settle = To(Prepare(layer), property, from, rest, layer == file ? 440 : 340);
                settle.EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut };
                landing.Add(settle);
            }
            mascotTracks.Clear();
            Run(host, landing.ToArray());
            return;
        }
        mascotTracks.Clear();
        Stop(host);
        if (!Runs || state == null) return;
        var tracks = new List<Timeline>();
        // All tracks end at their resting value, including the paper's original tilt.
        void Track(FrameworkElement layer, string property, params (int ms, double value)[] points)
        {
            var track = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(1800) };
            if (busy) track.RepeatBehavior = RepeatBehavior.Forever;
            foreach (var (ms, value) in points)
                track.KeyFrames.Add(new EasingDoubleKeyFrame {
                    KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms)), Value = value,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                });
            Storyboard.SetTarget(track, Prepare(layer));
            Storyboard.SetTargetProperty(track, property);
            if (busy) mascotTracks.Add((layer, property, track));
            tracks.Add(track);
        }
        if (busy || state is "Ready" or "Welcome")
        {
            int peak = busy ? 900 : 350;
            if (busy) Track(cat, "TranslateY", (0,0), (900,-7), (1800,0));
            else Track(cat, "TranslateY", (0,0), (350,-10), (700,0), (960,-2), (1230,0));
            Track(cat, "Rotation", (0,0), (peak,-4), (peak+380,2), (busy ? 1800 : 1180,0));
            Track(shadow, "ScaleX", (0,1), (peak,.76), (peak*2,1));
            Track(file, "TranslateY", (0,0), (190,0), (peak+240,-12), (busy ? 1800 : 1100,0));
            Track(file, "Rotation", (0,-13), (peak+150,5), (peak+460,-17), (busy ? 1800 : 1350,-13));
            foreach (var axis in new[] { "ScaleX", "ScaleY" })
            {
                Track(glow, axis, (0,1), (peak+120,1.16), (1750,1));
                Track(left, axis, (0,1), (180,.45), (510,1.34), (930,1));
                Track(top, axis, (0,1), (410,1), (650,.38), (970,1.52), (1510,1));
            }
            Track(left, "Rotation", (0,0), (930,90));
            Track(top, "Rotation", (0,0), (410,0), (1510,-90));
        }
        else if (state == "Paused")
        {
            Track(cat, "TranslateY", (0,0), (260,5), (680,0));
            Track(cat, "Rotation", (0,0), (300,5), (820,0));
        }
        if (tracks.Count > 0) Run(host, tracks.ToArray());
    }
}
