using System.IO;
using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WindowsSystemMonitor.Core.Telemetry;
using Forms = System.Windows.Forms;

namespace WindowsSystemMonitor.App;

public sealed class SettingsWindow : Window
{
    private readonly Dictionary<string,string> values;
    private readonly Action<string,string>? changed;
    private readonly StackPanel page = new() { Margin = new Thickness(22) };
    private int currentSection;
    private readonly TextBlock status = new() { Foreground = Brushes.LightGreen, Margin = new Thickness(20,8,20,12) };
    private static string PathName => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WindowsSystemMonitor", "settings-hub.json");
    private sealed record Item(string Key,string Name,string Kind,string Default,string Note,string[]? Options=null,double Min=0,double Max=100,string Suffix="");
    private sealed record Section(string Name,string Description,Item[] Items);
    private static Item Check(string k,string n,string d,string note)=>new(k,n,"check",d,note);
    private static Item Choice(string k,string n,string d,string note,params string[] opts)=>new(k,n,"choice",d,note,opts);
    private static Item Range(string k,string n,string d,string note,double min,double max,string suffix="")=>new(k,n,"range",d,note,null,min,max,suffix);
    // Keep unimplemented preferences visible in the approved settings structure, but
    // disable them until their behavior is wired to a real application subsystem.
    private static readonly HashSet<string> PendingSettings = new(StringComparer.Ordinal)
    {
        "layout.mode", "layout.free",
        "sensors.thresholds", "cards.threshold",
        "display.target", "display.profiles", "display.dpi", "display.portrait",
        "performance.perSensor", "performance.hidden",
        "diagnostics.approval"
    };
    private readonly Section[] sections;
    private readonly bool webView2Capabilities;

