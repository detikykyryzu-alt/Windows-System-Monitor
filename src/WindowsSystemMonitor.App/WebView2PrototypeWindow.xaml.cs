using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;
using WindowsSystemMonitor.Core.Telemetry;

namespace WindowsSystemMonitor.App;

public partial class WebView2PrototypeWindow : Window
{
    private static readonly string SettingsHubPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "WindowsSystemMonitor", "settings-hub.json");

    private SystemTelemetryService? telemetry;
    private IReadOnlyDictionary<string, MetricSample> latestSamples =
        new Dictionary<string, MetricSample>(StringComparer.Ordinal);
    private bool pageReady;
    private bool hardwareEnabled = true;
    private bool dragLocked;
    private Forms.NotifyIcon? trayIcon;
    private Forms.ContextMenuStrip? trayMenu;
    private readonly DispatcherTimer boundsSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer fullscreenWatcher = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool hiddenForFullscreen;
    private bool hiddenByUser;
    private bool telemetryPausedForFullscreen;
    private static string BoundsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "WindowsSystemMonitor", "webview2-prototype.json");

    public WebView2PrototypeWindow()
    {
        InitializeComponent();
        Loaded += Window_Loaded;
        Closed += Window_Closed;
        boundsSaveTimer.Tick += (_, _) =>
        {
            boundsSaveTimer.Stop();
            SaveWindowBounds();
        };
        fullscreenWatcher.Tick += (_, _) => UpdateFullscreenBehavior();
        SizeChanged += (_, _) => ScheduleBoundsSave();
        LocationChanged += (_, _) => ScheduleBoundsSave();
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
            Browser.CoreWebView2.NavigationStarting += (_, args) =>
            {
                if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var target) ||
                    target.Scheme != Uri.UriSchemeHttps ||
                    !target.Host.Equals("monitor.local", StringComparison.OrdinalIgnoreCase))
                    args.Cancel = true;
            };
            Browser.CoreWebView2.NewWindowRequested += (_, args) => args.Handled = true;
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

            var settings = LoadSettingsHub();
            ApplyInitialPlacement(settings);
            RestoreWindowBounds();
            if (!settings.TryGetValue("general.tray", out var trayValue) ||
                !bool.TryParse(trayValue, out var trayEnabled) || trayEnabled)
                CreateTrayIcon();
            hardwareEnabled = !settings.TryGetValue("sensors.source", out var source) ||
                              !string.Equals(source, "Windows API", StringComparison.OrdinalIgnoreCase);

            telemetry = new SystemTelemetryService();
            telemetry.SetHardwareEnabled(hardwareEnabled);
            telemetry.SamplesUpdated += Telemetry_SamplesUpdated;
            telemetry.ErrorOccurred += Telemetry_ErrorOccurred;
            telemetry.SetInterval(TimeSpan.FromMilliseconds(ReadPollingInterval(settings)));
            telemetry.Start();
            fullscreenWatcher.Start();
            UpdateFullscreenBehavior();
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

    private void ApplyInitialPlacement(IReadOnlyDictionary<string, string> settings)
    {
        Topmost = settings.TryGetValue("behavior.topmost", out var topmostValue) &&
                  bool.TryParse(topmostValue, out var topmost) && topmost;
        dragLocked = settings.TryGetValue("layout.lock", out var lockValue) &&
                     bool.TryParse(lockValue, out var isLocked) && isLocked;
        var resizeEnabled = !settings.TryGetValue("layout.resize", out var resizeValue) ||
                            !bool.TryParse(resizeValue, out var canResize) || canResize;
        ResizeMode = resizeEnabled ? System.Windows.ResizeMode.CanResize : System.Windows.ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        var workArea = SystemParameters.WorkArea;
        Width = Math.Min(Width, Math.Max(MinWidth, workArea.Width - 16));
        Height = Math.Min(Height, Math.Max(MinHeight, workArea.Height - 16));
        var side = settings.GetValueOrDefault("layout.side", "Справа");
        var offset = settings.TryGetValue("layout.offset", out var offsetValue) &&
                     double.TryParse(offsetValue, System.Globalization.NumberStyles.Float,
                         System.Globalization.CultureInfo.InvariantCulture, out var parsedOffset)
            ? Math.Clamp(parsedOffset, 0, 120)
            : 18;
        Left = side switch
        {
            "Слева" => workArea.Left + offset,
            "Свободно" => workArea.Left + (workArea.Width - Width) / 2,
            _ => workArea.Right - Width - offset
        };
        Top = workArea.Top + Math.Max(8, (workArea.Height - Height) / 2);
    }

    private void CreateTrayIcon()
    {
        trayMenu = new Forms.ContextMenuStrip();
        trayMenu.Items.Add("Показать / скрыть", null, (_, _) =>
            Dispatcher.BeginInvoke(new Action(ToggleVisibility)));
        trayMenu.Items.Add(new Forms.ToolStripSeparator());
        trayMenu.Items.Add("Выход", null, (_, _) =>
            Dispatcher.BeginInvoke(new Action(Close)));

        trayIcon = new Forms.NotifyIcon
        {
            Icon = Drawing.SystemIcons.Application,
            Text = "Системный монитор — WebView2",
            ContextMenuStrip = trayMenu,
            Visible = true
        };
        trayIcon.DoubleClick += (_, _) =>
            Dispatcher.BeginInvoke(new Action(ToggleVisibility));
    }

    private void ToggleVisibility()
    {
        if (IsVisible)
        {
            hiddenByUser = true;
            Hide();
        }
        else
        {
            hiddenByUser = false;
            Show();
            Activate();
        }
    }

    private void ScheduleBoundsSave()
    {
        if (!IsLoaded)
            return;
        boundsSaveTimer.Stop();
        boundsSaveTimer.Start();
    }

    private void RestoreWindowBounds()
    {
        try
        {
            if (!File.Exists(BoundsPath))
                return;
            using var document = JsonDocument.Parse(File.ReadAllText(BoundsPath));
            var root = document.RootElement;
            var width = ReadBound(root, "Width", Width);
            var height = ReadBound(root, "Height", Height);
            var left = ReadBound(root, "Left", double.NaN);
            var top = ReadBound(root, "Top", double.NaN);
            var workArea = SystemParameters.WorkArea;
            Width = Math.Clamp(width, MinWidth, Math.Max(MinWidth, Math.Min(900, workArea.Width - 16)));
            Height = Math.Clamp(height, MinHeight, Math.Max(MinHeight, Math.Min(1600, workArea.Height - 16)));
            if (double.IsFinite(left) && double.IsFinite(top) &&
                left >= SystemParameters.VirtualScreenLeft - Width + 80 &&
                left <= SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 80 &&
                top >= SystemParameters.VirtualScreenTop - Height + 80 &&
                top <= SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 80)
            {
                Left = left;
                Top = top;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // A damaged prototype-only geometry file must not prevent startup.
        }
    }

    private static double ReadBound(JsonElement root, string name, double fallback)
    {
        return root.TryGetProperty(name, out var value) && value.TryGetDouble(out var result) &&
               double.IsFinite(result)
            ? result
            : fallback;
    }

    private void SaveWindowBounds()
    {
        try
        {
            var directory = Path.GetDirectoryName(BoundsPath)!;
            Directory.CreateDirectory(directory);
            var temporaryPath = BoundsPath + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(new
            {
                Width,
                Height,
                Left,
                Top
            }, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporaryPath, BoundsPath, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The prototype remains usable if optional geometry persistence fails.
        }
    }

    private static int ReadPollingInterval(IReadOnlyDictionary<string, string> settings)
    {
        if (!settings.TryGetValue("performance.interval", out var value))
            return 1000;
        return value switch
        {
            "500 мс" => 500,
            "2000 мс" => 2000,
            "5000 мс" => 5000,
            _ => 1000
        };
    }

    private static Dictionary<string, string> LoadSettingsHub()
    {
        try
        {
            if (!File.Exists(SettingsHubPath))
                return new Dictionary<string, string>(StringComparer.Ordinal);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(SettingsHubPath))
                   ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private static void SaveSettingsHubValue(string key, string value)
    {
        var settings = LoadSettingsHub();
        settings[key] = value;
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsHubPath)!);
        var temporaryPath = SettingsHubPath + ".webview.tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings,
            new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporaryPath, SettingsHubPath, true);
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
        if (!pageReady || Browser.CoreWebView2 is null || telemetry is null)
            return;

        var settings = LoadSettingsHub();
        var defaults = DefaultSensorCatalog.Create().Select(definition =>
        {
            var visible = ReadVisibility(settings, definition.Id, defaultValue: true);
            var available = latestSamples.TryGetValue(definition.Id, out var sample);
            return new
            {
                id = definition.Id,
                name = definition.DisplayName,
                category = GetCategoryName(definition.Category),
                hardwareName = "",
                sensorType = "System",
                value = available ? sample!.Value : "—",
                unit = available ? sample!.Unit : definition.Unit,
                state = available ? sample!.State : "Нет актуального показания",
                available,
                visible,
                isDefault = true
            };
        });

        var hardware = hardwareEnabled
            ? telemetry.SensorCatalog.Select(sensor =>
            {
                var defaultVisible = sensor.SensorType.Equals("Fan", StringComparison.OrdinalIgnoreCase);
                var visible = ReadVisibility(settings, sensor.Id, defaultVisible);
                var available = latestSamples.TryGetValue(sensor.Id, out var sample);
                return new
                {
                    id = sensor.Id,
                    name = sensor.DisplayName,
                    category = sensor.Category,
                    hardwareName = sensor.HardwareName,
                    sensorType = sensor.SensorType,
                    value = available ? sample!.Value : "—",
                    unit = available ? sample!.Unit : sensor.Unit,
                    state = available ? sample!.State : "Датчик обнаружен, но показание недоступно",
                    available,
                    visible,
                    isDefault = false
                };
            })
            : Enumerable.Empty<object>();

        var metrics = defaults.Cast<object>().Concat(hardware).ToArray();
        Browser.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
        {
            type = "telemetry",
            metrics,
            providerStatus = hardwareEnabled ? telemetry.HardwareProviderStatus : "Аппаратный источник отключён настройкой",
            settings = new
            {
                panelOpacity = settings.GetValueOrDefault("appearance.panelOpacity", "92"),
                cardOpacity = settings.GetValueOrDefault("appearance.cardOpacity", "100"),
                spacing = settings.GetValueOrDefault("layout.spacing", "8"),
                theme = settings.GetValueOrDefault("appearance.theme", "Тёмная"),
                accent = settings.GetValueOrDefault("appearance.accent", "Сине-фиолетовый"),
                material = settings.GetValueOrDefault("appearance.material", "Полупрозрачный"),
                radius = settings.GetValueOrDefault("appearance.radius", "10"),
                border = settings.GetValueOrDefault("appearance.border", "45"),
                font = settings.GetValueOrDefault("appearance.font", "Средний"),
                icons = settings.GetValueOrDefault("appearance.icons", "Средний"),
                animations = settings.GetValueOrDefault("appearance.animations", "true"),
                cardFormat = settings.GetValueOrDefault("cards.format", "Авто"),
                cardsPeriod = settings.GetValueOrDefault("cards.period", "60 секунд"),
                graphInterval = settings.GetValueOrDefault("performance.graph", "1 секунда"),
                temperatureUnits = settings.GetValueOrDefault("sensors.units", "Авто"),
                layoutSide = settings.GetValueOrDefault("layout.side", "Справа"),
                layoutOffset = settings.GetValueOrDefault("layout.offset", "18"),
                topmost = settings.TryGetValue("behavior.topmost", out var topmostValue) &&
                          bool.TryParse(topmostValue, out var isTopmost) && isTopmost,
                layoutLock = settings.TryGetValue("layout.lock", out var layoutLockValue) &&
                             bool.TryParse(layoutLockValue, out var isLayoutLocked) && isLayoutLocked,
                layoutResize = !settings.TryGetValue("layout.resize", out var layoutResizeValue) ||
                               !bool.TryParse(layoutResizeValue, out var isLayoutResizeEnabled) || isLayoutResizeEnabled,
                hideFullscreen = !settings.TryGetValue("behavior.fullscreen", out var hideFullscreenValue) ||
                                 !bool.TryParse(hideFullscreenValue, out var isHideFullscreenEnabled) || isHideFullscreenEnabled,
                pauseFullscreen = settings.TryGetValue("behavior.pause", out var pauseFullscreenValue) &&
                                  bool.TryParse(pauseFullscreenValue, out var isPauseFullscreenEnabled) && isPauseFullscreenEnabled,
                slowGames = !settings.TryGetValue("behavior.games", out var slowGamesValue) ||
                            !bool.TryParse(slowGamesValue, out var isSlowGamesEnabled) || isSlowGamesEnabled,
                showUnavailable = !settings.TryGetValue("sensors.unavailable", out var unavailableValue) ||
                                  !bool.TryParse(unavailableValue, out var showUnavailableValue) || showUnavailableValue,
                historyPeriodSeconds = settings.GetValueOrDefault("cards.period", "60 секунд") switch
                {
                    "30 секунд" => 30,
                    "5 минут" => 300,
                    "15 минут" => 900,
                    _ => 60
                },
                graphIntervalMs = settings.GetValueOrDefault("performance.graph", "1 секунда") switch
                {
                    "500 мс" => 500,
                    "2 секунды" => 2000,
                    "5 секунд" => 5000,
                    _ => 1000
                }
            },
            updatedAt = DateTimeOffset.Now
        }));
    }

    private static bool ReadVisibility(
        IReadOnlyDictionary<string, string> settings,
        string id,
        bool defaultValue)
    {
        return settings.TryGetValue($"sensors.visible.{id}", out var value) &&
               bool.TryParse(value, out var visible)
            ? visible
            : defaultValue;
    }

    private static string GetCategoryName(SensorCategory category) => category switch
    {
        SensorCategory.Cpu => "Процессор",
        SensorCategory.Gpu => "Видеокарта",
        SensorCategory.Memory => "Память",
        SensorCategory.Storage => "Накопитель",
        SensorCategory.Network => "Сеть",
        SensorCategory.Cooling => "Охлаждение",
        _ => "Оборудование"
    };

    private void Browser_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var message = JsonDocument.Parse(e.WebMessageAsJson);
            if (!message.RootElement.TryGetProperty("type", out var type))
                return;

            switch (type.GetString())
            {
                case "closePrototype":
                    Dispatcher.BeginInvoke(new Action(Close));
                    break;

                case "sensorVisibility":
                    var sensorId = message.RootElement.GetProperty("id").GetString();
                    var visible = message.RootElement.GetProperty("visible").GetBoolean();
                    if (!string.IsNullOrWhiteSpace(sensorId) &&
                        (DefaultSensorCatalog.Create().Any(sensor => sensor.Id == sensorId) ||
                         telemetry?.SensorCatalog.Any(sensor => sensor.Id == sensorId) == true))
                    {
                        SaveSettingsHubValue($"sensors.visible.{sensorId}", visible.ToString());
                        PublishSamples();
                    }
                    break;

                case "appearanceSetting":
                    var key = message.RootElement.GetProperty("key").GetString();
                    var value = message.RootElement.GetProperty("value").GetString();
                    if (key is "appearance.panelOpacity" or "appearance.cardOpacity" &&
                        !string.IsNullOrWhiteSpace(value) &&
                        double.TryParse(value, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var opacity))
                    {
                        SaveSettingsHubValue(key, Math.Clamp(opacity, 0, 100)
                            .ToString("0", System.Globalization.CultureInfo.InvariantCulture));
                    }
                    else if (key == "layout.spacing" &&
                             !string.IsNullOrWhiteSpace(value) &&
                             int.TryParse(value, out var spacing))
                    {
                        SaveSettingsHubValue(key, Math.Clamp(spacing, 0, 32).ToString());
                    }
                    else if (key == "cards.format" && value is "Авто" or "Число" or "График")
                    {
                        SaveSettingsHubValue(key, value);
                        PublishSamples();
                    }
                    else if (key == "cards.period" && (value is "30 секунд" or "60 секунд" or "5 минут" or "15 минут"))
                    {
                        SaveSettingsHubValue(key, value);
                        PublishSamples();
                    }
                    else if (key == "performance.graph" && (value is "500 мс" or "1 секунда" or "2 секунды" or "5 секунд"))
                    {
                        SaveSettingsHubValue(key, value);
                        PublishSamples();
                    }
                    else if (key == "sensors.units" && value is "Авто" or "Цельсий" or "Фаренгейт" or "Кельвин")
                    {
                        SaveSettingsHubValue(key, value);
                        PublishSamples();
                    }
                    else if (key == "sensors.unavailable" && bool.TryParse(value, out var showUnavailable))
                    {
                        SaveSettingsHubValue(key, showUnavailable.ToString());
                        PublishSamples();
                    }
                    else if (key == "appearance.theme" && (value is "Тёмная" or "Светлая" or "Системная"))
                    {
                        SaveSettingsHubValue(key, value);
                        PublishSamples();
                    }
                    else if (key == "appearance.accent" && (value is "Сине-фиолетовый" or "Синий" or "Фиолетовый" or "Зелёный" or "Пользовательский"))
                    {
                        SaveSettingsHubValue(key, value);
                        PublishSamples();
                    }
                    else if (key == "appearance.material" && (value is "Полупрозрачный" or "Сплошной" or "Системный эффект"))
                    {
                        SaveSettingsHubValue(key, value);
                        PublishSamples();
                    }
                    else if ((key is "appearance.radius" or "appearance.border") &&
                             !string.IsNullOrWhiteSpace(value) &&
                             double.TryParse(value, System.Globalization.NumberStyles.Float,
                                 System.Globalization.CultureInfo.InvariantCulture, out var visualValue))
                    {
                        var maximum = key == "appearance.radius" ? 24 : 100;
                        SaveSettingsHubValue(key, Math.Clamp(visualValue, 0, maximum)
                            .ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
                        PublishSamples();
                    }
                    else if ((key is "appearance.font" or "appearance.icons") &&
                             (value is "Маленький" or "Средний" or "Большой"))
                    {
                        SaveSettingsHubValue(key, value);
                        PublishSamples();
                    }
                    else if (key == "appearance.animations" && bool.TryParse(value, out var animations))
                    {
                        SaveSettingsHubValue(key, animations.ToString());
                        PublishSamples();
                    }
                    else if (key == "layout.side" && value is "Слева" or "Справа" or "Свободно")
                    {
                        SaveSettingsHubValue(key, value);
                        ApplyPlacementSettings();
                        PublishSamples();
                    }
                    else if (key == "layout.offset" &&
                             int.TryParse(value, out var offset))
                    {
                        SaveSettingsHubValue(key, Math.Clamp(offset, 0, 120).ToString());
                        ApplyPlacementSettings();
                        PublishSamples();
                    }
                    else if (key == "behavior.topmost" && bool.TryParse(value, out var topmost))
                    {
                        SaveSettingsHubValue(key, topmost.ToString());
                        Topmost = topmost;
                        PublishSamples();
                    }
                    else if (key == "layout.lock" && bool.TryParse(value, out var layoutLocked))
                    {
                        SaveSettingsHubValue(key, layoutLocked.ToString());
                        dragLocked = layoutLocked;
                        PublishSamples();
                    }
                    else if (key == "layout.resize" && bool.TryParse(value, out var resizeEnabled))
                    {
                        SaveSettingsHubValue(key, resizeEnabled.ToString());
                        ResizeMode = resizeEnabled ? System.Windows.ResizeMode.CanResize : System.Windows.ResizeMode.NoResize;
                        PublishSamples();
                    }
                    else if (key is "behavior.fullscreen" or "behavior.pause" or "behavior.games" &&
                             bool.TryParse(value, out var behaviorEnabled))
                    {
                        SaveSettingsHubValue(key, behaviorEnabled.ToString());
                        UpdateFullscreenBehavior();
                        PublishSamples();
                    }
                    break;
            }
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (pageReady && Browser.CoreWebView2 is not null)
            {
                Browser.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
                {
                    type = "settings-error",
                    message = error.Message
                }));
            }
        }
    }

    private void UpdateFullscreenBehavior()
    {
        if (telemetry is null || !IsLoaded)
            return;

        var settings = LoadSettingsHub();
        var fullscreen = MonitorWorkArea.IsForegroundFullscreen(this);
        var hideInFullscreen = fullscreen &&
            (!settings.TryGetValue("behavior.fullscreen", out var hideValue) ||
             !bool.TryParse(hideValue, out var hideEnabled) || hideEnabled);

        if (hideInFullscreen && IsVisible)
        {
            hiddenForFullscreen = true;
            Hide();
        }
        else if (!hideInFullscreen && hiddenForFullscreen)
        {
            hiddenForFullscreen = false;
            if (!hiddenByUser)
            {
                Show();
                Activate();
            }
        }

        var pausePolling = fullscreen &&
            ((settings.TryGetValue("behavior.pause", out var pauseValue) &&
              bool.TryParse(pauseValue, out var pauseEnabled) && pauseEnabled) ||
             (settings.TryGetValue("performance.fullscreen", out var performancePauseValue) &&
              bool.TryParse(performancePauseValue, out var performancePause) && performancePause));

        if (pausePolling && !telemetryPausedForFullscreen)
        {
            telemetry.Pause();
            telemetryPausedForFullscreen = true;
        }
        else if (!pausePolling && telemetryPausedForFullscreen)
        {
            telemetry.Resume();
            telemetryPausedForFullscreen = false;
        }

        var configured = settings.GetValueOrDefault("performance.interval", "1000 мс");
        var normalInterval = int.TryParse(configured.Split(' ')[0], out var parsed)
            ? Math.Clamp(parsed, 250, 10000)
            : 1000;
        var slowForGames = fullscreen &&
            (!settings.TryGetValue("behavior.games", out var gamesValue) ||
             !bool.TryParse(gamesValue, out var gamesEnabled) || gamesEnabled);
        telemetry.SetInterval(TimeSpan.FromMilliseconds(
            slowForGames ? Math.Max(normalInterval, 5000) : normalInterval));
    }

    private void ApplyPlacementSettings()
    {
        var settings = LoadSettingsHub();
        var workArea = SystemParameters.WorkArea;
        var side = settings.GetValueOrDefault("layout.side", "Справа");
        var offset = settings.TryGetValue("layout.offset", out var value) &&
                     double.TryParse(value, System.Globalization.NumberStyles.Float,
                         System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, 0, 120)
            : 18;

        if (side == "Слева")
            Left = workArea.Left + offset;
        else if (side == "Справа")
            Left = workArea.Right - Width - offset;

        Top = Math.Clamp(Top, workArea.Top + 8, Math.Max(workArea.Top + 8, workArea.Bottom - Height - 8));
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!dragLocked && e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        boundsSaveTimer.Stop();
        fullscreenWatcher.Stop();
        SaveWindowBounds();
        if (trayIcon is not null)
        {
            trayIcon.Visible = false;
            trayIcon.Dispose();
            trayIcon = null;
        }
        trayMenu?.Dispose();
        trayMenu = null;
        if (telemetry is not null)
        {
            telemetry.SamplesUpdated -= Telemetry_SamplesUpdated;
            telemetry.ErrorOccurred -= Telemetry_ErrorOccurred;
            telemetry.Dispose();
            telemetry = null;
        }
    }
}
