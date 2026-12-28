using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace WindowsSystemMonitor.App;

/// <summary>Returns the work area of the monitor currently containing the WPF window.</summary>
internal static class MonitorWorkArea
{
    private const uint MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);


    public static bool IsForegroundFullscreen(Window window)
    {
        var foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero || foreground == new WindowInteropHelper(window).Handle)
            return false;

        var monitor = MonitorFromWindow(foreground, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info) ||
            !GetWindowRect(foreground, out var bounds))
            return false;

        const int tolerance = 2;
        return Math.Abs(bounds.Left - info.Monitor.Left) <= tolerance &&
               Math.Abs(bounds.Top - info.Monitor.Top) <= tolerance &&
               Math.Abs(bounds.Right - info.Monitor.Right) <= tolerance &&
               Math.Abs(bounds.Bottom - info.Monitor.Bottom) <= tolerance;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    public static Rect GetFor(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
                return SystemParameters.WorkArea;

            var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
                return SystemParameters.WorkArea;

            // Convert physical work-area coordinates to WPF DIPs using the
            // current monitor's DPI and the window's actual screen origin.
            var screenOrigin = window.PointToScreen(new Point(0, 0));
            var dpi = VisualTreeHelper.GetDpi(window);
            var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1;
            var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1;

            var left = window.Left + (info.Work.Left - screenOrigin.X) / scaleX;
            var top = window.Top + (info.Work.Top - screenOrigin.Y) / scaleY;
            var width = (info.Work.Right - info.Work.Left) / scaleX;
            var height = (info.Work.Bottom - info.Work.Top) / scaleY;
            return new Rect(left, top, width, height);
        }
        catch (InvalidOperationException)
        {
            return SystemParameters.WorkArea;
        }
        catch (ExternalException)
        {
            return SystemParameters.WorkArea;
        }
    }
}
