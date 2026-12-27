using System.Collections.ObjectModel;
using System.Windows;
using WindowsSystemMonitor.Core.Telemetry;

namespace WindowsSystemMonitor.App;

public partial class MainWindow : Window
{
    public ObservableCollection<MetricRow> Metrics { get; } = [];

    public MainWindow()
    {
        InitializeComponent();

        foreach (var sensor in DefaultSensorCatalog.Create())
        {
            Metrics.Add(new MetricRow(
                sensor.DisplayName,
                GetCategoryName(sensor.Category),
                sensor.Unit));
        }

        DataContext = this;
    }

    private static string GetCategoryName(SensorCategory category) => category switch
    {
        SensorCategory.Cpu => "Процессор",
        SensorCategory.Gpu => "Видеокарта",
        SensorCategory.Memory => "Память",
        SensorCategory.Storage => "Накопители",
        SensorCategory.Network => "Сеть",
        SensorCategory.Cooling => "Вентиляторы",
        _ => "Другое"
    };
}
