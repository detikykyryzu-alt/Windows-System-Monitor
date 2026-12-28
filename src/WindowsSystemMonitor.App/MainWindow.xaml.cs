using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Polyline = System.Windows.Shapes.Polyline;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;
using Point = System.Windows.Point;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using DragEventArgs = System.Windows.DragEventArgs;
using WindowsSystemMonitor.Core.Telemetry;

namespace WindowsSystemMonitor.App;

public partial class MainWindow : Window
{
    private Point _dragStartPoint;
    private MetricRow? _dragCandidate;
    private WidgetSettings _settings = new();
    private bool _isReady;
    private bool _dragLocked;
    private SystemTelemetryService? _telemetry;
    private Forms.NotifyIcon? _trayIcon;
    private Forms.ContextMenuStrip? _trayMenu;
    private IntPtr _windowHandle;
    private HwndSource? _windowSource;
    private bool _hotkeyRegistered;
    private readonly DispatcherTimer _fullscreenWatcher = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _hiddenForFullscreen;
    private bool _telemetryPausedForFullscreen;
    private bool _displayEventsSubscribed;
    private static readonly object DiagnosticLogSync = new();
    private bool _autoGameProfileActive;
    private string _profileBeforeAutoGame = "Рабочий стол";
    private const int GlobalHotkeyId = 0x4B41;
    private const int WmHotkey = 0x0312;
    private const uint ModControl = 0x0002;
    private const uint ModAlt = 0x0001;

