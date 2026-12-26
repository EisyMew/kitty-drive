using Microsoft.UI.Xaml;

namespace KittyDrive.WinUI;

public partial class App : Application
{
    private Window? window;
    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
#if DEBUG
        if (Environment.GetCommandLineArgs().Contains("--smoke-test"))
        {
            Environment.ExitCode = 3;
            var test = new MainWindow(preview: true);
            window = test;
            test.Activate();
            test.DispatcherQueue.TryEnqueue(test.CheckLanguages);
            return;
        }
#endif
        window = new MainWindow();
        window.Activate();
    }
}
