using WindowsSystemMonitor.Core.Telemetry;
using Xunit;

namespace WindowsSystemMonitor.Core.Tests;

public sealed class DefaultSensorCatalogTests
{
    [Fact]
    public void Create_ReturnsTenApprovedMetricsInDefaultOrder()
    {
        var catalog = DefaultSensorCatalog.Create();

        Assert.Equal(10, catalog.Count);
        Assert.Equal(
        new[]
        {
            "cpu.temperature",
            "cpu.load",
            "gpu.temperature",
            "gpu.load",
            "gpu.memory",
            "memory.usage",
            "cpu.frequency",
            "storage.temperature",
            "network.throughput",
            "cooling.fan-speed"
        }, catalog.OrderBy(sensor => sensor.DefaultOrder).Select(sensor => sensor.Id));
    }

    [Fact]
    public void Create_ReturnsUniqueNonEmptyIdsAndDisplayNames()
    {
        var catalog = DefaultSensorCatalog.Create();

        Assert.All(catalog, sensor =>
        {
            Assert.False(string.IsNullOrWhiteSpace(sensor.Id));
            Assert.False(string.IsNullOrWhiteSpace(sensor.DisplayName));
            Assert.False(string.IsNullOrWhiteSpace(sensor.Unit));
        });
        Assert.Equal(catalog.Count, catalog.Select(sensor => sensor.Id).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void SensorAvailability_ContainsExplicitFailureAndStaleStates()
    {
        Assert.Contains(SensorAvailability.Unsupported, Enum.GetValues<SensorAvailability>());
        Assert.Contains(SensorAvailability.ProviderError, Enum.GetValues<SensorAvailability>());
        Assert.Contains(SensorAvailability.Stale, Enum.GetValues<SensorAvailability>());
    }
}
