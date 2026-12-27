namespace WindowsSystemMonitor.Core.Telemetry;

public sealed record SensorDescriptor(
    string Id,
    string DisplayName,
    SensorCategory Category,
    string Unit,
    int DefaultOrder);
