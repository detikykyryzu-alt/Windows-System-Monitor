using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using Microsoft.Web.WebView2.Core;

namespace WindowsSystemMonitor.App;

public partial class WebView2PrototypeWindow : Window
{
    private static readonly (string Id, string Name, string Unit)[] DisplayMetrics =
    [
        ("cpu.temperature", "Температура CPU", "°C"),
        ("cpu.load", "Загрузка CPU", "%"),
        ("gpu.temperature", "Температура GPU", "°C"),
        ("gpu.load", "Загрузка GPU", "%"),
        ("gpu.memory", "Видеопамять VRAM", "ГБ"),
        ("memory.usage", "Оперативная память", "%"),
        ("cpu.frequency", "Частота CPU", "МГц"),
        ("storage.temperature", "Температура SSD", "°C"),
        ("network.throughput", "Скорость сети", "Мбит/с")
    ];

    private SystemTelemetryService? telemetry;
    private IReadOnlyDictionary<string, MetricSample> latestSamples =
        new Dictionary<string, MetricSample>(StringComparer.Ordinal);
    private bool pageReady;

    public WebView2PrototypeWindow()
    {
        InitializeComponent();
        Loaded += Window_Loaded;
        Closed += Window_Closed;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            Browser.DefaultBackgroundColor = System.Drawing.Color.Transparent;
            await Browser.EnsureCoreWebView2Async();

            Browser.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            Browser.CoreWebView2.Settings.AreDevToolsEnabled = false;
            Browser.CoreWebView2.Settings.IsStatusBarEnabled = false;
            Browser.CoreWebView2.Settings.IsZoomControlEnabled = false;
            Browser.CoreWebView2.WebMessageReceived += Browser_WebMessageReceived;
            Browser.CoreWebView2.NavigationCompleted += (_, args) =>
            {
                if (!args.IsSuccess)
                    return;
                pageReady = true;
                PublishSamples();
            };

            var webRoot = Path.Combine(AppContext.BaseDirectory, "WebView2Prototype");
            var pagePath = Path.Combine(webRoot, "index.html");
            if (!File.Exists(pagePath))
                throw new FileNotFoundException("Не найдены локальные файлы WebView2-прототипа.", pagePath);

            Browser.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "monitor.local", webRoot, CoreWebView2HostResourceAccessKind.DenyCors);
            Browser.Source = new Uri("https://monitor.local/index.html");

            telemetry = new SystemTelemetryService();
            telemetry.SetHardwareEnabled(true);
            telemetry.SamplesUpdated += Telemetry_SamplesUpdated;
            telemetry.ErrorOccurred += Telemetry_ErrorOccurred;
            telemetry.SetInterval(TimeSpan.FromSeconds(1));
            telemetry.Start();
        }
        catch (Exception error)
        {
            MessageBox.Show(
                "Не удалось запустить WebView2-прототип.\n\n" + error.Message +
                "\n\nПроверьте наличие Microsoft Edge WebView2 Runtime.",
                "WebView2 — прототип", MessageBoxButton.OK, MessageBoxImage.Error);
            Close();
        }
    }

    private void Telemetry_SamplesUpdated(IReadOnlyDictionary<string, MetricSample> samples)
    {
        latestSamples = samples;
        Dispatcher.BeginInvoke(new Action(PublishSamples));
    }

    private void Telemetry_ErrorOccurred(string message)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (pageReady && Browser.CoreWebView2 is not null)
            {
                Browser.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
                {
                    type = "telemetry-error",
                    message
                }));
            }
        }));
    }

    private void PublishSamples()
    {
        if (!pageReady || Browser.CoreWebView2 is null)
            return;

        var metrics = DisplayMetrics.Select(definition =>
        {
            var available = latestSamples.TryGetValue(definition.Id, out var sample);
            return new
            {
                id = definition.Id,
                name = definition.Name,
                value = available ? sample!.Value : "—",
                unit = available ? sample!.Unit : definition.Unit,
                state = available ? sample!.State : "Датчик пока не предоставил показание",
                available
            };
        }).ToArray();

        Browser.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
        {
            type = "telemetry",
            metrics
        }));
    }

    private void Browser_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var message = JsonDocument.Parse(e.WebMessageAsJson);
            if (message.RootElement.TryGetProperty("type", out var type) &&
                type.GetString() == "closePrototype")
            {
                Dispatcher.BeginInvoke(new Action(Close));
            }
        }
        catch (JsonException)
        {
            // Ignore malformed messages from the local prototype page.
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        if (telemetry is not null)
        {
            telemetry.SamplesUpdated -= Telemetry_SamplesUpdated;
            telemetry.ErrorOccurred -= Telemetry_ErrorOccurred;
            telemetry.Dispose();
            telemetry = null;
        }
    }
}
