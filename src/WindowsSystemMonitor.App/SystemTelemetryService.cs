using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace WindowsSystemMonitor.App;

public sealed record MetricSample(string Value, string Unit, string State)
{
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class SystemTelemetryService : IDisposable
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private HardwareSensorService? hardware;
    private readonly object hardwareGate = new();
    private ulong previousIdle;
    private ulong previousKernel;
    private ulong previousUser;
    private long previousReceivedBytes;
    private long previousSentBytes;
    private DateTime previousNetworkSample;
    private bool hasCpuBaseline;
    private bool hasNetworkBaseline;
    private volatile bool hardwareEnabled = true;

    public IReadOnlyList<HardwareSensorDescriptor> SensorCatalog
    {
        get
        {
            lock (hardwareGate)
                return hardware?.SensorCatalog ?? Array.Empty<HardwareSensorDescriptor>();
        }
    }
    public string? LastError { get; private set; }
    public string HardwareProviderStatus => hardware?.Status ?? "LibreHardwareMonitor: ещё не инициализирован";

    public Task<IReadOnlyList<HardwareSensorDescriptor>> RefreshSensorCatalogAsync()
    {
        return Task.Run<IReadOnlyList<HardwareSensorDescriptor>>(() =>
        {
            lock (hardwareGate)
            {
                if (disposed)
                    return Array.Empty<HardwareSensorDescriptor>();
                var source = hardware ??= new HardwareSensorService();
                _ = source.ReadSamples();
                return source.SensorCatalog;
            }
        });
    }

    public event Action<IReadOnlyDictionary<string, MetricSample>>? SamplesUpdated;
    public event Action<string>? ErrorOccurred;

    public SystemTelemetryService()
    {
        timer.Tick += async (_, _) => await PollAsync();
    }

    public void SetInterval(TimeSpan interval)
    {
        var next = TimeSpan.FromMilliseconds(Math.Clamp(interval.TotalMilliseconds, 250, 10000));
        // Avoid restarting DispatcherTimer when the effective interval is unchanged.
        if (timer.Interval != next)
            timer.Interval = next;
    }

    /// <summary>
    /// Enables or disables hardware polling. Windows API counters (CPU load,
    /// memory and network) remain active regardless of this preference.
    /// </summary>
    public void SetHardwareEnabled(bool enabled)
    {
        hardwareEnabled = enabled;
    }

    public void Start()
    {
        timer.Start();
        _ = PollAsync();
    }

    public void Pause()
    {
        timer.Stop();
    }

    public void Resume()
    {
        if (disposed)
            return;
        timer.Start();
        _ = PollAsync();
    }

    public void Dispose()
    {
        disposed = true;
        timer.Stop();
        lock (hardwareGate)
        {
            hardware?.Dispose();
            hardware = null;
        }
    }

    private int polling;
    private volatile bool disposed;

    private async Task PollAsync()
    {
        if (Interlocked.Exchange(ref polling, 1) != 0)
            return;

        try
        {
            // Sensor drivers can block while probing hardware. Keep all polling
            // off the WPF dispatcher so dragging/resizing remains responsive.
            var samples = await Task.Run(() =>
            {
                var current = new Dictionary<string, MetricSample>(StringComparer.Ordinal);
                AddCpuLoad(current);
                AddMemory(current);
                AddNetwork(current);

                if (hardwareEnabled)
                {
                    foreach (var sample in ReadHardwareSamples())
                        current[sample.Key] = sample.Value;
                }

                return current;
            });

            LastError = null;
            if (!disposed)
                SamplesUpdated?.Invoke(samples);
        }
        catch (Exception error)
        {
            // A failed sensor/provider cycle must never escape the async timer callback.
            LastError = $"Ошибка опроса телеметрии: {error.Message}";
            ErrorOccurred?.Invoke(LastError);
        }
        finally
        {
            Interlocked.Exchange(ref polling, 0);
        }
    }

    private IReadOnlyDictionary<string, MetricSample> ReadHardwareSamples()
    {
        lock (hardwareGate)
        {
            if (disposed)
                return new Dictionary<string, MetricSample>(StringComparer.Ordinal);
            hardware ??= new HardwareSensorService();
            return hardware.ReadSamples();
        }
    }

