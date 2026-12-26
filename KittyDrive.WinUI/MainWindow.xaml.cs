using System.Globalization;
using System.Resources;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Control;

namespace KittyDrive.WinUI;

public sealed partial class MainWindow : Window
{
    private static readonly ResourceManager Texts = new("KittyDrive.WinUI.Strings", typeof(MainWindow).Assembly);
    private static readonly string Preference = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KittyDrive", "language.txt");
    private CultureInfo culture = CultureInfo.CurrentUICulture;
    private EffectiveSettings[] entries = [];
    private ServiceStatus? status;
    private string state = "Loading";
    private readonly bool preview;
    private bool updating;
    private int revision;

    public MainWindow(bool preview = false)
    {
        this.preview = preview;
        InitializeComponent();
        AppWindow.Resize(new Windows.Graphics.SizeInt32(860, 650));
        string? saved = null;
        try { if (!preview && File.Exists(Preference)) saved = File.ReadAllText(Preference); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        updating = true;
        Languages.SelectedIndex = saved switch { "zh-Hans" => 1, "en" => 2, _ => 0 };
        updating = false;
        Render();
        Closed += (_, _) => revision++;
        if (preview) { state = "Empty"; Render(); }
        else _ = ReloadAsync();
    }

    private string T(string key) => Texts.GetString(key, culture) ?? key;

    private void Render()
    {
        culture = Languages.SelectedIndex switch
        {
            1 => CultureInfo.GetCultureInfo("zh-Hans"),
            2 => CultureInfo.GetCultureInfo("en-US"),
            _ => CultureInfo.CurrentUICulture
        };
        Heading.Text = T("Heading");
        SystemLanguage.Content = T("System");
        AutomationProperties.SetName(Languages, T("Language"));
        Drives.Header = T("Drive");
        Drives.Visibility = entries.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Refresh.Content = T("Refresh");
        Note.Text = T("Note");
        StateLabel.Text = T(state);
        Detail.Text = state == "Empty" ? T("Setup") : Drives.SelectedIndex < 0 ? "" :
            entries[Drives.SelectedIndex].SyncRoot.Value;
        if (status != null)
            Detail.Text += Environment.NewLine + string.Format(culture, T("Counts"), status.ItemsTracked, status.ProblemsReported);
    }

    private void LanguageChanged(object sender, SelectionChangedEventArgs args)
    {
        if (updating || Languages.SelectedIndex < 0) return;
        Render();
        if (preview) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Preference)!);
            File.WriteAllText(Preference, Languages.SelectedIndex switch { 1 => "zh-Hans", 2 => "en", _ => "system" });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private async Task ReloadAsync()
    {
        updating = true;
        revision++;
        try
        {
            var previous = Drives.SelectedIndex < 0 ? null : entries[Drives.SelectedIndex].SyncRoot.Value;
            entries = DriveSettingsFile.ResolveDrives(DriveSettingsFile.Load()).Where(d => d.HasRemote).ToArray();
            Drives.ItemsSource = entries.Select(d => d.DisplayName).ToArray();
            Drives.SelectedIndex = entries.Length == 0 ? -1 :
                Math.Max(0, Array.FindIndex(entries, d => d.SyncRoot.Value == previous));
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            entries = [];
            Drives.ItemsSource = null;
            status = null;
            state = "Error";
            Render();
            return;
        }
        finally { updating = false; }
        await QueryAsync();
    }

    private async Task QueryAsync()
    {
        int request = ++revision;
        status = null;
        state = Drives.SelectedIndex < 0 ? "Empty" : "Loading";
        Render();
        if (Drives.SelectedIndex < 0) return;
        try
        {
            var root = entries[Drives.SelectedIndex].SyncRoot.Value;
            var result = await ServiceControl.GetStatusAsync(root, TimeSpan.FromSeconds(2));
            if (request != revision) return;
            status = result;
            state = result?.State.ToString() ?? (ServiceControl.IsRunning(root) ? "Error" : "Stopped");
        }
        catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException)
        {
            if (request != revision) return;
            state = "Error";
        }
        Render();
    }

    private async void RefreshClicked(object sender, RoutedEventArgs args) => await ReloadAsync();
    private async void DriveChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!updating) await QueryAsync();
    }
}
