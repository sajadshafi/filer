using Filer.Desktop.App;
using Filer.Desktop.Transport;
using Microsoft.UI.Xaml;

namespace Filer.Windows;

public partial class App : Application
{
    private MainWindow? _window;

    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // The override lets tests run beside a real installation without touching its identity or settings.
        var state = Environment.GetEnvironmentVariable("FILER_STATE_DIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Filer");
        _window = new MainWindow(new DesktopController(state, new WindowsAdvertiser()));
        _window.Activate();
    }
}
