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
        new("memory.usage", "Загрузка памяти", SensorCategory.Memory, "%", 5),
        new("memory.used", "Память занята", SensorCategory.Memory, "ГБ", 6),
        new("memory.available", "Память доступна", SensorCategory.Memory, "ГБ", 7),
        new("cpu.frequency", "Частота CPU", SensorCategory.Cpu, "МГц", 8),
        new("storage.temperature", "Температура SSD", SensorCategory.Storage, "°C", 9),
        new("network.receive", "Приём сети", SensorCategory.Network, "Мбит/с", 10),
        new("network.send", "Передача сети", SensorCategory.Network, "Мбит/с", 11)
    ];
}
