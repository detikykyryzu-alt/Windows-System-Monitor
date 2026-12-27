namespace WindowsSystemMonitor.Core.Telemetry;

public enum SensorAvailability
{
    Available,
    TemporarilyUnavailable,
    Unsupported,
    ProviderDisabled,
    ProviderError,
    Stale
}
