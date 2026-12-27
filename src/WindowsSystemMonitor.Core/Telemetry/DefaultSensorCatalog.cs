namespace WindowsSystemMonitor.Core.Telemetry;

public static class DefaultSensorCatalog
{
    public static IReadOnlyList<SensorDescriptor> Create() =>
    [
        new("cpu.temperature", "Температура CPU", SensorCategory.Cpu, "°C", 0),
        new("cpu.load", "Загрузка CPU", SensorCategory.Cpu, "%", 1),
        new("gpu.temperature", "Температура GPU", SensorCategory.Gpu, "°C", 2),
        new("gpu.load", "Загрузка GPU", SensorCategory.Gpu, "%", 3),
        new("gpu.memory", "VRAM", SensorCategory.Gpu, "ГБ", 4),
        new("memory.usage", "Оперативная память", SensorCategory.Memory, "%", 5),
        new("cpu.frequency", "Частота CPU", SensorCategory.Cpu, "МГц", 6),
        new("storage.temperature", "Температура SSD", SensorCategory.Storage, "°C", 7),
        new("network.throughput", "Скорость интернета", SensorCategory.Network, "Мбит/с", 8),
        new("cooling.fan-speed", "Обороты вентиляторов", SensorCategory.Cooling, "об/мин", 9)
    ];
}
