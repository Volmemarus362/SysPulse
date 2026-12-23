using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using SysPulse.Services;
using SysPulse.Services.Fans;
using Color = System.Windows.Media.Color;
using Brush = System.Windows.Media.Brush;
using FontFamily = System.Windows.Media.FontFamily;
using Button = System.Windows.Controls.Button;
using Path = System.IO.Path;

namespace SysPulse;

/// <summary>Центр управления SysPulse 2.0: диагностика NVIDIA, история, процессы, отчёты и быстрые настройки.</summary>
public sealed class ControlCenterWindow : Window
{
    private readonly MonitorService _monitor;
    private readonly HistoryJournal _journal;
    private readonly SessionAnalyzer _sessions;
    private readonly AppSettings _settings;
    private readonly Action _apply;
    private readonly Action _openSettings;
    private readonly Action _requestHelper;
    private readonly Action<string>? _installUpdate;
    private readonly DispatcherTimer _timer;
    private readonly WirelessBatteryService _wirelessBatteries = new();
    private bool _batteryBusy;
    private StackPanel? _batteryRows;
    private TextBlock? _batteryStatus;
    private readonly FanControlService _lhmFans;
    private bool _lhmBusy;
    private StackPanel? _lhmRows;
    private TextBlock? _lhmStatus;
    private string _lhmRowsSig = "";
    private readonly Dictionary<string, (Slider Slider, TextBlock Value, TextBlock State)> _lhmControls = new();
    public SettingsWindow? SettingsView { get; private set; }

    private static Brush Bg = Solid("#07101D");
    private static Brush Panel = Solid("#0D1A2B");
    private static Brush Panel2 = Solid("#122238");
    private static Brush Stroke = Solid("#223A54");
    private static Brush Ink = Solid("#F1F5F9");
    private static Brush Muted = Solid("#93A9C2");
    private static Brush Cyan = Solid("#22D3EE");
    private static Brush Good = Solid("#34D399");
    private static Brush Amber = Solid("#FBBF24");
    private static Brush Bad = Solid("#F87171");

    private static void ApplyPalette(bool classic)
    {
        if (classic)
        {
            var g = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
            g.GradientStops.Add(new GradientStop(Color.FromRgb(10, 17, 32), 0));
            g.GradientStops.Add(new GradientStop(Color.FromRgb(16, 29, 50), 0.48));
            g.GradientStops.Add(new GradientStop(Color.FromRgb(11, 19, 36), 1));
            g.Freeze();
            Bg = g; Panel = Solid("#111C2E"); Panel2 = Solid("#172A40"); Stroke = Solid("#213249");
            Ink = Solid("#F4F8FD"); Muted = Solid("#9FB0C8"); Cyan = Solid("#67E8F9");
            Good = Solid("#2DD4BF"); Amber = Solid("#FBBF24"); Bad = Solid("#F87171");
        }
        else
        {
            Bg = Solid("#07101D"); Panel = Solid("#0D1A2B"); Panel2 = Solid("#122238"); Stroke = Solid("#223A54");
            Ink = Solid("#F1F5F9"); Muted = Solid("#93A9C2"); Cyan = Solid("#22D3EE");
            Good = Solid("#34D399"); Amber = Solid("#FBBF24"); Bad = Solid("#F87171");
        }
    }

    private readonly Dictionary<string, TextBlock> _values = new();
    private readonly StackPanel _nav = new();
    private readonly ContentControl _host = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly List<(Button Btn, FrameworkElement Page)> _pages = new();
    private SensorSnapshot _last = new();
    private MetricChart? _chart;
    private TextBlock? _chartInfo;
    private ComboBox? _metricBox, _rangeBox;
    private StackPanel? _procRows, _reportRows;
    private TextBlock? _procStatus, _reportStatus;
    private int _procSort; // 0 CPU, 1 RAM, 2 GPU
    private bool _ready;
    private int _tick;

    public ControlCenterWindow(MonitorService monitor, HistoryJournal journal, SessionAnalyzer sessions,
        AppSettings settings, Action apply, Action openSettings, Action? requestHelper = null, Action<string>? installUpdate = null)
    {
        ApplyPalette(string.Equals(settings.UiStyle, "classic", StringComparison.OrdinalIgnoreCase));
        _monitor = monitor;
        _journal = journal;
        _sessions = sessions;
        _settings = settings;
        _apply = apply;
        _openSettings = openSettings;
        _requestHelper = requestHelper ?? openSettings;
        _installUpdate = installUpdate;
        _lhmFans = new FanControlService(_monitor.Helper);

        Title = "SysPulse — Центр управления";
        Width = 1120;
        Height = 760;
        MinWidth = 920;
        MinHeight = 620;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Bg;
        Foreground = Ink;
        FontFamily = new FontFamily("Segoe UI");
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        InstallDarkTemplates();

        var root = new Grid { Background = Bg };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var head = new Border { Background = Solid("#0B1728"), BorderBrush = Stroke, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(24, 18, 24, 16) };
        var hg = new Grid();
        hg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titlePanel = new StackPanel();
        titlePanel.Children.Add(new TextBlock { Text = "SysPulse · Центр управления", FontSize = 24, FontWeight = FontWeights.Bold, Foreground = Ink });
        string appVersion = typeof(ControlCenterWindow).Assembly.GetName().Version?.ToString(3) ?? "2.2.0";
        titlePanel.Children.Add(new TextBlock { Text = $"NVIDIA + AMD · телеметрия в реальном времени · SysPulse {appVersion}", FontSize = 12, Foreground = Muted, Margin = new Thickness(0, 4, 0, 0) });
        Grid.SetColumn(titlePanel, 0);
        hg.Children.Add(titlePanel);
        var rightBar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var version = new Border { Background = Solid("#103149"), CornerRadius = new CornerRadius(14), Padding = new Thickness(12, 5, 12, 5), VerticalAlignment = VerticalAlignment.Center, Child = new TextBlock { Text = "TELEMETRY SUITE", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Cyan } };
        rightBar.Children.Add(version);
        Grid.SetColumn(rightBar, 1);
        hg.Children.Add(rightBar);
        head.Child = hg;
        Grid.SetRow(head, 0);
        root.Children.Add(head);

        var body = new Grid { Margin = new Thickness(18, 12, 18, 16) };
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _nav.Orientation = Orientation.Horizontal;
        var navBorder = new Border { Background = Panel, BorderBrush = Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(8, 7, 8, 6), HorizontalAlignment = HorizontalAlignment.Left, Child = _nav };
        Grid.SetRow(navBorder, 0);
        body.Children.Add(navBorder);
        _host.Margin = new Thickness(0, 10, 0, 0);
        Grid.SetRow(_host, 1);
        body.Children.Add(_host);
        Grid.SetRow(body, 1);
        root.Children.Add(body);
        Content = root;

        AddPage("Обзор", BuildOverview());
        AddPage("Графики", BuildCharts());
        AddPage("Процессы", BuildProcesses());
        AddPage("Сессии", BuildReports());
        AddPage("Вентиляторы", BuildFans());
        AddPage("HID-батареи", BuildBatteries());
        AddPage("Быстрые", BuildQuickSettings());
        AddPage("Настройки", BuildEmbeddedSettings());
        SelectPage(0);

        _ready = true;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => { _tick++; RefreshLive(); };
        _timer.Start();
        Closed += (_, _) => { _timer.Stop(); _wirelessBatteries.Dispose(); _lhmFans.Dispose(); SettingsView?.StopEmbeddedTimers(); };
        RefreshLive();
    }

    public void OnSnapshot(SensorSnapshot s)
    {
        _last = s;
        if (IsVisible) RefreshOverview();
    }

    private void SwitchWorkspaceStyle()
    {
        _settings.UiStyle = string.Equals(_settings.UiStyle, "classic", StringComparison.OrdinalIgnoreCase) ? "studio" : "classic";
        _apply();
        // Новый экземпляр соберёт панели в выбранной палитре; закрытие синхронно освободит App._controlCenter.
        Close();
        _openSettings();
    }

    private void RefreshLive()
    {
        _last = _monitor.Latest ?? _last;
        if (!IsVisible) return;
        // Только обнаружение и heartbeat. Режим канала меняется исключительно
        // явной командой пользователя из карточки «Вентиляторы и охлаждение».
        try { _lhmFans.Poll(); } catch { }
        RefreshOverview();
        if (_pages.Count > 1 && _pages[1].Btn.Tag as string == "active") RefreshCharts();
        if (_pages.Count > 2 && _pages[2].Btn.Tag as string == "active") RefreshProcesses();
        if (_pages.Count > 3 && _pages[3].Btn.Tag as string == "active" && _tick % 2 == 0) RefreshReports();
        if (_pages.Count > 4 && _pages[4].Btn.Tag as string == "active") RefreshFans();
        if (_pages.Count > 5 && _pages[5].Btn.Tag as string == "active" && _tick % 3 == 1) _ = RefreshBatteriesAsync();
    }

    private void AddPage(string title, FrameworkElement page)
    {
        var btn = new Button
        {
            Content = title, Height = 36, Margin = new Thickness(0, 0, 4, 0), HorizontalContentAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(13, 0, 13, 0), FontSize = 13, FontWeight = FontWeights.SemiBold, Cursor = System.Windows.Input.Cursors.Hand,
            BorderThickness = new Thickness(1), Background = Brushes.Transparent, Foreground = Muted,
        };
        btn.Template = NavButtonTemplate();
        btn.FocusVisualStyle = null;
        int index = _pages.Count;
        btn.Click += (_, _) => SelectPage(index);
        _nav.Children.Add(btn);
        _pages.Add((btn, page));
    }

    public void ShowTab(int index) => SelectPage(index);

    private void SelectPage(int index)
    {
        if (index < 0 || index >= _pages.Count) return;
        for (int i = 0; i < _pages.Count; i++)
        {
            _pages[i].Btn.Tag = i == index ? "active" : "";
            _pages[i].Btn.Background = i == index ? Solid("#12384D") : Brushes.Transparent;
            _pages[i].Btn.Foreground = i == index ? Ink : Muted;
            _pages[i].Btn.BorderBrush = i == index ? Solid("#1C6B83") : Brushes.Transparent;
        }
        _host.Content = _pages[index].Page;
        if (index == 7 && SettingsView != null) SettingsView.RefreshFromModel();
        RefreshLive();
        if (index == 5) _ = RefreshBatteriesAsync();
    }

