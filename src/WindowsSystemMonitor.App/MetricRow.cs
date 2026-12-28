using System.Collections.Generic;
using System.Linq;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;

namespace WindowsSystemMonitor.App;

public sealed class MetricRow(string id, string name, string category, string unit) : INotifyPropertyChanged
{
    private TimeSpan historyPeriod = TimeSpan.FromSeconds(60);
    private TimeSpan sampleInterval = TimeSpan.FromSeconds(1);
    private DateTimeOffset? lastGraphSample;
    private bool isAvailable;
    private bool showUnavailable = true;
    private readonly string baseUnit = unit;
    private string unitValue = unit;
    private string temperatureUnit = "Авто";
    private MetricSample? lastSample;
    private string value = "—";
    private string state = "Источник данных ещё не подключён";
    private readonly Queue<(DateTimeOffset Timestamp, double Value)> history = new();

    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Category { get; } = category;
    public string Unit { get => unitValue; private set => SetField(ref unitValue, value); }
    public string Value { get => value; private set => SetField(ref this.value, value); }
    public string State { get => state; private set => SetField(ref this.state, value); }
    public Visibility CardVisibility => isAvailable || showUnavailable ? Visibility.Visible : Visibility.Collapsed;
    public PointCollection TrendPoints { get; private set; } = [];
    public Visibility ValueVisibility { get; private set; } = Visibility.Visible;
    public Visibility TrendVisibility { get; private set; } = Visibility.Visible;

    public void SetDisplayFormat(string format)
    {
        var showValue = format != "График";
        var showTrend = format != "Число";
        var valueVisibility = showValue ? Visibility.Visible : Visibility.Collapsed;
        var trendVisibility = showTrend ? Visibility.Visible : Visibility.Collapsed;
        if (ValueVisibility == valueVisibility && TrendVisibility == trendVisibility) return;
        ValueVisibility = valueVisibility;
        TrendVisibility = trendVisibility;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ValueVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TrendVisibility)));
    }

    public string IconGlyph => Id switch
    {
        "cpu.temperature" => "▦", "cpu.load" => "◉",
        "gpu.temperature" => "▣", "gpu.load" => "◉",
        "gpu.memory" => "▤", "memory.usage" => "▥",
        "cpu.frequency" => "∿", "storage.temperature" => "▱",
        "network.throughput" => "⌁", "cooling.fan-speed" => "✣",
        _ => "◈"
    };

    public Brush IconBrush => MetricAccent;
    public Brush TrendBrush => MetricAccent;
    private Brush MetricAccent => Id switch
    {
        "gpu.temperature" or "gpu.load" or "gpu.memory" => new SolidColorBrush(Color.FromRgb(166, 139, 218)),
        "storage.temperature" or "cooling.fan-speed" => new SolidColorBrush(Color.FromRgb(112, 190, 164)),
        "memory.usage" => new SolidColorBrush(Color.FromRgb(112, 174, 207)),
        "network.throughput" => new SolidColorBrush(Color.FromRgb(145, 139, 210)),
        _ => new SolidColorBrush(Color.FromRgb(105, 174, 218))
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    public void SetShowUnavailable(bool show)
    {
        if (showUnavailable == show) return;
        showUnavailable = show;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardVisibility)));
    }

    public void SetTemperatureUnit(string unit)
    {
        var normalized = unit is "Цельсий" or "Фаренгейт" or "Кельвин" ? unit : "Авто";
        if (temperatureUnit == normalized) return;
        temperatureUnit = normalized;
        history.Clear();
        lastGraphSample = null;
        if (lastSample is not null)
            Update(lastSample);
        else
            Unit = baseUnit;
    }

    public void SetHistoryConfiguration(TimeSpan period, TimeSpan interval)
    {
        historyPeriod = TimeSpan.FromSeconds(Math.Clamp(period.TotalSeconds, 10, 3600));
        sampleInterval = TimeSpan.FromMilliseconds(Math.Clamp(interval.TotalMilliseconds, 250, 10000));
        TrimHistory(DateTimeOffset.UtcNow);
        RefreshTrend();
    }

    public void Update(MetricSample sample)
    {
        lastSample = sample;
        isAvailable = true;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardVisibility)));
        State = sample.State;

        var displayValue = sample.Value;
        var displayUnit = sample.Unit;
        if (sample.Unit == "°C" &&
            double.TryParse(sample.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var celsius))
        {
            switch (temperatureUnit)
            {
                case "Фаренгейт":
                    displayValue = (celsius * 9d / 5d + 32d).ToString("0.##", CultureInfo.InvariantCulture);
                    displayUnit = "°F";
                    break;
                case "Кельвин":
                    displayValue = (celsius + 273.15d).ToString("0.##", CultureInfo.InvariantCulture);
                    displayUnit = "K";
                    break;
                case "Цельсий":
                    displayUnit = "°C";
                    break;
            }
        }
        Unit = displayUnit;
        Value = displayValue;

        if (double.TryParse(displayValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var numeric) ||
            double.TryParse(displayValue, NumberStyles.Float, CultureInfo.CurrentCulture, out numeric))
        {
            if (double.IsFinite(numeric))
            {
                var now = DateTimeOffset.UtcNow;
                if (lastGraphSample is not null && now - lastGraphSample.Value < sampleInterval)
                    return;

                lastGraphSample = now;
                history.Enqueue((now, numeric));
                TrimHistory(now);
                RefreshTrend();
            }
        }
    }

    private void TrimHistory(DateTimeOffset now)
    {
        var cutoff = now - historyPeriod;
        while (history.Count > 0 && history.Peek().Timestamp < cutoff)
            history.Dequeue();
    }

    public void MarkUnavailable(string reason = "Датчик не обнаружен или временно недоступен")
    {
        isAvailable = false;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardVisibility)));
        lastSample = null;
        Unit = baseUnit;
        Value = "—";
        State = reason;
        history.Clear();
        lastGraphSample = null;
        TrendPoints = [];
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TrendPoints)));
    }

    private void RefreshTrend()
    {
        var values = history.Select(point => point.Value).ToArray();
        if (values.Length < 2)
        {
            TrendPoints = [];
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TrendPoints)));
            return;
        }
        var min = values.Min();
        var max = values.Max();
        var range = Math.Max(max - min, 0.0001);
        var points = new PointCollection(values.Length);
        for (var i = 0; i < values.Length; i++)
        {
            var x = i * 100d / (values.Length - 1);
            var y = 24d - ((values[i] - min) / range * 20d);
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