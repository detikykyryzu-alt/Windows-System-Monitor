using System.Security.Cryptography;
using System.Text;
using LibreHardwareMonitor.Hardware;

namespace WindowsSystemMonitor.App;

/// <summary>
/// Enumerates every sensor exposed by LibreHardwareMonitor. No values are
/// synthesized; sensors without a current reading remain in the catalog.
/// </summary>
public sealed class HardwareSensorService : IDisposable
{
    private readonly Computer computer;
    private readonly object sync = new();
    private bool opened;
    private List<HardwareSensorDescriptor> sensorCatalog = [];

    public string Status { get; private set; } = "Аппаратные датчики не инициализированы";

    public IReadOnlyList<HardwareSensorDescriptor> SensorCatalog
    {
        get { lock (sync) return sensorCatalog.ToArray(); }
    }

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
            IsNetworkEnabled = true,
            IsBatteryEnabled = true,
            IsPsuEnabled = true,
            IsPowerMonitorEnabled = true
        };

        try
        {
            computer.Open();
            opened = true;
            Status = "LibreHardwareMonitor: подключён";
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
        var discovered = new Dictionary<string, HardwareSensorDescriptor>(StringComparer.Ordinal);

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
                var hardwareType = hardware.HardwareType.ToString();
                var category = GetCategory(hardwareType);
                var isCpu = hardwareType.Equals("Cpu", StringComparison.OrdinalIgnoreCase);
                var isGpu = hardwareType.StartsWith("Gpu", StringComparison.OrdinalIgnoreCase);
                var isStorage = hardwareType.Equals("Storage", StringComparison.OrdinalIgnoreCase);

                foreach (var sensor in hardware.Sensors)
                {
                    var sensorType = sensor.SensorType.ToString();
                    var id = CreateStableId(hardware.Identifier.ToString(), sensor.Identifier.ToString());
                    var descriptor = new HardwareSensorDescriptor(
                        id,
                        $"{hardware.Name} • {sensor.Name}",
                        hardware.Name,
                        category,
                        GetUnit(sensorType),
                        sensorType);
                    discovered[id] = descriptor;

                    if (sensor.Value is not float value || !float.IsFinite(value))
                        continue;

                    samples[id] = new MetricSample(
                        value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
                        descriptor.Unit,
                        $"{hardware.Name} • {sensorType}");

                    if (isCpu && sensorType == "Temperature" &&
                        !sensor.Name.Contains("Distance to TjMax", StringComparison.OrdinalIgnoreCase) &&
                        !sensor.Name.Contains("TjMax Distance", StringComparison.OrdinalIgnoreCase))
                        cpuTemperatures.Add(value);
                    else if (isCpu && sensorType == "Clock")
                        cpuClocks.Add(value);
                    else if (isGpu && sensorType == "Temperature")
                        gpuTemperatures.Add(value);
                    else if (isGpu && sensorType == "Load" &&
                             (sensor.Name.Contains("core", StringComparison.OrdinalIgnoreCase) ||
                              sensor.Name.Contains("gpu", StringComparison.OrdinalIgnoreCase) ||
                              sensor.Name.Contains("D3D", StringComparison.OrdinalIgnoreCase)))
                        gpuLoads.Add(value);
                    else if (isGpu && sensor.Name.Contains("memory", StringComparison.OrdinalIgnoreCase) &&
                             sensor.Name.Contains("used", StringComparison.OrdinalIgnoreCase) &&
                             !sensor.Name.Contains("free", StringComparison.OrdinalIgnoreCase) &&
                             !sensor.Name.Contains("total", StringComparison.OrdinalIgnoreCase) &&
                             (sensorType == "Data" || sensorType == "SmallData"))
                        gpuMemoryGb.Add(sensorType == "SmallData" ? value / 1024f : value);

                    if (isStorage && sensorType == "Temperature" &&
                        !sensor.Name.Contains("warning", StringComparison.OrdinalIgnoreCase) &&
                        !sensor.Name.Contains("critical", StringComparison.OrdinalIgnoreCase) &&
                        !sensor.Name.Contains("threshold", StringComparison.OrdinalIgnoreCase))
                        storageTemperatures.Add(value);
                    if (sensorType == "Fan" && value > 0)
                        fanSpeeds.Add(value);
                }
            });

            sensorCatalog = discovered.Values
                .OrderBy(sensor => sensor.Category, StringComparer.CurrentCulture)
                .ThenBy(sensor => sensor.HardwareName, StringComparer.CurrentCulture)
                .ThenBy(sensor => sensor.DisplayName, StringComparer.CurrentCulture)
                .ToList();

            AddMaximum(samples, "cpu.temperature", cpuTemperatures, "°C", "LibreHardwareMonitor");
            AddMaximum(samples, "cpu.frequency", cpuClocks, "МГц", "LibreHardwareMonitor");
            AddMaximum(samples, "gpu.temperature", gpuTemperatures, "°C", "LibreHardwareMonitor");
            AddMaximum(samples, "gpu.load", gpuLoads, "%", "LibreHardwareMonitor");
            AddMaximum(samples, "storage.temperature", storageTemperatures, "°C", "LibreHardwareMonitor");
            AddMaximum(samples, "cooling.fan-speed", fanSpeeds, "об/мин", "LibreHardwareMonitor");
            AddMaximum(samples, "gpu.memory", gpuMemoryGb, "ГБ", "LibreHardwareMonitor");
            Status = $"LibreHardwareMonitor: обнаружено датчиков — {sensorCatalog.Count}";
        }
        catch (Exception error)
        {
            Status = $"Ошибка чтения аппаратных датчиков: {error.Message}";
        }

        return samples;
    }

    private static string CreateStableId(string hardwareId, string sensorId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{hardwareId}/{sensorId}"));
        return "lhm." + Convert.ToHexString(hash.AsSpan(0, 12)).ToLowerInvariant();
    }

    private static string GetCategory(string hardwareType) => hardwareType.ToLowerInvariant() switch
    {
        "cpu" => "Процессор",
        var value when value.StartsWith("gpu", StringComparison.Ordinal) => "Видеокарта",
        "memory" => "Память",
        "storage" => "Накопитель",
        "motherboard" => "Материнская плата",
        "controller" => "Контроллер",
        "network" => "Сеть",
        "battery" => "Батарея",
        "psu" => "Блок питания",
        "powermonitor" => "Монитор питания",
        _ => "Оборудование"
    };

    private static string GetUnit(string sensorType) => sensorType switch
    {
        "Voltage" => "В",
        "Current" => "А",
        "Power" => "Вт",
        "Clock" => "МГц",
        "Frequency" => "Гц",
        "Temperature" => "°C",
        "Load" or "Control" or "Level" or "Humidity" => "%",
        "Fan" => "об/мин",
        "Flow" => "л/ч",
        "Factor" => "×",
        "Data" => "ГБ",
        "SmallData" => "МБ",
        "Throughput" => "Б/с",
        "TimeSpan" => "с",
        "Timing" => "нс",
        "Energy" => "мВт·ч",
        "Noise" => "дБА",
        "Conductivity" => "мкСм/см",
        _ => ""
    };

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
        if (available.Length > 0)
            samples[id] = new MetricSample(available.Max().ToString("0.0"), unit, source);
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (!opened)
                return;
            try { computer.Close(); }
            catch (Exception error) { Status = $"Ошибка закрытия аппаратного источника: {error.Message}"; }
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
