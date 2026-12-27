using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI.ViewManagement;

namespace KittyDrive.WinUI;

internal sealed class Motion
{
    private readonly UISettings windows = new();
    private readonly Dictionary<DependencyObject, Storyboard> playing = [];
    internal bool Enabled { get; set; } = true;
    internal bool Allowed => windows.AnimationsEnabled;
    internal bool Runs => Enabled && Allowed;
    internal int Started { get; private set; }

    private void Stop(DependencyObject target)
    {
        if (!playing.Remove(target, out var old)) return;
        old.Stop();
#if DEBUG
        foreach (var timeline in old.Children)
        {
            if (!probes.Remove(timeline, out var probe)) continue;
            probe.Restore();
            ProbeHost?.Children.Remove(probe.Clock);
        }
#endif
    }

    public void Reset()
    {
        foreach (var item in playing.Keys.ToArray()) Stop(item);
    }

    private void Run(DependencyObject target, params DoubleAnimation[] animations)
    {
        Stop(target);
        if (!Runs) return;
        var story = new Storyboard();
        foreach (var part in animations) story.Children.Add(part);
        playing[target] = story;
        story.Completed += (_, _) =>
        {
            if (playing.TryGetValue(target, out var active) && active == story) Stop(target);
        };
        story.Begin();
#if DEBUG
        if (Sampling) story.Pause();
#endif
        Started++;
    }

    private DoubleAnimation To(DependencyObject target, string property, double from, double to, int duration, int delay = 0)
    {
        var step = new DoubleAnimation
        {
            Duration = TimeSpan.FromMilliseconds(duration), BeginTime = TimeSpan.FromMilliseconds(delay),
            From = from, To = to, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
#if DEBUG
        // RenderTargetBitmap samples the XAML tree, not all compositor-only
        // changes. During a recording, sample the very same WinUI easing and
        // timing through a dependent value and apply it to the target.
        if (Sampling && ProbeHost != null && property != "Value")
        {
            var key = property switch
            {
                "Opacity" => UIElement.OpacityProperty,
                "TranslateX" => CompositeTransform.TranslateXProperty,
                "TranslateY" => CompositeTransform.TranslateYProperty,
                "ScaleX" => CompositeTransform.ScaleXProperty,
                "ScaleY" => CompositeTransform.ScaleYProperty,
                "Rotation" => CompositeTransform.RotationProperty,
                _ => throw new InvalidOperationException(property)
            };
            var clock = new ProgressBar { Width = 1, Height = 1, Opacity = 0, Minimum = -1000, Maximum = 1000,
                Value = from, IsHitTestVisible = false };
            ProbeHost.Children.Add(clock);
            probes[step] = new(clock, target, key, target.GetValue(key));
            step.EnableDependentAnimation = true;
            target = clock;
            property = "Value";
        }
#endif
        Storyboard.SetTarget(step, target);
        Storyboard.SetTargetProperty(step, property);
        return step;
    }

    private static CompositeTransform Prepare(FrameworkElement target)
    {
        if (target.RenderTransform is CompositeTransform existing) return existing;
        target.RenderTransformOrigin = new(.5, .5);
        var transform = new CompositeTransform();
        target.RenderTransform = transform;
        return transform;
    }

    public void Enter(FrameworkElement target, bool vertical = true, int direction = 1)
    {
        var t = Prepare(target);
        Run(target, To(t, vertical ? "TranslateY" : "TranslateX", (vertical ? 12 : 18) * direction, 0, 275),
            To(target, "Opacity", 0.2, 1, 200));
    }

    // ContentDialog hosts its surface in a separate popup. Keep the native scale
    // transform intact and animate the surface, including its title and buttons.
    public void OnDialogLoad(FrameworkElement content)
    {
        content.Loaded += Start;
        void Start(object sender, RoutedEventArgs args)
        {
            content.Loaded -= Start;
            if (!Runs) return;
            for (DependencyObject? node = content; node != null; node = VisualTreeHelper.GetParent(node))
            {
                if (node is not Border { Name: "BackgroundElement" } surface) continue;
                var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(surface);
                var slide = visual.Compositor.CreateVector3KeyFrameAnimation();
                slide.Target = "Translation";
                slide.Duration = TimeSpan.FromMilliseconds(270);
                slide.InsertKeyFrame(0, new System.Numerics.Vector3(0, 18, 0));
                slide.InsertKeyFrame(1, System.Numerics.Vector3.Zero,
                    visual.Compositor.CreateCubicBezierEasingFunction(new(.12f, .85f), new(.24f, 1)));
                surface.StartAnimation(slide);
                Run(surface, To(surface, "Opacity", .05, 1, 210));
                return;
            }
            Enter(content);
        }
    }

    public void Pop(FrameworkElement badge)
    {
        var t = Prepare(badge);
        var x = To(t, "ScaleX", .72, 1, 380);
        var y = To(t, "ScaleY", .72, 1, 380);
        x.EasingFunction = new BackEase { Amplitude = .65, EasingMode = EasingMode.EaseOut };
        y.EasingFunction = new BackEase { Amplitude = .65, EasingMode = EasingMode.EaseOut };
        Run(badge, x, y);
    }

    public void Spin(FrameworkElement target, bool spinning)
    {
        if (!spinning || !Runs) { Stop(target); return; }
        if (playing.ContainsKey(target)) return;
        var step = To(Prepare(target), "Rotation", 0, 360, 1500);
        step.EasingFunction = null;
        step.RepeatBehavior = RepeatBehavior.Forever;
        Run(target, step);
    }

    public void Float(FrameworkElement target, bool moving)
    {
        if (!moving || !Runs) { Stop(target); return; }
        if (playing.ContainsKey(target)) return;
        var step = To(Prepare(target), "TranslateY", 0, -6, 1300);
        step.AutoReverse = true;
        step.EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut };
        step.RepeatBehavior = RepeatBehavior.Forever;
        Run(target, step);
    }

    public void Meter(ProgressBar bar, double value, bool fromZero)
    {
        var from = fromZero ? 0 : bar.Value;
        Stop(bar);
        bar.Value = value;
        if (!Runs || Math.Abs(value - from) < .1) return;
        var step = To(bar, "Value", from, value, 530);
        step.EnableDependentAnimation = true;
        Run(bar, step);
    }

#if DEBUG
    private sealed record Probe(ProgressBar Clock, DependencyObject Destination, DependencyProperty Key, object Original)
    {
        public void Apply() => Destination.SetValue(Key, Clock.Value);
        public void Restore() => Destination.SetValue(Key, Original);
    }
    private readonly Dictionary<Timeline, Probe> probes = [];
    internal Grid? ProbeHost { get; set; }
    internal bool Sampling { get; set; }
    internal void Seek(int millisecond)
    {
        foreach (var current in playing.Values.ToArray())
            current.SeekAlignedToLastTick(TimeSpan.FromMilliseconds(millisecond));
        foreach (var value in probes.Values.ToArray()) value.Apply();
    }
#endif
}