    private FrameworkElement BuildEmbeddedSettings()
    {
        SettingsView = new SettingsWindow(_settings, _apply, _requestHelper, _monitor.Hardware.Disks);
        var content = SettingsView.TakeEmbeddedContent();
        SettingsView.EmbeddedCloseRequested += Close;
        SettingsView.EmbeddedDragRequested += () => { try { DragMove(); } catch { } };
        // Вкладка живёт внутри уже оформленной рабочей области: не оборачиваем её
        // ещё одной цветной рамкой и не дублируем фон.
        return content;
    }

    // ───────────────────────── Overview ─────────────────────────
    private FrameworkElement BuildOverview()
    {
        var panel = new StackPanel();
        panel.Children.Add(PageTitle("Обзор системы", "Живые показатели и диагностика GPU. После переустановки драйвера NVML переподключается сама."));
        var grid = new UniformGrid { Columns = 4, Rows = 3 };
        foreach (var (key, title) in new[]
        {
            ("cpu", "Процессор · загрузка"), ("ctemp", "Процессор · температура"), ("gpu", "Видеокарта · загрузка"), ("gtemp", "Видеокарта · температура"),
            ("gram", "Видеопамять"), ("gpower", "Потребление GPU"), ("gfan", "Кулер GPU · % · об/мин"), ("ram", "Оперативная память"),
            ("fps", "Кадры в секунду"), ("gclk", "Частота GPU"), ("driver", "Драйвер NVIDIA"), ("nvml", "NVML · состояние"),
        })
            grid.Children.Add(MetricCard(key, title));
        panel.Children.Add(grid);

        var diag = Card(new StackPanel());
        var dsp = (StackPanel)diag.Child;
        dsp.Children.Add(new TextBlock { Text = "ДИАГНОСТИКА И ОГРАНИЧЕНИЯ", FontSize = 11.5, FontWeight = FontWeights.Bold, Foreground = Cyan, Margin = new Thickness(0, 0, 0, 8) });
        dsp.Children.Add(ValueRow("gpu_name", "Видеокарта"));
        dsp.Children.Add(ValueRow("gpu_status", "Статус драйвера"));
        dsp.Children.Add(ValueRow("throttle", "Троттлинг"));
        dsp.Children.Add(ValueRow("limits", "Лимит мощности · пороги"));
        dsp.Children.Add(ValueRow("clocks", "Частоты · максимум"));
        diag.Margin = new Thickness(0, 14, 0, 0);
        panel.Children.Add(diag);
        var note = new TextBlock { Text = "Данные NVIDIA читаются через NVML (nvml.dll). Управление ядром/напряжением GeForce через NVML недоступно; энерголимиты и вентиляторы доступны только если их разрешает конкретный драйвер и видеокарта.", TextWrapping = TextWrapping.Wrap, Foreground = Muted, FontSize = 12, Margin = new Thickness(4, 12, 4, 0) };
        panel.Children.Add(note);
        return Scroll(panel);
    }