    private void AddCpuLoad(Dictionary<string, MetricSample> samples)
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
            return;

        var idleNow = idle.ToUInt64();
        var kernelNow = kernel.ToUInt64();
        var userNow = user.ToUInt64();

        if (hasCpuBaseline)
        {
            var idleDelta = idleNow - previousIdle;
            var totalDelta = (kernelNow - previousKernel) + (userNow - previousUser);
            var busyDelta = totalDelta > idleDelta ? totalDelta - idleDelta : 0;
            var percent = totalDelta == 0 ? 0 : Math.Clamp(busyDelta * 100d / totalDelta, 0, 100);
            samples["cpu.load"] = new MetricSample(percent.ToString("0.0"), "%", "Windows API");
        }

        previousIdle = idleNow;
        previousKernel = kernelNow;
        previousUser = userNow;
        hasCpuBaseline = true;
    }

    private static void AddMemory(Dictionary<string, MetricSample> samples)
    {
        var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref status))
            return;

        var totalBytes = status.ullTotalPhys;
        var availableBytes = status.ullAvailPhys;
        var usedBytes = totalBytes >= availableBytes ? totalBytes - availableBytes : 0;
        samples["memory.usage"] = new MetricSample(status.dwMemoryLoad.ToString(), "%", "Windows API");
        samples["memory.used"] = new MetricSample(ToGigabytes(usedBytes), "ГБ", "Windows API");
        samples["memory.available"] = new MetricSample(ToGigabytes(availableBytes), "ГБ", "Windows API");
    }

    private void AddNetwork(Dictionary<string, MetricSample> samples)
    {
        long receivedBytes;
        long sentBytes;
        try
        {
            var interfaces = NetworkInterface.GetAllNetworkInterfaces()
                .Where(network => network.OperationalStatus == OperationalStatus.Up &&
                                  (network.NetworkInterfaceType is NetworkInterfaceType.Ethernet
                                      or NetworkInterfaceType.FastEthernetT
                                      or NetworkInterfaceType.GigabitEthernet
                                      or NetworkInterfaceType.Wireless80211) &&
                                  !IsVirtualOrTunnelAdapter(network))
                .Select(network => network.GetIPv4Statistics())
                .ToArray();
            receivedBytes = interfaces.Sum(statistics => (long)statistics.BytesReceived);
            sentBytes = interfaces.Sum(statistics => (long)statistics.BytesSent);
        }
        catch (NetworkInformationException)
        {
            return;
        }

        var now = DateTime.UtcNow;
        if (hasNetworkBaseline)
        {
            var elapsed = (now - previousNetworkSample).TotalSeconds;
            if (elapsed > 0)
            {
                var receivedRate = Math.Max(0, receivedBytes - previousReceivedBytes) * 8d / elapsed / 1_000_000d;
                var sentRate = Math.Max(0, sentBytes - previousSentBytes) * 8d / elapsed / 1_000_000d;
                samples["network.receive"] = new MetricSample(receivedRate.ToString("0.00"), "Мбит/с", "Windows Network API");
                samples["network.send"] = new MetricSample(sentRate.ToString("0.00"), "Мбит/с", "Windows Network API");
            }
        }

        previousReceivedBytes = receivedBytes;
        previousSentBytes = sentBytes;
        previousNetworkSample = now;
        hasNetworkBaseline = true;
    }

    private static string ToGigabytes(ulong bytes) =>
        (bytes / 1024d / 1024d / 1024d).ToString("0.0");

    private static bool IsVirtualOrTunnelAdapter(NetworkInterface network)
    {
        var identity = $"{network.Name} {network.Description}";
        string[] excluded =
        [
            "virtual", "vmware", "hyper-v", "virtualbox", "vpn", "tap", "tun",
            "wsl", "docker", "loopback", "wireguard", "tailscale", "zerotier"
        ];
        return excluded.Any(term => identity.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out NativeFileTime idleTime, out NativeFileTime kernelTime, out NativeFileTime userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileTime
    {
        public uint Low;
        public uint High;
        public readonly ulong ToUInt64() => ((ulong)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }
}