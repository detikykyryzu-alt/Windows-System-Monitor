namespace WindowsSystemMonitor.App;

public sealed class MetricRow(string id, string name, string category, string unit)
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Category { get; } = category;
    public string Unit { get; } = unit;
    public string State => "Источник данных ещё не подключён";
}
