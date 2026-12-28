using System;
using System.Windows;

namespace WindowsSystemMonitor.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        Window window = Array.Exists(e.Args, argument =>
            string.Equals(argument, "--webview2-prototype", StringComparison.OrdinalIgnoreCase))
            ? new WebView2PrototypeWindow()
            : new MainWindow();

        MainWindow = window;
        window.Show();
    }
}
