using KittyDrive.Sync.Host;
using Microsoft.UI.Xaml;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace KittyDrive.WinUI;

public partial class App : Application
{
    private MainWindow? window;
    private Mutex? instance;
    private EventWaitHandle? wake;
    private RegisteredWaitHandle? watch;

    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var options = Environment.GetCommandLineArgs();
        bool test = false;
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KittyDrive");
#if DEBUG
        if (options.Contains("--smoke-test"))
        {
            test = true;
            Environment.ExitCode = 3;
            var lab = Environment.GetEnvironmentVariable("KITTY_SMOKE_DIR");
            root = Path.Combine(lab ?? Path.GetTempPath(), "WindowTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "started.txt"), "Kitty Drive");
            UnhandledException += (_, e) => File.WriteAllText(Path.Combine(root, "failure.txt"), e.Exception.ToString());
        }
#endif
        if (options.Contains("--self-check"))
        {
            test = true;
            Environment.ExitCode = 3;
            root = Path.Combine(Path.GetTempPath(), "KittyDrive-Check", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            UnhandledException += (_, e) => File.WriteAllText(Path.Combine(root, "failure.txt"), e.Exception.ToString());
        }
        if (!test)
        {
            string key = @"Local\KittyDrive." + WindowsIdentity.GetCurrent().User?.Value;
            instance = new Mutex(false, key, out var first);
            wake = new EventWaitHandle(false, EventResetMode.AutoReset, key + ".Show");
            if (!first) { wake.Set(); Exit(); return; }
        }

        try
        {
            var model = new Workspace(root);
            window = new MainWindow(model, test);
            window.Closed += (_, _) =>
            {
                watch?.Unregister(null);
                wake?.Dispose();
                instance?.Dispose();
            };
            if (wake != null) watch = ThreadPool.RegisterWaitForSingleObject(wake,
                (_, _) => window.DispatcherQueue.TryEnqueue(window.BringToFront), null, Timeout.Infinite, false);
            window.Begin(options.Contains("--background"));
        }
        catch (Exception e)
        {
            Environment.ExitCode = 2;
            if (test) File.WriteAllText(Path.Combine(root, "failure.txt"), e.ToString());
            else MessageBoxW(0, Words.T("Error") + Environment.NewLine + e.GetType().Name, "Kitty Drive", 0x10);
            Exit();
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(nint hwnd, string text, string caption, uint flags);
}
