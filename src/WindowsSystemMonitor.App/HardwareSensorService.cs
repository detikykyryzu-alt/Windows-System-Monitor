using LibreHardwareMonitor.Hardware;

namespace WindowsSystemMonitor.App;

/// <summary>
/// Optional hardware telemetry adapter. A missing driver or unsupported sensor
/// never produces fabricated readings; unavailable metrics simply remain absent.
/// </summary>
public sealed class HardwareSensorService : IDisposable
{
    private readonly Computer computer;
    private bool opened;
    private readonly object sync = new();

    public string Status { get; private set; } = "Аппаратные датчики не инициализированы";

    public HardwareSensorService()
    {
        computer = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = true,
            IsMemoryEnabled = true,
            IsMotherboardEnabled = true,
            IsControllerEnabled = true,
            IsStorageEnabled = true,
            IsNetworkEnabled = false,
            IsBatteryEnabled = false,
            IsPsuEnabled = false
        };

        try
        {
            computer.Open();
            opened = true;
            Status = "LibreHardwareMonitor";
        }
        catch (Exception error)
        {
            Status = $"Аппаратный источник недоступен: {error.Message}";
        }
    }

    public IReadOnlyDictionary<string, MetricSample> ReadSamples()
    {
        lock (sync)
            return ReadSamplesCore();
    }

    private IReadOnlyDictionary<string, MetricSample> ReadSamplesCore()
    {
        if (!opened)
            return new Dictionary<string, MetricSample>();

        var samples = new Dictionary<string, MetricSample>(StringComparer.Ordinal);
        try
        {
            computer.Accept(new UpdateVisitor());
            var cpuTemperatures = new List<float>();
            var cpuClocks = new List<float>();
            var gpuTemperatures = new List<float>();
            var gpuLoads = new List<float>();
            var storageTemperatures = new List<float>();
            var fanSpeeds = new List<float>();
            var gpuMemoryGb = new List<float>();

            VisitHardware(computer.Hardware, hardware =>
            {
                var type = hardware.HardwareType.ToString();
                var isCpu = type.Equals("Cpu", StringComparison.OrdinalIgnoreCase);
                var isGpu = type.StartsWith("Gpu", StringComparison.OrdinalIgnoreCase);
                var isStorage = type.Equals("Storage", StringComparison.OrdinalIgnoreCase);

                foreach (var sensor in hardware.Sensors)
                {
                    if (sensor.Value is not float value || !float.IsFinite(value))
                        continue;

                    var sensorType = sensor.SensorType.ToString();
                    var sensorName = sensor.Name;

                    if (isCpu && sensorType == "Temperature")
                        cpuTemperatures.Add(value);
                    else if (isCpu && sensorType == "Clock")
                        cpuClocks.Add(value);
                    else if (isGpu && sensorType == "Temperature")
                        gpuTemperatures.Add(value);
                    else if (isGpu && sensorType == "Load" &&
                             (sensorName.Contains("core", StringComparison.OrdinalIgnoreCase) ||
                              sensorName.Contains("gpu", StringComparison.OrdinalIgnoreCase) ||
                              sensorName.Contains("D3D", StringComparison.OrdinalIgnoreCase)))
                        gpuLoads.Add(value);
                    else if (isGpu && sensorName.Contains("memory", StringComparison.OrdinalIgnoreCase) &&
                             (sensorType == "Data" || sensorType == "SmallData"))
                        gpuMemoryGb.Add(sensorType == "SmallData" ? value / 1024f : value);
                    else if (isStorage && sensorType == "Temperature")
                        storageTemperatures.Add(value);

                    if (sensorType == "Fan" && value > 0)
                        fanSpeeds.Add(value);
                }
            });

            AddMaximum(samples, "cpu.temperature", cpuTemperatures, "°C", "LibreHardwareMonitor");
            AddMaximum(samples, "cpu.frequency", cpuClocks, "МГц", "LibreHardwareMonitor");
            AddMaximum(samples, "gpu.temperature", gpuTemperatures, "°C", "LibreHardwareMonitor");
            AddMaximum(samples, "gpu.load", gpuLoads, "%", "LibreHardwareMonitor");
            AddMaximum(samples, "storage.temperature", storageTemperatures, "°C", "LibreHardwareMonitor");
            AddMaximum(samples, "cooling.fan-speed", fanSpeeds, "об/мин", "LibreHardwareMonitor");

            // LHM exposes GPU memory sensor values using its Data/SmallData
            // units. Keep the native numeric value only when a matching sensor
            // is present; the device-specific interpretation is validated later.
            AddMaximum(samples, "gpu.memory", gpuMemoryGb, "ГБ", "LibreHardwareMonitor");
        }
        catch (Exception error)
        {
            Status = $"Ошибка чтения аппаратных датчиков: {error.Message}";
        }

        return samples;
    }

    private static void VisitHardware(IEnumerable<IHardware> hardwareItems, Action<IHardware> visit)
    {
        foreach (var hardware in hardwareItems)
        {
            visit(hardware);
            VisitHardware(hardware.SubHardware, visit);
        }
    }

    private static void AddMaximum(
        IDictionary<string, MetricSample> samples,
        string id,
        IEnumerable<float> values,
        string unit,
        string source)
    {
        var available = values.Where(value => float.IsFinite(value)).ToArray();
        if (available.Length == 0)
            return;

        samples[id] = new MetricSample(available.Max().ToString("0.0"), unit, source);
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (!opened)
                return;

            try { computer.Close(); }
            catch { /* Shutdown must not prevent the application from closing. */ }
            opened = false;
        }
    }

    private sealed class UpdateVisitor : IVisitor
    {
        public void VisitComputer(IComputer computer) => computer.Traverse(this);

        public void VisitHardware(IHardware hardware)
        {
            hardware.Update();
            foreach (var subHardware in hardware.SubHardware)
                subHardware.Accept(this);
        }

        public void VisitSensor(ISensor sensor) { }
        public void VisitParameter(IParameter parameter) { }
    }
}