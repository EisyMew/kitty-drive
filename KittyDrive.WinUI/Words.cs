using System.Globalization;
using System.Resources;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace KittyDrive.WinUI;

public sealed partial class Words : DependencyObject
{
    internal static readonly ResourceManager Texts = new("KittyDrive.WinUI.Strings", typeof(Words).Assembly);
    internal static CultureInfo Culture { get; private set; } = CultureInfo.CurrentUICulture;
    internal static bool Chinese => Culture.TwoLetterISOLanguageName == "zh";
    private static readonly List<WeakReference<DependencyObject>> Targets = [];
    public static DependencyProperty KeyProperty { get; } = DependencyProperty.RegisterAttached("Key", typeof(string),
        typeof(Words), new PropertyMetadata(null, OnKey));
    public static void SetKey(DependencyObject target, string value) => target.SetValue(KeyProperty, value);
    public static string GetKey(DependencyObject target) => (string)target.GetValue(KeyProperty);
    private static void OnKey(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not string key) return;
        Targets.Add(new(target));
        Set(target, key);
    }
    private static void Set(DependencyObject target, string key)
    {
        var value = T(key);
        if (target is TextBlock text) text.Text = value;
        else if (target is Expander expander) expander.Header = value;
        else if (target is ContentControl content) content.Content = value;
    }
    internal static void Change(string language)
    {
        Culture = language switch
        {
            "zh-Hans" => CultureInfo.GetCultureInfo("zh-CN"),
            "en" => CultureInfo.GetCultureInfo("en-US"),
            _ => CultureInfo.CurrentUICulture
        };
        foreach (var weak in Targets.ToArray())
            if (weak.TryGetTarget(out var item)) Set(item, GetKey(item));
            else Targets.Remove(weak);
    }

    internal static string T(string key, params object[] values)
    {
        var s = Texts.GetString(key, Chinese ? CultureInfo.GetCultureInfo("zh-Hans") : Culture) ?? key;
        return values.Length == 0 ? s : string.Format(Culture, s, values);
    }

    internal static string Bytes(double value)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return value.ToString(unit == 0 ? "N0" : "0.##", Culture) + " " + units[unit];
    }
}
