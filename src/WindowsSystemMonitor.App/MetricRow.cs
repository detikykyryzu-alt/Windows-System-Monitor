using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace WindowsSystemMonitor.App;

public sealed class MetricRow(string id, string name, string category, string unit) : INotifyPropertyChanged
{
    private string value = "—";
    private string state = "Источник данных ещё не подключён";

    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Category { get; } = category;
    public string Unit { get; } = unit;
    public string Value { get => value; private set => SetField(ref this.value, value); }
    public string State { get => state; private set => SetField(ref this.state, value); }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Update(MetricSample sample)
    {
        Value = sample.Value;
        State = sample.State;
    }

    public void MarkUnavailable()
    {
        Value = "—";
        State = "Датчик не обнаружен или временно недоступен";
    }

    private void SetField(ref string field, string newValue, [CallerMemberName] string? propertyName = null)
    {
        if (field == newValue) return;
        field = newValue;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
