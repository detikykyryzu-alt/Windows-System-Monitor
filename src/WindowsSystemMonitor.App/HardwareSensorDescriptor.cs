namespace WindowsSystemMonitor.App;

public sealed record HardwareSensorDescriptor(
    string Id,
    string DisplayName,
    string HardwareName,
    string Category,
    string Unit,
    string SensorType);
