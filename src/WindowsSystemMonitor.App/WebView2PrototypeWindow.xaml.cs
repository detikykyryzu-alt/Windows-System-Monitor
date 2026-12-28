using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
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
    private static readonly string DiagnosticLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WindowsSystemMonitor", "Logs", "application.log");
    private static readonly object DiagnosticLogSync = new();

    private SystemTelemetryService? telemetry;
    private IReadOnlyDictionary<string, MetricSample> latestSamples =
        new Dictionary<string, MetricSample>(StringComparer.Ordinal);
    private bool pageReady;
    private bool hardwareEnabled = true;
    private bool dragLocked;
    private bool freePlacementEnabled = true;
    private Forms.NotifyIcon? trayIcon;
    private Forms.ContextMenuStrip? trayMenu;
    private readonly DispatcherTimer boundsSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer fullscreenWatcher = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer displayWatcher = new() { Interval = TimeSpan.FromSeconds(2) };
    private string displaySignature = "";
    private bool hiddenForFullscreen;
    private bool hiddenByUser;
    private bool telemetryPausedForFullscreen;
    private IntPtr windowHandle;
    private System.Windows.Interop.HwndSource? windowSource;
    private bool hotkeyRegistered;
    private const int GlobalHotkeyId = 0x4B41;
    private const int WmHotkey = 0x0312;
    private const uint ModControl = 0x0002;
    private const uint ModAlt = 0x0001;
    private static string BoundsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "WindowsSystemMonitor", "webview2-prototype.json");

    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    private sealed class DisplayBoundsProfile
    {
        public int Left { get; set; }
        public int Top { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter,
        int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    public WebView2PrototypeWindow()
    {
        InitializeComponent();
        Loaded += Window_Loaded;
        SourceInitialized += (_, _) => InitializeHotkey();
        Closed += Window_Closed;
        Browser.MouseEnter += (_, _) => ApplyHoverBehavior(true);
        Browser.MouseLeave += (_, _) => ApplyHoverBehavior(false);
        boundsSaveTimer.Tick += (_, _) =>
        {
            boundsSaveTimer.Stop();
            SaveWindowBounds();
        };
        fullscreenWatcher.Tick += (_, _) => UpdateFullscreenBehavior();
        displayWatcher.Tick += (_, _) => RefreshDisplayConfiguration();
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
            EnsureTargetDisplayAvailable();
            displaySignature = GetDisplaySignature();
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
            WriteDiagnosticLog("INFO", "Запущен WebView2-прототип.");
            fullscreenWatcher.Start();
            displayWatcher.Start();
            Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
            ApplyHotkeySetting(LoadSettingsHub().GetValueOrDefault("behavior.hotkeys", "Отключены"));
            UpdateFullscreenBehavior();
            if (Environment.GetCommandLineArgs().Contains("--start-hidden", StringComparer.Ordinal) &&
                trayIcon is not null)
            {
                hiddenByUser = true;
                Hide();
            }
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
        dragLocked = (settings.TryGetValue("layout.lock", out var lockValue) &&
                      bool.TryParse(lockValue, out var isLocked) && isLocked) ||
                     (settings.TryGetValue("behavior.lockDrag", out var behaviorLockValue) &&
                      bool.TryParse(behaviorLockValue, out var isBehaviorLocked) && isBehaviorLocked);
        freePlacementEnabled = !settings.TryGetValue("layout.free", out var freeValue) ||
                               !bool.TryParse(freeValue, out var isFreeEnabled) || isFreeEnabled;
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
        var appSettings = LoadSettingsHub();
        if (appSettings.TryGetValue("general.restore", out var restoreValue) &&
            bool.TryParse(restoreValue, out var restoreEnabled) && !restoreEnabled)
        {
            ApplyDisplayTarget();
            return;
        }

        try
        {
            if (!File.Exists(BoundsPath))
            {
                ApplyDisplayTarget();
                return;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(BoundsPath));
            var root = document.RootElement;
            if (root.TryGetProperty("Profiles", out var profilesElement) &&
                profilesElement.ValueKind == JsonValueKind.Object &&
                IsPerDisplayProfilesEnabled())
            {
                var profiles = JsonSerializer.Deserialize<Dictionary<string, DisplayBoundsProfile>>(
                    profilesElement.GetRawText());
                var target = ResolveTargetScreen();
                if (target is not null && profiles?.TryGetValue(target.DeviceName, out var profile) == true)
                {
                    ApplyPhysicalBounds(target, profile);
                    return;
                }
            }

            var width = ReadBound(root, "Width", Width);
            var height = ReadBound(root, "Height", Height);
            var targetScreen = ResolveTargetScreen();
            var targetWorkArea = targetScreen?.WorkingArea;
            var (scaleX, scaleY) = targetScreen is null ? (1d, 1d) : GetDpiScale(targetScreen);
            var maxWidth = targetWorkArea is null ? 900 : Math.Max(MinWidth, (targetWorkArea.Value.Width - 16) / scaleX);
            var maxHeight = targetWorkArea is null ? 1600 : Math.Max(MinHeight, (targetWorkArea.Value.Height - 16) / scaleY);
            Width = Math.Clamp(width, MinWidth, Math.Max(MinWidth, Math.Min(900, maxWidth)));
            Height = Math.Clamp(height, MinHeight, Math.Max(MinHeight, Math.Min(1600, maxHeight)));
            // The selected monitor owns placement; legacy global coordinates are never allowed
            // to pull the widget onto a different display after an upgrade.
            ApplyDisplayTarget();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            ApplyDisplayTarget();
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
            var profiles = ReadDisplayProfiles();
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            var screen = hwnd == IntPtr.Zero ? Forms.Screen.PrimaryScreen : Forms.Screen.FromHandle(hwnd);
            if (IsPerDisplayProfilesEnabled() && screen is not null &&
                GetWindowRect(hwnd, out var rect))
            {
                profiles[screen.DeviceName] = new DisplayBoundsProfile
                {
                    Left = rect.Left,
                    Top = rect.Top,
                    Width = rect.Right - rect.Left,
                    Height = rect.Bottom - rect.Top
                };
            }

            var temporaryPath = BoundsPath + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(new
            {
                Width,
                Height,
                Left,
                Top,
                ActiveDisplay = screen?.DeviceName ?? "",
                Profiles = profiles
            }, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporaryPath, BoundsPath, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // The prototype remains usable if optional geometry persistence fails.
        }
    }

    private Dictionary<string, DisplayBoundsProfile> ReadDisplayProfiles()
    {
        try
        {
            if (!File.Exists(BoundsPath))
                return new Dictionary<string, DisplayBoundsProfile>(StringComparer.OrdinalIgnoreCase);
            using var document = JsonDocument.Parse(File.ReadAllText(BoundsPath));
            if (!document.RootElement.TryGetProperty("Profiles", out var profiles) ||
                profiles.ValueKind != JsonValueKind.Object)
                return new Dictionary<string, DisplayBoundsProfile>(StringComparer.OrdinalIgnoreCase);
            return JsonSerializer.Deserialize<Dictionary<string, DisplayBoundsProfile>>(profiles.GetRawText())
                   ?? new Dictionary<string, DisplayBoundsProfile>(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new Dictionary<string, DisplayBoundsProfile>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private bool IsPerDisplayProfilesEnabled()
    {
        var settings = LoadSettingsHub();
        return !settings.TryGetValue("display.profiles", out var value) ||
               !bool.TryParse(value, out var enabled) || enabled;
    }

    private Forms.Screen? ResolveTargetScreen()
    {
        var screens = Forms.Screen.AllScreens;
        if (screens.Length == 0)
            return null;

        var target = LoadSettingsHub().GetValueOrDefault("display.target", "Основной");
        if (target == "Основной")
            return screens.FirstOrDefault(screen => screen.Primary) ?? screens[0];
        if (target == "Текущий")
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            return hwnd == IntPtr.Zero ? Forms.Screen.PrimaryScreen : Forms.Screen.FromHandle(hwnd);
        }
        return screens.FirstOrDefault(screen =>
                   string.Equals(screen.DeviceName, target, StringComparison.OrdinalIgnoreCase))
               ?? screens.FirstOrDefault(screen => screen.Primary)
               ?? screens[0];
    }

    private static (double X, double Y) GetDpiScale(Forms.Screen screen)
    {
        try
        {
            var point = new NativePoint
            {
                X = screen.Bounds.Left + screen.Bounds.Width / 2,
                Y = screen.Bounds.Top + screen.Bounds.Height / 2
            };
            var monitor = MonitorFromPoint(point, 2);
            if (monitor != IntPtr.Zero &&
                GetDpiForMonitor(monitor, 0, out var dpiX, out var dpiY) == 0)
                return (dpiX / 96d, dpiY / 96d);
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        return (1, 1);
    }

    private void SetPhysicalBounds(int left, int top, int width, int height)
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            SetWindowPos(hwnd, IntPtr.Zero, left, top, width, height,
                SwpNoZOrder | SwpNoActivate);
    }

    private void ApplyPhysicalBounds(Forms.Screen screen, DisplayBoundsProfile profile)
    {
        var area = screen.WorkingArea;
        var (scaleX, scaleY) = GetDpiScale(screen);
        var minWidth = (int)Math.Ceiling(MinWidth * scaleX);
        var minHeight = (int)Math.Ceiling(MinHeight * scaleY);
        var width = Math.Clamp(profile.Width, minWidth, Math.Max(minWidth, area.Width - 16));
        var height = Math.Clamp(profile.Height, minHeight, Math.Max(minHeight, area.Height - 16));
        var left = Math.Clamp(profile.Left, area.Left + 8, Math.Max(area.Left + 8, area.Right - width - 8));
        var top = Math.Clamp(profile.Top, area.Top + 8, Math.Max(area.Top + 8, area.Bottom - height - 8));
        SetPhysicalBounds(left, top, width, height);
    }

    private void ApplyDefaultPlacement(Forms.Screen screen)
    {
        var area = screen.WorkingArea;
        var (scaleX, scaleY) = GetDpiScale(screen);
        var minWidth = (int)Math.Ceiling(MinWidth * scaleX);
        var minHeight = (int)Math.Ceiling(MinHeight * scaleY);
        var width = Math.Clamp((int)Math.Round(Width * scaleX), minWidth, Math.Max(minWidth, area.Width - 16));
        var height = Math.Clamp((int)Math.Round(Height * scaleY), minHeight, Math.Max(minHeight, area.Height - 16));
        var settings = LoadSettingsHub();
        var offsetDip = settings.TryGetValue("layout.offset", out var offsetText) &&
                        double.TryParse(offsetText, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var parsedOffset)
            ? Math.Clamp(parsedOffset, 0, 120)
            : 18;
        var offset = (int)Math.Round(offsetDip * scaleX);
        var side = settings.GetValueOrDefault("layout.side", "Справа");
        var left = side == "Слева"
            ? area.Left + offset
            : side == "Свободно"
                ? area.Left + (area.Width - width) / 2
                : area.Right - width - offset;
        var top = area.Top + Math.Max(8, (area.Height - height) / 2);
        SetPhysicalBounds(left, top, width, height);
    }

    private void ApplyDisplayTarget()
    {
        var screen = ResolveTargetScreen();
        if (screen is null)
            return;

        SaveCurrentDisplayProfileIfEnabled();
        if (IsPerDisplayProfilesEnabled())
        {
            var profiles = ReadDisplayProfiles();
            if (profiles.TryGetValue(screen.DeviceName, out var saved))
            {
                ApplyPhysicalBounds(screen, saved);
                return;
            }
        }

        ApplyDefaultPlacement(screen);
    }

    private void SaveCurrentDisplayProfileIfEnabled()
    {
        if (!IsPerDisplayProfilesEnabled())
            return;
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var rect))
            return;

        try
        {
            var screen = Forms.Screen.FromHandle(hwnd);
            var profiles = ReadDisplayProfiles();
            profiles[screen.DeviceName] = new DisplayBoundsProfile
            {
                Left = rect.Left, Top = rect.Top,
                Width = rect.Right - rect.Left, Height = rect.Bottom - rect.Top
            };
            Directory.CreateDirectory(Path.GetDirectoryName(BoundsPath)!);
            var temporaryPath = BoundsPath + ".profile.tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(new { Profiles = profiles },
                new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporaryPath, BoundsPath, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // A profile write failure must not interrupt display switching.
        }
    }

    private string GetDisplaySignature() => string.Join("|", Forms.Screen.AllScreens
        .OrderBy(screen => screen.DeviceName, StringComparer.OrdinalIgnoreCase)
        .Select(screen => $"{screen.DeviceName}:{screen.Bounds}:{screen.WorkingArea}:{screen.Primary}"));

    private object[] GetDisplayOptions()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var currentDevice = hwnd == IntPtr.Zero ? "" : Forms.Screen.FromHandle(hwnd).DeviceName;
        return Forms.Screen.AllScreens
            .OrderByDescending(screen => screen.Primary)
            .ThenBy(screen => screen.DeviceName, StringComparer.OrdinalIgnoreCase)
            .Select((screen, index) => (object)new
            {
                deviceName = screen.DeviceName,
                label = $"Экран {index + 1}{(screen.Primary ? " (основной)" : "")}{(screen.DeviceName == currentDevice ? " (текущий)" : "")} — {screen.Bounds.Width}×{screen.Bounds.Height}",
                primary = screen.Primary,
                current = screen.DeviceName == currentDevice
            }).ToArray();
    }

    private void EnsureTargetDisplayAvailable()
    {
        var settings = LoadSettingsHub();
        var target = settings.GetValueOrDefault("display.target", "Основной");
        if (target is "Основной" or "Текущий" ||
            Forms.Screen.AllScreens.Any(screen =>
                string.Equals(screen.DeviceName, target, StringComparison.OrdinalIgnoreCase)))
            return;

        var primary = Forms.Screen.PrimaryScreen ?? Forms.Screen.AllScreens.FirstOrDefault();
        if (primary is not null)
            SaveSettingsHubValue("display.target", primary.DeviceName);
    }

    private void RefreshDisplayConfiguration()
    {
        var signature = GetDisplaySignature();
        if (signature == displaySignature)
            return;

        displaySignature = signature;
        WriteDiagnosticLog("INFO", "Обнаружено изменение конфигурации дисплеев.");
        var settings = LoadSettingsHub();
        if (settings.TryGetValue("display.detect", out var detectValue) &&
            bool.TryParse(detectValue, out var detectEnabled) && !detectEnabled)
        {
            PublishSamples();
            return;
        }

        var target = settings.GetValueOrDefault("display.target", "Основной");
        if (target is not "Основной" and not "Текущий" &&
            !Forms.Screen.AllScreens.Any(screen =>
                string.Equals(screen.DeviceName, target, StringComparison.OrdinalIgnoreCase)))
        {
            var primary = Forms.Screen.PrimaryScreen ?? Forms.Screen.AllScreens.FirstOrDefault();
            if (primary is not null)
                SaveSettingsHubValue("display.target", primary.DeviceName);
        }

        ApplyDisplayTarget();
        PublishSamples();
    }

    private static int ReadPollingInterval(IReadOnlyDictionary<string, string> settings)
    {
        if (settings.TryGetValue("performance.budget", out var budget))
        {
            if (budget == "Экономичный") return 5000;
            if (budget == "Сбалансированный") return 1000;
            if (budget == "Высокая частота") return 500;
        }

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
        WriteDiagnosticLog("ERROR", message);
        Dispatcher.BeginInvoke(new Action(() =>
        {
            // Clear stale readings: old values must not look current after a failed poll.
            latestSamples = new Dictionary<string, MetricSample>(StringComparer.Ordinal);
            PublishSamples();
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
                sampledAt = available ? sample!.Timestamp.ToString("O") : null,
                available,
                visible,
                thresholdLow = settings.GetValueOrDefault($"sensors.threshold.{definition.Id}.low", ""),
                thresholdHigh = settings.GetValueOrDefault($"sensors.threshold.{definition.Id}.high", ""),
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
                    sampledAt = available ? sample!.Timestamp.ToString("O") : null,
                    available,
                    visible,
                    thresholdLow = settings.GetValueOrDefault($"sensors.threshold.{sensor.Id}.low", ""),
                    thresholdHigh = settings.GetValueOrDefault($"sensors.threshold.{sensor.Id}.high", ""),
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
                cardOrder = settings.GetValueOrDefault("layout.cardOrder", "[]"),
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
                cardsIcon = !settings.TryGetValue("cards.icon", out var cardsIconValue) ||
                            !bool.TryParse(cardsIconValue, out var isCardsIconEnabled) || isCardsIconEnabled,
                cardsTitle = !settings.TryGetValue("cards.title", out var cardsTitleValue) ||
                             !bool.TryParse(cardsTitleValue, out var isCardsTitleEnabled) || isCardsTitleEnabled,
                cardsUnit = !settings.TryGetValue("cards.unit", out var cardsUnitValue) ||
                            !bool.TryParse(cardsUnitValue, out var isCardsUnitEnabled) || isCardsUnitEnabled,
                cardsGraph = !settings.TryGetValue("cards.graph", out var cardsGraphValue) ||
                             !bool.TryParse(cardsGraphValue, out var isCardsGraphEnabled) || isCardsGraphEnabled,
                cardsDensity = settings.GetValueOrDefault("cards.density", "Обычная"),
                sensorSearch = !settings.TryGetValue("sensors.search", out var sensorSearchValue) ||
                               !bool.TryParse(sensorSearchValue, out var isSensorSearchEnabled) || isSensorSearchEnabled,
                sensorCategories = !settings.TryGetValue("sensors.categories", out var sensorCategoriesValue) ||
                                   !bool.TryParse(sensorCategoriesValue, out var isSensorCategoriesEnabled) || isSensorCategoriesEnabled,
                sensorsThresholdsEnabled = !settings.TryGetValue("sensors.thresholds", out var sensorsThresholdsValue) ||
                                           !bool.TryParse(sensorsThresholdsValue, out var areSensorsThresholdsEnabled) || areSensorsThresholdsEnabled,
                cardsThresholdEnabled = !settings.TryGetValue("cards.threshold", out var cardsThresholdValue) ||
                                        !bool.TryParse(cardsThresholdValue, out var areCardsThresholdsEnabled) || areCardsThresholdsEnabled,
                cardsPeriod = settings.GetValueOrDefault("cards.period", "60 секунд"),
                graphInterval = settings.GetValueOrDefault("performance.graph", "1 секунда"),
                temperatureUnits = settings.GetValueOrDefault("sensors.units", "Авто"),
                layoutSide = settings.GetValueOrDefault("layout.side", "Справа"),
                layoutOffset = settings.GetValueOrDefault("layout.offset", "18"),
                topmost = settings.TryGetValue("behavior.topmost", out var topmostValue) &&
                          bool.TryParse(topmostValue, out var isTopmost) && isTopmost,
                layoutLock = (settings.TryGetValue("layout.lock", out var layoutLockValue) &&
                              bool.TryParse(layoutLockValue, out var isLayoutLocked) && isLayoutLocked) ||
                             (settings.TryGetValue("behavior.lockDrag", out var behaviorLockValue) &&
                              bool.TryParse(behaviorLockValue, out var isBehaviorLocked) && isBehaviorLocked),
                layoutFree = !settings.TryGetValue("layout.free", out var layoutFreeValue) ||
                             !bool.TryParse(layoutFreeValue, out var isLayoutFree) || isLayoutFree,
                layoutResize = !settings.TryGetValue("layout.resize", out var layoutResizeValue) ||
                               !bool.TryParse(layoutResizeValue, out var isLayoutResizeEnabled) || isLayoutResizeEnabled,
                hideFullscreen = !settings.TryGetValue("behavior.fullscreen", out var hideFullscreenValue) ||
                                 !bool.TryParse(hideFullscreenValue, out var isHideFullscreenEnabled) || isHideFullscreenEnabled,
                pauseFullscreen = settings.TryGetValue("behavior.pause", out var pauseFullscreenValue) &&
                                  bool.TryParse(pauseFullscreenValue, out var isPauseFullscreenEnabled) && isPauseFullscreenEnabled,
                slowGames = !settings.TryGetValue("behavior.games", out var slowGamesValue) ||
                            !bool.TryParse(slowGamesValue, out var isSlowGamesEnabled) || isSlowGamesEnabled,
                displayTarget = settings.GetValueOrDefault("display.target", "Основной"),
                displayDetect = !settings.TryGetValue("display.detect", out var displayDetectValue) ||
                                !bool.TryParse(displayDetectValue, out var isDisplayDetectEnabled) || isDisplayDetectEnabled,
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
            displays = GetDisplayOptions(),
            updatedAt = DateTimeOffset.Now
        }));
    }

    private static string NormalizeThreshold(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";
        return double.TryParse(value, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed)
            ? parsed.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)
            : "";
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

                case "openSettingsHub":
                    Dispatcher.BeginInvoke(new Action(OpenSettingsHub));
                    break;

                case "sensorThreshold":
                {
                    var thresholdSensorId = message.RootElement.GetProperty("id").GetString();
                    var lowText = message.RootElement.GetProperty("low").GetString() ?? "";
                    var highText = message.RootElement.GetProperty("high").GetString() ?? "";
                    var sensorExists = !string.IsNullOrWhiteSpace(thresholdSensorId) &&
                        (DefaultSensorCatalog.Create().Any(sensor => sensor.Id == thresholdSensorId) ||
                         telemetry?.SensorCatalog.Any(sensor => sensor.Id == thresholdSensorId) == true);
                    var lowValid = string.IsNullOrWhiteSpace(lowText) ||
                        (double.TryParse(lowText, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var lowValue) && double.IsFinite(lowValue));
                    var highValid = string.IsNullOrWhiteSpace(highText) ||
                        (double.TryParse(highText, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var highValue) && double.IsFinite(highValue));
                    var ordered = !double.TryParse(lowText, System.Globalization.NumberStyles.Float,
                                      System.Globalization.CultureInfo.InvariantCulture, out var parsedLow) ||
                                  !double.TryParse(highText, System.Globalization.NumberStyles.Float,
                                      System.Globalization.CultureInfo.InvariantCulture, out var parsedHigh) ||
                                  parsedLow <= parsedHigh;
                    if (sensorExists && lowValid && highValid && ordered)
                    {
                        SaveSettingsHubValues(new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            [$"sensors.threshold.{thresholdSensorId}.low"] = NormalizeThreshold(lowText),
                            [$"sensors.threshold.{thresholdSensorId}.high"] = NormalizeThreshold(highText)
                        });
                        PublishSamples();
                    }
                    else
                    {
                        Browser.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new
                        {
                            type = "settings-error",
                            message = "Проверьте значения порогов: они должны быть числами, нижний порог не выше верхнего."
                        }));
                    }
                    break;
                }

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
                    else if (key == "layout.cardOrder" && IsValidCardOrder(value))
                    {
                        SaveSettingsHubValue(key, value);
                        PublishSamples();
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
                        SaveSettingsHubValue("behavior.lockDrag", layoutLocked.ToString());
                        dragLocked = layoutLocked;
                        PublishSamples();
                    }
                    else if (key == "layout.free" && bool.TryParse(value, out var freeEnabled))
                    {
                        SaveSettingsHubValue(key, freeEnabled.ToString());
                        freePlacementEnabled = freeEnabled;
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
                    else if (key == "display.target" && !string.IsNullOrWhiteSpace(value) &&
                             (value is "Основной" or "Текущий" ||
                              Forms.Screen.AllScreens.Any(screen => screen.DeviceName == value)))
                    {
                        SaveCurrentDisplayProfileIfEnabled();
                        SaveSettingsHubValue(key, value);
                        ApplyDisplayTarget();
                        PublishSamples();
                    }
                    else if (key == "display.profiles" && bool.TryParse(value, out var profilesEnabled))
                    {
                        SaveSettingsHubValue(key, profilesEnabled.ToString());
                        if (profilesEnabled) SaveWindowBounds();
                        PublishSamples();
                    }
                    else if (key == "display.detect" && bool.TryParse(value, out var detectEnabled))
                    {
                        SaveSettingsHubValue(key, detectEnabled.ToString());
                        if (detectEnabled)
                        {
                            displaySignature = GetDisplaySignature();
                            ApplyDisplayTarget();
                        }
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

    private void OpenSettingsHub()
    {
        var settings = LoadSettingsHub();
        var opacity = settings.TryGetValue("appearance.panelOpacity", out var opacityValue) &&
                      double.TryParse(opacityValue, System.Globalization.NumberStyles.Float,
                          System.Globalization.CultureInfo.InvariantCulture, out var parsedOpacity)
            ? Math.Clamp(parsedOpacity / 100d, 0.55, 1d)
            : 0.92;
        var window = new SettingsWindow(opacity, ApplySettingsHubChange, supportsWebView2Capabilities: true) { Owner = this };
        window.ShowDialog();
        PublishSamples();
    }

    private void HandleSettingsHubAction(string key)
    {
        switch (key)
        {
            case "sensors.openCatalog":
                if (Browser.CoreWebView2 is not null)
                    _ = Browser.CoreWebView2.ExecuteScriptAsync(
                        "document.getElementById('settingsPanel').hidden = false; document.querySelector('[data-tab=sensors]').click();");
                break;

            case "settings.export":
                ExportSettingsHub();
                break;

            case "settings.import":
                ImportSettingsHub();
                break;

            case "settings.resetNow":
                ResetSettingsHub();
                break;

            case "diagnostics.report":
                ExportDiagnosticsReport();
                break;
        }
    }

    private void ExportSettingsHub()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Экспорт настроек Windows System Monitor",
            Filter = "Файл настроек (*.json)|*.json",
            FileName = "WindowsSystemMonitor-settings.json",
            AddExtension = true,
            DefaultExt = ".json"
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(LoadSettingsHub(),
                new JsonSerializerOptions { WriteIndented = true }));
            MessageBox.Show(this, "Настройки экспортированы.", "Windows System Monitor",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "Не удалось экспортировать настройки: " + error.Message,
                "Windows System Monitor", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ImportSettingsHub()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Импорт настроек Windows System Monitor",
            Filter = "Файл настроек (*.json)|*.json",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            var fileInfo = new FileInfo(dialog.FileName);
            if (fileInfo.Length > 256 * 1024)
                throw new JsonException("Файл настроек превышает допустимый размер 256 КБ.");

            using var importedDocument = JsonDocument.Parse(File.ReadAllText(dialog.FileName));
            if (importedDocument.RootElement.ValueKind != JsonValueKind.Object ||
                importedDocument.RootElement.EnumerateObject().Count() > 512)
                throw new JsonException("Ожидается JSON-объект не более чем с 512 параметрами.");

            var imported = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in importedDocument.RootElement.EnumerateObject())
            {
                if (!IsAllowedSettingsKey(property.Name) ||
                    property.Value.ValueKind != JsonValueKind.String)
                    throw new JsonException("Файл содержит неизвестный параметр или значение неверного типа.");
                var settingValue = property.Value.GetString() ?? "";
                if (property.Name.Length > 160 || settingValue.Length > 2048)
                    throw new JsonException("Имя или значение параметра превышает допустимую длину.");
                imported[property.Name] = settingValue;
            }

            SaveSettingsHubValues(imported);
            foreach (var pair in imported)
                ApplySettingsHubChange(pair.Key, pair.Value);
            MessageBox.Show(this, "Настройки импортированы.", "Windows System Monitor",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            MessageBox.Show(this, "Не удалось импортировать настройки: " + error.Message,
                "Windows System Monitor", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static bool IsAllowedSettingsKey(string key) =>
        key.StartsWith("general.", StringComparison.Ordinal) ||
        key.StartsWith("appearance.", StringComparison.Ordinal) ||
        key.StartsWith("cards.", StringComparison.Ordinal) ||
        key.StartsWith("behavior.", StringComparison.Ordinal) ||
        key.StartsWith("layout.", StringComparison.Ordinal) ||
        key.StartsWith("display.", StringComparison.Ordinal) ||
        key.StartsWith("performance.", StringComparison.Ordinal) ||
        key.StartsWith("diagnostics.", StringComparison.Ordinal) ||
        key.StartsWith("sensors.", StringComparison.Ordinal) ||
        key.StartsWith("updates.", StringComparison.Ordinal);

    private bool IsValidCardOrder(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 64 * 1024)
            return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array ||
                document.RootElement.GetArrayLength() > 1024)
                return false;
            var knownIds = DefaultSensorCatalog.Create().Select(sensor => sensor.Id)
                .Concat(telemetry?.SensorCatalog.Select(sensor => sensor.Id) ?? [])
                .ToHashSet(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    return false;
                var id = item.GetString();
                if (string.IsNullOrWhiteSpace(id) || id.Length > 256 ||
                    !knownIds.Contains(id) || !seen.Add(id))
                    return false;
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private void ResetSettingsHub()
    {
        var settings = LoadSettingsHub();
        var confirm = !settings.TryGetValue("general.resetConfirm", out var confirmValue) ||
                      !bool.TryParse(confirmValue, out var confirmEnabled) || confirmEnabled;
        if (confirm && MessageBox.Show(this,
                "Сбросить все настройки Windows System Monitor к значениям по умолчанию?",
                "Сброс настроек", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        try
        {
            if (File.Exists(SettingsHubPath))
                File.Delete(SettingsHubPath);
            if (File.Exists(BoundsPath))
                File.Delete(BoundsPath);
            ApplyStartupSetting(false);
            Topmost = false;
            dragLocked = false;
            ResizeMode = System.Windows.ResizeMode.CanResize;
            hardwareEnabled = true;
            telemetry?.SetHardwareEnabled(true);
            SetTrayIcon(true);
            var primary = Forms.Screen.PrimaryScreen ?? Forms.Screen.AllScreens.FirstOrDefault();
            if (primary is not null)
                ApplyDefaultPlacement(primary);
            ScheduleBoundsSave();
            PublishSamples();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "Не удалось сбросить настройки: " + error.Message,
                "Windows System Monitor", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void WriteDiagnosticLog(string level, string message, bool force = false)
    {
        if (!force && LoadSettingsHub().TryGetValue("diagnostics.log", out var enabledValue) &&
            bool.TryParse(enabledValue, out var enabled) && !enabled)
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
            System.Diagnostics.Debug.WriteLine("Не удалось записать журнал: " + error.Message);
        }
    }

    private static string[] ReadDiagnosticLogTail(int maxLines)
    {
        try
        {
            if (!File.Exists(DiagnosticLogPath))
                return Array.Empty<string>();
            return File.ReadAllLines(DiagnosticLogPath)
                .TakeLast(Math.Clamp(maxLines, 1, 500)).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            System.Diagnostics.Debug.WriteLine("Не удалось прочитать журнал: " + error.Message);
            return Array.Empty<string>();
        }
    }

    private void ExportDiagnosticsReport()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Сохранить диагностический отчёт",
            Filter = "Диагностический отчёт (*.json)|*.json",
            FileName = $"WindowsSystemMonitor-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.json",
            AddExtension = true,
            DefaultExt = ".json"
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            var report = new
            {
                generatedAt = DateTimeOffset.Now,
                application = typeof(WebView2PrototypeWindow).Assembly.GetName().Version?.ToString(),
                operatingSystem = Environment.OSVersion.ToString(),
                framework = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
                displays = GetDisplayOptions(),
                settings = LoadSettingsHub(),
                logTail = ReadDiagnosticLogTail(200),
                sensors = telemetry is null
                    ? Array.Empty<object>()
                    : telemetry.SensorCatalog.Select(sensor => (object)new
                    {
                        sensor.Id, sensor.DisplayName, sensor.HardwareName, sensor.SensorType,
                        sensor.Category, sensor.Unit
                    }).ToArray(),
                latestSamples
            };
            File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(report,
                new JsonSerializerOptions { WriteIndented = true }));
            MessageBox.Show(this, "Диагностический отчёт сохранён.", "Windows System Monitor",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "Не удалось сохранить отчёт: " + error.Message,
                "Windows System Monitor", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ApplySettingsHubChange(string key, string value)
    {
        if (value == "execute")
        {
            HandleSettingsHubAction(key);
            return;
        }

        var settings = LoadSettingsHub();
        switch (key)
        {
            case "layout.free":
                freePlacementEnabled = bool.TryParse(value, out var freeEnabled) && freeEnabled;
                break;

            case "layout.lock":
            case "behavior.lockDrag":
                dragLocked = (settings.TryGetValue("layout.lock", out var layoutLock) &&
                              bool.TryParse(layoutLock, out var isLayoutLocked) && isLayoutLocked) ||
                             (settings.TryGetValue("behavior.lockDrag", out var behaviorLock) &&
                              bool.TryParse(behaviorLock, out var isBehaviorLocked) && isBehaviorLocked);
                break;

            case "layout.resize":
                ResizeMode = bool.TryParse(value, out var resizeEnabled) && resizeEnabled
                    ? System.Windows.ResizeMode.CanResize
                    : System.Windows.ResizeMode.NoResize;
                break;

            case "behavior.topmost":
                Topmost = bool.TryParse(value, out var topmost) && topmost;
                break;

            case "layout.side":
            case "layout.offset":
                ApplyPlacementSettings();
                break;

            case "display.target":
                ApplyDisplayTarget();
                break;

            case "display.profiles":
                if (bool.TryParse(value, out var profilesEnabled) && profilesEnabled)
                    SaveWindowBounds();
                break;

            case "display.detect":
                displaySignature = GetDisplaySignature();
                if (bool.TryParse(value, out var detectEnabled) && detectEnabled)
                    ApplyDisplayTarget();
                break;

            case "sensors.source":
                hardwareEnabled = !string.Equals(value, "Windows API", StringComparison.OrdinalIgnoreCase);
                telemetry?.SetHardwareEnabled(hardwareEnabled);
                break;

            case "general.tray":
                SetTrayIcon(bool.TryParse(value, out var trayEnabled) && trayEnabled);
                break;

            case "general.start":
            {
                var enableStartup = bool.TryParse(value, out var startupEnabled) && startupEnabled;
                var approvalRequired = !settings.TryGetValue("diagnostics.approval", out var approvalValue) ||
                                       !bool.TryParse(approvalValue, out var requireApproval) || requireApproval;
                if (enableStartup && approvalRequired &&
                    MessageBox.Show(this,
                        "Разрешить добавление Windows System Monitor в автозапуск текущего пользователя?",
                        "Подтверждение изменения системы", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                {
                    SaveSettingsHubValue("general.start", "false");
                    break;
                }
                ApplyStartupSetting(enableStartup);
                break;
            }

            case "general.login":
                if (settings.TryGetValue("general.start", out var startValue) &&
                    bool.TryParse(startValue, out var startupIsEnabled) && startupIsEnabled)
                    ApplyStartupSetting(true);
                break;

            case "general.restore":
                if (!bool.TryParse(value, out var restoreGeometry) || restoreGeometry)
                    RestoreWindowBounds();
                else
                    ApplyDisplayTarget();
                break;

            case "performance.interval":
                SaveSettingsHubValue("performance.budget", "Пользовательский");
                telemetry?.SetInterval(TimeSpan.FromMilliseconds(ReadPollingInterval(LoadSettingsHub())));
                break;

            case "performance.budget":
                telemetry?.SetInterval(TimeSpan.FromMilliseconds(ReadPollingInterval(settings)));
                break;

            case "behavior.fullscreen":
            case "behavior.pause":
            case "behavior.games":
            case "performance.fullscreen":
                UpdateFullscreenBehavior();
                break;

            case "behavior.hotkeys":
                ApplyHotkeySetting(value);
                break;

            case "behavior.hover":
                ApplyHoverBehavior(false);
                break;

            case "behavior.wake":
                break;
        }

        PublishSamples();
    }

    private static void ApplyStartupSetting(bool enabled)
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable))
            return;

        try
        {
            using var runKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (runKey is null)
                return;

            if (enabled)
            {
                var settings = LoadSettingsHub();
                var showAfterLogin = !settings.TryGetValue("general.login", out var loginValue) ||
                                     !bool.TryParse(loginValue, out var show) || show;
                var trayEnabled = !settings.TryGetValue("general.tray", out var trayValue) ||
                                  !bool.TryParse(trayValue, out var tray) || tray;
                var startHidden = !showAfterLogin && trayEnabled;
                var arguments = startHidden ? "--start-hidden --webview2-prototype" : "--webview2-prototype";
                runKey.SetValue("WindowsSystemMonitor", $"\"{executable}\" {arguments}");
            }
            else
            {
                runKey.DeleteValue("WindowsSystemMonitor", throwOnMissingValue: false);
            }
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException)
        {
            MessageBox.Show("Не удалось изменить автозапуск текущего пользователя: " + error.Message,
                "Windows System Monitor", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SetTrayIcon(bool enabled)
    {
        if (!enabled)
        {
            if (trayIcon is not null)
            {
                trayIcon.Visible = false;
                trayIcon.Dispose();
                trayIcon = null;
            }
            trayMenu?.Dispose();
            trayMenu = null;
            return;
        }

        if (trayIcon is null)
            CreateTrayIcon();
    }

    private static void SaveSettingsHubValues(IReadOnlyDictionary<string, string> updates)
    {
        try
        {
            var settings = LoadSettingsHub();
            foreach (var pair in updates)
                settings[pair.Key] = pair.Value;

            Directory.CreateDirectory(Path.GetDirectoryName(SettingsHubPath)!);
            var temporaryPath = SettingsHubPath + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings,
                new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporaryPath, SettingsHubPath, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Debug.WriteLine("Не удалось сохранить настройки: " + error.Message);
        }
    }

    private void InitializeHotkey()
    {
        windowHandle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        windowSource = System.Windows.Interop.HwndSource.FromHwnd(windowHandle);
        windowSource?.AddHook(WindowMessageHook);
        ApplyHotkeySetting(LoadSettingsHub().GetValueOrDefault("behavior.hotkeys", "Отключены"));
    }

    private void ApplyHotkeySetting(string setting)
    {
        if (windowHandle == IntPtr.Zero)
            return;

        if (hotkeyRegistered)
        {
            UnregisterHotKey(windowHandle, GlobalHotkeyId);
            hotkeyRegistered = false;
        }

        if (setting != "Настроить")
            return;

        var virtualKey = (uint)System.Windows.Input.KeyInterop.VirtualKeyFromKey(System.Windows.Input.Key.M);
        hotkeyRegistered = RegisterHotKey(windowHandle, GlobalHotkeyId,
            ModControl | ModAlt, virtualKey);
        if (!hotkeyRegistered)
        {
            MessageBox.Show(this,
                "Не удалось зарегистрировать Ctrl+Alt+M. Возможно, комбинация уже используется.",
                "Windows System Monitor", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private IntPtr WindowMessageHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmHotkey && wParam.ToInt32() == GlobalHotkeyId)
        {
            ToggleVisibility();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void ApplyHoverBehavior(bool hovered)
    {
        var behavior = LoadSettingsHub().GetValueOrDefault("behavior.hover", "Без изменений");
        Opacity = behavior == "Снижать прозрачность" && hovered ? 0.72 : 1;
    }

    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode != Microsoft.Win32.PowerModes.Resume)
            return;
        var settings = LoadSettingsHub();
        if (settings.TryGetValue("behavior.wake", out var wakeValue) &&
            bool.TryParse(wakeValue, out var wakeEnabled) && !wakeEnabled)
            return;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            telemetry?.Resume();
            telemetryPausedForFullscreen = false;
            UpdateFullscreenBehavior();
        }));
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

        // Respect the selected performance budget outside fullscreen too.
        // ReadPollingInterval resolves economy/balanced/high-frequency/custom modes.
        var normalInterval = ReadPollingInterval(settings);
        var slowForGames = fullscreen &&
            (!settings.TryGetValue("behavior.games", out var gamesValue) ||
             !bool.TryParse(gamesValue, out var gamesEnabled) || gamesEnabled);
        telemetry.SetInterval(TimeSpan.FromMilliseconds(
            slowForGames ? Math.Max(normalInterval, 5000) : normalInterval));
    }

    private void ApplyPlacementSettings()
    {
        // Placement controls always apply to the explicitly selected display.
        // Using Screen.FromHandle here silently ignored display.target whenever
        // the widget was still sitting on a different monitor.
        var screen = ResolveTargetScreen();
        if (screen is null)
            return;

        SaveCurrentDisplayProfileIfEnabled();
        ApplyDefaultPlacement(screen);
        ScheduleBoundsSave();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (freePlacementEnabled && !dragLocked && e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        boundsSaveTimer.Stop();
        fullscreenWatcher.Stop();
        displayWatcher.Stop();
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        if (hotkeyRegistered && windowHandle != IntPtr.Zero)
            UnregisterHotKey(windowHandle, GlobalHotkeyId);
        windowSource?.RemoveHook(WindowMessageHook);
        SaveWindowBounds();
        WriteDiagnosticLog("INFO", "WebView2-прототип завершает работу.", force: true);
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
