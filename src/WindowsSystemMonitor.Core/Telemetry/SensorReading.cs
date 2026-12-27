namespace WindowsSystemMonitor.Core.Telemetry;

public sealed record SensorReading(
    string SensorId,
    double? Value,
    string Unit,
    DateTimeOffset Timestamp,
    SensorAvailability Availability,
    string? StatusMessage = null);
