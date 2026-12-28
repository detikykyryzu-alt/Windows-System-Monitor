using System.Collections.Generic;
using System.Linq;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;

namespace WindowsSystemMonitor.App;

public sealed class MetricRow(string id, string name, string category, string unit) : INotifyPropertyChanged
{
    private const int HistoryCapacity = 24;
    private string value = "—";
    private string state = "Источник данных ещё не подключён";
    private readonly Queue<double> history = new();

    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Category { get; } = category;
    public string Unit { get; } = unit;
    public string Value { get => value; private set => SetField(ref this.value, value); }
    public string State { get => state; private set => SetField(ref this.state, value); }
    public PointCollection TrendPoints { get; private set; } = [];

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Update(MetricSample sample)
    {
        Value = sample.Value;
        State = sample.State;

        if (double.TryParse(sample.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var numeric) ||
            double.TryParse(sample.Value, NumberStyles.Float, CultureInfo.CurrentCulture, out numeric))
        {
            if (double.IsFinite(numeric))
            {
                history.Enqueue(numeric);
                while (history.Count > HistoryCapacity)
                    history.Dequeue();
                RefreshTrend();
            }
        }
    }

    public void MarkUnavailable(string reason = "Датчик не обнаружен или временно недоступен")
    {
        Value = "—";
        State = reason;
        // Do not leave a misleading historical curve visible while the source is unavailable.
        history.Clear();
        TrendPoints = [];
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TrendPoints)));
    }

    private void RefreshTrend()
    {
        var values = history.ToArray();
        if (values.Length < 2)
            return;

        var min = values.Min();
        var max = values.Max();
        var range = Math.Max(max - min, 0.0001);
        var points = new PointCollection(values.Length);
        for (var i = 0; i < values.Length; i++)
        {
            var x = i * 100d / (values.Length - 1);
            var y = 17d - ((values[i] - min) / range * 14d);
            points.Add(new Point(x, y));
        }

        TrendPoints = points;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TrendPoints)));
    }

    private void SetField(ref string field, string newValue, [CallerMemberName] string? propertyName = null)
    {
        if (field == newValue) return;
        field = newValue;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