    public SettingsWindow(double opacity, Action<string,string>? onChanged=null, bool supportsWebView2Capabilities=false)
    {
        changed=onChanged; webView2Capabilities=supportsWebView2Capabilities; values=Load(); sections=Build();
        sections[3] = sections[3] with { Items = sections[3].Items
            .Concat(DefaultSensorCatalog.Create().Select(sensor =>
                Check($"sensors.visible.{sensor.Id}", sensor.DisplayName, "true", $"Показывать карточку • {sensor.Unit}")))
            .Append(new Item("sensors.openCatalog", "Открыть полный каталог датчиков", "action", "", "Показать все датчики, обнаруженные LibreHardwareMonitor, и выбрать показатели для ленты."))
            .ToArray() };
        values.TryAdd("appearance.panelOpacity",Math.Round(opacity*100).ToString());
        Title="Настройки Windows System Monitor"; Width=980; Height=700; MinWidth=760; MinHeight=540;
        WindowStartupLocation=WindowStartupLocation.CenterOwner; Background=Brush("#10131B"); Foreground=Brush("#F2F3FA");
        var root=new Grid(); root.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(230)}); root.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        var nav=new DockPanel{Background=Brush("#171D29")};
        DockPanel.SetDock(new TextBlock{Text="WINDOWS SYSTEM MONITOR",FontWeight=FontWeights.Bold,Margin=new Thickness(16,22,8,18),Foreground=Brush("#C5D2E5")},Dock.Top);
        var brand=new TextBlock{Text="WINDOWS SYSTEM MONITOR",FontWeight=FontWeights.Bold,Margin=new Thickness(16,22,8,18),Foreground=Brush("#C5D2E5")}; DockPanel.SetDock(brand,Dock.Top); nav.Children.Add(brand);
        var list=new ListBox{Background=Brush("#171D29"),Foreground=Foreground,BorderThickness=new Thickness(0),Padding=new Thickness(8)};
        for(int i=0;i<sections.Length;i++) list.Items.Add(new ListBoxItem{Content=sections[i].Name,Tag=i,Padding=new Thickness(10)});
        list.SelectionChanged+=(_,_)=>{if(list.SelectedItem is ListBoxItem x && x.Tag is int i) Show(i);}; nav.Children.Add(list); root.Children.Add(nav);
        var right=new DockPanel(); Grid.SetColumn(right,1); root.Children.Add(right);
        var close=new Button{Content="Закрыть",Width=90,Margin=new Thickness(0,12,22,12),HorizontalAlignment=HorizontalAlignment.Right};
        close.Click+=(_,_)=>Close(); DockPanel.SetDock(close,Dock.Bottom); right.Children.Add(close);
        DockPanel.SetDock(status,Dock.Bottom); right.Children.Add(status);
        right.Children.Add(new ScrollViewer{VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Content=page});
        Content=root; list.SelectedIndex=0;
    }

    private void Show(int index)
    {
        currentSection = index;
        page.Children.Clear(); var s=sections[index];
        page.Children.Add(new TextBlock{Text=s.Name,FontSize=25,FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,0,0,6)});
        page.Children.Add(new TextBlock{Text=s.Description,Foreground=Brush("#A5ABC0"),TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,18)});
        if (index == 3 && (!values.TryGetValue("sensors.search", out var searchSetting) ||
            !bool.TryParse(searchSetting, out var searchEnabled) || searchEnabled))
        {
            var search = new TextBox { Height = 34, Padding = new Thickness(9), Margin = new Thickness(0,0,0,14),
                ToolTip = "Поиск датчика по названию или категории" };
            search.TextChanged += (_, _) =>
            {
                var query = search.Text.Trim();
                foreach (var card in page.Children.OfType<Border>())
                    card.Visibility = string.IsNullOrWhiteSpace(query) ||
                        (card.Tag as string)?.Contains(query, StringComparison.CurrentCultureIgnoreCase) == true
                            ? Visibility.Visible : Visibility.Collapsed;
            };
            page.Children.Add(search);
        }
        foreach(var item in s.Items)
        {
            var row=new DockPanel();
            var text=new StackPanel(); text.Children.Add(new TextBlock{Text=item.Name,FontWeight=FontWeights.SemiBold});
            var note = IsPending(item.Key)
                ? item.Note + " • Пока не реализовано — параметр отключён."
                : item.Note;
            text.Children.Add(new TextBlock{Text=note,Foreground=Brush("#98A4B9"),FontSize=11,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,4,10,0)});
            row.Children.Add(text);
            var control=ControlFor(item);
            if (IsPending(item.Key)) control.IsEnabled = false;
            DockPanel.SetDock(control,Dock.Right); row.Children.Add(control);
            page.Children.Add(new Border{Tag=$"{item.Name} {item.Note} {item.Key}",Background=Brush("#191F2D"),BorderBrush=Brush("#303B50"),BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(9),Padding=new Thickness(14),Margin=new Thickness(0,0,0,9),Child=row});
        }
        page.Children.Add(new TextBlock{Text="Изменения активных параметров сохраняются автоматически. Отключённые пункты будут включены после реализации и проверки соответствующей функции.",Foreground=Brush("#8998B2"),FontSize=11,Margin=new Thickness(0,8,0,0)});
    }

    private bool IsPending(string key)
    {
        if (!PendingSettings.Contains(key))
            return false;
        if (!webView2Capabilities)
            return true;
        return key is not ("layout.free" or "sensors.thresholds" or "cards.threshold" or
            "display.target" or "display.profiles" or "diagnostics.approval");
    }

    private FrameworkElement ControlFor(Item item)
    {
        values.TryGetValue(item.Key,out var current); current??=item.Default;
        if(item.Kind=="action")
        {
            var button = new Button { Content=item.Name, MinWidth=150, Padding=new Thickness(9,6,9,6), Margin=new Thickness(4,0,0,0) };
            button.Click += (_,_) => RunAction(item);
            return button;
        }
        if(item.Kind=="check")
        {
            var c=new CheckBox{IsChecked=bool.TryParse(current,out var b)&&b,MinWidth=120,VerticalAlignment=VerticalAlignment.Center};
            c.Checked+=(_,_)=>Set(item,"true"); c.Unchecked+=(_,_)=>Set(item,"false"); return c;
        }
        if(item.Kind=="choice")
        {
            var c=new ComboBox{ItemsSource=item.Options,SelectedItem=item.Options!.Contains(current)?current:item.Default,MinWidth=155,Padding=new Thickness(5)};
            c.SelectionChanged+=(_,_)=>{if(c.SelectedItem is string v)Set(item,v);}; return c;
        }
        if(item.Kind=="range")
        {
            double.TryParse(current,out var v); var slider=new Slider{Minimum=item.Min,Maximum=item.Max,Value=Math.Clamp(v,item.Min,item.Max),Width=135};
            var label=new TextBlock{Text=slider.Value.ToString("0")+item.Suffix,Width=55,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(6,0,0,0)};
            slider.ValueChanged+=(_,e)=>{label.Text=e.NewValue.ToString("0")+item.Suffix;Set(item,e.NewValue.ToString("0.##"));};
            return new StackPanel{Orientation=Orientation.Horizontal,Children={slider,label}};
        }
        var input=new TextBox{Text=current,Width=150,Padding=new Thickness(5)}; input.LostFocus+=(_,_)=>Set(item,input.Text); return input;
    }

    private async void RunAction(Item item)
    {
        if (item.Key == "updates.checkNow")
        {
            status.Text = "Проверка GitHub Releases…";
            var result = await UpdateService.CheckAsync();
            var details = result.UpdateAvailable
                ? $"Доступна версия {result.LatestVersion}.\n\n{result.ReleaseNotes}"
                : result.Message;
            var choice = MessageBox.Show(this,
                $"Установленная версия: {result.CurrentVersion}\nПоследняя версия: {result.LatestVersion}\n\n{details}\n\nОткрыть страницу GitHub Releases?",
                "Обновления Windows System Monitor",
                MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (choice == MessageBoxResult.Yes &&
                Uri.TryCreate(result.ReleaseUrl, UriKind.Absolute, out var releaseUri) &&
                releaseUri.Scheme == Uri.UriSchemeHttps &&
                releaseUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
                Process.Start(new ProcessStartInfo(releaseUri.AbsoluteUri) { UseShellExecute = true });
            status.Text = result.Message;
            return;
        }

        changed?.Invoke(item.Key, "execute");
        if (item.Key == "profiles.resetNow")
        {
            // Refresh either the reset defaults or the unchanged values after cancellation.
            var resetValues = Load();
            values.Clear();
            foreach (var pair in resetValues) values[pair.Key] = pair.Value;
            Show(currentSection);
            return;
        }
        status.Text = "Действие передано";
        var refreshed = Load();
        values.Clear();
        foreach (var pair in refreshed) values[pair.Key] = pair.Value;
        Show(currentSection);
    }

    private void Set(Item item,string value)
    {
        try
        {
            // The sensor catalog can update the same file while this window remains open.
            // Merge the latest on-disk state before writing so stale in-memory values
            // cannot erase sensor visibility selections.
            var latest = Load();
            foreach (var pair in latest)
                values[pair.Key] = pair.Value;
            values[item.Key] = value;
            Directory.CreateDirectory(Path.GetDirectoryName(PathName)!);
            var temporaryPath = PathName + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(values, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporaryPath, PathName, true);
            status.Text = "Сохранено";
            changed?.Invoke(item.Key, value);
            var refreshed = Load();
            values.Clear();
            foreach (var pair in refreshed) values[pair.Key] = pair.Value;
            if (item.Key is "profiles.active" or "sensors.search" ||
                item.Key.StartsWith("sensors.visible.", StringComparison.Ordinal))
                Show(currentSection);
        }
        catch(IOException){status.Text="Не удалось сохранить настройки: ошибка файла.";}
        catch(UnauthorizedAccessException){status.Text="Нет доступа для сохранения настроек.";}
    }

    private static Dictionary<string,string> Load()
    {
        try{return File.Exists(PathName)?JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(PathName))??new():new();}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException){return new();}
    }
    private static SolidColorBrush Brush(string c)=>new((Color)ColorConverter.ConvertFromString(c));

    private static Section[] Build() =>
    [
        new("Общие","Запуск, язык, обновления и восстановление.",[
            Check("general.start","Запуск вместе с Windows","false","Автозапуск текущего пользователя."),
            Check("general.login","Показывать виджет после входа","true","Восстановление виджета после входа."),
            Check("general.tray","Значок в системной области","true","Значок рядом с часами."),
            Choice("general.language","Язык интерфейса","Русский","Язык меню и уведомлений.","Русский"),
            Choice("general.updates","Проверка обновлений","Вручную","Пока доступна ручная проверка; автоматическая проверка появится после настройки безопасного update feed.","Вручную"),
            Check("general.restore","Восстанавливать положение и профиль","true","Последняя геометрия и активный профиль."),
            Check("general.resetConfirm","Подтверждать полный сброс","true","Защита от случайного сброса."),
            new Item("updates.checkNow","Проверить обновления сейчас","action","","Проверить GitHub Releases и показать установленную и последнюю версии.")]),
        new("Внешний вид","Темы, прозрачность, цвета и плотность.",[
            Choice("appearance.theme","Тема","Тёмная","Светлая, тёмная или системная.","Тёмная","Светлая","Системная"),
            Choice("appearance.accent","Акцентный цвет","Сине-фиолетовый","Цвет выделения и графиков.","Сине-фиолетовый","Синий","Фиолетовый","Зелёный","Пользовательский"),
            Range("appearance.panelOpacity","Прозрачность панели","92","Общая прозрачность панели.",55,100,"%"),
            Range("appearance.cardOpacity","Прозрачность карточек","100","Отдельная прозрачность карточек.",40,100,"%"),
            Range("appearance.border","Видимость границ","45","Интенсивность разделителей.",0,100,"%"),
            Range("appearance.radius","Скругление углов","10","Радиус карточек и панели.",0,24," px"),
            Choice("appearance.material","Материал поверхности","Полупрозрачный","Тип фона и эффект размытия.","Полупрозрачный","Сплошной","Системный эффект"),
            Choice("appearance.font","Размер шрифта","Средний","Масштаб текста.","Маленький","Средний","Большой"),
            Choice("appearance.icons","Размер значков","Средний","Масштаб пиктограмм.","Маленький","Средний","Большой"),
            Check("appearance.animations","Плавные анимации","true","Можно отключить для экономии ресурсов.")]),
        new("Компоновка","Ориентация, положение, размеры и порядок.",[
            Choice("layout.mode","Формат отображения","Вертикальная лента","Тип компоновки.","Вертикальная лента","Горизонтальная лента","Боковая панель","Отдельные виджеты"),
            Choice("layout.side","Сторона экрана","Справа","Положение панели.","Справа","Слева","Свободно"),
            Range("layout.offset","Отступ от края","18","Расстояние от границы рабочей области.",0,120," px"),
            Range("layout.spacing","Расстояние между карточками","8","Интервал между элементами.",0,32," px"),
            Range("layout.height","Высота карточки","92","Базовая высота карточки.",48,180," px"),
            Choice("layout.align","Выравнивание","По центру","Выравнивание содержимого.","По центру","Слева","Справа"),
            Check("layout.free","Свободное размещение","true","Независимое размещение виджетов."),
            Check("layout.lock","Закрепить положение","false","Блокировать перемещение."),
            Check("layout.resize","Изменять размер за края","true","Перетаскивание краёв и углов."),
            Check("layout.workarea","Удерживать в рабочей области","true","Учитывать панель задач.")]),
        new("Показатели и датчики","Каталог сенсоров, поиск, источники и пороги.",[
            Choice("sensors.source","Источник датчиков","LibreHardwareMonitor","Основной аппаратный источник — LibreHardwareMonitor; Windows API используется для системных счётчиков.","LibreHardwareMonitor","Windows API"),
            Check("sensors.unavailable","Показывать недоступные датчики","true","Показывать причину отсутствия."),
            Check("sensors.search","Поиск по названию и категории","true","Фильтр каталога."),
            Choice("sensors.units","Единицы температуры","Авто","Преобразование температурных датчиков.","Авто","Цельсий","Фаренгейт","Кельвин"),
            Check("sensors.thresholds","Предупреждения и пороги","true","Пользовательские границы."),
            Check("sensors.categories","Категории CPU/GPU/RAM/SSD/сеть/охлаждение","true","Фильтры категорий.")]),
        new("Карточки","Содержимое и индивидуальное оформление метрик.",[
            Choice("cards.format","Формат значения","Авто","Авто — значение и график; Число — только значение; График — только история.","Авто","Число","График"),
            Check("cards.icon","Показывать значок","true","Иконка метрики."),
            Check("cards.title","Показывать название","true","Название карточки."),
            Check("cards.unit","Показывать единицы","true","°C, %, МБ/с и т. п."),
            Check("cards.graph","Мини-график","true","История при наличии данных."),
            Choice("cards.period","Период графика","60 секунд","Окно истории.","30 секунд","60 секунд","5 минут","15 минут"),
            Choice("cards.density","Плотность","Обычная","Компактный или подробный вид.","Компактная","Обычная","Подробная"),
            Check("cards.threshold","Индивидуальные пороги","true","Пороги для каждой карточки.")]),
        new("Поведение","Окна, игры, полноэкранный режим и горячие клавиши.",[
            Check("behavior.topmost","Поверх остальных окон","false","Always on top."),
            Check("behavior.fullscreen","Скрывать в полноэкранном режиме","true","Не перекрывать приложения."),
            Check("behavior.games","Снижать частоту в играх","true","Уменьшать нагрузку."),
            Check("behavior.pause","Пауза опроса в полноэкранном режиме","false","Останавливать обновление."),
            Check("behavior.lockDrag","Блокировать перетаскивание","false","Защита положения."),
            Choice("behavior.hover","Поведение при наведении","Без изменений","Реакция на курсор.","Без изменений","Показывать управление","Снижать прозрачность"),
            Choice("behavior.hotkeys","Горячие клавиши","Отключены","Ctrl+Alt+M — показать/скрыть виджет.","Отключены","Настроить"),
            Check("behavior.wake","Восстановление после сна","true","Повторный запуск опроса.")]),
        new("Мониторы и экраны","Выбор дисплея, DPI и рабочая область.",[
            Check("display.detect","Автообнаружение мониторов","true","Реакция на изменение конфигурации."),
            Choice("display.target","Целевой экран","Основной","Выбор монитора по имени устройства.", new[] { "Основной", "Текущий" }.Concat(Forms.Screen.AllScreens.Select(screen => screen.DeviceName)).ToArray()),
            Check("display.profiles","Отдельное положение на каждом экране","true","Геометрия для каждого дисплея."),
            Check("display.dpi","Учитывать DPI и масштаб Windows","true","Масштабирование элементов."),
            Check("display.workarea","Учитывать рабочую область и панель задач","true","Не перекрывать панель задач."),
            Check("display.portrait","Портретная ориентация","true","Вертикальные экраны."),
            Check("display.reflow","Перестраивать при отключении экрана","true","Перенос на доступный дисплей.")]),
        new("Производительность","Частота опроса, история и нагрузка.",[
            Choice("performance.interval","Общий интервал опроса","1000 мс","Частота обновления.","500 мс","1000 мс","2000 мс","5000 мс"),
            Check("performance.perSensor","Индивидуальные интервалы датчиков","true","Разные интервалы для разных сенсоров."),
            Choice("performance.graph","Частота записи графиков","1 секунда","Интервал истории.","500 мс","1 секунда","2 секунды","5 секунд"),
            Check("performance.hidden","Останавливать опрос скрытых карточек","true","Не опрашивать скрытые метрики."),
            Check("performance.fullscreen","Пауза в полноэкранных приложениях","false","Снижать нагрузку."),
            Choice("performance.budget","Режим нагрузки","Сбалансированный","Пресеты частоты опроса и записи графиков.","Экономичный","Сбалансированный","Высокая частота","Пользовательский")]),
        new("Профили","Рабочие, игровые и пользовательские наборы.",[
            Choice("profiles.active","Активный профиль","Рабочий стол","Выбранный профиль.","Рабочий стол","Игровой","Компактный","Расширенный мониторинг"),
            Check("profiles.auto","Автопереключение профиля","false","Игровой профиль в полноэкранных приложениях, возврат к вашему профилю после выхода."),
            new Item("profiles.export","Экспортировать настройки","action","","Сохранить параметры в JSON-файл."),
            new Item("profiles.import","Импортировать настройки","action","","Загрузить параметры из JSON-файла."),
            new Item("profiles.resetNow","Сбросить настройки профиля","action","","Вернуть настройки виджета по умолчанию."),
            Check("profiles.reset","Подтверждать сброс профиля","true","Подтверждение операции.")]),
        new("Диагностика","Источники, оборудование, ошибки и журнал.",[
            Check("diagnostics.providers","Статус источников данных","true","Состояние провайдеров."),
            Check("diagnostics.hardware","Обнаруженное оборудование","true","CPU/GPU/накопители."),
            Check("diagnostics.sensors","Доступные температуры, частоты и вентиляторы","true","Только реальные датчики."),
            Check("diagnostics.errors","Ошибки провайдеров","true","Причины отказов."),
            Check("diagnostics.log","Журнал приложения","true","Локальные записи событий."),
            new Item("diagnostics.report","Сформировать диагностический отчёт","action","","Экспортировать JSON с версиями, параметрами виджета, настройками и обнаруженными датчиками."),
            Check("diagnostics.approval","Не менять систему без подтверждения","true","Без скрытых изменений Windows/драйверов/служб.")])
    ];
}