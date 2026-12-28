using System;
using System.Windows;

namespace WindowsSystemMonitor.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // WebView2 is the single supported user interface.
        // WPF remains the native host for telemetry, settings, windowing and tray integration.
        Window window = new WebView2PrototypeWindow();

        MainWindow = window;
        window.Show();
    }
}