    private FrameworkElement MetricCard(string key, string title)
    {
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock { Text = title.ToUpperInvariant(), FontSize = 10.5, Foreground = Muted, FontWeight = FontWeights.SemiBold });
        var val = new TextBlock { Text = "—", FontSize = 29, FontWeight = FontWeights.Bold, Foreground = Ink, Margin = new Thickness(0, 7, 0, 2), FontFamily = new FontFamily("Bahnschrift, Segoe UI") };
        _values[key] = val;
        sp.Children.Add(val);
        var card = new Border { Background = Panel, BorderBrush = Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(16, 13, 16, 13), Margin = new Thickness(0, 0, 10, 10), Child = sp };
        return card;
    }

    private FrameworkElement ValueRow(string key, string label)
    {
        var g = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(new TextBlock { Text = label, Foreground = Muted, FontSize = 12.5 });
        var v = new TextBlock { Text = "—", Foreground = Ink, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis };
        _values[key] = v;
        Grid.SetColumn(v, 1);
        g.Children.Add(v);
        return g;
    }

    private void RefreshOverview()
    {
        if (_values.Count == 0) return;
        var s = _last;
        Set("cpu", $"{Fmt.N(Math.Round(s.CpuLoad))}%");
        Set("ctemp", s.CpuTempC is double ct ? $"{Fmt.N(Math.Round(ct))}°C" : "н/д");
        Set("gpu", s.GpuOk ? $"{Fmt.N(Math.Round(s.GpuLoad))}%" : "—");
        Set("gtemp", s.GpuOk && s.GpuTempSensorAvailable ? $"{Fmt.N(Math.Round(s.GpuTemp))}°C" : (s.GpuOk ? "н/д" : "—"));
        Set("gram", s.GpuOk && s.GpuMemTotalMb > 0 ? $"{Fmt.N(s.GpuMemUsedMb)} / {Fmt.N(Math.Round(s.GpuMemTotalMb / 1024.0, 1))} ГБ" : "—");
        Set("gpower", s.GpuOk ? $"{Fmt.N(Math.Round(s.GpuPowerW))} Вт" : "—");
        Set("gfan", s.GpuOk && s.GpuFanCount > 0 ? $"{Fmt.N(Math.Round(s.GpuFanPercent))}% · {Fmt.N(Math.Round(s.GpuFanRpm))}" : (s.GpuOk ? "датчик н/д" : "—"));
        Set("ram", $"{Fmt.N(Math.Round(s.RamLoadPercent))}% · {Fmt.N(Math.Round(s.RamUsedGb, 1))} ГБ");
        Set("fps", s.FpsOk ? $"{Fmt.N(Math.Round(s.Fps))}" : "—");
        Set("gclk", s.GpuOk ? $"{Fmt.N(s.GpuClockGraphicsMhz)} МГц" : "—");
        Set("driver", s.GpuOk ? (string.IsNullOrWhiteSpace(s.GpuDriverVersion) ? "NVML" : s.GpuDriverVersion) : "—");
        Set("nvml", s.GpuOk ? "Подключено" : (s.GpuRecovering ? $"Переподключение… попытка {s.GpuRecoveryAttempts}" : "Недоступно · ожидание драйвера"));
        _values["nvml"].Foreground = s.GpuOk ? Good : (s.GpuRecovering ? Amber : Bad);
        Set("gpu_name", s.GpuOk ? s.GpuTitle : "Видеокарта пока не отвечает · NVML автоматически повторит запрос");
        Set("gpu_status", string.IsNullOrWhiteSpace(s.GpuStatus) ? "—" : s.GpuStatus);
        Set("throttle", s.GpuOk ? (s.GpuThrottleText.Length == 0 ? "нет ограничений" : s.GpuThrottleText) : "—");
        _values["throttle"].Foreground = s.GpuOk && (s.GpuThrottleThermal || s.GpuThrottlePower || s.GpuThrottleReliability) ? Amber : Ink;
        Set("limits", s.GpuOk ? $"{Fmt.N(Math.Round(s.GpuPowerLimitW))} Вт из {Fmt.N(Math.Round(s.GpuPowerMaxW))} Вт макс · slowdown {Fmt.N(Math.Round(s.GpuThermalSlowdownC))}°C · shutdown {Fmt.N(Math.Round(s.GpuShutdownTempC))}°C" : "—");
        Set("clocks", s.GpuOk ? $"{Fmt.N(s.GpuClockGraphicsMhz)} / {Fmt.N(s.GpuClockMaxGraphicsMhz)} МГц · память {Fmt.N(s.GpuClockMemMhz)} / {Fmt.N(s.GpuClockMaxMemMhz)} МГц" : "—");
    }

    private void Set(string key, string text) { if (_values.TryGetValue(key, out var tb)) tb.Text = text; }

    // ───────────────────────── Charts ─────────────────────────
    private FrameworkElement BuildCharts()
    {
        var panel = new StackPanel();
        panel.Children.Add(PageTitle("Графики и история", $"{_settings.HistoryMinutes} мин истории в памяти · выбор метрики · экспорт сырых данных в CSV"));
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        bar.Children.Add(new TextBlock { Text = "Метрика:", Foreground = Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        _metricBox = Combo(300, ("Нагрузка ЦП, %", 0), ("Температура ЦП, °C", 1), ("Занятость ОЗУ, %", 2), ("Нагрузка ГП, %", 3), ("Температура ГП, °C", 4), ("Частота ГП, МГц", 5), ("Мощность ГП, Вт", 6), ("Кулер ГП, %", 7), ("FPS", 8));
        _metricBox.SelectedIndex = 0;
        bar.Children.Add(_metricBox);
        bar.Children.Add(new TextBlock { Text = "Окно:", Foreground = Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 8, 0) });
        _rangeBox = Combo(120, ("1 мин", 1), ("5 мин", 5), ("15 мин", 15), ("30 мин", 30), ("60 мин", 60), ("120 мин", 120));
        _rangeBox.SelectedValue = 15;
        bar.Children.Add(_rangeBox);
        var export = MakeButton("Экспорт CSV…", (_, _) => _ = ExportCsvAsync());
        export.Margin = new Thickness(16, 0, 0, 0);
        bar.Children.Add(export);
        panel.Children.Add(bar);
        _chartInfo = new TextBlock { Foreground = Muted, FontSize = 12, Margin = new Thickness(2, 0, 0, 8) };
        panel.Children.Add(_chartInfo);
        _chart = new MetricChart { Height = 380 };
        panel.Children.Add(_chart);
        foreach (ComboBox cb in new[] { _metricBox, _rangeBox }) cb.SelectionChanged += (_, _) => { if (_ready) RefreshCharts(); };
        return panel;
    }

    private static readonly HistoryMetric[] Metrics =
    {
        HistoryMetric.CpuLoad, HistoryMetric.CpuTemp, HistoryMetric.RamLoadPercent, HistoryMetric.GpuLoad, HistoryMetric.GpuTemp,
        HistoryMetric.GpuClockMhz, HistoryMetric.GpuPower, HistoryMetric.GpuFanPercent, HistoryMetric.Fps,
    };

    private void RefreshCharts()
    {
        if (_chart == null || _metricBox == null || _rangeBox == null) return;
        int mi = Math.Clamp(_metricBox.SelectedIndex, 0, Metrics.Length - 1);
        int minutes = _rangeBox.SelectedValue is int m ? m : 15;
        var metric = Metrics[mi];
        var pts = _journal.GetGraph(TimeSpan.FromMinutes(minutes), 600, metric);
        _chart.SetData(pts, metric);
            var vals = pts.Select(p => MetricValue(p, metric)).Where(v => v.HasValue).Select(v => v.GetValueOrDefault()).ToList();
        string suffix = metric switch { HistoryMetric.CpuTemp or HistoryMetric.GpuTemp => "°C", HistoryMetric.CpuLoad or HistoryMetric.RamLoadPercent or HistoryMetric.GpuLoad or HistoryMetric.GpuFanPercent => "%", HistoryMetric.GpuClockMhz => " МГц", HistoryMetric.GpuPower => " Вт", HistoryMetric.Fps => " FPS", _ => "" };
        _chartInfo!.Text = vals.Count == 0 ? "Данные ещё собираются — первые точки появятся через несколько секунд." : $"Точек: {pts.Count} из {_journal.Count} записей · минимум {vals.Min().ToString("0.#", CultureInfo.GetCultureInfo("ru-RU"))}{suffix} · среднее {vals.Average().ToString("0.#", CultureInfo.GetCultureInfo("ru-RU"))}{suffix} · максимум {vals.Max().ToString("0.#", CultureInfo.GetCultureInfo("ru-RU"))}{suffix}";
        _chart.InvalidateVisual();
    }

    private static double? MetricValue(HistorySample p, HistoryMetric m) => m switch
    {
        HistoryMetric.CpuLoad => p.CpuLoadPercent, HistoryMetric.CpuTemp => p.CpuTempC, HistoryMetric.RamLoadPercent => p.RamLoadPercent,
        HistoryMetric.GpuLoad => p.GpuLoadPercent, HistoryMetric.GpuTemp => p.GpuTempC, HistoryMetric.GpuPower => p.GpuPowerW,
        HistoryMetric.GpuFanPercent => p.GpuFanPercent, HistoryMetric.GpuClockMhz => p.GpuClockMhz, HistoryMetric.Fps => p.Fps, _ => null,
    };

    private sealed class MetricChart : FrameworkElement
    {
        private IReadOnlyList<HistorySample> _pts = Array.Empty<HistorySample>();
        private HistoryMetric _metric;
        public void SetData(IReadOnlyList<HistorySample> pts, HistoryMetric metric) { _pts = pts; _metric = metric; }
        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w < 40 || h < 40) return;
            var bg = new LinearGradientBrush(Color.FromRgb(13, 26, 43), Color.FromRgb(8, 18, 32), 90);
            dc.DrawRoundedRectangle(bg, new Pen(Stroke, 1), new Rect(0, 0, w, h), 14, 14);
            var vals = _pts.Select(p => MetricValue(p, _metric)).ToList();
            var valid = vals.Where(v => v.HasValue).Select(v => v.GetValueOrDefault()).ToList();
            if (valid.Count == 0)
            {
                var empty = new FormattedText("Ожидание данных…", CultureInfo.GetCultureInfo("ru-RU"), FlowDirection.LeftToRight, new Typeface("Segoe UI"), 14, Muted, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                dc.DrawText(empty, new Point((w - empty.Width) / 2, (h - empty.Height) / 2));
                return;
            }
            double padL = 54, padR = 16, padT = 18, padB = 28;
            double lo = valid.Min(), hi = valid.Max();
            if (hi - lo < 0.001) { hi += 1; lo = Math.Max(0, lo - 1); }
            double span = hi - lo; lo -= span * 0.08; hi += span * 0.08;
            var gridPen = new Pen(Solid("#1B3048"), 1) { DashStyle = new DashStyle(new double[] { 3, 4 }, 0) };
            var axisPen = Solid("#7AA3C4");
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            for (int i = 0; i <= 4; i++)
            {
                double yy = padT + (h - padT - padB) * i / 4.0;
                dc.DrawLine(gridPen, new Point(padL, yy), new Point(w - padR, yy));
                double vv = hi - (hi - lo) * i / 4.0;
                var ft = new FormattedText(vv.ToString("0.#", CultureInfo.GetCultureInfo("ru-RU")), CultureInfo.GetCultureInfo("ru-RU"), FlowDirection.LeftToRight, new Typeface("Segoe UI"), 11, axisPen, dpi);
                dc.DrawText(ft, new Point(padL - ft.Width - 8, yy - ft.Height / 2));
            }
            var start = _pts[0].Timestamp; var end = _pts[^1].Timestamp; double totalSec = Math.Max(1, (end - start).TotalSeconds);
            for (int i = 0; i <= 4; i++)
            {
                var text = TimeSpan.FromSeconds(totalSec * i / 4.0).ToString(@"mm\:ss");
                var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 11, axisPen, dpi);
                double xx = padL + (w - padL - padR) * i / 4.0;
                dc.DrawText(ft, new Point(xx - ft.Width / 2, h - padB + 7));
            }
            var line = new StreamGeometry();
            var area = new StreamGeometry();
            bool started = false;
            Point last = default;
            double baseY = h - padB;
            using (var g = line.Open()) using (var ag = area.Open())
            {
                bool pen = false;
                for (int i = 0; i < vals.Count; i++)
                {
                    if (!vals[i].HasValue) { pen = false; continue; }
                    double x = padL + (w - padL - padR) * (totalSec <= 0 ? 0 : (_pts[i].Timestamp - start).TotalSeconds / totalSec);
                    double y = padT + (1 - (vals[i]!.Value - lo) / (hi - lo)) * (h - padT - padB);
                    var p = new Point(x, y);
                    if (!pen) { g.BeginFigure(p, false, false); if (!started) { ag.BeginFigure(new Point(x, baseY), true, true); ag.LineTo(p, true, false); started = true; } else { ag.LineTo(p, true, false); } pen = true; }
                    else { g.LineTo(p, true, true); ag.LineTo(p, true, true); }
                    last = p;
                }
                if (started) { ag.LineTo(new Point(last.X, baseY), true, false); }
            }
            area.Freeze();
            Brush fill = new LinearGradientBrush(Color.FromArgb(110, 34, 211, 238), Color.FromArgb(0, 34, 211, 238), 90);
            dc.DrawGeometry(fill, null, area);
            line.Freeze();
            dc.DrawGeometry(null, new Pen(Cyan, 2) { LineJoin = PenLineJoin.Round }, line);
            if (!double.IsNaN(last.X)) dc.DrawEllipse(Ink, new Pen(Cyan, 2), last, 3.5, 3.5);
        }
    }

    // ───────────────────────── Processes ─────────────────────────
    private FrameworkElement BuildProcesses()
    {
        var panel = new DockPanel();
        var top = new StackPanel();
        top.Children.Add(PageTitle("Топ процессов", "ЦП и память — через системные счётчики; ГП/VRAM — через GPU Engine и Dedicated Usage, если Windows отдаёт их без ограничений."));
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        var countLabel = new TextBlock { Text = "Показывать процессов:", Foreground = Muted, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        bar.Children.Add(countLabel);
        var countCombo = Combo(76, ("5", 5), ("8", 8), ("10", 10), ("12", 12), ("16", 16), ("20", 20));
        countCombo.SelectedValue = Math.Clamp(_settings.TopProcessCount, 5, 20);
        countCombo.SelectionChanged += (_, _) =>
        {
            if (!_ready) return;
            if (countCombo.SelectedValue is int n)
            {
                _settings.TopProcessCount = n;
                SaveApply();
                RefreshProcesses();
            }
        };
        countCombo.Margin = new Thickness(0, 0, 18, 0);
        bar.Children.Add(countCombo);
        foreach (var (title, idx) in new[] { ("По загрузке ЦП", 0), ("По памяти", 1), ("По нагрузке ГП", 2) })
        {
            int k = idx;
            var b = MakeButton(title, (_, _) => { _procSort = k; RefreshProcesses(); });
            b.Tag = "sort" + idx; b.Margin = new Thickness(0, 0, 8, 0);
            bar.Children.Add(b);
        }
        _procStatus = new TextBlock { Foreground = Muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        bar.Children.Add(_procStatus);
        top.Children.Add(bar);
        DockPanel.SetDock(top, Dock.Top);
        panel.Children.Add(top);

        var card = new Border { Background = Panel, BorderBrush = Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(14) };
        var dg = new DockPanel();
        var hdr = ProcHeader();
        DockPanel.SetDock(hdr, Dock.Top);
        dg.Children.Add(hdr);
        _procRows = new StackPanel();
        dg.Children.Add(new ScrollViewer { Content = _procRows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        card.Child = dg;
        panel.Children.Add(card);
        return panel;
    }

    private static readonly double[] ProcCols = { 3.2, 0.9, 1.0, 1.15, 1.0, 1.05 };
    private static Grid ProcHeader()
    {
        var g = RowGrid(new[] { "Процесс", "PID", "ЦП", "Память", "ГП", "Видеопамять" }, true);
        g.Margin = new Thickness(6, 0, 18, 8);
        return g;
    }
    private static Grid RowGrid(string[] cells, bool header)
    {
        var g = new Grid();
        for (int i = 0; i < ProcCols.Length; i++) g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ProcCols[i], GridUnitType.Star) });
        for (int i = 0; i < cells.Length && i < ProcCols.Length; i++)
        {
            var tb = new TextBlock { Text = cells[i], Foreground = header ? Muted : Ink, FontSize = header ? 11 : 13, FontWeight = header ? FontWeights.SemiBold : FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(tb, i);
            g.Children.Add(tb);
        }
        return g;
    }
    private void RefreshProcesses()
    {
        if (_procRows == null) return;
        var s = _last;
        int wanted = Math.Clamp(_settings.TopProcessCount, 1, 20);
        var rows = _procSort == 1
                 ? s.TopProcesses.Select(p => s.TopProcessesGpu.FirstOrDefault(g => g.Pid == p.Pid) is { } g ? p with { GpuPercent = g.GpuPercent, VramMb = g.VramMb } : p).OrderByDescending(p => p.RamWorkingSetMb).Take(wanted).ToList()
                 : _procSort == 2
                 ? s.TopProcessesGpu.Select(g => s.TopProcesses.FirstOrDefault(p => p.Pid == g.Pid) is { } p ? g with { CpuPercent = p.CpuPercent, RamWorkingSetMb = p.RamWorkingSetMb } : g).OrderByDescending(p => p.GpuPercent ?? 0).Take(wanted).ToList()
                 : s.TopProcesses.Concat(s.TopProcessesGpu).GroupBy(p => p.Pid).Select(g => g.First() with { GpuPercent = g.Select(p => p.GpuPercent).FirstOrDefault(v => v.HasValue), VramMb = g.Select(p => p.VramMb).FirstOrDefault(v => v.HasValue) }).OrderByDescending(p => p.CpuPercent).Take(wanted).ToList();
        // TopProcesses from MonitorService already is TopCpu, but GPU rows may only exist in the GPU list; merge by PID for completeness.
        _procRows.Children.Clear();
        if (rows.Count == 0)
        {
            _procRows.Children.Add(new TextBlock { Text = "Нет данных: счётчики процессов ещё прогреваются или недоступны.", Foreground = Muted, Margin = new Thickness(8, 14, 8, 14), TextWrapping = TextWrapping.Wrap });
            _procStatus!.Text = "Ожидание снимка…";
            return;
        }
        foreach (var p in rows)
        {
            var name = string.IsNullOrWhiteSpace(p.DisplayName) ? p.Name : p.DisplayName;
            var g = RowGrid(new[]
            {
                $"{name}  ·  {p.Name}.exe", p.Pid.ToString(CultureInfo.InvariantCulture),
                p.CpuPercent.ToString("0.0", CultureInfo.GetCultureInfo("ru-RU")) + "%",
                p.RamWorkingSetMb >= 1024 ? (p.RamWorkingSetMb / 1024).ToString("0.00", CultureInfo.GetCultureInfo("ru-RU")) + " ГБ" : p.RamWorkingSetMb.ToString("0", CultureInfo.GetCultureInfo("ru-RU")) + " МБ",
                p.GpuPercent is double gp ? gp.ToString("0.0", CultureInfo.GetCultureInfo("ru-RU")) + "%" : (s.ProcessGpuAvailable ? "0%" : "н/д"),
                p.VramMb is double vr ? vr >= 1024 ? (vr / 1024).ToString("0.00", CultureInfo.GetCultureInfo("ru-RU")) + " ГБ" : vr.ToString("0", CultureInfo.GetCultureInfo("ru-RU")) + " МБ" : "н/д",
            }, false);
            var b = new Border { Child = g, Padding = new Thickness(6, 8, 18, 8), BorderBrush = Solid("#193049"), BorderThickness = new Thickness(0, 0, 0, 1), Background = Brushes.Transparent };
            _procRows.Children.Add(b);
        }
        _procStatus!.Text = $"Показано {rows.Count} из {_settings.TopProcessCount} · обновлено {s.Time:HH:mm:ss} · ГП-статистика {(s.ProcessGpuAvailable ? "доступна" : "недоступна")}";
    }

    // ───────────────────────── Reports ─────────────────────────
    private FrameworkElement BuildReports()
    {
        var panel = new DockPanel();
        var top = new StackPanel();
        top.Children.Add(PageTitle("Игровые сессии", "Автоматические отчёты: средний FPS, худшая секунда, 1% low, температуры и причины троттлинга. Данные хранятся локально."));
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        bar.Children.Add(Margin(MakeButton("Завершить текущую сессию", (_, _) => { _sessions.EndSession(); RefreshReports(); }), 0, 0, 8, 0));
        bar.Children.Add(Margin(MakeButton("Экспорт отчётов .md…", (_, _) => _ = ExportReportsAsync()), 0, 0, 8, 0));
        bar.Children.Add(Margin(MakeButton("Экспорт JSON…", (_, _) => _ = ExportReportsJsonAsync()), 0, 0, 8, 0));
        bar.Children.Add(Margin(MakeButton("Очистить историю", (_, _) => { var r = MessageBox.Show(this, "Удалить сохранённые отчёты игровых сессий?", "SysPulse", MessageBoxButton.YesNo, MessageBoxImage.Question); if (r == MessageBoxResult.Yes) { _sessions.ClearReports(); RefreshReports(); } }), 0, 0, 0, 0));
        top.Children.Add(bar);
        _reportStatus = new TextBlock { Foreground = Muted, FontSize = 12, Margin = new Thickness(2, 0, 0, 10), TextWrapping = TextWrapping.Wrap };
        top.Children.Add(_reportStatus);
        DockPanel.SetDock(top, Dock.Top);
        panel.Children.Add(top);
        _reportRows = new StackPanel();
        panel.Children.Add(new ScrollViewer { Content = _reportRows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        return panel;
    }

    private void RefreshReports()
    {
        if (_reportRows == null) return;
        _reportRows.Children.Clear();
        var reps = _sessions.GetReports();
        var s = _last;
        string active = _sessions.HasActiveSession ? $"Активная сессия: {(string.IsNullOrWhiteSpace(s.FpsLabel) ? "игра" : s.FpsLabel)} · {(s.FpsOk ? Fmt.N(Math.Round(s.Fps)) + " FPS сейчас" : "FPS-поток ещё не активен")} · отчёт автоматически завершится при выходе из игры или через 3 с без кадров." : "Активной игры сейчас нет. Запустите игру с активным FPS-помощником — отчёт появится автоматически.";
        _reportStatus!.Text = active + $"\nСохранено отчётов: {reps.Count}. 1% low считается по секундным FPS-снимкам, если PresentMon не передаёт отдельные времена кадров.";
        if (reps.Count == 0)
        {
            _reportRows.Children.Add(new Border { Background = Panel, BorderBrush = Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(18), Child = new TextBlock { Text = "Отчётов пока нет. Они сохраняются в папке данных SysPulse (session-reports.json).", Foreground = Muted, TextWrapping = TextWrapping.Wrap } });
            return;
        }
        foreach (var r in reps.Take(12))
        {
            var sp = new StackPanel();
            var hdr = new Grid();
            hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            hdr.Children.Add(new TextBlock { Text = r.AppName, FontSize = 17, FontWeight = FontWeights.Bold, Foreground = Ink });
            var when = new TextBlock { Text = $"{r.StartLocal:dd.MM HH:mm} — {r.EndLocal:HH:mm} · {FormatDuration(r.DurationSeconds)}", Foreground = Muted, FontSize = 12 };
            Grid.SetColumn(when, 1); hdr.Children.Add(when);
            sp.Children.Add(hdr);
            var stats = new UniformGrid { Columns = 6, Margin = new Thickness(0, 12, 0, 0) };
            foreach (var (label, value, good) in new[]
            {
                ("Средний FPS", r.AvgFps > 0 ? r.AvgFps.ToString("0.0", CultureInfo.GetCultureInfo("ru-RU")) : "—", true),
                ("Минимум FPS (секунда)", r.MinFps > 0 ? r.MinFps.ToString("0.0", CultureInfo.GetCultureInfo("ru-RU")) : "—", false),
                ("1% low", r.Low1Fps is double l ? l.ToString("0.0", CultureInfo.GetCultureInfo("ru-RU")) : "—", false),
                ("Худший кадр", r.WorstFrameMs is double w ? w.ToString("0.0", CultureInfo.GetCultureInfo("ru-RU")) + " мс" : "—", false),
                ("Темп. ГП макс.", r.GpuTempMaxC is double gt ? gt.ToString("0", CultureInfo.GetCultureInfo("ru-RU")) + "°C" : "—", false),
                ("Троттлинг", r.ThrottleEvents > 0 ? $"{r.ThrottleEvents} соб. · {FormatDuration(r.ThrottleSeconds)}" : "нет", false),
            })
            {
                var cell = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
                cell.Children.Add(new TextBlock { Text = label, FontSize = 10.5, Foreground = Muted });
                cell.Children.Add(new TextBlock { Text = value, FontSize = 17, FontWeight = FontWeights.SemiBold, Foreground = good ? Cyan : Ink, Margin = new Thickness(0, 3, 0, 0) });
                stats.Children.Add(cell);
            }
            sp.Children.Add(stats);
            if (r.ThrottleReasons.Count > 0)
                sp.Children.Add(new TextBlock { Text = "Причины: " + string.Join(" · ", r.ThrottleReasons.Select(t => $"{t.Reason} {FormatDuration(t.Seconds)}")), Foreground = Amber, FontSize = 12, Margin = new Thickness(0, 10, 0, 0) });
            sp.Children.Add(new TextBlock { Text = $"Кадров: {r.Frames} · источник: {(r.Source == "fps-samples" ? "секундные FPS-снимки" : r.Source == "frames" ? "времена кадров" : "нет данных")} · макс. ЦП {r.CpuTempMaxC?.ToString("0", CultureInfo.GetCultureInfo("ru-RU")) ?? "—"}°C", Foreground = Muted, FontSize = 11.5, Margin = new Thickness(0, 10, 0, 0) });
            _reportRows.Children.Add(new Border { Background = Panel, BorderBrush = Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(18, 15, 18, 15), Margin = new Thickness(0, 0, 0, 10), Child = sp });
        }
    }
    private static string FormatDuration(double sec) => sec >= 3600 ? $"{sec / 3600:0.#} ч" : sec >= 60 ? $"{(int)(sec / 60)} мин {sec % 60:0} с" : $"{sec:0} с";

    // ───────────────────────── GPU fans ─────────────────────────
    private TextBlock? _fanCapText, _fanStatusText;
    private string _lhmMessage = "";
    private ComboBox? _fanModeBox;
    private Slider? _fanSlider;
    private TextBlock? _fanSliderText, _fanMaxLabel;
    private TextBox? _fanMaxTempBox, _fanHysteresisBox;

    private FrameworkElement BuildFans()
    {
        var panel = new StackPanel();
        panel.Children.Add(PageTitle("Вентиляторы и охлаждение", "Автоопределение каналов и безопасное управление: видеокарта через NVML, плата и процессор — через LibreHardwareMonitor помощника. Auto всегда возвращает управление прошивке."));
        var info = Card(new StackPanel());
        var isp = (StackPanel)info.Child;
        isp.Children.Add(Section("ДОСТУПНОЕ ОБОРУДОВАНИЕ"));
        _fanCapText = new TextBlock { Foreground = Ink, FontSize = 13, TextWrapping = TextWrapping.Wrap, LineHeight = 21 };
        isp.Children.Add(_fanCapText);
        _fanStatusText = new TextBlock { Foreground = Cyan, FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap };
        isp.Children.Add(_fanStatusText);
        panel.Children.Add(info);

        var ctrl = Card(new StackPanel());
        var sp = (StackPanel)ctrl.Child;
        sp.Children.Add(Section("РЕЖИМ ОХЛАЖДЕНИЯ"));
        var modeRow = FormRow("Режим кулера");
        _fanModeBox = Combo(280, ("Авто · прошивка видеокарты", "auto"), ("Тихий · плавная кривая", "quiet"), ("Игровой · активнее под нагрузкой", "game"), ("Максимум · 100%", "max"), ("Вручную · ползунком", "manual"));
        _fanModeBox.SelectedValue = _settings.FanMode;
        modeRow.Children.Add(_fanModeBox);
        sp.Children.Add(modeRow);
        var sliderRow = FormRow("Обороты вручную");
        _fanSlider = new Slider { Width = 280, Minimum = 30, Maximum = 100, Value = Math.Clamp(_settings.FanManualPercent, 0, 100), TickFrequency = 1, IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center };
        _fanSlider.ValueChanged += (_, _) => { if (_fanSliderText != null) _fanSliderText.Text = $"{Math.Round(_fanSlider.Value)}%"; };
        sliderRow.Children.Add(_fanSlider);
        _fanSliderText = new TextBlock { Text = $"{_settings.FanManualPercent}%", Foreground = Ink, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), Width = 46 };
        sliderRow.Children.Add(_fanSliderText);
        sp.Children.Add(sliderRow);
        var maxRow = FormRow("Аварийный порог температуры, °C");
        _fanMaxTempBox = SmallBox(_settings.FanMaxTempC.ToString(CultureInfo.InvariantCulture)); maxRow.Children.Add(_fanMaxTempBox);
        _fanMaxLabel = new TextBlock { Text = "при достижении принудительно включается Auto", Foreground = Muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) }; maxRow.Children.Add(_fanMaxLabel);
        sp.Children.Add(maxRow);
        var hystRow = FormRow("Гистерезис кривой, °C");
        _fanHysteresisBox = SmallBox(_settings.FanHysteresisC.ToString(CultureInfo.InvariantCulture)); hystRow.Children.Add(_fanHysteresisBox);
        sp.Children.Add(hystRow);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(Margin(MakeButton("Применить режим", (_, _) => ApplyFanFromUi()), 0, 0, 10, 0));
        buttons.Children.Add(Margin(MakeButton("Вернуть авто", (_, _) => ReturnFanAuto()), 0, 0, 0, 0));
        sp.Children.Add(buttons);
        sp.Children.Add(new TextBlock { Text = "Кривые Quiet/Game повышают обороты ступенями с гистерезисом. Manual и Max удерживаются до выбора другого режима. При выходе из SysPulse, потере NVML, перегреве или ошибке команды приложение пытается немедленно вернуть Auto.", Foreground = Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 0) });
        panel.Children.Add(ctrl);

        var hw = Card(new StackPanel());
        var hsp = (StackPanel)hw.Child;
        hsp.Children.Add(Section("АВТООПРЕДЕЛЕНИЕ · ПЛАТА, ПРОЦЕССОР, GPU"));
        _lhmStatus = new TextBlock { Foreground = Ink, FontSize = 13, TextWrapping = TextWrapping.Wrap, LineHeight = 21 };
        hsp.Children.Add(_lhmStatus);
        _lhmRows = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        hsp.Children.Add(_lhmRows);
        var lhmButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        lhmButtons.Children.Add(Margin(MakeButton("Обновить обнаружение", async (_, _) =>
        {
            try { await _lhmFans.DiscoverAsync(); _lhmMessage = "Список каналов обновлён."; }
            catch (Exception ex) { _lhmMessage = "Ошибка обнаружения: " + ex.Message; }
            RefreshFans();
        }), 0, 0, 10, 0));
        lhmButtons.Children.Add(MakeButton("Вернуть все каналы в Auto", async (_, _) =>
        {
            if (_lhmBusy) return;
            _lhmBusy = true;
            try
            {
                var r = await _lhmFans.ReleaseAllAsync();
                _lhmMessage = r.Ok ? "Все каналы, которыми управлял SysPulse, возвращены прошивке." : r.Message;
            }
            catch (Exception ex) { _lhmMessage = "Ошибка возврата Auto: " + ex.Message; }
            finally { _lhmBusy = false; RefreshFans(); }
        }));
        hsp.Children.Add(lhmButtons);
        hsp.Children.Add(new TextBlock { Text = "SysPulse не перехватывает каналы при запуске и не трогает чужие настройки. Вентиляторы платы доступны, только если LHM действительно нашёл управляемые IControl-каналы; неподдерживаемые датчики показываются без ползунка. Аварийный возврат Auto работает и для этих каналов.", Foreground = Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) });
        panel.Children.Add(hw);
        var warning = new TextBlock { Text = "Важно: управление кулером меняет реальные обороты. Нулевой RPM на некоторых картах — штатная остановка вентиляторов при простое. Не отключайте аварийный возврат Auto. Для платы и CPU-кулеров нужны права администратора и поддержка конкретного контроллера в LHM. Изменения в BIOS и программы вроде MSI Afterburner не перезаписываются SysPulse автоматически.", Foreground = Amber, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 4, 4, 0) };
        panel.Children.Add(warning);
        return Scroll(panel);
    }

    private static TextBox SmallBox(string value) => new() { Text = value, Width = 70, Height = 28, Background = Solid("#0A1626"), Foreground = Ink, CaretBrush = Cyan, BorderBrush = Stroke, BorderThickness = new Thickness(1), Padding = new Thickness(7, 3, 7, 3), VerticalContentAlignment = VerticalAlignment.Center };

    private void ApplyFanFromUi()
    {
        if (_fanModeBox == null || _fanSlider == null) return;
        string mode = _fanModeBox.SelectedValue as string ?? "auto";
        int manual = (int)Math.Round(_fanSlider.Value);
        if (!double.TryParse(_fanMaxTempBox?.Text?.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double maxT)) maxT = 80;
        if (!double.TryParse(_fanHysteresisBox?.Text?.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double hyst)) hyst = 3;
        _settings.FanMode = mode; _settings.FanManualPercent = Math.Clamp(manual, 0, 100);
        _settings.FanMaxTempC = Math.Clamp((int)Math.Round(maxT), 60, 95); _settings.FanHysteresisC = Math.Clamp((int)Math.Round(hyst), 0, 15);
        SaveApply();
        _monitor.SetGpuFanPolicy(mode, manual, _settings.FanMaxTempC, _settings.FanHysteresisC);
        RefreshFans();
    }
    private void ReturnFanAuto()
    {
        _settings.FanMode = "auto"; SaveApply();
        if (_fanModeBox != null && _fanModeBox.Items.Count > 0) _fanModeBox.SelectedIndex = 0;
        _monitor.SetGpuFanPolicy("auto", _settings.FanManualPercent, _settings.FanMaxTempC, _settings.FanHysteresisC);
        RefreshFans();
    }
    private void RefreshFans()
    {
        if (_fanCapText == null) return;
        var s = _monitor.Latest;
        var cap = _monitor.Gpu.GetFanControlCapability();
        if (!s.GpuOk && !s.GpuRecovering)
            _fanCapText!.Text = "NVML сейчас не отвечает. Как только драйвер и видеокарта станут доступны, SysPulse автоматически повторит подключение.\n" + s.GpuStatus;
        else if (!cap.Supported)
            _fanCapText!.Text = $"Видеокарта: {(string.IsNullOrWhiteSpace(s.GpuTitle) ? "NVIDIA GPU" : s.GpuTitle)} · драйвер {s.GpuDriverVersion}\nУправление кулером недоступно: {cap.Message}";
        else
            _fanCapText!.Text = $"Видеокарта: {s.GpuTitle} · драйвер {s.GpuDriverVersion}\nВентиляторов: {cap.FanCount} · диапазон {cap.MinPercent}–{cap.MaxPercent}% · сейчас {Fmt.N(Math.Round(s.GpuFanPercent))}% / {Fmt.N(Math.Round(s.GpuFanRpm))} RPM · политика {(cap.CurrentPolicy == FanPolicy.Manual ? "ручная" : "автоматическая")}\nАвтовозврат прошивке: {(cap.AutoRestoreSupported ? "поддерживается" : "не подтверждён драйвером")}";
        _fanStatusText!.Text = "Текущий режим SysPulse: " + _monitor.GpuFanStatus;
        _fanStatusText.Foreground = _monitor.GpuFanMode == "auto" ? Good : Cyan;
        if (_fanSlider != null && cap.Supported) { _fanSlider.Minimum = Math.Max(0, cap.MinPercent); _fanSlider.Maximum = Math.Max(cap.MinPercent + 1, cap.MaxPercent); }
        RefreshHardwareFans();
    }

    private void RefreshHardwareFans()
    {
        if (_lhmStatus == null || _lhmRows == null) return;
        var snap = _lhmFans.Snapshot;
        var live = _monitor.Latest;
        var inv = live?.HardwareInventory ?? new List<string>();
        bool helper = _monitor.Helper.IsConnected;
        int controlled = snap.Devices.Count(d => d.Available);
        string status;
        if (!helper)
            status = "Помощник датчиков не запущен. Каналы платы и процессора появятся после его запуска; видеокарта выше управляется напрямую через NVML.";
        else if (!_lhmFans.IsConnected)
            status = string.IsNullOrWhiteSpace(snap.Error) ? "Подключение к помощнику…" : snap.Error;
        else if (snap.Devices.Count == 0)
            status = "Помощник работает. LHM не нашёл ни одного канала вентиляторов с управлением для этого оборудования. Датчики только для чтения не получают ползунок.";
        else
            status = $"Подключено · режим {snap.Mode.ToDisplayName()} · управляемых каналов: {controlled} из {snap.Devices.Count} обнаруженных";
        if (inv.Count > 0)
        {
            string names = string.Join(" · ", inv.Select(raw =>
            {
                int bar = raw.IndexOf('|');
                string kind = bar > 0 ? raw[..bar] : "";
                string name = bar > 0 ? raw[(bar + 1)..] : raw;
                string label = kind switch
                {
                    "Cpu" => "процессор", "Motherboard" => "плата", "SuperIO" => "SuperIO",
                    "GpuNvidia" or "GpuAmd" or "GpuIntel" => "видеокарта", "Storage" => "накопитель",
                    _ => kind,
                };
                return label.Length > 0 ? $"{label}: {name}" : name;
            }));
            status += "\nКомпоненты: " + names;
        }
        if (_lhmMessage.Length > 0) status += "\n" + _lhmMessage;
        _lhmStatus.Text = status;
        _lhmStatus.Foreground = helper && _lhmFans.IsConnected ? Ink : Muted;

        var devices = snap.Devices;
        string sig = string.Join("|", devices.Select(d => $"{d.Id}^{d.Name}^{d.Available}^{d.MinPercent:0.#}^{d.MaxPercent:0.#}"));
        if (!string.Equals(sig, _lhmRowsSig, StringComparison.Ordinal))
        {
            _lhmRowsSig = sig;
            _lhmRows.Children.Clear();
            _lhmControls.Clear();
            foreach (var d in devices)
            {
                var block = new StackPanel { Margin = new Thickness(0, 7, 0, 5) };
                var head = new Grid();
                head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var state = new TextBlock { Foreground = Muted, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
                Grid.SetColumn(state, 1);
                head.Children.Add(new TextBlock { Text = d.Name, Foreground = Ink, FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                head.Children.Add(state);
                block.Children.Add(head);
                if (!d.Available)
                {
                    state.Text = "только чтение · " + (d.UnavailableReason.Length > 0 ? d.UnavailableReason : "управление не поддерживается");
                    _lhmControls[d.Id] = (null!, null!, state);
                }
                else
                {
                    var ctl = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 5, 0, 0) };
                    double lo = Math.Max(d.MinPercent, _lhmFans.Options.MinimumManualPercent);
                    double hi = Math.Max(lo + 1, d.MaxPercent);
                    var slider = new Slider { Width = 250, Minimum = lo, Maximum = hi, TickFrequency = 1, IsSnapToTickEnabled = true, Value = Math.Clamp(d.CurrentPercent ?? d.AppliedPercent ?? 50, lo, hi), VerticalAlignment = VerticalAlignment.Center };
                    var value = new TextBlock { Text = $"{Math.Round(slider.Value)}%", Foreground = Ink, Width = 48, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
                    slider.ValueChanged += (_, _) => value.Text = $"{Math.Round(slider.Value)}%";
                    string id = d.Id;
                    var apply = MakeButton("Применить", (_, _) => _ = ApplyLhmChannelAsync(id, slider.Value));
                    apply.Height = 28;
                    ctl.Children.Add(slider);
                    ctl.Children.Add(value);
                    ctl.Children.Add(Margin(apply, 8, 0, 0, 0));
                    block.Children.Add(ctl);
                    _lhmControls[d.Id] = (slider, value, state);
                }
                _lhmRows.Children.Add(block);
            }
        }
        foreach (var d in devices)
        {
            if (!_lhmControls.TryGetValue(d.Id, out var ctl) || !d.Available) continue;
            string mode = d.Mode switch
            {
                "software" => $"программно{(d.AppliedPercent.HasValue ? $" {d.AppliedPercent.Value:0.#}%" : "")}",
                "auto" => "Auto · прошивка",
                "undefined" => "прошивка · SysPulse не перехватывал",
                _ => d.Mode,
            };
            string current = d.CurrentPercent is double cur ? $"{cur:0.#}%" : "нет датчика %";
            if (d.Rpm is double rpm) current += $" · {rpm:0} об/мин";
            ctl.State.Text = $"{current} · {mode}";
            if (!ctl.Slider.IsMouseCaptureWithin && !ctl.Slider.IsKeyboardFocusWithin)
            {
                double want = Math.Clamp(d.AppliedPercent ?? d.CurrentPercent ?? ctl.Slider.Value, ctl.Slider.Minimum, ctl.Slider.Maximum);
                if (Math.Abs(ctl.Slider.Value - want) > 0.01) ctl.Slider.Value = want;
            }
        }
    }

    private async Task ApplyLhmChannelAsync(string id, double percent)
    {
        if (_lhmBusy) return;
        _lhmBusy = true;
        try
        {
            var r = await _lhmFans.ApplyManualAsync(id, Math.Round(percent));
            _lhmMessage = r.Message;
        }
        catch (Exception ex) { _lhmMessage = "Ошибка управления каналом: " + ex.Message; }
        finally { _lhmBusy = false; if (IsVisible) RefreshFans(); }
    }

    // ───────────────────────── HID batteries ─────────────────────────
    private FrameworkElement BuildBatteries()
    {
        var panel = new StackPanel();
        panel.Children.Add(PageTitle("Беспроводные батареи HID", "Уровень заряда совместимых USB/Bluetooth HID-устройств: мыши, клавиатуры, геймпады. Чтение идёт в фоне и не блокирует интерфейс."));
        _batteryStatus = new TextBlock { Foreground = Muted, FontSize = 12, Margin = new Thickness(2, 0, 0, 12), TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(_batteryStatus);
        _batteryRows = new StackPanel();
        panel.Children.Add(_batteryRows);
        return Scroll(panel);
    }

    private async Task RefreshBatteriesAsync()
    {
        if (_batteryBusy || _batteryRows == null) return;
        _batteryBusy = true;
        try
        {
            await Task.Yield();
            var devices = _monitor.Latest?.WirelessBatteries ?? WirelessBatteryService.LatestDevices;
            if (!IsVisible || _batteryRows == null) return;
            _batteryRows.Children.Clear();
            _batteryStatus!.Text = $"Обновлено {DateTime.Now:HH:mm:ss} · устройств с зарядом: {devices.Count}";
            if (devices.Count == 0)
            {
                _batteryRows.Children.Add(new Border { Background = Panel, BorderBrush = Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(18), Child = new TextBlock { Text = "Устройства с переданным уровнем заряда не найдены. Это нормально, если мышь/клавиатура подключены по проводу, выключены или их прошивка не сообщает заряд через HID. Проводные устройства и Bluetooth-батареи с ненативным протоколом не показываются, чтобы не выводить выдуманные проценты.", Foreground = Muted, TextWrapping = TextWrapping.Wrap } });
                return;
            }
            foreach (var d in devices)
            {
                double pct = d.Percent ?? 0;
                Brush color = pct <= 15 ? Bad : pct <= 35 ? Amber : Good;
                var g = new Grid();
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var icon = new Border { Width = 48, Height = 48, CornerRadius = new CornerRadius(13), Background = Solid("#122C42"), Child = new TextBlock { Text = pct <= 15 ? "!" : "HID", Foreground = color, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 } };
                g.Children.Add(icon);
                var mid = new StackPanel { Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                mid.Children.Add(new TextBlock { Text = d.Name, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Ink, TextTrimming = TextTrimming.CharacterEllipsis });
                string kind = System.Text.RegularExpressions.Regex.IsMatch(d.Name, "key|клавиат|keyboard|kb", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                    ? "Клавиатура" : System.Text.RegularExpressions.Regex.IsMatch(d.Name, "head|наушник|audio|buds", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? "Наушники" : "Мышь";
                string state = d.IsCharging == true ? "заряжается" : d.Status == WirelessBatteryStatus.Sleeping ? "спит или выключена" : d.Status == WirelessBatteryStatus.NotResponding ? "нет ответа" : d.Status == WirelessBatteryStatus.Ok ? "от батареи" : d.Status;
                mid.Children.Add(new TextBlock { Text = $"{kind} · {state}", Foreground = Muted, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
                var bar = new ProgressBar { Minimum = 0, Maximum = 100, Value = pct, Height = 7, Width = 230, Foreground = color, Background = Solid("#1B3048"), BorderThickness = new Thickness(0), Margin = new Thickness(0, 7, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
                mid.Children.Add(bar);
                Grid.SetColumn(mid, 1); g.Children.Add(mid);
                var val = new TextBlock { Text = d.Percent.HasValue ? $"{d.Percent.Value}%" : d.Status, FontSize = 25, FontWeight = FontWeights.Bold, Foreground = color, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0), FontFamily = new FontFamily("Bahnschrift, Segoe UI") };
                Grid.SetColumn(val, 2); g.Children.Add(val);
                _batteryRows.Children.Add(new Border { Background = Panel, BorderBrush = Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(16, 13, 18, 13), Margin = new Thickness(0, 0, 0, 10), Child = g });
            }
        }
        catch (Exception ex) { if (_batteryStatus != null) _batteryStatus.Text = "Не удалось опросить HID-устройства: " + ex.Message; }
        finally { _batteryBusy = false; }
    }

    // ───────────────────────── Quick settings ─────────────────────────
    private FrameworkElement BuildQuickSettings()
    {
        var panel = new StackPanel();
        panel.Children.Add(PageTitle("Быстрые настройки", "Применяются сразу и сохраняются в settings.json. Полный набор параметров — в основном окне настроек."));
        panel.Children.Add(BuildUpdatesCard());
        var card2 = Card(new StackPanel());
        var sp2 = (StackPanel)card2.Child;
        sp2.Children.Add(Section("ТРЕЙ И ГОРЯЧИЕ КЛАВИШИ"));
        var trayRow = FormRow("Значок в системном трее");
        var tray = Combo(260, ("Логотип SysPulse", "default"), ("Температура GPU", "gpu_temp"), ("Температура CPU", "cpu_temp"), ("Занятость RAM", "ram"));
        tray.SelectedValue = _settings.TrayIconMode;
        tray.SelectionChanged += (_, _) => { if (!_ready) return; if (tray.SelectedValue is string m) { _settings.TrayIconMode = m; SaveApply(); } };
        trayRow.Children.Add(tray);
        sp2.Children.Add(trayRow);
        sp2.Children.Add(Toggle("Глобальные горячие клавиши включены", _settings.HotkeysEnabled, v => { _settings.HotkeysEnabled = v; SaveApply(); }));
        sp2.Children.Add(HotkeyRow("Настройки", _settings.HotkeySettings, v => _settings.HotkeySettings = v));
        sp2.Children.Add(HotkeyRow("Быстрый режим (сквозь окна)", _settings.HotkeyClickThrough, v => _settings.HotkeyClickThrough = v));
        sp2.Children.Add(HotkeyRow("Свернуть в компактную полоску", _settings.HotkeyToggleCompact, v => _settings.HotkeyToggleCompact = v));
        _hkStatus = new TextBlock { Foreground = Muted, FontSize = 12, Margin = new Thickness(0, 6, 0, 0) };
        sp2.Children.Add(_hkStatus);
        panel.Children.Add(card2);

        var card3 = Card(new StackPanel());
        var sp3 = (StackPanel)card3.Child;
        sp3.Children.Add(Section("ДИАГНОСТИКА И ДАННЫЕ"));
        var pollRow = FormRow("Обновление датчиков");
        var poll = Combo(180, ("250 мс · максимум отзывчивости", 250), ("500 мс", 500), ("1000 мс · баланс", 1000), ("2000 мс · экономия", 2000));
        poll.SelectedValue = _settings.PollIntervalMs;
        poll.SelectionChanged += (_, _) => { if (!_ready) return; if (poll.SelectedValue is int ms) { _settings.PollIntervalMs = ms; SaveApply(); } };
        pollRow.Children.Add(poll);
        sp3.Children.Add(pollRow);
        var historyRow = FormRow("История графиков в памяти");
        var hist = Combo(180, ("15 минут", 15), ("30 минут", 30), ("60 минут", 60), ("120 минут", 120), ("240 минут", 240), ("720 минут", 720));
        hist.SelectedValue = _settings.HistoryMinutes;
        hist.SelectionChanged += (_, _) => { if (!_ready) return; if (hist.SelectedValue is int mins) { _settings.HistoryMinutes = mins; SaveApply(); } };
        historyRow.Children.Add(hist);
        sp3.Children.Add(historyRow);
        sp3.Children.Add(Toggle("Запуск вентиляторов при старте SysPulse (только для поддерживаемых карт)", _settings.FanApplyOnStart, v => { _settings.FanApplyOnStart = v; SaveApply(); }));
        var open = MakeButton("Открыть полные настройки", (_, _) => SelectPage(7));
        open.HorizontalAlignment = HorizontalAlignment.Left; open.Margin = new Thickness(0, 14, 0, 0);
        sp3.Children.Add(open);
        panel.Children.Add(card3);
        return Scroll(panel);
    }
    private FrameworkElement BuildUpdatesCard()
    {
        var sp = new StackPanel();
        sp.Children.Add(Section("ОБНОВЛЕНИЯ SYSPULSE"));
        string current = UpdateCheckResult.Format(UpdateService.CurrentVersion);
        _updateStatus = new TextBlock
        {
            Text = $"Установлена версия {current}. Кнопка проверит последний релиз на GitHub.",
            Foreground = Muted, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10),
        };
        sp.Children.Add(_updateStatus);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        _updateCheckButton = MakeButton("Проверить обновления", (_, _) => _ = CheckUpdatesAsync());
        buttons.Children.Add(_updateCheckButton);
        _updateInstallButton = MakeButton("Скачать и установить", (_, _) => _ = InstallUpdateAsync());
        _updateInstallButton.Margin = new Thickness(10, 0, 0, 0);
        _updateInstallButton.Background = Solid("#0E3B4E");
        _updateInstallButton.BorderBrush = Cyan;
        _updateInstallButton.Foreground = Solid("#ECFEFF");
        _updateInstallButton.Visibility = Visibility.Collapsed;
        buttons.Children.Add(_updateInstallButton);
        var releases = MakeButton("Открыть релизы на GitHub", (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(_updateInfo?.ReleaseUrl ?? UpdateService.ReleasesPage) { UseShellExecute = true }); } catch { }
        });
        releases.Margin = new Thickness(10, 0, 0, 0);
        buttons.Children.Add(releases);
        sp.Children.Add(buttons);
        _updateNotes = new TextBlock
        {
            Foreground = Ink, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0),
            Visibility = Visibility.Collapsed, LineHeight = 18,
        };
        sp.Children.Add(_updateNotes);
        return Card(sp);
    }

    private async Task CheckUpdatesAsync()
    {
        if (_updateBusy) return;
        _updateBusy = true;
        if (_updateCheckButton != null) _updateCheckButton.IsEnabled = false;
        if (_updateInstallButton != null) _updateInstallButton.Visibility = Visibility.Collapsed;
        if (_updateNotes != null) _updateNotes.Visibility = Visibility.Collapsed;
        if (_updateStatus != null) { _updateStatus.Text = "Проверяем GitHub Releases…"; _updateStatus.Foreground = Muted; }
        try
        {
            var info = await UpdateService.CheckAsync();
            _updateInfo = info;
            if (_updateStatus != null)
            {
                _updateStatus.Text = info.Message;
                _updateStatus.Foreground = !info.Ok ? Bad : info.UpdateAvailable ? Good : Muted;
            }
            if (info.Ok && info.UpdateAvailable)
            {
                bool canInstall = info.Installer != null && info.Checksums != null;
                if (_updateInstallButton != null)
                {
                    _updateInstallButton.Content = $"Установить {info.LatestText}";
                    _updateInstallButton.Visibility = canInstall ? Visibility.Visible : Visibility.Collapsed;
                }
                if (_updateNotes != null)
                {
                    string notes = UpdateService.NotesPreview(info);
                    string head = string.IsNullOrWhiteSpace(notes) ? "" : "\n\nЧто нового:\n" + notes;
                    _updateNotes.Text = (canInstall
                        ? "Установщик будет скачан с GitHub, проверен по SHA-256, после чего SysPulse закроется, обновится и запустится заново."
                        : "EXE-установщик для этой версии пока не приложен к релизу — его можно скачать со страницы релиза.") + head;
                    _updateNotes.Visibility = Visibility.Visible;
                }
            }
        }
        catch (Exception ex)
        {
            if (_updateStatus != null) { _updateStatus.Text = "Ошибка проверки: " + ex.Message; _updateStatus.Foreground = Bad; }
        }
        finally
        {
            _updateBusy = false;
            if (_updateCheckButton != null) _updateCheckButton.IsEnabled = true;
        }
    }

    private async Task InstallUpdateAsync()
    {
        if (_updateBusy || _updateInfo is not { Ok: true, UpdateAvailable: true } info || info.Installer == null) return;
        var answer = MessageBox.Show(this,
            $"Скачать и установить SysPulse {info.LatestText}?\n\nТекущая версия будет закрыта, установщик заменит файлы и запустит новую версию. Настройки сохранятся.",
            "SysPulse · обновление", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        _updateBusy = true;
        if (_updateCheckButton != null) _updateCheckButton.IsEnabled = false;
        if (_updateInstallButton != null) _updateInstallButton.IsEnabled = false;
        try
        {
            if (_updateStatus != null) { _updateStatus.Text = "Скачиваем установщик с GitHub… 0%"; _updateStatus.Foreground = Cyan; }
            var progress = new Progress<double>(pct =>
            {
                if (_updateStatus != null) _updateStatus.Text = $"Скачиваем установщик с GitHub… {pct:0}%";
            });
            string path = await UpdateService.DownloadInstallerAsync(info, progress);
            if (_updateStatus != null) { _updateStatus.Text = "SHA-256 подтверждён. Запускаем установщик…"; _updateStatus.Foreground = Good; }
            if (_installUpdate != null) _installUpdate(path);
            else UpdateService.ScheduleInstaller(path);
        }
        catch (Exception ex)
        {
            if (_updateStatus != null) { _updateStatus.Text = "Не удалось установить обновление: " + ex.Message; _updateStatus.Foreground = Bad; }
            _updateBusy = false;
            if (_updateCheckButton != null) _updateCheckButton.IsEnabled = true;
            if (_updateInstallButton != null) _updateInstallButton.IsEnabled = true;
        }
    }
    private TextBlock? _hkStatus;
    private TextBlock? _updateStatus;
    private TextBlock? _updateNotes;
    private Button? _updateCheckButton;
    private Button? _updateInstallButton;
    private UpdateCheckResult? _updateInfo;
    private bool _updateBusy;
    private FrameworkElement HotkeyRow(string label, string value, Action<string> set)
    {
        var row = FormRow(label);
        var tb = new TextBox { Text = value, Width = 160, Height = 30, Background = Solid("#0A1626"), Foreground = Ink, CaretBrush = Cyan, BorderBrush = Stroke, BorderThickness = new Thickness(1), Padding = new Thickness(8, 4, 8, 4), VerticalContentAlignment = VerticalAlignment.Center };
        row.Children.Add(tb);
        var btn = MakeButton("Применить", (_, _) =>
        {
            if (!HotkeyBinding.TryParse(tb.Text, out var parsed)) { if (_hkStatus != null) { _hkStatus.Text = "Некорректное сочетание. Пример: Ctrl+Alt+S"; _hkStatus.Foreground = Bad; } return; }
            tb.Text = parsed.Text; set(parsed.Text); _settings.HotkeysEnabled = true; SaveApply();
            if (_hkStatus != null) { _hkStatus.Text = $"Сохранено: {label} → {parsed.Text}. Если клавиши заняты другим приложением, Windows не даст их зарегистрировать."; _hkStatus.Foreground = Good; }
        });
        btn.Margin = new Thickness(8, 0, 0, 0);
        row.Children.Add(btn);
        return row;
    }
    private void SaveApply() { _settings.Normalize(); _apply(); }

    // ───────────────────────── Export ─────────────────────────
    private string SuggestPath(string name) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SysPulse", name);
    private async Task ExportCsvAsync()
    {
        var dlg = new SaveFileDialog { Title = "Экспорт истории SysPulse", Filter = "CSV · таблица (*.csv)|*.csv", FileName = $"SysPulse-history-{DateTime.Now:yyyyMMdd-HHmm}.csv", InitialDirectory = Directory.Exists(Path.GetDirectoryName(_settings.LastCsvDirectory)) ? Path.GetDirectoryName(_settings.LastCsvDirectory) : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)) };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            await _journal.ExportCsvToFileAsync(dlg.FileName);
            _settings.LastCsvDirectory = dlg.FileName; SaveApply();
            MessageBox.Show(this, $"Сохранено записей: {_journal.Count}.\n{dlg.FileName}", "SysPulse · экспорт", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) { MessageBox.Show(this, "Не удалось сохранить CSV: " + ex.Message, "SysPulse", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
    private async Task ExportReportsAsync()
    {
        var reps = _sessions.GetReports();
        var dlg = new SaveFileDialog { Title = "Экспорт отчётов SysPulse", Filter = "Markdown (*.md)|*.md", FileName = $"SysPulse-sessions-{DateTime.Now:yyyyMMdd}.md" };
        if (dlg.ShowDialog(this) != true) return;
        var sb = new StringBuilder();
        sb.AppendLine("# SysPulse · отчёты игровых сессий").AppendLine();
        sb.AppendLine($"Сформировано: {DateTime.Now:yyyy-MM-dd HH:mm:ss}. Отчётов: {reps.Count}.").AppendLine();
        foreach (var r in reps)
        {
            sb.AppendLine($"## {r.AppName} — {r.StartLocal:yyyy-MM-dd HH:mm} … {r.EndLocal:HH:mm}").AppendLine();
            sb.AppendLine($"- Длительность: {FormatDuration(r.DurationSeconds)}");
            sb.AppendLine($"- Средний FPS: {r.AvgFps:0.0}; худшая секунда: {r.MinFps:0.0}; 1% low: {(r.Low1Fps?.ToString("0.0") ?? "н/д")}");
            sb.AppendLine($"- Худший кадр: {(r.WorstFrameMs?.ToString("0.0") ?? "н/д")} мс; кадров: {r.Frames}; источник: {r.Source}");
            sb.AppendLine($"- GPU: макс. {r.GpuTempMaxC?.ToString("0.0") ?? "н/д"}°C, средняя {r.GpuTempAvgC?.ToString("0.0") ?? "н/д"}°C; CPU: макс. {r.CpuTempMaxC?.ToString("0.0") ?? "н/д"}°C");
            sb.AppendLine($"- Троттлинг: событий {r.ThrottleEvents}, около {r.ThrottleSeconds:0} с" + (r.ThrottleReasons.Count > 0 ? " (" + string.Join(", ", r.ThrottleReasons.Select(t => $"{t.Reason}: {t.Events}") ) + ")" : ""));
            sb.AppendLine();
        }
        try { await HistoryJournal.AtomicWriteAllTextAsync(dlg.FileName, sb.ToString()); MessageBox.Show(this, "Отчёты сохранены:\n" + dlg.FileName, "SysPulse", MessageBoxButton.OK, MessageBoxImage.Information); }
        catch (Exception ex) { MessageBox.Show(this, "Не удалось сохранить отчёты: " + ex.Message, "SysPulse", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
    private async Task ExportReportsJsonAsync()
    {
        var dlg = new SaveFileDialog { Title = "Экспорт отчётов SysPulse", Filter = "JSON (*.json)|*.json", FileName = $"SysPulse-sessions-{DateTime.Now:yyyyMMdd}.json" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var reps = _sessions.GetReports();
            string json = System.Text.Json.JsonSerializer.Serialize(reps, new System.Text.Json.JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });
            await HistoryJournal.AtomicWriteAllTextAsync(dlg.FileName, json);
            MessageBox.Show(this, $"Сохранено отчётов: {reps.Count}.\n{dlg.FileName}", "SysPulse", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) { MessageBox.Show(this, "Не удалось сохранить JSON: " + ex.Message, "SysPulse", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    // ───────────────────────── UI helpers ─────────────────────────
    private static SolidColorBrush Solid(string hex) => (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
    private static Thickness Th(double l, double t, double r, double b) => new(l, t, r, b);
    private static new FrameworkElement Margin(FrameworkElement e, double l, double t, double r, double b) { e.Margin = Th(l, t, r, b); return e; }
    private static StackPanel PageTitle(string title, string subtitle)
    {
        var sp = new StackPanel { Margin = Th(2, 2, 2, 16) };
        sp.Children.Add(new TextBlock { Text = title, FontSize = 21, FontWeight = FontWeights.Bold, Foreground = Ink });
        sp.Children.Add(new TextBlock { Text = subtitle, FontSize = 12, Foreground = Muted, Margin = Th(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap });
        return sp;
    }
    private static Border Card(UIElement child) => new() { Background = Panel, BorderBrush = Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = Th(18, 15, 18, 15), Margin = Th(0, 0, 0, 12), Child = child };
    private static TextBlock Section(string text) => new() { Text = text, FontSize = 11.5, FontWeight = FontWeights.Bold, Foreground = Cyan, Margin = Th(0, 0, 0, 10) };
    private static ScrollViewer Scroll(UIElement child) => new() { Content = child, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 8, 0) };
    private static Button MakeButton(string text, RoutedEventHandler click)
    {
        var b = new Button { Content = text, Height = 32, Padding = Th(13, 0, 13, 0), FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = Ink, Background = Panel2, BorderBrush = Stroke, BorderThickness = new Thickness(1), Cursor = System.Windows.Input.Cursors.Hand };
        b.Click += click; return b;
    }
    private static CheckBox Toggle(string text, bool value, Action<bool> changed)
    {
        var cb = new CheckBox { Content = text, IsChecked = value, Foreground = Ink, FontSize = 13, Margin = Th(0, 6, 0, 10), VerticalContentAlignment = VerticalAlignment.Center };
        cb.Click += (_, _) => changed(cb.IsChecked == true); return cb;
    }
    private static StackPanel FormRow(string label)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = Th(0, 5, 0, 5) };
        var tb = new TextBlock { Text = label, Foreground = Ink, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Width = 300 };
        row.Children.Add(tb);
        return row;
    }
    private static ComboBox Combo(double width, params (string Label, object Value)[] options)
    {
        var cb = new ComboBox { Width = width, Height = 30, Background = Solid("#0A1626"), Foreground = Ink, BorderBrush = Stroke, BorderThickness = new Thickness(1), FontSize = 12.5, VerticalContentAlignment = VerticalAlignment.Center, SelectedValuePath = "Tag" };
        foreach (var (label, value) in options) cb.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        return cb;
    }

    private void InstallDarkTemplates()
    {
        const string ns = "xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'";
        var item = (Style)System.Windows.Markup.XamlReader.Parse($@"
<Style {ns} TargetType='ComboBoxItem'>
  <Setter Property='Foreground' Value='#F1F5F9'/>
  <Setter Property='Background' Value='Transparent'/>
  <Setter Property='Padding' Value='11,7'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='ComboBoxItem'>
        <Border x:Name='Bd' Background='{{TemplateBinding Background}}' Padding='{{TemplateBinding Padding}}' CornerRadius='6'>
          <ContentPresenter/>
        </Border>
        <ControlTemplate.Triggers>
          <Trigger Property='IsHighlighted' Value='True'><Setter TargetName='Bd' Property='Background' Value='#1A3C55'/></Trigger>
          <Trigger Property='IsSelected' Value='True'><Setter TargetName='Bd' Property='Background' Value='#12384D'/></Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>");
        var combo = (Style)System.Windows.Markup.XamlReader.Parse($@"
<Style {ns} TargetType='ComboBox'>
  <Setter Property='Foreground' Value='#F1F5F9'/>
  <Setter Property='Background' Value='#0A1626'/>
  <Setter Property='BorderBrush' Value='#2B506E'/>
  <Setter Property='BorderThickness' Value='1'/>
  <Setter Property='FontSize' Value='12.5'/>
  <Setter Property='ItemContainerStyle' Value='{{x:Null}}'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='ComboBox'>
        <Grid>
          <ToggleButton x:Name='ToggleButton' Focusable='False' ClickMode='Press' IsChecked='{{Binding IsDropDownOpen, RelativeSource={{RelativeSource TemplatedParent}}, Mode=TwoWay}}'>
            <ToggleButton.Template>
              <ControlTemplate TargetType='ToggleButton'>
                <Border x:Name='Bd' Background='#0A1626' BorderBrush='#2B506E' BorderThickness='1' CornerRadius='8'>
                  <Border.Background><SolidColorBrush Color='#0A1626'/></Border.Background>
                </Border>
                <ControlTemplate.Triggers>
                  <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Bd' Property='BorderBrush' Value='#22D3EE'/></Trigger>
                  <Trigger Property='IsChecked' Value='True'><Setter TargetName='Bd' Property='BorderBrush' Value='#22D3EE'/></Trigger>
                </ControlTemplate.Triggers>
              </ControlTemplate>
            </ToggleButton.Template>
          </ToggleButton>
          <ContentPresenter IsHitTestVisible='False' Content='{{TemplateBinding SelectionBoxItem}}' ContentTemplate='{{TemplateBinding SelectionBoxItemTemplate}}' Margin='12,0,32,0' VerticalAlignment='Center' HorizontalAlignment='Left' TextElement.Foreground='#F1F5F9'/>
          <Path Data='M 0 0 L 4.5 4.5 L 9 0' Stroke='#22D3EE' StrokeThickness='1.8' StrokeStartLineCap='Round' StrokeEndLineCap='Round' HorizontalAlignment='Right' VerticalAlignment='Center' Margin='0,0,13,0' IsHitTestVisible='False'/>
          <Popup x:Name='PART_Popup' Placement='Bottom' IsOpen='{{TemplateBinding IsDropDownOpen}}' AllowsTransparency='True' Focusable='False' PopupAnimation='Fade'>
            <Border Background='#0E2034' BorderBrush='#274B68' BorderThickness='1' CornerRadius='9' MinWidth='{{Binding ActualWidth, ElementName=ToggleButton}}' MaxHeight='330' Padding='4' Margin='0,4,0,0'>
              <Border.Effect><DropShadowEffect BlurRadius='18' ShadowDepth='5' Opacity='0.45' Color='#000000'/></Border.Effect>
              <ScrollViewer VerticalScrollBarVisibility='Auto'><ItemsPresenter/></ScrollViewer>
            </Border>
          </Popup>
        </Grid>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>");
        Resources[typeof(ComboBoxItem)] = item;
        Resources[typeof(ComboBox)] = combo;
    }

    private static ControlTemplate NavButtonTemplate()
    {
        const string ns = "xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'";
        return (ControlTemplate)System.Windows.Markup.XamlReader.Parse($@"
<ControlTemplate {ns} TargetType='Button'>
  <Border x:Name='Bd' Background='{{TemplateBinding Background}}' BorderBrush='{{TemplateBinding BorderBrush}}' BorderThickness='{{TemplateBinding BorderThickness}}' CornerRadius='11' Padding='{{TemplateBinding Padding}}'>
    <ContentPresenter VerticalAlignment='Center' HorizontalAlignment='{{TemplateBinding HorizontalContentAlignment}}' RecognizesAccessKey='True'/>
  </Border>
  <ControlTemplate.Triggers>
    <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Bd' Property='Background' Value='#10283D'/></Trigger>
    <Trigger Property='IsPressed' Value='True'><Setter TargetName='Bd' Property='Background' Value='#16425A'/></Trigger>
  </ControlTemplate.Triggers>
</ControlTemplate>");
    }
}
