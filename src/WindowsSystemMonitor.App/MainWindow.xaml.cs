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
                sensor.Category.ToString(),
                sensor.Unit));
        }

        DataContext = this;
    }
}
