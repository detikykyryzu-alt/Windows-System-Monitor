using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using WindowsSystemMonitor.Core.Telemetry;

namespace WindowsSystemMonitor.App;

public partial class MainWindow : Window
{
    private Point _dragStartPoint;
    private MetricRow? _dragCandidate;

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
        Loaded += (_, _) => ApplyAdaptiveBounds(initial: true);
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        Closed += (_, _) => SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
    }

    private void ApplyAdaptiveBounds(bool initial)
    {
        var workArea = SystemParameters.WorkArea;
        if (workArea.Width <= 0 || workArea.Height <= 0)
            return;

        if (initial)
        {
            Width = Math.Clamp(workArea.Width * 0.22, MinWidth, 390);
            Height = Math.Clamp(workArea.Height * 0.84, MinHeight, Math.Max(MinHeight, workArea.Height - 32));
            Left = Math.Max(workArea.Left + 8, workArea.Right - Width - 18);
            Top = Math.Max(workArea.Top + 8, workArea.Top + (workArea.Height - Height) / 2);
            return;
        }

        Width = Math.Min(Width, Math.Max(MinWidth, workArea.Width - 16));
        Height = Math.Min(Height, Math.Max(MinHeight, workArea.Height - 16));
        Left = Math.Clamp(Left, workArea.Left + 8, Math.Max(workArea.Left + 8, workArea.Right - Width - 8));
        Top = Math.Clamp(Top, workArea.Top + 8, Math.Max(workArea.Top + 8, workArea.Bottom - Height - 8));
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() => ApplyAdaptiveBounds(initial: false));
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        SettingsPanel.Visibility = SettingsPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void TransparencySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (WidgetSurface is null || TransparencyValue is null)
            return;

        var value = Math.Clamp(e.NewValue, 55, 100);
        WidgetSurface.Opacity = value / 100d;
        TransparencyValue.Text = $"{value:0}%";
    }

    private void Metrics_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(MetricsList);
        var container = ItemsControl.ContainerFromElement(MetricsList, e.OriginalSource as DependencyObject) as ContentPresenter;
        _dragCandidate = container?.Content as MetricRow;
    }

    private void Metrics_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragCandidate is null)
            return;

        var current = e.GetPosition(MetricsList);
        if (Math.Abs(current.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        var item = _dragCandidate;
        _dragCandidate = null;
        DragDrop.DoDragDrop(MetricsList, item, DragDropEffects.Move);
    }

    private void Metrics_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(typeof(MetricRow)) ||
            e.Data.GetData(typeof(MetricRow)) is not MetricRow source)
            return;

        var container = ItemsControl.ContainerFromElement(MetricsList, e.OriginalSource as DependencyObject) as ContentPresenter;
        if (container?.Content is not MetricRow target || ReferenceEquals(source, target))
            return;

        var oldIndex = Metrics.IndexOf(source);
        var newIndex = Metrics.IndexOf(target);
        if (oldIndex >= 0 && newIndex >= 0)
            Metrics.Move(oldIndex, newIndex);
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
