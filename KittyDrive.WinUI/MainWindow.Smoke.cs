#if DEBUG
using System.Globalization;
using OpenCfDrive.Core.Control;

namespace KittyDrive.WinUI;

public sealed partial class MainWindow
{
    internal async void CheckLanguages()
    {
        try
        {
            var systemTitle = Heading.Text;
            var chinese = Texts.GetResourceSet(CultureInfo.GetCultureInfo("zh-Hans"), true, false)!;
            var neutral = Texts.GetResourceSet(CultureInfo.InvariantCulture, true, false)!;
            foreach (System.Collections.DictionaryEntry entry in neutral)
                if (string.IsNullOrWhiteSpace(chinese.GetString((string)entry.Key)))
                    throw new InvalidOperationException((string)entry.Key);
            foreach (var (index, title, empty) in new[] {
                (1, "网盘状态", "尚未配置网盘"), (2, "Drive status", "No drive configured") })
            {
                Languages.SelectedIndex = index;
                if (Heading.Text != title || StateLabel.Text != empty)
                    throw new InvalidOperationException("Window language did not change");
                foreach (var key in Enum.GetNames<ServiceState>())
                    if (T(key) == key && index == 1) throw new InvalidOperationException(key);
                _ = string.Format(culture, T("Counts"), 1234, 2);
            }
            Languages.SelectedIndex = 0;
            if (Heading.Text != systemTitle || culture.Name != CultureInfo.CurrentUICulture.Name)
                throw new InvalidOperationException("System language was not restored");
            if (Texts.GetString("Heading", CultureInfo.GetCultureInfo("fr-FR")) != "Drive status")
                throw new InvalidOperationException("Missing English fallback");
            // A made-up pipe name tests the real status client without starting a service.
            var fake = new OpenCfDrive.Core.Configuration.DriveSettings
            {
                SyncRoot = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")),
                Remote = "local-test:"
            };
            updating = true;
            entries = [OpenCfDrive.Core.Configuration.DriveSettingsFile.Resolve(fake, _ => null)];
            Drives.ItemsSource = new[] { "Test" };
            Drives.SelectedIndex = 0;
            updating = false;
            await QueryAsync();
            if (state != "Stopped" || Detail.Text != fake.SyncRoot)
                throw new InvalidOperationException("Missing service not detected");
            Environment.ExitCode = 0;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            Environment.ExitCode = 2;
        }
        Close();
    }
}
#endif