    public ObservableCollection<MetricRow> Metrics { get; } = [];

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "WindowsSystemMonitor",
        "widget-settings.json");

    public MainWindow()
    {
        InitializeComponent();
        _settings = LoadSettings();

        if (!_settings.HasSensorVisibility)
        {
            _settings.HiddenMetricIds = LoadHiddenMetricIds();
            _settings.HasSensorVisibility = true;
        }
        foreach (var sensor in DefaultSensorCatalog.Create())
        {
            if (_settings.HiddenMetricIds.Contains(sensor.Id, StringComparer.Ordinal))
                continue;
            Metrics.Add(new MetricRow(
                sensor.Id,
                sensor.DisplayName,
                GetCategoryName(sensor.Category),
                sensor.Unit));
        }

        RestoreMetricOrder();
        DataContext = this;

        Loaded += (_, _) =>
        {
            ApplyAdaptiveBounds(initial: true);
            RestoreWindowSettings();
            if (LoadBooleanSetting("general.start"))
                ApplyStartupSetting(true);
            SetTrayIcon(LoadBooleanSetting("general.tray", fallback: true));
            if (Environment.GetCommandLineArgs().Contains("--start-hidden", StringComparer.Ordinal))
                Hide();
            ApplyResponsiveLayout();
            _isReady = true;
            _telemetry = new SystemTelemetryService();
            _telemetry.SetHardwareEnabled(LoadStringSetting("sensors.source", "LibreHardwareMonitor") != "Windows API");
            _telemetry.SamplesUpdated += ApplyTelemetrySamples;
            _telemetry.ErrorOccurred += OnTelemetryError;
            WriteDiagnosticLog("INFO", "Приложение запущено.");
            var interval = LoadStringSetting("performance.interval", "1000 мс") switch
            {
                "500 мс" => 500, "2000 мс" => 2000, "5000 мс" => 5000, _ => 1000
            };
            _telemetry.SetInterval(TimeSpan.FromMilliseconds(interval));
            _telemetry.Start();
            _fullscreenWatcher.Start();
            UpdateFullscreenBehavior();
        };
        SizeChanged += (_, _) =>
        {
            ApplyResponsiveLayout();
            if (_isReady && IsWorkAreaConstraintEnabled())
                Dispatcher.BeginInvoke(new Action(() => ApplyAdaptiveBounds(initial: false)));
            SaveSettingsIfReady();
        };
        WidgetSurface.MouseEnter += (_, _) => ApplyHoverBehavior(true);
        WidgetSurface.MouseLeave += (_, _) => ApplyHoverBehavior(false);
        LocationChanged += (_, _) =>
        {
            if (_isReady && IsWorkAreaConstraintEnabled())
                Dispatcher.BeginInvoke(new Action(() => ApplyAdaptiveBounds(initial: false)));
            SaveSettingsIfReady();
        };
        SetDisplayChangeMonitoring(LoadBooleanSetting("display.detect", fallback: true));
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        Closed += (_, _) =>
        {
            SaveSettings();
            _fullscreenWatcher.Stop();
            if (_telemetry is not null)
                _telemetry.ErrorOccurred -= OnTelemetryError;
            WriteDiagnosticLog("INFO", "Приложение завершает работу.");
            _telemetry?.Dispose();
            SetTrayIcon(false);
            ApplyHotkeySetting("Отключены");
            _windowSource?.RemoveHook(WindowMessageHook);
            SetDisplayChangeMonitoring(false);
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        };
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    private void ApplyResponsiveLayout()
    {
        if (!IsLoaded || MetricsList is null)
            return;

        // Scale typography and card density with the actual usable widget width.
        // Keep a readable floor instead of shrinking text into illegible sizes.
        var usableWidth = Math.Max(0, ActualWidth - 48);
        var scale = Math.Clamp((usableWidth - 232d) / 150d, 0d, 1d);

        var fontScale = LoadStringSetting("appearance.font", "Средний") switch
        {
            "Маленький" => 0.88d,
            "Большой" => 1.12d,
            _ => 1d
        };
        var iconScale = LoadStringSetting("appearance.icons", "Средний") switch
        {
            "Маленький" => 0.82d,
            "Большой" => 1.2d,
            _ => 1d
        };
        var nameSize = (11d + scale * 2d) * fontScale;
        var categorySize = (9d + scale) * fontScale;
        var stateSize = (8.5d + scale * 0.5d) * fontScale;
        var valueSize = (14d + scale * 2d) * fontScale;
        var unitSize = (9d + scale) * fontScale;
        var chartHeight = 13d + scale * 5d;
        var cardPadding = 7d + scale * 4d;
        var contentAlignment = LoadStringSetting("layout.align", "По центру") switch
        {
            "Слева" => TextAlignment.Left,
            "Справа" => TextAlignment.Right,
            _ => TextAlignment.Center
        };

        foreach (var text in FindVisualChildren<TextBlock>(MetricsList))
        {
            switch (text.Tag as string)
            {
                case "MetricName": text.FontSize = nameSize; break;
                case "MetricCategory": text.FontSize = categorySize; break;
                case "MetricState": text.FontSize = stateSize; break;
                case "MetricValue": text.FontSize = valueSize; break;
                case "MetricUnit": text.FontSize = unitSize; break;
                case "MetricIcon": text.FontSize = 17d * iconScale; break;
            }

            if (text.Tag as string is "MetricName" or "MetricCategory" or "MetricState" or "MetricValue" or "MetricUnit")
                text.TextAlignment = contentAlignment;
        }

        foreach (var chart in FindVisualChildren<Polyline>(MetricsList))
            chart.Height = chartHeight;

        var densityScale = LoadStringSetting("cards.density", "Обычная") switch
        {
            "Компактная" => 0.86d,
            "Подробная" => 1.14d,
            _ => 1d
        };
        foreach (var card in FindVisualChildren<Border>(MetricsList))
            card.Padding = new Thickness(cardPadding * densityScale, cardPadding * densityScale,
                cardPadding * densityScale, cardPadding * densityScale);

        ApplyGraphSettings();
        ApplyTemperatureUnits();
        ApplyCardFormat();
        var showUnavailable = LoadBooleanSetting("sensors.unavailable", fallback: true);
        foreach (var metric in Metrics)
            metric.SetShowUnavailable(showUnavailable);
    }

    private void ApplyPerformanceBudget(string budget)
    {
        var settings = budget switch
        {
            "Экономичный" => (Interval: "5000 мс", Graph: "5 секунд"),
            "Сбалансированный" => (Interval: "1000 мс", Graph: "1 секунда"),
            "Высокая частота" => (Interval: "500 мс", Graph: "500 мс"),
            _ => (Interval: "", Graph: "")
        };
        if (string.IsNullOrEmpty(settings.Interval))
            return;

        SaveSettingsHubValue("performance.interval", settings.Interval);
        SaveSettingsHubValue("performance.graph", settings.Graph);
        _telemetry?.SetInterval(TimeSpan.FromMilliseconds(
            int.Parse(settings.Interval.Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture)));
        ApplyGraphSettings();
    }

    private void ApplyCardFormat()
    {
        var format = LoadStringSetting("cards.format", "Авто");
        foreach (var metric in Metrics)
            metric.SetDisplayFormat(format);
    }

    private void ApplyTemperatureUnits()
    {
        var unit = LoadStringSetting("sensors.units", "Авто");
        foreach (var metric in Metrics)
            metric.SetTemperatureUnit(unit);
    }

    private void ApplyGraphSettings()
    {
        var period = LoadStringSetting("cards.period", "60 секунд") switch
        {
            "30 секунд" => TimeSpan.FromSeconds(30),
            "5 минут" => TimeSpan.FromMinutes(5),
            "15 минут" => TimeSpan.FromMinutes(15),
            _ => TimeSpan.FromMinutes(1)
        };
        var interval = LoadStringSetting("performance.graph", "1 секунда") switch
        {
            "500 мс" => TimeSpan.FromMilliseconds(500),
            "2 секунды" => TimeSpan.FromSeconds(2),
            "5 секунд" => TimeSpan.FromSeconds(5),
            _ => TimeSpan.FromSeconds(1)
        };
        foreach (var metric in Metrics)
            metric.SetHistoryConfiguration(period, interval);
    }

    private bool IsWorkAreaConstraintEnabled() =>
        LoadBooleanSetting("display.workarea",
            fallback: LoadBooleanSetting("layout.workarea", fallback: true));

    private static void SaveSettingsHubValue(string key, string value)
    {
        try
        {
            var settings = File.Exists(SettingsHubPath)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(SettingsHubPath))
                    ?? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            settings[key] = value;
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsHubPath)!);
            var temporaryPath = SettingsHubPath + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings,
                new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporaryPath, SettingsHubPath, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            MessageBox.Show("Не удалось синхронизировать настройки рабочей области: " + error.Message,
                "Windows System Monitor", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SetDisplayChangeMonitoring(bool enabled)
    {
        if (enabled && !_displayEventsSubscribed)
        {
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            _displayEventsSubscribed = true;
        }
        else if (!enabled && _displayEventsSubscribed)
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            _displayEventsSubscribed = false;
        }
    }

    private void ApplyAdaptiveBounds(bool initial)
    {
        if (!initial && !IsWorkAreaConstraintEnabled())
            return;

        var workArea = MonitorWorkArea.GetFor(this);
        if (workArea.Width <= 0 || workArea.Height <= 0)
            return;

        if (initial)
        {
            Width = Math.Clamp(workArea.Width * 0.22, MinWidth, 390);
            Height = Math.Clamp(workArea.Height * 0.84, MinHeight, Math.Max(MinHeight, workArea.Height - 32));
            Left = Math.Max(workArea.Left + 8, workArea.Right - Width - 18);
            Top = Math.Max(workArea.Top + 8, workArea.Top + (workArea.Height - Height) / 2);
            return;
        }

        Width = Math.Min(Width, Math.Max(MinWidth, workArea.Width - 16));
        Height = Math.Min(Height, Math.Max(MinHeight, workArea.Height - 16));
        Left = Math.Clamp(Left, workArea.Left + 8, Math.Max(workArea.Left + 8, workArea.Right - Width - 8));
        Top = Math.Clamp(Top, workArea.Top + 8, Math.Max(workArea.Top + 8, workArea.Bottom - Height - 8));
    }

    private void RestoreWindowSettings()
    {
        var restoreGeometry = bool.TryParse(LoadStringSetting("general.restore", "true"), out var restoreValue)
            ? restoreValue : true;
        if (restoreGeometry && _settings.Width > 0 && _settings.Height > 0)
        {
            // Restore the saved location first so the helper resolves the target monitor,
            // then clamp dimensions and position to that monitor's usable work area.
            Left = _settings.Left;
            Top = _settings.Top;
            var workArea = MonitorWorkArea.GetFor(this);
            Width = Math.Clamp(_settings.Width, MinWidth, Math.Max(MinWidth, workArea.Width - 16));
            Height = Math.Clamp(_settings.Height, MinHeight, Math.Max(MinHeight, workArea.Height - 16));
            ApplyAdaptiveBounds(initial: false);
        }
        else if (!restoreGeometry)
        {
            ApplyAdaptiveBounds(initial: true);
        }

        Topmost = _settings.Topmost;
        _dragLocked = LoadBooleanSetting("layout.lock") || LoadBooleanSetting("behavior.lockDrag");
        var transparency = Math.Clamp(_settings.Transparency, 0.55, 1.0);
        var cardOpacity = LoadNumericSetting("appearance.cardOpacity", 100);
        MetricsList.Opacity = Math.Clamp(cardOpacity / 100d, 0.4, 1.0);
        ApplyCardStyle(cornerRadius: LoadNumericSetting("appearance.radius", 10),
            spacing: LoadNumericSetting("layout.spacing", 8),
            minHeight: LoadNumericSetting("layout.height", 92));
        ApplyTheme(LoadStringSetting("appearance.theme", "Тёмная"), LoadStringSetting("appearance.accent", "Сине-фиолетовый"));
        ApplyCardContentSettings();
        ApplyResizeSetting(LoadBooleanSetting("layout.resize", fallback: true));
        var borderAlpha = (byte)Math.Clamp(LoadNumericSetting("appearance.border", 45) * 2.2, 0, 220);
        WidgetSurface.BorderBrush = new SolidColorBrush(Color.FromArgb(borderAlpha, 84, 100, 130));
        ApplyPanelSideAndOffset();
        WidgetSurface.Opacity = transparency;
    }

    private void RestoreMetricOrder()
    {
        // Hidden or not-yet-discovered sensors must not make visible indexes skip.
        var visibleOrder = _settings.MetricOrder
            .Where(id => Metrics.Any(metric => metric.Id == id || metric.Name == id))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        for (var targetIndex = 0; targetIndex < visibleOrder.Count; targetIndex++)
        {
            var id = visibleOrder[targetIndex];
            var currentIndex = -1;
            for (var i = targetIndex; i < Metrics.Count; i++)
            {
                if (string.Equals(Metrics[i].Id, id, StringComparison.Ordinal) ||
                    string.Equals(Metrics[i].Name, id, StringComparison.Ordinal))
                {
                    currentIndex = i;
                    break;
                }
            }

            if (currentIndex >= 0 && currentIndex != targetIndex)
                Metrics.Move(currentIndex, targetIndex);
        }
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color))
            return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (LoadStringSetting("appearance.theme", "Тёмная") == "Системная")
                ApplyTheme("Системная", LoadStringSetting("appearance.accent", "Сине-фиолетовый"));
        }));
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (!LoadBooleanSetting("display.detect", fallback: true) ||
            !LoadBooleanSetting("display.reflow", fallback: true))
            return;

        WriteDiagnosticLog("INFO", "Обнаружено изменение конфигурации дисплеев.");
        Dispatcher.BeginInvoke(new Action(() =>
        {
            ApplyAdaptiveBounds(initial: false);
            if (LoadStringSetting("layout.side", "Справа") != "Свободно")
                ApplyPanelSideAndOffset();
            SaveSettingsIfReady();
        }));
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed && e.ChangedButton == MouseButton.Left && e.OriginalSource is not Button)
        {
            try { DragMove(); } catch (InvalidOperationException) { }
        }
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => OpenSettingsWindow();


    private static string DiagnosticLogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WindowsSystemMonitor", "Logs", "application.log");

    private void OnTelemetryError(string message) =>
        WriteDiagnosticLog("ERROR", message);

    private void WriteDiagnosticLog(string level, string message, bool force = false)
    {
        if (!force && !LoadBooleanSetting("diagnostics.log", fallback: true))
            return;

        try
        {
            lock (DiagnosticLogSync)
            {
                var directory = Path.GetDirectoryName(DiagnosticLogPath)!;
                Directory.CreateDirectory(directory);
                if (File.Exists(DiagnosticLogPath) && new FileInfo(DiagnosticLogPath).Length >= 1_000_000)
                    File.Move(DiagnosticLogPath, DiagnosticLogPath + ".1", true);

                var safeMessage = message.Replace("\r", " ").Replace("\n", " ");
                File.AppendAllText(DiagnosticLogPath,
                    $"{DateTimeOffset.Now:O}\t{level}\t{safeMessage}{Environment.NewLine}");
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            System.Diagnostics.Debug.WriteLine($"Diagnostic log write failed: {error.Message}");
        }
    }

    private static string[] ReadDiagnosticLogTail(int maxLines)
    {
        try
        {
            if (!File.Exists(DiagnosticLogPath))
                return Array.Empty<string>();
            return File.ReadAllLines(DiagnosticLogPath).TakeLast(Math.Clamp(maxLines, 1, 500)).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            System.Diagnostics.Debug.WriteLine($"Diagnostic log read failed: {error.Message}");
            return Array.Empty<string>();
        }
    }

    private void ExportDiagnosticsReport()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Сохранить диагностический отчёт",
            Filter = "JSON отчёт (*.json)|*.json",
            FileName = $"WindowsSystemMonitor-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.json",
            AddExtension = true,
            DefaultExt = ".json"
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            var settings = LoadSettingsHubSnapshot();
            bool Enabled(string key, bool fallback = true) =>
                !settings.TryGetValue(key, out var value) || !bool.TryParse(value, out var enabled)
                    ? fallback : enabled;

            var report = new Dictionary<string, object?>
            {
                ["GeneratedAt"] = DateTimeOffset.Now,
                ["Application"] = new
                {
                    Name = "Windows System Monitor",
                    Version = typeof(MainWindow).Assembly.GetName().Version?.ToString() ?? "unknown"
                },
                ["OperatingSystem"] = Environment.OSVersion.VersionString,
                ["Runtime"] = Environment.Version.ToString(),
                ["Architecture"] = new
                {
                    OS = RuntimeInformation.OSArchitecture.ToString(),
                    Process = RuntimeInformation.ProcessArchitecture.ToString()
                },
                ["Widget"] = new
                {
                    Width, Height, Left, Top, Topmost,
                    ResizeMode = ResizeMode.ToString(),
                    WorkArea = MonitorWorkArea.GetFor(this)
                },
                ["Settings"] = settings
            };

            var sensors = _telemetry?.SensorCatalog ?? Array.Empty<HardwareSensorDescriptor>();
            if (Enabled("diagnostics.providers"))
            {
                report["Providers"] = new
                {
                    Hardware = _telemetry?.HardwareProviderStatus ?? "Телеметрия не запущена",
                    System = "Windows API"
                };
            }
            if (Enabled("diagnostics.hardware"))
            {
                report["Hardware"] = sensors
                    .Select(sensor => sensor.HardwareName)
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
                    .ToArray();
            }
            if (Enabled("diagnostics.sensors"))
            {
                report["Sensors"] = sensors.Select(sensor => new
                {
                    sensor.Id,
                    sensor.DisplayName,
                    sensor.HardwareName,
                    sensor.Category,
                    sensor.Unit,
                    sensor.SensorType
                }).ToArray();
                report["DiscoveredSensorCount"] = sensors.Count;
            }
            if (Enabled("diagnostics.errors"))
            {
                report["Errors"] = new
                {
                    Telemetry = _telemetry?.LastError,
                    HardwareProvider = _telemetry?.HardwareProviderStatus
                };
            }
            if (Enabled("diagnostics.log"))
                report["RecentLog"] = ReadDiagnosticLogTail(200);

            File.WriteAllText(dialog.FileName,
                JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            MessageBox.Show(this, "Диагностический отчёт сохранён.",
                "Windows System Monitor", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or System.Security.SecurityException)
        {
            MessageBox.Show(this, "Не удалось сохранить отчёт: " + error.Message,
                "Windows System Monitor", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static Dictionary<string, string> LoadSettingsHubSnapshot()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WindowsSystemMonitor", "settings-hub.json");
        try
        {
            if (!File.Exists(path))
                return new Dictionary<string, string>(StringComparer.Ordinal);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))
                ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["report.readError"] = error.Message
            };
        }
    }

    private void OpenSettingsWindow()
    {
        var settingsWindow = new SettingsWindow(_settings.Transparency, ApplySettingsHubValue)
        {
            Owner = this
        };
        settingsWindow.ShowDialog();
    }


    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _windowHandle = new WindowInteropHelper(this).Handle;
        _windowSource = HwndSource.FromHwnd(_windowHandle);
        _windowSource?.AddHook(WindowMessageHook);
        ApplyHotkeySetting(LoadStringSetting("behavior.hotkeys", "Отключены"));
    }

    private void ApplyHotkeySetting(string setting)
    {
        if (_windowHandle == IntPtr.Zero)
            return;

        if (_hotkeyRegistered)
        {
            UnregisterHotKey(_windowHandle, GlobalHotkeyId);
            _hotkeyRegistered = false;
        }

        if (setting != "Настроить")
            return;

        _hotkeyRegistered = RegisterHotKey(_windowHandle, GlobalHotkeyId,
            ModControl | ModAlt, (uint)KeyInterop.VirtualKeyFromKey(Key.M));
        if (!_hotkeyRegistered)
        {
            MessageBox.Show(this, "Не удалось зарегистрировать Ctrl+Alt+M. Возможно, эта комбинация уже занята другой программой.",
                "Windows System Monitor", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private IntPtr WindowMessageHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmHotkey && wParam.ToInt32() == GlobalHotkeyId)
        {
            if (IsVisible)
                Hide();
            else
                ShowWidget();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void SetTrayIcon(bool enabled)
    {
        if (!enabled)
        {
            if (_trayIcon is not null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
                _trayIcon = null;
            }
            _trayMenu?.Dispose();
            _trayMenu = null;
            return;
        }

        if (_trayIcon is not null)
            return;

        _trayMenu = new Forms.ContextMenuStrip();
        var menu = _trayMenu;
        var showItem = new Forms.ToolStripMenuItem("Показать виджет");
        showItem.Click += (_, _) => Dispatcher.BeginInvoke(new Action(ShowWidget));
        var hideItem = new Forms.ToolStripMenuItem("Скрыть виджет");
        hideItem.Click += (_, _) => Dispatcher.BeginInvoke(new Action(Hide));
        var settingsItem = new Forms.ToolStripMenuItem("Настройки");
        settingsItem.Click += (_, _) => Dispatcher.BeginInvoke(new Action(OpenSettingsWindow));
        var exitItem = new Forms.ToolStripMenuItem("Выход");
        exitItem.Click += (_, _) => Dispatcher.BeginInvoke(new Action(Close));
        menu.Items.Add(showItem);
        menu.Items.Add(hideItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(settingsItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        _trayIcon = new Forms.NotifyIcon
        {
            Text = "Системный монитор",
            Icon = Drawing.SystemIcons.Application,
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.BeginInvoke(new Action(ShowWidget));
    }

    private void ShowWidget()
    {
        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }
    private async Task OpenSensorCatalogAsync()
    {
        try
        {
            var catalog = _telemetry is null
                ? Array.Empty<HardwareSensorDescriptor>()
                : await _telemetry.RefreshSensorCatalogAsync();
            if (!IsLoaded)
                return;

            Window owner = Application.Current.Windows.OfType<SettingsWindow>().FirstOrDefault() ?? (Window)this;
            var catalogWindow = new SensorCatalogWindow(catalog, ApplySettingsHubValue)
            {
                Owner = owner
            };
            catalogWindow.ShowDialog();
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"Не удалось обновить каталог датчиков: {error.Message}",
                "Каталог датчиков", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }




    private void UpdateFullscreenBehavior()
    {
        var fullscreen = MonitorWorkArea.IsForegroundFullscreen(this);
        var hideInFullscreen = fullscreen && LoadBooleanSetting("behavior.fullscreen", fallback: true);

        if (hideInFullscreen && IsVisible)
        {
            _hiddenForFullscreen = true;
            Hide();
        }
        else if (!hideInFullscreen && _hiddenForFullscreen)
        {
            _hiddenForFullscreen = false;
            ShowWidget();
        }

        var autoProfile = LoadBooleanSetting("profiles.auto", fallback: false);
        if (autoProfile && fullscreen && !_autoGameProfileActive)
        {
            _profileBeforeAutoGame = LoadStringSetting("profiles.active", "Рабочий стол");
            ApplyBuiltInProfile("Игровой");
            _autoGameProfileActive = true;
        }
        else if ((!autoProfile || !fullscreen) && _autoGameProfileActive)
        {
            ApplyBuiltInProfile(_profileBeforeAutoGame);
            _autoGameProfileActive = false;
        }

        var pausePolling = fullscreen &&
            (LoadBooleanSetting("behavior.pause", fallback: false) ||
             LoadBooleanSetting("performance.fullscreen", fallback: false));
        if (pausePolling && !_telemetryPausedForFullscreen)
        {
            _telemetry?.Pause();
            _telemetryPausedForFullscreen = true;
        }
        else if (!pausePolling && _telemetryPausedForFullscreen)
        {
            _telemetry?.Resume();
            _telemetryPausedForFullscreen = false;
        }

        if (_telemetry is not null)
        {
            var configured = LoadStringSetting("performance.interval", "1000 мс");
            var normalInterval = int.TryParse(configured.Split(' ')[0], out var parsed)
                ? Math.Clamp(parsed, 250, 10000) : 1000;
            var slowForGames = fullscreen && LoadBooleanSetting("behavior.games", fallback: true);
            _telemetry.SetInterval(TimeSpan.FromMilliseconds(slowForGames
                ? Math.Max(normalInterval, 5000) : normalInterval));
        }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume || !LoadBooleanSetting("behavior.wake", fallback: true))
            return;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            _telemetry?.Resume();
            _telemetryPausedForFullscreen = false;
            UpdateFullscreenBehavior();
        }));
    }

    private void ApplyResizeSetting(bool enabled)
    {
        ResizeMode = enabled ? ResizeMode.CanResizeWithGrip : ResizeMode.NoResize;
    }

    private void ApplyHoverBehavior(bool hovered)
    {
        var behavior = LoadStringSetting("behavior.hover", "Без изменений");
        var factor = behavior == "Снижать прозрачность" && hovered ? 0.72d : 1d;
        var targetOpacity = Math.Clamp(_settings.Transparency * factor, 0.4, 1d);
        if (!LoadBooleanSetting("appearance.animations", fallback: true))
        {
            WidgetSurface.BeginAnimation(OpacityProperty, null);
            WidgetSurface.Opacity = targetOpacity;
            return;
        }

        WidgetSurface.BeginAnimation(OpacityProperty, new DoubleAnimation
        {
            To = targetOpacity,
            Duration = TimeSpan.FromMilliseconds(160),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        }, HandoffBehavior.SnapshotAndReplace);
    }

    private void ApplyPanelSideAndOffset()
    {
        var side = LoadStringSetting("layout.side", "Справа");
        if (side == "Свободно")
            return;

        var area = MonitorWorkArea.GetFor(this);
        var offset = Math.Clamp(LoadNumericSetting("layout.offset", 18), 0, 120);
        if (side == "Слева")
            Left = area.Left + offset;
        else
            Left = area.Right - Width - offset;

        SaveSettingsIfReady();
    }

    private void ApplyStartupSetting(bool enabled)
    {
        const string runKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string valueName = "WindowsSystemMonitor";
        try
        {
            using var runKey = Registry.CurrentUser.CreateSubKey(runKeyPath, writable: true)
                ?? throw new InvalidOperationException("Не удалось открыть раздел автозапуска текущего пользователя.");

            if (enabled)
            {
                var executablePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(executablePath))
                    throw new InvalidOperationException("Не удалось определить путь к исполняемому файлу приложения.");
                var startHidden = !LoadBooleanSetting("general.login", fallback: true) &&
                    LoadBooleanSetting("general.tray", fallback: true);
                var startupArguments = startHidden ? " --start-hidden" : string.Empty;
                runKey.SetValue(valueName, $"\"{executablePath}\"{startupArguments}");
            }
            else
            {
                runKey.DeleteValue(valueName, throwOnMissingValue: false);
            }
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException or InvalidOperationException)
        {
            MessageBox.Show(this, "Не удалось изменить автозапуск: " + error.Message,
                "Windows System Monitor", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ApplySettingsHubValue(string key, string value)
    {
        if (key == "appearance.panelOpacity" && double.TryParse(value, out var opacity))
        {
            _settings.Transparency = Math.Clamp(opacity / 100d, 0.55, 1.0);
            WidgetSurface.Opacity = _settings.Transparency;
            SaveSettings();
        }
        else if (key == "behavior.topmost" && bool.TryParse(value, out var topmost))
        {
            Topmost = topmost;
            _settings.Topmost = topmost;
            SaveSettings();
        }
        else if (key == "general.start" && bool.TryParse(value, out var startWithWindows))
        {
            ApplyStartupSetting(startWithWindows);
        }
        else if (key == "general.login" && LoadBooleanSetting("general.start"))
        {
            // Keep the per-user startup command in sync: the app can start hidden
            // in the tray without changing how a manual launch behaves.
            ApplyStartupSetting(true);
        }
        else if (key == "general.tray" && bool.TryParse(value, out var trayEnabled))
        {
            SetTrayIcon(trayEnabled);
        }
        else if (key == "behavior.hotkeys")
        {
            ApplyHotkeySetting(value);
        }
        else if (key == "general.restore" && bool.TryParse(value, out var restoreGeometry))
        {
            if (restoreGeometry)
                RestoreWindowSettings();
            else
            {
                ApplyAdaptiveBounds(initial: true);
                SaveSettingsIfReady();
            }
        }
        else if (key.StartsWith("sensors.visible.", StringComparison.Ordinal) &&
                 bool.TryParse(value, out var visible))
        {
            ApplySensorVisibility(key["sensors.visible.".Length..], visible);
        }
        else if (key == "sensors.openCatalog")
        {
            _ = OpenSensorCatalogAsync();
        }
        else if (key == "sensors.unavailable")
        {
            var showUnavailable = LoadBooleanSetting("sensors.unavailable", fallback: true);
            foreach (var metric in Metrics)
                metric.SetShowUnavailable(showUnavailable);
        }
        else if (key == "sensors.units")
        {
            ApplyTemperatureUnits();
        }
        else if (key == "sensors.source")
        {
            _telemetry?.SetHardwareEnabled(value != "Windows API");
        }
        else if (key == "diagnostics.report")
        {
            ExportDiagnosticsReport();
        }
        else if (key == "diagnostics.log" && bool.TryParse(value, out var loggingEnabled))
        {
            WriteDiagnosticLog("INFO", loggingEnabled ? "Журнал включён." : "Журнал выключен.", force: true);
        }
        else if (key == "profiles.active")
        {
            if (_autoGameProfileActive)
                _profileBeforeAutoGame = value;
            else
                ApplyBuiltInProfile(value);
        }
        else if (key is "profiles.export" or "profiles.import" or "profiles.resetNow")
        {
            HandleProfileAction(key);
        }
        else if (key == "appearance.theme")
        {
            ApplyTheme(value, LoadStringSetting("appearance.accent", "Сине-фиолетовый"));
        }
        else if (key == "appearance.accent")
        {
            ApplyTheme(LoadStringSetting("appearance.theme", "Тёмная"), value);
        }
        else if (key == "appearance.material")
        {
            ApplyTheme(LoadStringSetting("appearance.theme", "Тёмная"), LoadStringSetting("appearance.accent", "Сине-фиолетовый"));
        }
        else if (key == "appearance.cardOpacity" && double.TryParse(value, out var cardOpacity))
        {
            MetricsList.Opacity = Math.Clamp(cardOpacity / 100d, 0.4, 1.0);
        }
        else if (key is "appearance.font" or "appearance.icons")
        {
            ApplyResponsiveLayout();
        }
        else if (key == "appearance.animations")
        {
            ApplyHoverBehavior(WidgetSurface.IsMouseOver);
        }
        else if (key == "behavior.hover")
        {
            ApplyHoverBehavior(WidgetSurface.IsMouseOver);
        }
        else if (key is "behavior.fullscreen" or "behavior.games" or "behavior.wake" or "profiles.auto")
        {
            UpdateFullscreenBehavior();
        }
        else if (key == "performance.fullscreen" && bool.TryParse(value, out var pauseInFullscreen))
        {
            SaveSettingsHubValue("behavior.pause", value);
            UpdateFullscreenBehavior();
        }
        else if (key == "behavior.pause" && bool.TryParse(value, out var legacyPauseInFullscreen))
        {
            SaveSettingsHubValue("performance.fullscreen", value);
            UpdateFullscreenBehavior();
        }
        else if (key == "cards.format")
        {
            ApplyCardFormat();
        }
        else if (key is "cards.icon" or "cards.title" or "cards.unit" or "cards.graph")
        {
            ApplyCardContentSettings();
        }
        else if (key is "cards.period" or "performance.graph")
        {
            if (key == "performance.graph")
                SaveSettingsHubValue("performance.budget", "Пользовательский");
            ApplyGraphSettings();
        }
        else if (key == "performance.budget")
        {
            ApplyPerformanceBudget(value);
        }
        else if (key == "cards.density")
        {
            ApplyCardStyle(minHeight: LoadNumericSetting("layout.height", 92));
            ApplyResponsiveLayout();
        }
        else if (key == "appearance.radius" && double.TryParse(value, out var radius))
        {
            ApplyCardStyle(cornerRadius: Math.Clamp(radius, 0, 24));
        }
        else if (key == "appearance.border" && double.TryParse(value, out var border))
        {
            var alpha = (byte)Math.Clamp(border * 2.2, 0, 220);
            WidgetSurface.BorderBrush = new SolidColorBrush(Color.FromArgb(alpha, 84, 100, 130));
        }
        else if (key == "layout.spacing" && double.TryParse(value, out var spacing))
        {
            ApplyCardStyle(spacing: Math.Clamp(spacing, 0, 32));
        }
        else if (key == "layout.height" && double.TryParse(value, out var cardHeight))
        {
            ApplyCardStyle(minHeight: Math.Clamp(cardHeight, 48, 180));
        }
        else if ((key == "layout.lock" || key == "behavior.lockDrag") && bool.TryParse(value, out var locked))
        {
            _dragLocked = locked || LoadBooleanSetting(key == "layout.lock" ? "behavior.lockDrag" : "layout.lock");
        }
        else if (key is "layout.side" or "layout.offset")
        {
            ApplyPanelSideAndOffset();
        }
        else if (key == "display.detect" && bool.TryParse(value, out var detectDisplays))
        {
            SetDisplayChangeMonitoring(detectDisplays);
            if (detectDisplays && LoadBooleanSetting("display.reflow", fallback: true))
                OnDisplaySettingsChanged(this, EventArgs.Empty);
        }
        else if (key == "display.reflow" && bool.TryParse(value, out var reflowDisplays))
        {
            if (reflowDisplays && LoadBooleanSetting("display.detect", fallback: true))
                OnDisplaySettingsChanged(this, EventArgs.Empty);
        }
        else if (key is "display.workarea" or "layout.workarea")
        {
            var aliasKey = key == "display.workarea" ? "layout.workarea" : "display.workarea";
            SaveSettingsHubValue(aliasKey, value);
            if (IsWorkAreaConstraintEnabled())
                ApplyAdaptiveBounds(initial: false);
        }
        else if (key == "layout.resize" && bool.TryParse(value, out var allowResize))
        {
            ApplyResizeSetting(allowResize);
        }
        else if (key == "layout.align")
        {
            ApplyResponsiveLayout();
        }
        else if (key == "performance.interval" && _telemetry is not null)
        {
            SaveSettingsHubValue("performance.budget", "Пользовательский");
            var milliseconds = value switch { "500 мс" => 500, "2000 мс" => 2000, "5000 мс" => 5000, _ => 1000 };
            _telemetry.SetInterval(TimeSpan.FromMilliseconds(milliseconds));
        }
    }

    private void ApplyTelemetrySamples(IReadOnlyDictionary<string, MetricSample> samples)
    {
        SyncDiscoveredSensors();
        foreach (var metric in Metrics)
        {
            if (samples.TryGetValue(metric.Id, out var sample))
                metric.Update(sample);
            else
                metric.MarkUnavailable();
        }
    }

    private void SyncDiscoveredSensors()
    {
        if (_telemetry is null)
            return;

        // Read and parse the settings file once per synchronization pass, not once per sensor.
        var visibility = LoadSettingsHubValues();
        var added = false;
        foreach (var sensor in _telemetry.SensorCatalog)
        {
            var isFan = sensor.SensorType.Equals("Fan", StringComparison.OrdinalIgnoreCase);
            var isVisible = false;
            var hasVisibilitySetting = visibility.TryGetValue($"sensors.visible.{sensor.Id}", out var saved) &&
                                       bool.TryParse(saved, out isVisible);
            // Every detected fan gets its own named card by default. Other optional
            // hardware sensors remain opt-in through the sensor catalog.
            if ((hasVisibilitySetting ? !isVisible : !isFan) ||
                Metrics.Any(metric => metric.Id == sensor.Id))
                continue;

            Metrics.Add(new MetricRow(sensor.Id, sensor.DisplayName, sensor.Category, sensor.Unit));
            added = true;
        }

        if (added)
        {
            RestoreMetricOrder();
            ApplyResponsiveLayout();
            ApplyCardStyle(
                cornerRadius: LoadNumericSetting("appearance.radius", 10),
                spacing: LoadNumericSetting("layout.spacing", 8),
                minHeight: LoadNumericSetting("layout.height", 92));
            ApplyTheme(
                LoadStringSetting("appearance.theme", "Тёмная"),
                LoadStringSetting("appearance.accent", "Сине-фиолетовый"));
            ApplyCardContentSettings();
            ApplyCardFormat();
        }
    }

    private void ApplySensorVisibility(string sensorId, bool visible)
    {
        var descriptor = DefaultSensorCatalog.Create().FirstOrDefault(sensor => sensor.Id == sensorId);
        var hardwareDescriptor = _telemetry?.SensorCatalog.FirstOrDefault(sensor => sensor.Id == sensorId);
        if (descriptor is null && hardwareDescriptor is null)
            return;

        var displayName = descriptor?.DisplayName ?? hardwareDescriptor!.DisplayName;
        var categoryName = descriptor is not null
            ? GetCategoryName(descriptor.Category)
            : hardwareDescriptor!.Category;
        var unit = descriptor?.Unit ?? hardwareDescriptor!.Unit;

        _settings.HasSensorVisibility = true;
        var existing = Metrics.FirstOrDefault(metric => metric.Id == sensorId);
        if (visible && existing is null)
        {
            Metrics.Add(new MetricRow(sensorId, displayName, categoryName, unit));
            RestoreMetricOrder();
            ApplyResponsiveLayout();
            ApplyCardStyle(
                cornerRadius: LoadNumericSetting("appearance.radius", 10),
                spacing: LoadNumericSetting("layout.spacing", 8),
                minHeight: LoadNumericSetting("layout.height", 92));
            ApplyTheme(
                LoadStringSetting("appearance.theme", "Тёмная"),
                LoadStringSetting("appearance.accent", "Сине-фиолетовый"));
            ApplyCardContentSettings();
            ApplyCardFormat();
        }
        else if (!visible && existing is not null)
        {
            Metrics.Remove(existing);
            _settings.HiddenMetricIds.Add(sensorId);
        }

        if (visible)
            _settings.HiddenMetricIds.RemoveAll(id => id == sensorId);
        SaveSettingsIfReady();
    }

    private static string SettingsHubPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "WindowsSystemMonitor", "settings-hub.json");

    private void HandleProfileAction(string action)
    {
        if (action == "profiles.export")
        {
            var dialog = new SaveFileDialog { Title = "Экспорт настроек", Filter = "JSON (*.json)|*.json", FileName = "WindowsSystemMonitor-settings.json" };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                File.WriteAllText(dialog.FileName, File.Exists(SettingsHubPath)
                    ? File.ReadAllText(SettingsHubPath) : "{}");
                MessageBox.Show(this, "Настройки экспортированы.", "Windows System Monitor", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                MessageBox.Show(this, "Не удалось экспортировать настройки: " + error.Message, "Windows System Monitor", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            return;
        }

        if (action == "profiles.import")
        {
            var dialog = new OpenFileDialog { Title = "Импорт настроек", Filter = "JSON (*.json)|*.json" };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                var imported = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(dialog.FileName))
                    ?? throw new InvalidDataException("Файл не содержит корректный объект настроек.");
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsHubPath)!);
                File.WriteAllText(SettingsHubPath, JsonSerializer.Serialize(imported, new JsonSerializerOptions { WriteIndented = true }));
                foreach (var pair in imported.Where(pair => pair.Key != "profiles.active" && !pair.Key.StartsWith("sensors.visible.", StringComparison.Ordinal)))
                    ApplySettingsHubValue(pair.Key, pair.Value);
                if (imported.TryGetValue("profiles.active", out var profile))
                    ApplySettingsHubValue("profiles.active", profile);
                foreach (var pair in imported.Where(pair => pair.Key.StartsWith("sensors.visible.", StringComparison.Ordinal)))
                    ApplySettingsHubValue(pair.Key, pair.Value);
                MessageBox.Show(this, "Настройки импортированы и применены.", "Windows System Monitor", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                MessageBox.Show(this, "Не удалось импортировать настройки: " + error.Message, "Windows System Monitor", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            return;
        }

        if (action == "profiles.resetNow")
        {
            if (LoadBooleanSetting("general.resetConfirm", fallback: true) ||
                LoadBooleanSetting("profiles.reset", fallback: true))
            {
                var confirm = MessageBox.Show(this, "Сбросить настройки и расположение виджета к значениям по умолчанию?",
                    "Сброс настроек", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.Yes) return;
            }
            try
            {
                if (File.Exists(SettingsHubPath)) File.Delete(SettingsHubPath);
                if (File.Exists(SettingsPath)) File.Delete(SettingsPath);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                MessageBox.Show(this, "Не удалось сбросить файлы настроек: " + error.Message, "Windows System Monitor", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            _settings = new WidgetSettings { HasSensorVisibility = true };
            Metrics.Clear();
            foreach (var sensor in DefaultSensorCatalog.Create())
                Metrics.Add(new MetricRow(sensor.Id, sensor.DisplayName, GetCategoryName(sensor.Category), sensor.Unit));
            _dragLocked = false;
            Topmost = false;
            MetricsList.Opacity = 1;
            WidgetSurface.Opacity = 0.92;
            ApplyCardStyle(cornerRadius: 9, spacing: 8, minHeight: 92);
            _telemetry?.SetInterval(TimeSpan.FromSeconds(1));
            ApplyTheme("Тёмная", "Сине-фиолетовый");
            ApplyAdaptiveBounds(initial: true);
            _settings.Width = Width; _settings.Height = Height; _settings.Left = Left; _settings.Top = Top;
            SaveSettings();
        }
    }

    private void ApplyBuiltInProfile(string profile)
    {
        var defaultIds = DefaultSensorCatalog.Create().Select(sensor => sensor.Id).ToHashSet(StringComparer.Ordinal);
        var all = new HashSet<string>(defaultIds, StringComparer.Ordinal);
        if (_telemetry is not null)
            all.UnionWith(_telemetry.SensorCatalog.Select(sensor => sensor.Id));

        var visible = profile switch
        {
            "Игровой" => new[] { "cpu.temperature", "cpu.load", "gpu.temperature", "gpu.load", "gpu.memory", "memory.usage", "cooling.fan-speed" }.ToHashSet(StringComparer.Ordinal),
            "Компактный" => new[] { "cpu.load", "gpu.load", "memory.usage", "network.throughput" }.ToHashSet(StringComparer.Ordinal),
            "Расширенный мониторинг" => all,
            _ => defaultIds
        };

        _settings.HiddenMetricIds = all.Except(visible).ToList();
        foreach (var sensorId in all)
            ApplySensorVisibility(sensorId, visible.Contains(sensorId));
        PersistSensorVisibilitySettings(_settings.HiddenMetricIds);
        SaveSettingsIfReady();
    }

    private static void PersistSensorVisibilitySettings(IReadOnlyCollection<string> hiddenIds)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WindowsSystemMonitor", "settings-hub.json");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var values = File.Exists(path)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? new()
                : new Dictionary<string, string>();
            foreach (var sensor in DefaultSensorCatalog.Create())
                values[$"sensors.visible.{sensor.Id}"] = hiddenIds.Contains(sensor.Id) ? "false" : "true";
            File.WriteAllText(path, JsonSerializer.Serialize(values, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // Profile remains active in memory; settings persistence is best effort.
        }
    }

    private static List<string> LoadHiddenMetricIds()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WindowsSystemMonitor", "settings-hub.json");
        try
        {
            if (!File.Exists(path))
                return [];
            var values = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
            return values?.Where(pair => pair.Key.StartsWith("sensors.visible.", StringComparison.Ordinal) &&
                    bool.TryParse(pair.Value, out var visible) && !visible)
                .Select(pair => pair.Key["sensors.visible.".Length..]).ToList() ?? [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    private static Dictionary<string, string> LoadSettingsHubValues()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WindowsSystemMonitor", "settings-hub.json");
        try
        {
            if (!File.Exists(path))
                return new Dictionary<string, string>(StringComparer.Ordinal);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))
                   ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private static string LoadStringSetting(string key, string fallback)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WindowsSystemMonitor", "settings-hub.json");
        try
        {
            if (!File.Exists(path)) return fallback;
            var values = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
            return values is not null && values.TryGetValue(key, out var value) ? value : fallback;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return fallback;
        }
    }

    private static double LoadNumericSetting(string key, double fallback)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WindowsSystemMonitor", "settings-hub.json");
        try
        {
            if (!File.Exists(path)) return fallback;
            var values = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
            return values is not null && values.TryGetValue(key, out var value) &&
                   double.TryParse(value, out var result) ? result : fallback;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return fallback;
        }
    }

    private static bool LoadBooleanSetting(string key) => LoadBooleanSetting(key, fallback: false);

    private static bool LoadBooleanSetting(string key, bool fallback)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WindowsSystemMonitor", "settings-hub.json");
        try
        {
            if (!File.Exists(path)) return fallback;
            var values = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
            return values is not null && values.TryGetValue(key, out var value) &&
                   bool.TryParse(value, out var result) ? result : fallback;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return fallback;
        }
    }

    private void ApplyTheme(string theme, string accent)
    {
        var light = theme switch
        {
            "Светлая" => true,
            "Тёмная" => false,
            _ => IsWindowsLightTheme()
        };
        var solidMaterial = LoadStringSetting("appearance.material", "Полупрозрачный") == "Сплошной";
        var accentColor = accent switch
        {
            "Синий" => Color.FromRgb(65, 145, 235),
            "Фиолетовый" => Color.FromRgb(145, 112, 230),
            "Зелёный" => Color.FromRgb(42, 145, 92),
            _ => Color.FromRgb(112, 132, 230)
        };
        var panel = light
            ? (solidMaterial ? Color.FromRgb(246, 248, 252) : Color.FromArgb(242, 246, 249, 253))
            : (solidMaterial ? Color.FromRgb(26, 31, 43) : Color.FromArgb(233, 26, 27, 43));
        var card = light ? Color.FromRgb(255, 255, 255) : Color.FromArgb(185, 35, 45, 64);
        var primary = light ? Color.FromRgb(30, 41, 59) : Color.FromRgb(229, 236, 248);
        var secondary = light ? Color.FromRgb(83, 98, 119) : Color.FromRgb(183, 197, 217);
        var muted = light ? Color.FromRgb(100, 116, 139) : Color.FromRgb(165, 171, 192);
        var border = light ? Color.FromRgb(199, 211, 226) : Color.FromRgb(55, 71, 94);
        var state = light ? Color.FromRgb(145, 91, 20) : Color.FromRgb(198, 169, 106);

        WidgetSurface.Background = new SolidColorBrush(panel);
        WidgetSurface.BorderBrush = new SolidColorBrush(light
            ? Color.FromRgb(176, 190, 210) : Color.FromArgb(70, 84, 100, 130));
        Foreground = new SolidColorBrush(primary);

        foreach (var text in FindVisualChildren<TextBlock>(WidgetSurface))
        {
            text.Foreground = (text.Tag as string) switch
            {
                "MetricCategory" or "MetricUnit" => new SolidColorBrush(secondary),
                "MetricState" => new SolidColorBrush(state),
                "MetricIcon" => new SolidColorBrush(accentColor),
                "BrandIcon" => new SolidColorBrush(accentColor),
                "Footer" => new SolidColorBrush(muted),
                _ => new SolidColorBrush(primary)
            };
        }

        foreach (var cardBorder in FindVisualChildren<Border>(MetricsList))
        {
            cardBorder.Background = new SolidColorBrush(card);
            cardBorder.BorderBrush = new SolidColorBrush(border);
        }

        // Re-theme live chart strokes as well as text and surfaces. TrendBrush is
        // the metric's category colour; the selected accent is the user-facing theme accent.
        foreach (var chart in FindVisualChildren<Polyline>(MetricsList))
            chart.Stroke = new SolidColorBrush(accentColor);

        SettingsButton.Background = new SolidColorBrush(light
            ? Color.FromArgb(235, 232, 239, 248) : Color.FromArgb(38, 52, 72, 94));
        SettingsButton.Foreground = new SolidColorBrush(primary);
        SettingsButton.BorderBrush = new SolidColorBrush(accentColor);
    }

    private static bool IsWindowsLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return Convert.ToInt32(key?.GetValue("AppsUseLightTheme", 0) ?? 0) == 1;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return false;
        }
    }


    private void ApplyCardContentSettings()
    {
        var showIcons = LoadBooleanSetting("cards.icon", fallback: true);
        var showTitles = LoadBooleanSetting("cards.title", fallback: true);
        var showUnits = LoadBooleanSetting("cards.unit", fallback: true);
        var showGraphs = LoadBooleanSetting("cards.graph", fallback: true);

        foreach (var text in FindVisualChildren<TextBlock>(MetricsList))
        {
            if (text.Tag as string == "MetricIcon")
                text.Visibility = showIcons ? Visibility.Visible : Visibility.Collapsed;
            else if (text.Tag as string == "MetricName")
                text.Visibility = showTitles ? Visibility.Visible : Visibility.Collapsed;
            else if (text.Tag as string == "MetricUnit")
                text.Visibility = showUnits ? Visibility.Visible : Visibility.Collapsed;
        }

        foreach (var chart in FindVisualChildren<Polyline>(MetricsList))
            chart.Visibility = showGraphs ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyCardStyle(double? cornerRadius = null, double? spacing = null, double? minHeight = null)
    {
        var densityScale = minHeight.HasValue
            ? LoadStringSetting("cards.density", "Обычная") switch
            {
                "Компактная" => 0.86d,
                "Подробная" => 1.14d,
                _ => 1d
            }
            : 1d;

        foreach (var border in FindVisualChildren<Border>(MetricsList))
        {
            if (cornerRadius.HasValue) border.CornerRadius = new CornerRadius(cornerRadius.Value);
            if (spacing.HasValue) border.Margin = new Thickness(0, 0, 0, spacing.Value);
            if (minHeight.HasValue) border.MinHeight = minHeight.Value * densityScale;
        }
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed) yield return typed;
            foreach (var descendant in FindVisualChildren<T>(child))
                yield return descendant;
        }
    }

    private void Metrics_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_dragLocked) return;
        _dragStartPoint = e.GetPosition(MetricsList);
        var container = ItemsControl.ContainerFromElement(MetricsList, e.OriginalSource as DependencyObject) as ContentPresenter;
        _dragCandidate = container?.Content as MetricRow;
    }

    private void Metrics_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragLocked) return;
        if (e.LeftButton != MouseButtonState.Pressed || _dragCandidate is null)
            return;

        var current = e.GetPosition(MetricsList);
        if (Math.Abs(current.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        var item = _dragCandidate;
        _dragCandidate = null;
        DragDrop.DoDragDrop(MetricsList, item, DragDropEffects.Move);
    }

    private void Metrics_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(typeof(MetricRow)) ||
            e.Data.GetData(typeof(MetricRow)) is not MetricRow source)
            return;

        var container = ItemsControl.ContainerFromElement(MetricsList, e.OriginalSource as DependencyObject) as ContentPresenter;
        if (container?.Content is not MetricRow target || ReferenceEquals(source, target))
            return;

        var oldIndex = Metrics.IndexOf(source);
        var newIndex = Metrics.IndexOf(target);
        if (oldIndex >= 0 && newIndex >= 0)
        {
            Metrics.Move(oldIndex, newIndex);
            SaveSettingsIfReady();
        }
    }

    private void SaveSettingsIfReady()
    {
        if (!_isReady)
            return;

        _settings.Width = Width;
        _settings.Height = Height;
        _settings.Left = Left;
        _settings.Top = Top;
        _settings.MetricOrder = Metrics.Select(metric => metric.Id).ToList();
        SaveSettings();
    }

    private void SaveSettings()
    {
        try
        {
            var directory = Path.GetDirectoryName(SettingsPath);
            if (string.IsNullOrWhiteSpace(directory))
                return;

            Directory.CreateDirectory(directory);
            var temporaryPath = SettingsPath + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(_settings, new JsonSerializerOptions
            {
                WriteIndented = true
            }));
            File.Move(temporaryPath, SettingsPath, true);
        }
        catch (IOException)
        {
            // Configuration persistence is best-effort; the widget remains usable.
        }
        catch (UnauthorizedAccessException)
        {
            // Configuration persistence is best-effort; the widget remains usable.
        }
    }

    private static WidgetSettings LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath))
                return new WidgetSettings();

            return JsonSerializer.Deserialize<WidgetSettings>(File.ReadAllText(SettingsPath))
                   ?? new WidgetSettings();
        }
        catch (IOException)
        {
            return new WidgetSettings();
        }
        catch (UnauthorizedAccessException)
        {
            return new WidgetSettings();
        }
        catch (JsonException)
        {
            return new WidgetSettings();
        }
    }

    private static string GetCategoryName(SensorCategory category) => category switch
    {
        SensorCategory.Cpu => "Процессор",
        SensorCategory.Gpu => "Видеокарта",
        SensorCategory.Memory => "Память",
        SensorCategory.Storage => "Накопители",
        SensorCategory.Network => "Сеть",
        SensorCategory.Cooling => "Вентиляторы",
        _ => "Другое"
    };

    private sealed class WidgetSettings
    {
        public double Width { get; set; }
        public double Height { get; set; }
        public double Left { get; set; }
        public double Top { get; set; }
        public double Transparency { get; set; } = 0.92;
        public bool Topmost { get; set; }
        public bool HasSensorVisibility { get; set; }
        public List<string> HiddenMetricIds { get; set; } = [];
        public List<string> MetricOrder { get; set; } = [];
    }
}
