using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WindowsSystemMonitor.App;

/// <summary>Interactive list of every sensor discovered by LibreHardwareMonitor.</summary>
public sealed class SensorCatalogWindow : Window
{
    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "WindowsSystemMonitor", "settings-hub.json");

    private readonly Action<string, string>? changed;
    private readonly Dictionary<string, string> settings;
    private readonly StackPanel rows = new() { Margin = new Thickness(14) };
    private readonly TextBlock count = new() { Margin = new Thickness(14, 8, 14, 4), Foreground = Brushes.LightGray };
    private readonly IReadOnlyList<HardwareSensorDescriptor> sensors;
    private string selectedCategory = "Все категории";
    private string searchQuery = "";

    public SensorCatalogWindow(
        IReadOnlyList<HardwareSensorDescriptor> discoveredSensors,
        Action<string, string>? onChanged = null)
    {
        sensors = discoveredSensors;
        changed = onChanged;
        settings = LoadSettings();

        Title = "Полный каталог датчиков";
        Width = 850;
        Height = 720;
        MinWidth = 620;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(16, 19, 27));
        Foreground = Brushes.White;

        var root = new DockPanel();
        var header = new StackPanel { Margin = new Thickness(16, 14, 16, 8) };
        header.Children.Add(new TextBlock
        {
            Text = "Все обнаруженные датчики",
            FontSize = 22,
            FontWeight = FontWeights.SemiBold
        });
        header.Children.Add(new TextBlock
        {
            Text = "Отметьте показатели, которые нужно добавить на ленту. Список формируется из реальных датчиков оборудования.",
            Foreground = Brushes.LightGray,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 5, 0, 10)
        });
        var filters = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        var search = new TextBox { Height = 34, Width = 360, Padding = new Thickness(8),
            ToolTip = "Поиск по датчику, устройству или категории" };
        if (!settings.TryGetValue("sensors.search", out var searchEnabledValue) ||
            !bool.TryParse(searchEnabledValue, out var searchEnabled) || searchEnabled)
        {
            search.TextChanged += (_, _) =>
            {
                searchQuery = search.Text;
                Filter();
            };
            filters.Children.Add(search);
        }

        if (!settings.TryGetValue("sensors.categories", out var categoriesEnabledValue) ||
            !bool.TryParse(categoriesEnabledValue, out var categoriesEnabled) || categoriesEnabled)
        {
            var categoryPicker = new ComboBox
            {
                Height = 34,
                MinWidth = 190,
                Margin = new Thickness(8, 0, 0, 0),
                Padding = new Thickness(6),
                ItemsSource = new[] { "Все категории" }.Concat(sensors.Select(sensor => sensor.Category)
                    .Distinct(StringComparer.CurrentCulture).OrderBy(category => category, StringComparer.CurrentCulture)),
                SelectedIndex = 0
            };
            categoryPicker.SelectionChanged += (_, _) =>
            {
                selectedCategory = categoryPicker.SelectedItem as string ?? "Все категории";
                Filter();
            };
            filters.Children.Add(categoryPicker);
        }

        if (filters.Children.Count > 0)
            header.Children.Add(filters);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var footer = new DockPanel { Margin = new Thickness(14) };
        var close = new Button { Content = "Готово", Width = 100, Padding = new Thickness(8, 6, 8, 6) };
        close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Right);
        footer.Children.Add(close);
        footer.Children.Add(count);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = rows };
        root.Children.Add(scroll);
        Content = root;

        BuildRows();
    }

    private void BuildRows()
    {
        rows.Children.Clear();
        var categories = sensors.GroupBy(sensor => sensor.Category).OrderBy(group => group.Key, StringComparer.CurrentCulture);
        foreach (var category in categories)
        {
            rows.Children.Add(new TextBlock
            {
                Text = $"{category.Key} ({category.Count()})",
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(153, 177, 225)),
                Margin = new Thickness(2, 12, 2, 7),
                Tag = category.Key
            });

            foreach (var sensor in category.OrderBy(item => item.HardwareName).ThenBy(item => item.DisplayName))
            {
                settings.TryGetValue($"sensors.visible.{sensor.Id}", out var saved);
                var check = new CheckBox
                {
                    IsChecked = bool.TryParse(saved, out var enabled) && enabled,
                    Content = new StackPanel
                    {
                        Children =
                        {
                            new TextBlock { Text = sensor.DisplayName, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap },
                            new TextBlock { Text = $"{sensor.HardwareName} • {sensor.SensorType} • {sensor.Unit}", Foreground = Brushes.LightGray, FontSize = 11 }
                        }
                    },
                    Margin = new Thickness(5, 5, 5, 5),
                    Tag = sensor
                };
                check.Checked += (_, _) => SetVisibility(sensor.Id, true);
                check.Unchecked += (_, _) => SetVisibility(sensor.Id, false);
                rows.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(25, 31, 45)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(48, 59, 80)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(10),
                    Margin = new Thickness(0, 0, 0, 5),
                    Child = check,
                    Tag = sensor
                });
            }
        }

        var enabledCount = sensors.Count(sensor =>
            settings.TryGetValue($"sensors.visible.{sensor.Id}", out var value) &&
            bool.TryParse(value, out var enabled) && enabled);
        count.Text = $"Обнаружено: {sensors.Count} • Добавлено в ленту: {enabledCount}";
        Filter();
    }

    private void SetVisibility(string id, bool visible)
    {
        var key = $"sensors.visible.{id}";
        try
        {
            // Merge current settings to preserve changes made by the settings hub.
            var latest = LoadSettings();
            settings.Clear();
            foreach (var pair in latest)
                settings[pair.Key] = pair.Value;
            settings[key] = visible ? "true" : "false";
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            var temporaryPath = SettingsPath + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporaryPath, SettingsPath, true);
            changed?.Invoke(key, visible ? "true" : "false");
            var enabledCount = sensors.Count(sensor =>
                settings.TryGetValue($"sensors.visible.{sensor.Id}", out var value) &&
                bool.TryParse(value, out var enabled) && enabled);
            count.Text = $"Обнаружено: {sensors.Count} • Добавлено в ленту: {enabledCount}";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"Не удалось сохранить выбор датчиков: {error.Message}",
                "Каталог датчиков", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Filter()
    {
        var term = searchQuery.Trim();
        foreach (var card in rows.Children.OfType<Border>())
        {
            var sensor = card.Tag as HardwareSensorDescriptor;
            if (sensor is null)
                continue;

            var matchesCategory = selectedCategory == "Все категории" ||
                string.Equals(sensor.Category, selectedCategory, StringComparison.CurrentCulture);
            var searchable = $"{sensor.DisplayName} {sensor.HardwareName} {sensor.Category} {sensor.SensorType}";
            var matchesSearch = string.IsNullOrWhiteSpace(term) ||
                searchable.Contains(term, StringComparison.CurrentCultureIgnoreCase);
            card.Visibility = matchesCategory && matchesSearch ? Visibility.Visible : Visibility.Collapsed;
        }

        foreach (var heading in rows.Children.OfType<TextBlock>())
        {
            if (heading.Tag is not string category)
                continue;
            heading.Visibility = rows.Children.OfType<Border>().Any(card =>
                card.Tag is HardwareSensorDescriptor sensor &&
                string.Equals(sensor.Category, category, StringComparison.CurrentCulture) &&
                card.Visibility == Visibility.Visible)
                    ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static Dictionary<string, string> LoadSettings()
    {
        try
        {
            return File.Exists(SettingsPath)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(SettingsPath)) ?? new()
                : new();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }
}
