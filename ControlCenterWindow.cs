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
using System.Windows.Shell;
using System.Windows.Interop;
using Microsoft.Win32;
using PulseEye.Controls;
using PulseEye.Services;
using PulseEye.Services.Fans;
using Color = System.Windows.Media.Color;
using Brush = System.Windows.Media.Brush;
using FontFamily = System.Windows.Media.FontFamily;
using Button = System.Windows.Controls.Button;
using Path = System.IO.Path;

namespace PulseEye;

/// <summary>Центр управления PulseEye: диагностика, история, процессы, отчёты, вентиляторы, веб-панель, профили игр и настройки.</summary>
public sealed class ControlCenterWindow : Window
{
    public const int SettingsTabIndex = 8;

    private readonly MonitorService _monitor;
    private readonly HistoryJournal _journal;
    private readonly SessionAnalyzer _sessions;
    private readonly AppSettings _settings;
    private readonly Action _apply;
    private readonly Action _openSettings;
    private readonly Action _requestHelper;
    private readonly Func<string, bool>? _installUpdate;
    private readonly AlertService? _alerts;
    private readonly WebPanelServer? _webPanel;
    private readonly GameProfileService? _profiles;
    private readonly DispatcherTimer _timer;
    private StackPanel? _batteryRows;
    private TextBlock? _batteryStatus;
    private readonly FanControlService _lhmFans;
    private bool _lhmBusy, _syncingLhm;
    /// <summary>Обороты, выбранные ползунком, но ещё не применённые.</summary>
    private readonly Dictionary<string, double> _lhmPending = new();
    private StackPanel? _lhmRows;
    private TextBlock? _lhmStatus;
    private string _lhmRowsSig = "";
    private int _activeTab;
    private string _lastQrUrl = "";
    private readonly Dictionary<string, (Slider? Slider, TextBlock State)> _lhmControls = new();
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
        // UI proposal B: Aurora Glass.
        Bg = MultiGrad(0, "#071021", "#101631", "#191538", "#12132B");
        Panel = Solid("#101B31"); Panel2 = Solid("#192744"); Stroke = Solid("#334A72");
        Ink = Solid("#F7F8FF"); Muted = Solid("#A8B6D8"); Cyan = Solid("#A99BFF");
        Good = Solid("#48E8C2"); Amber = Solid("#FFD166"); Bad = Solid("#FF7A9C");
        return;
#pragma warning disable CS0162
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
#pragma warning restore CS0162
    }

    private static Color HexColor(string hex) => (Color)ColorConverter.ConvertFromString(hex);
    private static LinearGradientBrush Grad(string a, string b, double angle = 0)
    {
        var g = new LinearGradientBrush(HexColor(a), HexColor(b), angle);
        g.Freeze();
        return g;
    }
    private static LinearGradientBrush MultiGrad(int angle, params string[] hexes)
    {
        var g = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        for (int i = 0; i < hexes.Length; i++) g.GradientStops.Add(new GradientStop(HexColor(hexes[i]), i / (double)(hexes.Length - 1)));
        g.Freeze();
        return g;
    }
    private static (string Label, string From, string To, string Border) AuroraFor(string key)
    {
        if (key is "cpu" or "ctemp") return ("#FFD18C", "#342A2A", "#1B2037", "#775C4A");
        if (key is "ram") return ("#C6B5FF", "#292451", "#171D3B", "#5D519B");
        if (key is "fps") return ("#6FF2D2", "#123C43", "#142238", "#286D75");
        if (key is "driver" or "gclk" or "gpower" or "gfan") return ("#A9C7F5", "#1C2B4A", "#151D3A", "#3D5584");
        return ("#82E2FF", "#153552", "#18213F", "#2D739A");
    }

    private readonly Dictionary<string, TextBlock> _values = new();
    private readonly WrapPanel _nav = new();
    private readonly ContentControl _host = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly List<(Button Btn, FrameworkElement Page, string TitleKey)> _pages = new();
    private readonly TextBlock _headerTitle;
    private Button? _capMin, _capMax, _capClose;
    private readonly ComboBox _langCombo;
    private bool _syncingLang;
    private SensorSnapshot _last = new();
    private MetricChart? _chart;
    private TextBlock? _chartInfo;
    private ComboBox? _metricBox, _rangeBox;
    private StackPanel? _procRows, _reportRows;
    private TextBlock? _procStatus, _reportStatus, _ignoredStatusText;
    private int _procSort; // 0 CPU, 1 RAM, 2 GPU
    private readonly List<Button> _sortButtons = new();
    private int _tick;
    private bool _languagePending, _closed;

    public ControlCenterWindow(MonitorService monitor, HistoryJournal journal, SessionAnalyzer sessions,
        AppSettings settings, Action apply, Action openSettings, Action? requestHelper = null, Func<string, bool>? installUpdate = null,
        AlertService? alerts = null, WebPanelServer? webPanel = null, GameProfileService? profiles = null)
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
        _alerts = alerts;
        _webPanel = webPanel;
        _profiles = profiles;
        _lhmFans = new FanControlService(_monitor.Helper);

        Title = Loc.T("PulseEye — Центр управления");
        Width = 1120;
        Height = 760;
        MinWidth = 920;
        MinHeight = 620;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResize;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(12),
            UseAeroCaptionButtons = false
        });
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

        var head = new Border { Background = Grad("#0B142B", "#1C1640", 0), BorderBrush = Solid("#3B376B"), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(24, 18, 24, 16) };
        head.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2 && e.OriginalSource is not Button)
            {
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                e.Handled = true;
            }
            else if (e.LeftButton == System.Windows.Input.MouseButtonState.Pressed && e.OriginalSource is not Button)
            {
                try { DragMove(); } catch { /* отпустили кнопку мыши */ }
            }
        };
        var hg = new Grid();
        hg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titlePanel = new StackPanel();
        _headerTitle = new TextBlock { Text = Loc.T("PulseEye · Центр управления"), FontSize = 24, FontWeight = FontWeights.Bold, Foreground = Ink };
        titlePanel.Children.Add(_headerTitle);
        string appVersion = typeof(ControlCenterWindow).Assembly.GetName().Version?.ToString(3) ?? "3.0.0";
        titlePanel.Children.Add(new TextBlock { Text = $"NVIDIA + AMD + Intel · Zero-Injection ETW · PulseEye {appVersion}", FontSize = 12, Foreground = Muted, Margin = new Thickness(0, 4, 0, 0) });
        Grid.SetColumn(titlePanel, 0);
        hg.Children.Add(titlePanel);
        var rightBar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _langCombo = Combo(145, Loc.Languages.Select(l => ($"{l.ShortCode} · {l.NativeName}", (object)l.Id)).ToArray());
        _langCombo.SelectedValue = Loc.Language;
        _langCombo.Margin = new Thickness(0, 0, 10, 0);
        _langCombo.SelectionChanged += (_, _) =>
        {
            if (_syncingLang || _langCombo.SelectedValue is not string code || code == _settings.Language) return;
            // Страницы перестроит Loc.Changed — так же, как при смене языка на вкладке настроек.
            _settings.Language = code;
            SaveApply();
        };
        rightBar.Children.Add(_langCombo);
        var version = new Border { Background = Grad("#7C5CFF", "#16A6B6", 15), CornerRadius = new CornerRadius(14), Padding = new Thickness(13, 5, 13, 5), VerticalAlignment = VerticalAlignment.Center, Child = new TextBlock { Text = "TELEMETRY SUITE", FontSize = 11, FontWeight = FontWeights.Bold, Foreground = Brushes.White } };
        rightBar.Children.Add(version);
        Button Caption(string glyph, string tip, RoutedEventHandler click, Brush? hover = null)
        {
            var b = new Button { Content = glyph, ToolTip = Loc.T(tip), Width = 32, Height = 30, Padding = new Thickness(0), Margin = new Thickness(8, 0, 0, 0), FontSize = 15, Foreground = Ink, Background = Solid("#1A2647"), BorderBrush = Solid("#40578A"), BorderThickness = new Thickness(1), Template = ActionButtonTemplate, Cursor = System.Windows.Input.Cursors.Hand };
            b.Click += (_, e) => { click(b, e); e.Handled = true; };
            return b;
        }
        _capMin = Caption("—", "Свернуть", (_, _) => WindowState = WindowState.Minimized);
        _capMax = Caption("□", "Развернуть", (_, _) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized);
        _capClose = Caption("✕", "Закрыть", (_, _) => Close());
        rightBar.Children.Add(_capMin);
        rightBar.Children.Add(_capMax);
        rightBar.Children.Add(_capClose);
        Grid.SetColumn(rightBar, 1);
        hg.Children.Add(rightBar);
        Loc.Changed += OnLanguageChanged;
        head.Child = hg;
        Grid.SetRow(head, 0);
        root.Children.Add(head);

        var body = new Grid { Margin = new Thickness(18, 12, 18, 16) };
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var navBorder = new Border { Background = Solid("#111B33"), BorderBrush = Solid("#303F69"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(19), Padding = new Thickness(10, 5, 7, 5), HorizontalAlignment = HorizontalAlignment.Left, Child = _nav };
        Grid.SetRow(navBorder, 0);
        body.Children.Add(navBorder);
        _host.Margin = new Thickness(0, 10, 0, 0);
        Grid.SetRow(_host, 1);
        body.Children.Add(_host);
        Grid.SetRow(body, 1);
        root.Children.Add(body);
        Content = root;

        _builders = new Func<FrameworkElement>[]
        {
            BuildOverview, BuildCharts, BuildProcesses, BuildReports, BuildFans, BuildBatteries, BuildWebAndProfiles, BuildQuickSettings,
        };
        var titles = new[] { "Обзор", "Графики", "Процессы", "Сессии", "Вентиляторы", "HID-батареи", "Web / Профили", "Быстрые" };
        for (int i = 0; i < _builders.Length; i++) AddPage(titles[i], _builders[i]());
        AddPage("Настройки", BuildEmbeddedSettings());
        SelectPage(0);

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => { _tick++; RefreshLive(); };
        _timer.Start();
        Closed += (_, _) =>
        {
            _closed = true;
            Loc.Changed -= OnLanguageChanged;
            _timer.Stop();
            _updateCancel?.Cancel();
            _lhmFans.Dispose();
            // Окно настроек не показывалось само, но остаётся в списке окон приложения, пока его не закрыть.
            SettingsView?.StopEmbeddedTimers();
            SettingsView?.Close();
        };
    }

    /// <summary>Построители всех вкладок, кроме встроенных настроек: их при смене языка переводит само окно настроек.</summary>
    private readonly Func<FrameworkElement>[] _builders;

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
        RefreshActivePage();
    }

    private void RefreshActivePage()
    {
        foreach (var sync in _syncers) sync();
        switch (_activeTab)
        {
            case 0: RefreshOverview(); break;
            case 1: RefreshCharts(); break;
            case 2: RefreshProcesses(); break;
            case 3: RefreshReports(); break;
            case 4: RefreshFans(); break;
            case 5: RefreshBatteries(); break;
            case 6: RefreshWebAndProfiles(); break;
        }
    }

    private void OnLanguageChanged()
    {
        if (_languagePending) return;
        _languagePending = true;
        // Событие приходит из обработчика списка, который сам может быть перестроен, поэтому — сразу после него.
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            _languagePending = false;
            if (!_closed) ApplyLanguageChrome();
        }));
    }

    private void ApplyLanguageChrome()
    {
        Title = Loc.T("PulseEye — Центр управления");
        _headerTitle.Text = Loc.T("PulseEye · Центр управления");
        if (_capMin != null) _capMin.ToolTip = Loc.T("Свернуть");
        if (_capMax != null) _capMax.ToolTip = Loc.T("Развернуть");
        if (_capClose != null) _capClose.ToolTip = Loc.T("Закрыть");
        _syncingLang = true;
        try { _langCombo.SelectedValue = Loc.Language; } finally { _syncingLang = false; }

        // Страницы строятся заново на новом языке, а введённое, выбранное и место прокрутки остаются прежними.
        double scroll = (_pages[_activeTab].Page as ScrollViewer)?.VerticalOffset ?? 0;
        _keptEdits = _edits.Select(e => (e.Key, Value: e.Value())).Where(e => e.Value != null).ToDictionary(e => e.Key, e => e.Value!);
        _edits.Clear();
        _syncers.Clear();
        _values.Clear();
        _sortButtons.Clear();
        _lhmRowsSig = _cmpSig = _lastQrUrl = "";
        for (int i = 0; i < _pages.Count; i++)
        {
            var (btn, page, key) = _pages[i];
            btn.Content = Loc.T(key);
            _pages[i] = (btn, i < _builders.Length ? _builders[i]() : page, key);
        }
        _keptEdits.Clear();
        SettingsView?.ApplyLanguage();
        SelectPage(_activeTab);
        if (scroll > 0 && _pages[_activeTab].Page is ScrollViewer viewer)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => viewer.ScrollToVerticalOffset(scroll)));
    }

    private void AddPage(string title, FrameworkElement page)
    {
        var btn = new Button
        {
            Content = Loc.T(title), Height = 36, Margin = new Thickness(0, 2, 4, 2), HorizontalContentAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(13, 0, 13, 0), FontSize = 13, FontWeight = FontWeights.SemiBold, Cursor = System.Windows.Input.Cursors.Hand,
            BorderThickness = new Thickness(1), Background = Brushes.Transparent, Foreground = Muted,
        };
        btn.Template = NavButtonTemplate();
        btn.FocusVisualStyle = null;
        int index = _pages.Count;
        btn.Click += (_, _) => SelectPage(index);
        _nav.Children.Add(btn);
        _pages.Add((btn, page, title));
    }

    public void ShowTab(int index) => SelectPage(index);

    private void SelectPage(int index)
    {
        if (index < 0 || index >= _pages.Count) return;
        _activeTab = index;
        for (int i = 0; i < _pages.Count; i++)
        {
            _pages[i].Btn.Tag = i == index ? "active" : "";
            _pages[i].Btn.Background = i == index ? Grad("#7C5CFF", "#169EAF", 0) : Brushes.Transparent;
            _pages[i].Btn.Foreground = i == index ? Ink : Muted;
            _pages[i].Btn.BorderBrush = Brushes.Transparent;
        }
        _host.Content = _pages[index].Page;
        if (index == SettingsTabIndex && SettingsView != null) SettingsView.RefreshFromModel();
        _last = _monitor.Latest ?? _last;
        if (index == SettingsTabIndex) SettingsView?.SyncTogglesFromSettings();
        RefreshActivePage();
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
        var grid = new UniformGrid { Columns = 4, Rows = 3, Margin = new Thickness(0, 0, -10, 0) };
        foreach (var (key, title) in new[]
        {
            ("cpu", "Процессор · загрузка"), ("ctemp", "Процессор · температура"), ("gpu", "Видеокарта · загрузка"), ("gtemp", "Видеокарта · температура"),
            ("gram", "Видеопамять"), ("gpower", "Потребление GPU"), ("gfan", "Кулер GPU · % · об/мин"), ("ram", "Оперативная память"),
            ("fps", "Кадры в секунду"), ("gclk", "Частота GPU"), ("driver", "Драйвер видеокарты"), ("nvml", "Связь с видеокартой"),
        })
            grid.Children.Add(MetricCard(key, title));
        panel.Children.Add(grid);

        var diag = Card(new StackPanel());
        var dsp = (StackPanel)diag.Child;
        dsp.Children.Add(Section("ДИАГНОСТИКА И ОГРАНИЧЕНИЯ"));
        dsp.Children.Add(ValueRow("gpu_name", "Видеокарта"));
        dsp.Children.Add(ValueRow("gpu_status", "Статус драйвера"));
        dsp.Children.Add(ValueRow("throttle", "Троттлинг"));
        dsp.Children.Add(ValueRow("limits", "Лимит мощности · пороги"));
        dsp.Children.Add(ValueRow("clocks", "Частоты · максимум"));
        dsp.Children.Add(ValueRow("net_ping", "Сеть и пинг"));
        dsp.Children.Add(ValueRow("fps_diag", "Фреймтайм · ботлнек"));
        diag.Margin = new Thickness(0, 14, 0, 0);
        panel.Children.Add(diag);
        var note = new TextBlock { Text = Loc.T("Поддерживаются видеокарты NVIDIA (NVML), AMD Radeon и Intel Arc (LHM / Windows). Захват FPS идёт через PresentMon ETW без инжекта в игры."), TextWrapping = TextWrapping.Wrap, Foreground = Muted, FontSize = 12, Margin = new Thickness(4, 12, 4, 0) };
        panel.Children.Add(note);
        return Scroll(panel);
    }

    private FrameworkElement MetricCard(string key, string title)
    {
        var (labelHex, fromHex, toHex, borderHex) = AuroraFor(key);
        var labelBrush = Solid(labelHex);
        var sp = new StackPanel();
        var heading = new StackPanel { Orientation = Orientation.Horizontal };
        heading.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = labelBrush, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center });
        heading.Children.Add(new TextBlock { Text = Upper(title), FontSize = 10.5, Foreground = labelBrush, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = Loc.T(title) });
        sp.Children.Add(heading);
        var val = new TextBlock { Text = "—", FontSize = 29, FontWeight = FontWeights.Bold, Foreground = Ink, Margin = new Thickness(0, 7, 0, 2), FontFamily = new FontFamily("Bahnschrift, Segoe UI") };
        _values[key] = val;
        sp.Children.Add(Shrink(val));
        var card = new Border { Background = Grad(fromHex, toHex, 22), BorderBrush = Solid(borderHex), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(18), Padding = new Thickness(17, 13, 16, 13), Margin = new Thickness(0, 0, 10, 10), Child = sp };
        return card;
    }

    private FrameworkElement ValueRow(string key, string label)
    {
        var g = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(new TextBlock { Text = Loc.T(label), Foreground = Muted, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 10, 0) });
        var v = new TextBlock { Text = "—", Foreground = Ink, FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
        _values[key] = v;
        Grid.SetColumn(v, 1);
        g.Children.Add(v);
        return g;
    }

    private void RefreshOverview()
    {
        if (_values.Count == 0) return;
        var s = _last;
        string none = Loc.T("н/д");
        // У видеокарт без NVML (AMD, Intel) часть датчиков недоступна: «0 Вт» и «нет ограничений» были бы неправдой.
        bool nvml = s.GpuOk && string.Equals(s.GpuVendor, "NVIDIA", StringComparison.OrdinalIgnoreCase);
        Set("cpu", $"{Fmt.N(s.CpuLoad)}%");
        Set("ctemp", s.CpuTempC is double ct ? $"{Fmt.N(ct)}°C" : none);
        Set("gpu", s.GpuOk ? $"{Fmt.N(s.GpuLoad)}%" : "—");
        Set("gtemp", s.GpuTempOk ? $"{Fmt.N(s.GpuTemp)}°C" : s.GpuOk ? none : "—");
        Set("gram", s.GpuOk && s.GpuMemTotalMb > 0 ? Loc.Format("{0:0.0} / {1:0.0} ГБ", s.GpuMemUsedMb / 1024.0, s.GpuMemTotalMb / 1024.0) : s.GpuOk ? none : "—");
        Set("gpower", s.GpuOk ? (s.GpuPowerW > 0 ? Loc.Format("{0:0} Вт", s.GpuPowerW) : none) : "—");
        Set("gfan", s.GpuOk ? (s.GpuFanCount > 0 ? $"{Fmt.N(s.GpuFanPercent)}% · {Fmt.N(s.GpuFanRpm)}" : none) : "—");
        Set("ram", Loc.Format("{0:0}% · {1:0.0} ГБ", s.RamLoadPercent, s.RamUsedGb));
        Set("fps", s.FpsOk ? Fmt.N(s.Fps) : "—");
        Set("gclk", s.GpuOk && s.GpuClockGraphicsMhz > 0 ? Loc.Format("{0:0} МГц", s.GpuClockGraphicsMhz) : s.GpuOk ? none : "—");
        Set("driver", s.GpuOk ? (string.IsNullOrWhiteSpace(s.GpuDriverVersion) ? none : s.GpuDriverVersion) : "—");
        // Пока NVML переподключается, часть показаний идёт из запасного источника, поэтому GpuOk здесь ещё не «подключено».
        Set("nvml", s.GpuRecovering ? Loc.Format("Переподключение… {0}", s.GpuRecoveryAttempts) : s.GpuOk ? Loc.T("Подключено") : Loc.T("Ожидание"));
        _values["nvml"].Foreground = s.GpuRecovering ? Amber : s.GpuOk ? Good : Bad;
        Set("gpu_name", s.GpuOk ? s.GpuTitle : Loc.T("Видеокарта пока не отвечает. PulseEye подключится к ней сам."));
        Set("gpu_status", s.GpuStatus.IsEmpty ? "—" : s.GpuStatus);
        Set("throttle", nvml ? ReasonList(s.GpuThrottleText) : s.GpuOk ? none : "—");
        _values["throttle"].Foreground = s.GpuOk && (s.GpuThrottleThermal || s.GpuThrottlePower || s.GpuThrottleReliability) ? Amber : Ink;
        Set("limits", s.GpuOk && s.GpuPowerLimitW > 0
            ? JoinParts(Loc.Format("{0:0} Вт (максимум {1:0} Вт)", s.GpuPowerLimitW, s.GpuPowerMaxW),
                s.GpuThermalSlowdownC > 0 ? Loc.Format("замедление при {0:0}°C", s.GpuThermalSlowdownC) : "",
                s.GpuShutdownTempC > 0 ? Loc.Format("отключение при {0:0}°C", s.GpuShutdownTempC) : "")
            : s.GpuOk ? none : "—");
        Set("clocks", s.GpuOk && s.GpuClockGraphicsMhz > 0
            ? Loc.Format("ядро {0:0} из {1:0} МГц · память {2:0} из {3:0} МГц", s.GpuClockGraphicsMhz, s.GpuClockMaxGraphicsMhz, s.GpuClockMemMhz, s.GpuClockMaxMemMhz)
            : s.GpuOk ? none : "—");
        Set("net_ping", s.NetOk
            ? JoinParts(Loc.Format("↓ {0:0.0} / ↑ {1:0.0} Мбит/с", s.NetDownMbps, s.NetUpMbps),
                !_settings.PingEnabled ? Loc.T("пинг выключен")
                : s.PingOk && s.PingMs is double ping ? Loc.Format("пинг {0:0} мс (±{1:0.0} мс, потери {2:0.#}%)", ping, s.JitterMs ?? 0, s.PacketLossPercent)
                : Loc.Format("пинг {0}: нет ответа", s.PingHost))
            : Loc.T("нет активного подключения"));
        Set("fps_diag", s.FpsOk
            ? JoinParts(s.FpsLabel,
                s.FrametimeMs is double frame ? Loc.Format("кадр {0:0.0} мс", frame) : "",
                s.Low1Fps is double low ? $"1% low {Fmt.N(low)}" : "",
                s.GpuBusyMs is double busy ? Loc.Format("GPU занят {0:0.0} мс", busy) : "",
                string.IsNullOrEmpty(s.BottleneckLabel) ? "" : Loc.Format("ограничивает: {0}", Loc.T(s.BottleneckLabel)))
            : Loc.T("нет активной игры"));
    }

    private static string JoinParts(params string[] parts) => string.Join(" · ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));

    /// <summary>Причины троттлинга приходят одной строкой через «·»; переводится каждая отдельно.</summary>
    private static string ReasonList(string reasons)
    {
        var parts = reasons.Split('·', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(r => Loc.T(r)).ToArray();
        return parts.Length == 0 ? Loc.T("нет ограничений") : string.Join(" · ", parts);
    }
    private void Set(string key, string text) { if (_values.TryGetValue(key, out var tb)) tb.Text = text; }

    // ───────────────────────── Charts ─────────────────────────
    private static (string, object)[] Indexed(params string[] labels) => labels.Select((label, i) => (label, (object)i)).ToArray();
    private int _chartMetric, _chartMinutes = 15;

    private FrameworkElement BuildCharts()
    {
        var panel = new StackPanel();
        panel.Children.Add(PageTitle("Графики и история", "Выберите показатель и отрезок времени. Все записанные данные можно сохранить в CSV."));
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        bar.Children.Add(Labelled("Показатель:", _metricBox = Combo(240, Indexed("Нагрузка ЦП, %", "Температура ЦП, °C", "Занятость ОЗУ, %", "Нагрузка ГП, %", "Температура ГП, °C", "Частота ГП, МГц", "Мощность ГП, Вт", "Кулер ГП, %", "FPS", "Время кадра, мс", "Сеть, приём, Мбит/с", "Сеть, отдача, Мбит/с", "Пинг, мс"))));
        _metricBox.SelectedValue = _chartMetric;
        bar.Children.Add(Labelled("Отрезок:", _rangeBox = Combo(110, MinuteOptions(1, 5, 15, 30, 60, 120))));
        _rangeBox.SelectedValue = _chartMinutes;
        bar.Children.Add(Margin(MakeButton("Экспорт CSV…", (_, _) => _ = ExportCsvAsync()), 0, 0, 0, 8));
        panel.Children.Add(bar);
        _chartInfo = new TextBlock { Foreground = Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 0, 8) };
        panel.Children.Add(_chartInfo);
        _chart = new MetricChart { Height = 380 };
        panel.Children.Add(_chart);
        _metricBox.SelectionChanged += (_, _) => ChooseChart();
        _rangeBox.SelectionChanged += (_, _) => ChooseChart();
        return panel;
    }

    private static StackPanel Labelled(string label, FrameworkElement input)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 16, 8) };
        sp.Children.Add(new TextBlock { Text = Loc.T(label), Foreground = Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        sp.Children.Add(input);
        return sp;
    }

    private void ChooseChart()
    {
        if (_metricBox?.SelectedValue is int metric) _chartMetric = metric;
        if (_rangeBox?.SelectedValue is int minutes) _chartMinutes = minutes;
        RefreshCharts();
    }

    private static readonly HistoryMetric[] Metrics =
    {
        HistoryMetric.CpuLoad, HistoryMetric.CpuTemp, HistoryMetric.RamLoadPercent, HistoryMetric.GpuLoad, HistoryMetric.GpuTemp,
        HistoryMetric.GpuClockMhz, HistoryMetric.GpuPower, HistoryMetric.GpuFanPercent, HistoryMetric.Fps,
        HistoryMetric.FrametimeMs, HistoryMetric.NetDownMbps, HistoryMetric.NetUpMbps, HistoryMetric.PingMs,
    };

    private void RefreshCharts()
    {
        if (_chart == null || _chartInfo == null) return;
        var window = TimeSpan.FromMinutes(_chartMinutes);
        var metric = Metrics[Math.Clamp(_chartMetric, 0, Metrics.Length - 1)];
        _chart.SetData(_journal.GetGraph(window, 600, metric), metric);
        _chart.InvalidateVisual();
        // Среднее — по всем замерам отрезка: на графике остаются только крайние точки, и их среднее было бы завышено.
        var recordedStats = _journal.GetStats(window, metric);
        string recorded = Loc.Format("В памяти хранится {0} мин истории.", _settings.HistoryMinutes);
        if (recordedStats is not { } stats)
        {
            _chartInfo.Text = (metric == HistoryMetric.PingMs && !_settings.PingEnabled
                ? Loc.T("Пинг не измеряется: включите его на вкладке «Web / Профили».")
                : Loc.T("За этот отрезок данных пока нет.")) + " " + recorded;
            return;
        }
        string unit = metric switch
        {
            HistoryMetric.CpuTemp or HistoryMetric.GpuTemp => "{0:0.#}°C",
            HistoryMetric.CpuLoad or HistoryMetric.RamLoadPercent or HistoryMetric.GpuLoad or HistoryMetric.GpuFanPercent => "{0:0.#}%",
            HistoryMetric.GpuClockMhz => "{0:0.#} МГц",
            HistoryMetric.GpuPower => "{0:0.#} Вт",
            HistoryMetric.FrametimeMs or HistoryMetric.PingMs => "{0:0.#} мс",
            HistoryMetric.NetDownMbps or HistoryMetric.NetUpMbps => "{0:0.#} Мбит/с",
            _ => "{0:0.#} FPS",
        };
        _chartInfo.Text = Loc.Format("Минимум {0} · среднее {1} · максимум {2}", Loc.Format(unit, stats.Min), Loc.Format(unit, stats.Average), Loc.Format(unit, stats.Max)) + ". " + recorded;
    }

    private static double? MetricValue(HistorySample p, HistoryMetric m) => HistoryJournal.GetMetric(p, m);
    private sealed class MetricChart : FrameworkElement
    {
        private IReadOnlyList<HistorySample> _pts = Array.Empty<HistorySample>();
        private HistoryMetric _metric;
        public void SetData(IReadOnlyList<HistorySample> pts, HistoryMetric metric) { _pts = pts; _metric = metric; }
        /// <summary>Подпись оси времени. На отрезке от часа добавляются часы, иначе после 59:59 счёт начинался бы заново.</summary>
        internal static string AxisTime(double seconds, double totalSeconds) =>
            TimeSpan.FromSeconds(seconds).ToString(totalSeconds >= 3600 ? @"h\:mm\:ss" : @"mm\:ss", CultureInfo.InvariantCulture);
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
                var empty = new FormattedText(Loc.T("Ожидание данных…"), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 14, Muted, VisualTreeHelper.GetDpi(this).PixelsPerDip);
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
                var ft = new FormattedText(Fmt.N(vv, "0.#"), Loc.Culture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 11, axisPen, dpi);
                dc.DrawText(ft, new Point(padL - ft.Width - 8, yy - ft.Height / 2));
            }
            var start = _pts[0].Timestamp; var end = _pts[^1].Timestamp; double totalSec = Math.Max(1, (end - start).TotalSeconds);
            for (int i = 0; i <= 4; i++)
            {
                var text = AxisTime(totalSec * i / 4.0, totalSec);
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
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        bar.Children.Add(Labelled("Показывать процессов:", Choice(76, () => _settings.TopProcessCount, v => _settings.TopProcessCount = (int)v,
            new[] { 5, 8, 10, 12, 16, 20 }.Append(_settings.TopProcessCount).Distinct().Order().Select(n => (Invariant(n), (object)n)).ToArray())));
        foreach (var (title, idx) in new[] { ("По загрузке ЦП", 0), ("По памяти", 1), ("По нагрузке ГП", 2) })
        {
            int k = idx;
            var b = MakeButton(title, (_, _) => { _procSort = k; RefreshProcesses(); });
            b.Margin = new Thickness(0, 0, 8, 8);
            _sortButtons.Add(b);
            bar.Children.Add(b);
        }
        _procStatus = new TextBlock { Foreground = Muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 8) };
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

    // PID — служебное поле, поэтому оно последнее: ЦП → Память → ГП → Видеопамять → PID.
    private static readonly double[] ProcCols = { 3.2, 1.0, 1.15, 1.0, 1.05, 0.9 };
    private static Grid ProcHeader()
    {
        var g = RowGrid(new[] { Loc.T("Процесс"), Loc.T("ЦП"), Loc.T("Память"), Loc.T("ГП"), Loc.T("Видеопамять"), "PID" }, true);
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
        if (_procRows == null || _procStatus == null) return;
        for (int i = 0; i < _sortButtons.Count; i++)
        {
            _sortButtons[i].Background = i == _procSort ? Solid("#12384D") : Panel2;
            _sortButtons[i].BorderBrush = i == _procSort ? Cyan : Stroke;
        }
        var s = _last;
        // Каждая сортировка берёт свой список лидеров, а недостающие показатели добираются из двух других по PID.
        var main = _procSort switch { 1 => s.TopProcessesRam, 2 => s.TopProcessesGpu, _ => s.TopProcesses };
        var gpuByPid = s.TopProcesses.Concat(s.TopProcessesRam).Concat(s.TopProcessesGpu).Where(p => p.GpuPercent.HasValue || p.VramMb.HasValue)
            .GroupBy(p => p.Pid).ToDictionary(g => g.Key, g => g.First());
        var rows = main.Take(Math.Clamp(_settings.TopProcessCount, 1, 20))
            .Select(p => p.GpuPercent.HasValue || !gpuByPid.TryGetValue(p.Pid, out var g) ? p : p with { GpuPercent = g.GpuPercent, VramMb = g.VramMb }).ToList();
        _procRows.Children.Clear();
        if (rows.Count == 0)
        {
            _procRows.Children.Add(new TextBlock { Text = Loc.T("Нет данных: счётчики процессов ещё прогреваются или недоступны."), Foreground = Muted, Margin = new Thickness(8, 14, 8, 14), TextWrapping = TextWrapping.Wrap });
            _procStatus.Text = "";
            return;
        }
        foreach (var p in rows)
        {
            var name = string.IsNullOrWhiteSpace(p.DisplayName) ? p.Name : p.DisplayName;
            var g = RowGrid(new[]
            {
                $"{name}  ·  {p.Name}.exe",
                $"{Fmt.N(p.CpuPercent, "0.0")}%",
                SizeText(p.RamWorkingSetMb),
                p.GpuPercent is double gp ? $"{Fmt.N(gp, "0.0")}%" : s.ProcessGpuAvailable ? "0%" : Loc.T("н/д"),
                p.VramMb is double vr ? SizeText(vr) : s.ProcessGpuAvailable ? "—" : Loc.T("н/д"),
                p.Pid.ToString(CultureInfo.InvariantCulture),
            }, false);
            var b = new Border { Child = g, Padding = new Thickness(6, 8, 18, 8), BorderBrush = Solid("#193049"), BorderThickness = new Thickness(0, 0, 0, 1), Background = Brushes.Transparent };
            _procRows.Children.Add(b);
        }
        _procStatus.Text = Loc.Format("Обновлено в {0:HH:mm:ss}", s.Time) + (s.ProcessGpuAvailable ? "" : " · " + Loc.T("Windows не отдаёт нагрузку ГП по процессам"));
    }

    private static string SizeText(double megabytes) =>
        megabytes >= 1024 ? Loc.Format("{0:0.00} ГБ", megabytes / 1024) : Loc.Format("{0:0} МБ", megabytes);

    // ───────────────────────── Reports & Autopsy & A/B Diff ─────────────────────────
    private ComboBox? _cmpBoxA, _cmpBoxB;
    private TextBlock? _cmpResult;
    private string _cmpSig = "", _reportsSig = "";
    /// <summary>Выбранные для сравнения отчёты. null — пользователь ещё не выбирал, сравниваются две последние сессии.</summary>
    private string? _cmpIdA, _cmpIdB;
    private bool _fillingCmp;

    private FrameworkElement BuildReports()
    {
        var panel = new DockPanel();
        var top = new StackPanel();
        top.Children.Add(PageTitle("Игровые сессии · Разбор фризов и сравнение A vs B", "Автоматические отчёты: средний FPS, 1% low, ботлнек GPU/CPU, причины статтеров (VRAM, троттлинг, фоновые процессы) и сравнение двух сессий."));
        top.Children.Add(ButtonRow(0,
            MakeButton("Завершить текущую сессию", (_, _) =>
            {
                var ended = _sessions.EndSession();
                RefreshReports();
                if (ended != null && ended.DurationSeconds < SessionAnalyzer.MinStoredSeconds)
                    MessageBox.Show(this, Loc.Format("Сессия короче {0} с, поэтому отчёт не сохранён.", (int)SessionAnalyzer.MinStoredSeconds), "PulseEye", MessageBoxButton.OK, MessageBoxImage.Information);
            }),
            MakeButton("Экспорт отчётов .md…", (_, _) => _ = ExportReportsAsync()),
            MakeButton("Экспорт JSON…", (_, _) => _ = ExportReportsJsonAsync()),
            MakeButton("Очистить историю", (_, _) =>
            {
                if (MessageBox.Show(this, Loc.T("Удалить сохранённые отчёты игровых сессий?"), "PulseEye", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                _sessions.ClearReports();
                RefreshReports();
            }),
            MakeButton("Отслеживание сессий…", (_, _) => ShowSessionTrackingDialog())));

        // Панель сравнения A vs B (мини-CapFrameX)
        var cmpCard = new Border { Background = Panel, BorderBrush = Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 2, 0, 10) };
        var csp = new StackPanel();
        var crow = new WrapPanel();
        crow.Children.Add(new TextBlock { Text = Loc.T("Сравнение A → B:"), Foreground = Cyan, FontWeight = FontWeights.Bold, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) });
        _cmpBoxA = Combo(290);
        _cmpBoxB = Combo(290);
        _cmpBoxA.SelectionChanged += (_, _) => ChooseComparison();
        _cmpBoxB.SelectionChanged += (_, _) => ChooseComparison();
        crow.Children.Add(_cmpBoxA);
        crow.Children.Add(new TextBlock { Text = "  vs  ", Foreground = Muted, VerticalAlignment = VerticalAlignment.Center });
        crow.Children.Add(_cmpBoxB);
        csp.Children.Add(crow);
        _cmpResult = new TextBlock { Foreground = Muted, FontSize = 12, Margin = new Thickness(0, 7, 0, 0), TextWrapping = TextWrapping.Wrap };
        csp.Children.Add(_cmpResult);
        cmpCard.Child = csp;
        top.Children.Add(cmpCard);

        _reportStatus = new TextBlock { Foreground = Muted, FontSize = 12, Margin = new Thickness(2, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
        top.Children.Add(_reportStatus);
        _ignoredStatusText = new TextBlock { Foreground = Muted, FontSize = 12, Margin = new Thickness(2, 0, 0, 8), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        top.Children.Add(_ignoredStatusText);
        DockPanel.SetDock(top, Dock.Top);
        panel.Children.Add(top);
        _reportRows = new StackPanel();
        panel.Children.Add(new ScrollViewer { Content = _reportRows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        return panel;
    }

    private void ChooseComparison()
    {
        if (_fillingCmp) return;
        _cmpIdA = _cmpBoxA?.SelectedValue as string;
        _cmpIdB = _cmpBoxB?.SelectedValue as string;
        UpdateComparison(_sessions.GetReports());
    }

    private void FillComparison(IReadOnlyList<SessionReport> reps)
    {
        if (_cmpBoxA == null || _cmpBoxB == null) return;
        _fillingCmp = true;
        try
        {
            foreach (var box in new[] { _cmpBoxA, _cmpBoxB })
            {
                box.Items.Clear();
                foreach (var r in reps)
                    box.Items.Add(new ComboBoxItem { Content = $"{r.AppName} · {Fmt.DayTime(r.StartLocal)} ({Fmt.N(r.AvgFps)} FPS)", Tag = r.Id });
            }
            if (reps.Count < 2) return;
            _cmpBoxA.SelectedValue = reps.Any(r => r.Id == _cmpIdA) ? _cmpIdA : reps[1].Id;
            _cmpBoxB.SelectedValue = reps.Any(r => r.Id == _cmpIdB) ? _cmpIdB : reps[0].Id;
        }
        finally { _fillingCmp = false; }
    }

    private void UpdateComparison(IReadOnlyList<SessionReport> reps)
    {
        if (_cmpResult == null) return;
        _cmpResult.Foreground = Muted;
        if (reps.Count < 2) { _cmpResult.Text = Loc.T("Нужно минимум 2 сохранённые сессии, чтобы сравнить «до» и «после»."); return; }
        var a = reps.FirstOrDefault(r => r.Id == _cmpBoxA?.SelectedValue as string);
        var b = reps.FirstOrDefault(r => r.Id == _cmpBoxB?.SelectedValue as string);
        if (a == null || b == null || a.Id == b.Id) { _cmpResult.Text = Loc.T("Выберите две разные сессии для сравнения."); return; }
        var diff = SessionComparer.Compare(a, b);
        _cmpResult.Text = $"{diff.BaselineLabel} → {diff.CandidateLabel}: {diff.Verdict}";
        _cmpResult.Foreground = diff.AvgFpsDelta >= 1 ? Good : diff.AvgFpsDelta <= -1 ? Bad : Ink;
    }

    private void RefreshReports()
    {
        if (_reportRows == null || _reportStatus == null) return;
        var reps = _sessions.GetReports();
        var s = _last;
        string active = _sessions.HasActiveSession
            ? Loc.Format("Активная сессия: {0} · {1} · отчёт сохранится сам после выхода из игры.",
                string.IsNullOrWhiteSpace(s.FpsLabel) ? Loc.T("игра") : s.FpsLabel,
                s.FpsOk ? Loc.Format("сейчас {0:0} FPS", s.Fps) : Loc.T("кадров пока нет"))
            : Loc.T("Активной игры сейчас нет. Запустите игру при работающем помощнике датчиков, и отчёт появится автоматически.");
        _reportStatus.Text = active + "\n" + Loc.Format("Сохранено отчётов: {0}.", reps.Count);
        if (_ignoredStatusText != null)
        {
            string ignoredList = string.Join(", ", _settings.IgnoredSessionApps);
            _ignoredStatusText.Text = ignoredList.Length == 0 ? "" : Loc.Format("Не отслеживаются: {0}", ignoredList);
            _ignoredStatusText.Visibility = ignoredList.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        // Список меняется, только когда завершается или удаляется сессия: без причины строки не пересоздаём.
        string sig = string.Join("|", reps.Select(r => r.Id));
        if (sig != _cmpSig)
        {
            _cmpSig = sig;
            FillComparison(reps);
            UpdateComparison(reps);
        }
        if (_reportRows.Children.Count > 0 && sig == _reportsSig) return;
        _reportsSig = sig;
        _reportRows.Children.Clear();
        if (reps.Count == 0)
        {
            _reportRows.Children.Add(EmptyCard("Отчётов пока нет. Они сохраняются в папке данных PulseEye (session-reports.json)."));
            return;
        }
        foreach (var r in reps.Take(MaxReportCards)) _reportRows.Children.Add(BuildReportCard(r));
        if (reps.Count > MaxReportCards)
            _reportRows.Children.Add(new TextBlock { Text = Loc.Format("Показаны последние {0} из {1}. Остальные есть в экспорте.", MaxReportCards, reps.Count), Foreground = Muted, FontSize = 12, Margin = new Thickness(4, 2, 0, 8) });
    }

    private const int MaxReportCards = 12;

    /// <summary>
    /// Диалог «Отслеживание сессий»: список приложений из последних сессий и уже отключённых.
    /// Отметка снимает приложение с отслеживания: его отчёты удаляются, активная сессия закрывается
    /// без сохранения, новые кадры и снимки FPS от него игнорируются.
    /// </summary>
    private void ShowSessionTrackingDialog()
    {
        var ignored = new HashSet<string>(_settings.IgnoredSessionApps, StringComparer.OrdinalIgnoreCase);
        var recent = _sessions.GetReports();
        var apps = new List<string>();
        foreach (var r in recent)
            if (!string.IsNullOrWhiteSpace(r.AppName) && !apps.Contains(r.AppName, StringComparer.OrdinalIgnoreCase)) apps.Add(r.AppName);
        foreach (var name in _settings.IgnoredSessionApps)
            if (!apps.Contains(name, StringComparer.OrdinalIgnoreCase)) apps.Add(name);

        var dlg = new Window
        {
            Title = Loc.T("Отслеживание сессий"),
            Owner = this,
            Width = 540,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = Bg,
            Foreground = Ink,
            ShowInTaskbar = false,
        };
        dlg.SourceInitialized += (_, _) =>
        {
            IntPtr handle = new WindowInteropHelper(dlg).Handle;
            if (handle != IntPtr.Zero) Native.UseDarkTitleBar(handle);
        };
        var root = new StackPanel { Margin = Th(22, 16, 22, 16) };
        root.Children.Add(new TextBlock
        {
            Text = Loc.T("Отметьте игры и программы, которые не нужно записывать в сессии. Их отчёты будут удалены из истории, а новые сессии перестанут создаваться. Снимите отметку, чтобы снова включить отслеживание."),
            Foreground = Muted, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = Th(0, 0, 0, 12),
        });
        var rows = new StackPanel();
        var boxes = new List<(string App, CheckBox Box)>();
        if (apps.Count == 0)
            rows.Children.Add(new TextBlock { Text = Loc.T("Пока нет сохранённых сессий и отключённых приложений."), Foreground = Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        foreach (var app in apps)
        {
            var last = recent.FirstOrDefault(r => string.Equals(r.AppName, app, StringComparison.OrdinalIgnoreCase));
            string label = last != null ? $"{app} · {Fmt.DayTime(last.StartLocal)}" : app;
            var box = CheckRow(label, ignored.Contains(app));
            boxes.Add((app, box));
            rows.Children.Add(box);
        }
        root.Children.Add(new ScrollViewer { Content = rows, MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = Th(0, 0, 0, 14) });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(Margin(MakeButton("Отменить", (_, _) => dlg.Close()), 0, 0, 8, 0));
        buttons.Children.Add(MakeButton("Применить", (_, _) =>
        {
            _settings.IgnoredSessionApps = boxes.Where(b => b.Box.IsChecked == true).Select(b => b.App).ToList();
            _settings.Normalize();
            _sessions.SetIgnoredApps(_settings.IgnoredSessionApps);
            _apply();
            dlg.Close();
            RefreshReports();
        }));
        root.Children.Add(buttons);
        dlg.Content = root;
        dlg.ShowDialog();
    }

    private static Border BuildReportCard(SessionReport r)
    {
        const string none = "—";
        var sp = new StackPanel();
        var hdr = new Grid();
        hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        hdr.Children.Add(new TextBlock { Text = r.AppName, FontSize = 17, FontWeight = FontWeights.Bold, Foreground = Ink, TextTrimming = TextTrimming.CharacterEllipsis });
        var when = new TextBlock { Text = $"{Fmt.DayTime(r.StartLocal)} — {r.EndLocal:HH:mm} · {Fmt.Duration(r.DurationSeconds)}", Foreground = Muted, FontSize = 12, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(when, 1);
        hdr.Children.Add(when);
        sp.Children.Add(hdr);
        var stats = new UniformGrid { Columns = 6, Margin = new Thickness(0, 12, 0, 0) };
        foreach (var (label, value, accent) in new[]
        {
            (Loc.T("Средний FPS"), r.AvgFps > 0 ? Fmt.N(r.AvgFps, "0.0") : none, true),
            (Loc.T("Минимум FPS (секунда)"), r.MinFps > 0 ? Fmt.N(r.MinFps, "0.0") : none, false),
            ("1% low", r.Low1Fps is double low ? Fmt.N(low, "0.0") : none, false),
            (Loc.T("Худший кадр"), r.WorstFrameMs is double worst ? Loc.Format("{0:0.0} мс", worst) : none, false),
            (Loc.T("Темп. ГП макс."), r.GpuTempMaxC is double hot ? $"{Fmt.N(hot)}°C" : none, false),
            (Loc.T("Троттлинг"), r.ThrottleEvents > 0 ? Loc.Format("{0} раз · {1}", r.ThrottleEvents, Fmt.Duration(r.ThrottleSeconds)) : Loc.T("нет"), false),
        })
        {
            var cell = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
            cell.Children.Add(new TextBlock { Text = label, FontSize = 10.5, Foreground = Muted, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = label });
            cell.Children.Add(Shrink(new TextBlock { Text = value, FontSize = 17, FontWeight = FontWeights.SemiBold, Foreground = accent ? Cyan : Ink, Margin = new Thickness(0, 3, 0, 0) }));
            stats.Children.Add(cell);
        }
        sp.Children.Add(stats);
        if (r.ThrottleReasons.Count > 0)
        {
            string reasons = string.Join(" · ", r.ThrottleReasons.Select(t => $"{Loc.T(t.Reason)} {Fmt.Duration(t.Seconds)}"));
            sp.Children.Add(new TextBlock { Text = Loc.Format("Причины троттлинга: {0}", reasons), Foreground = Amber, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) });
        }
        if (r.AutopsySummary is { Count: > 0 })
        {
            var box = new StackPanel();
            string title = Upper("Разбор сессии") + (string.IsNullOrEmpty(r.BottleneckVerdict) ? "" : " · " + Upper(r.BottleneckVerdict));
            box.Children.Add(new TextBlock { Text = title, FontSize = 10.5, FontWeight = FontWeights.Bold, Foreground = Cyan, Margin = new Thickness(0, 0, 0, 4) });
            foreach (var line in r.AutopsySummary)
                box.Children.Add(new TextBlock { Text = "• " + line, Foreground = Ink, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
            sp.Children.Add(new Border { Background = Solid("#0A1626"), BorderBrush = Solid("#1E3C5A"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 10, 0, 0), Child = box });
        }
        sp.Children.Add(new TextBlock
        {
            Text = Loc.Format("Кадров: {0} · статтеров: {1} · макс. ЦП {2}°C · пик VRAM {3}%", r.Frames, r.StutterCount,
                r.CpuTempMaxC is double cpu ? Fmt.N(cpu) : none, r.VramUsageMaxPercent is double vram ? Fmt.N(vram) : none),
            Foreground = Muted, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0),
        });
        return new Border { Background = Panel, BorderBrush = Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(18, 15, 18, 15), Margin = new Thickness(0, 0, 0, 10), Child = sp };
    }
    // ───────────────────────── GPU fans & Power Limit ─────────────────────────
    private TextBlock? _fanCapText, _fanStatusText, _powerLimitStatusText, _curveStateText;
    private LocText _lhmMessage;
    private ComboBox? _fanModeBox, _fanTempSourceBox;
    private Slider? _fanSlider;
    private TextBlock? _fanSliderText;
    private TextBox? _fanMaxTempBox, _fanHysteresisBox;
    private FanCurveEditor? _curveEditor;
    private WrapPanel? _powerLimitButtons;
    private bool _powerBusy;

    private FrameworkElement BuildFans()
    {
        var panel = new StackPanel();
        panel.Children.Add(PageTitle("Вентиляторы и охлаждение", "Автоопределение каналов и безопасное управление: видеокарта — через NVML, плата и процессор — через LibreHardwareMonitor помощника. «Авто» всегда возвращает управление прошивке."));
        var risk = Card(new StackPanel());
        risk.Background = Solid("#211B13");
        risk.BorderBrush = Amber;
        risk.BorderThickness = new Thickness(1.5);
        var rsp = (StackPanel)risk.Child;
        rsp.Children.Add(new TextBlock { Text = Loc.T("ВНИМАНИЕ: УПРАВЛЕНИЕ ВЕНТИЛЯТОРАМИ — НА ВАШ РИСК"), Foreground = Amber, FontSize = 13, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap });
        rsp.Children.Add(new TextBlock { Text = Loc.T("Изменение оборотов может привести к перегреву, шуму, нестабильной работе, ускоренному износу или повреждению оборудования. Не запускайте одновременно MSI Afterburner, FanControl и другие программы ручного управления теми же кулерами. При сбое верните режим «Авто». Ответственность за выбранные режимы и возможные последствия лежит на пользователе."), Foreground = Ink, FontSize = 13, TextWrapping = TextWrapping.Wrap, LineHeight = 21, Margin = new Thickness(0, 8, 0, 0) });
        panel.Children.Add(risk);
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
        _fanModeBox = Combo(300, ("Авто · прошивка видеокарты", "auto"), ("Своя кривая · визуальный редактор", "custom"), ("Тихий · плавная кривая", "quiet"), ("Игровой · активнее под нагрузкой", "game"), ("Максимум · 100%", "max"), ("Вручную · ползунком", "manual"));
        _fanModeBox.SelectedValue = Kept("fanMode", _settings.FanMode);
        _edits["fanMode"] = () => _fanModeBox.SelectedValue is string mode && mode != _settings.FanMode ? mode : null;
        modeRow.Children.Add(_fanModeBox);
        sp.Children.Add(modeRow);
        _fanModeBox.SelectionChanged += (_, _) => RefreshFanCurvePreview();

        var srcRow = FormRow("Датчик для кривой");
        _fanTempSourceBox = Combo(300, ("GPU · температура ядра", "gpu"), ("GPU Hotspot · горячая точка", "gpu_hotspot"), ("CPU · пакет процессора", "cpu"), ("Максимум из CPU и GPU", "max_cpu_gpu"));
        _fanTempSourceBox.SelectedValue = Kept("fanSource", _settings.FanTempSource);
        _edits["fanSource"] = () => _fanTempSourceBox.SelectedValue is string source && source != _settings.FanTempSource ? source : null;
        srcRow.Children.Add(_fanTempSourceBox);
        sp.Children.Add(srcRow);

        // Интерактивный визуальный редактор кривой
        sp.Children.Add(new TextBlock { Text = Loc.T("ВИЗУАЛЬНАЯ КРИВАЯ (перетаскивайте точки мышью · двойной клик — добавить · правая кнопка — удалить)"), FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 6) });
        _curveStateText = new TextBlock { Foreground = Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
        sp.Children.Add(_curveStateText);
        _curveEditor = new FanCurveEditor();
        _curveEditor.SetPoints(_settings.CustomFanCurve);
        _curveEditor.CurveChanged += pts =>
        {
            _settings.CustomFanCurve = pts;
            SaveApply();
            if (_settings.FanMode == "custom") ApplyFanPolicy();
        };
        sp.Children.Add(_curveEditor);
        var sliderRow = FormRow("Обороты вручную");
        _fanSlider = new Slider { Width = 280, Minimum = 30, Maximum = 100, TickFrequency = 1, IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center };
        _fanSliderText = new TextBlock { Foreground = Ink, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), Width = 46 };
        _fanSlider.ValueChanged += (_, _) =>
        {
            _fanSliderText.Text = $"{Math.Round(_fanSlider.Value)}%";
            if (_fanModeBox?.SelectedValue as string == "manual") RefreshFanCurvePreview();
        };
        _fanSlider.Value = Kept("fanManual", (double)_settings.FanManualPercent);
        _fanSliderText.Text = $"{Math.Round(_fanSlider.Value)}%";
        _edits["fanManual"] = () => Math.Round(_fanSlider.Value) != _settings.FanManualPercent ? _fanSlider.Value : null;
        sliderRow.Children.Add(_fanSlider);
        sliderRow.Children.Add(_fanSliderText);
        sp.Children.Add(sliderRow);
        RefreshFanCurvePreview();
        var maxRow = FormRow("Аварийный порог температуры, °C");
        _fanMaxTempBox = EditBox("fanMaxTemp", Invariant(_settings.FanMaxTempC));
        maxRow.Children.Add(_fanMaxTempBox);
        maxRow.Children.Add(new TextBlock { Text = Loc.T("60–95; при достижении управление возвращается прошивке"), Foreground = Muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) });
        sp.Children.Add(maxRow);
        var hystRow = FormRow("Гистерезис кривой, °C");
        _fanHysteresisBox = EditBox("fanHysteresis", Invariant(_settings.FanHysteresisC));
        hystRow.Children.Add(_fanHysteresisBox);
        sp.Children.Add(hystRow);
        sp.Children.Add(ButtonRow(10, MakeButton("Применить режим", (_, _) => ApplyFanFromUi()), MakeButton("Вернуть авто", (_, _) => ReturnFanAuto())));
        sp.Children.Add(Note("Кривые повышают обороты ступенями с гистерезисом. Режимы «Вручную» и «Максимум» действуют, пока вы не выберете другой. При выходе из PulseEye, потере связи с видеокартой, перегреве или ошибке команды управление сразу возвращается прошивке."));
        panel.Children.Add(ctrl);

        // Быстрый лимит мощности GPU
        var plCard = Card(new StackPanel());
        var plSp = (StackPanel)plCard.Child;
        plSp.Children.Add(Section("ЛИМИТ МОЩНОСТИ GPU (NVIDIA)"));
        _powerLimitButtons = ButtonRow(0,
            MakeButton("65% · тихо", (_, _) => _ = SetPowerLimitAsync(65)),
            MakeButton("80% · экономно", (_, _) => _ = SetPowerLimitAsync(80)),
            MakeButton("100% · штатно", (_, _) => _ = SetPowerLimitAsync(null)),
            MakeButton("110% · максимум", (_, _) => _ = SetPowerLimitAsync(110)));
        plSp.Children.Add(_powerLimitButtons);
        _powerLimitStatusText = new TextBlock { Foreground = Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        plSp.Children.Add(_powerLimitStatusText);
        panel.Children.Add(plCard);

        var hw = Card(new StackPanel());
        var hsp = (StackPanel)hw.Child;
        hsp.Children.Add(Section("ПЛАТА, ПРОЦЕССОР И ДРУГИЕ КАНАЛЫ"));
        _lhmStatus = new TextBlock { Foreground = Ink, FontSize = 13, TextWrapping = TextWrapping.Wrap, LineHeight = 21 };
        hsp.Children.Add(_lhmStatus);
        _lhmRows = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        hsp.Children.Add(_lhmRows);
        hsp.Children.Add(ButtonRow(8,
            MakeButton("Обновить обнаружение", (_, _) => _ = RunLhmAsync(async () =>
            {
                await _lhmFans.DiscoverAsync();
                return _lhmFans.IsConnected ? new LocText("Список каналов обновлён.") : _lhmFans.Snapshot.StatusText;
            })),
            MakeButton("Вернуть все каналы в «Авто»", (_, _) => _ = RunLhmAsync(async () =>
            {
                var r = await _lhmFans.ReleaseAllAsync();
                if (r.Ok) _lhmPending.Clear();
                return r.Ok ? new LocText("Все каналы, которыми управлял PulseEye, возвращены прошивке.") : r.Message;
            }))));
        hsp.Children.Add(Note("Заданные здесь обороты действуют, пока открыт Центр управления: при закрытии окна PulseEye возвращает каналы прошивке. Он не перехватывает каналы при запуске и не трогает чужие настройки, а датчики без управления показывает без ползунка."));
        panel.Children.Add(hw);
        return Scroll(panel);
    }

    private static int ReadInt(TextBox? box, int fallback) =>
        double.TryParse(box?.Text?.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && Math.Abs(value) < 1_000_000
            ? (int)Math.Round(value) : fallback;

    private void ApplyFanFromUi()
    {
        if (_fanModeBox == null || _fanSlider == null || _fanTempSourceBox == null) return;
        _settings.FanMode = _fanModeBox.SelectedValue as string ?? "auto";
        if (_settings.FanMode == "auto") _settings.CustomFanCurve = AppSettings.DefaultCustomFanCurve();
        _settings.FanTempSource = _fanTempSourceBox.SelectedValue as string ?? "gpu";
        _settings.FanManualPercent = (int)Math.Round(_fanSlider.Value);
        // Ввод не из допустимого диапазона исправляет Normalize, а поля затем показывают то, что действует на деле.
        _settings.FanMaxTempC = Math.Max(1, ReadInt(_fanMaxTempBox, _settings.FanMaxTempC));
        _settings.FanHysteresisC = ReadInt(_fanHysteresisBox, _settings.FanHysteresisC);
        SaveApply();
        Commit(_fanMaxTempBox, Invariant(_settings.FanMaxTempC));
        Commit(_fanHysteresisBox, Invariant(_settings.FanHysteresisC));
        RefreshFanCurvePreview();
        ApplyFanPolicy();
    }

    private void ReturnFanAuto()
    {
        _settings.FanMode = "auto";
        _settings.CustomFanCurve = AppSettings.DefaultCustomFanCurve();
        SaveApply();
        if (_fanModeBox != null) _fanModeBox.SelectedValue = "auto";
        RefreshFanCurvePreview();
        ApplyFanPolicy();
    }

    /// <summary>
    /// Показывает фактическую кривую выбранного режима. Редактируется только «Своя кривая»;
    /// для пресетов, ручного процента и «Авто» это предпросмотр, поэтому клики не меняют сохранённые точки.
    /// </summary>
    private void RefreshFanCurvePreview()
    {
        if (_curveEditor == null) return;
        string mode = _fanModeBox?.SelectedValue as string ?? _settings.FanMode;
        var custom = _settings.CustomFanCurve.Select(p => new FanCurvePoint(p.TempC, p.Percent));
        int manual = (int)Math.Round(_fanSlider?.Value ?? _settings.FanManualPercent);
        FanCurve curve;
        bool editable = mode == "custom";
        switch (mode)
        {
            case "quiet":
                curve = FanCurves.Quiet;
                SetCurveState(Loc.T("Тихий · предпросмотр фактической кривой. Чтобы менять точки, выберите «Своя кривая»."), false);
                break;
            case "game":
                curve = FanCurves.Game;
                SetCurveState(Loc.T("Игровой · предпросмотр фактической кривой. Чтобы менять точки, выберите «Своя кривая»."), false);
                break;
            case "max":
                curve = FanCurves.Max;
                SetCurveState(Loc.T("Максимум · 100% на всей шкале."), false);
                break;
            case "manual":
                curve = FanCurves.Manual(manual);
                SetCurveState(Loc.Format("Вручную · постоянные {0}% на всей шкале.", manual), false);
                break;
            case "custom":
                curve = FanCurves.ForMode("custom", custom);
                SetCurveState(Loc.T("Своя кривая · можно редактировать: тяните точки мышью, двойной клик добавляет, правая кнопка удаляет."), true);
                break;
            default:
                curve = FanCurves.InitialTemplate;
                SetCurveState(Loc.T("Авто · управляет прошивка. Показан исходный шаблон; кнопка «Вернуть авто» сбрасывает кривую в исходное положение."), false);
                break;
        }
        _curveEditor.SetPoints(curve.Points.Select(p => new FanCurvePointDto { TempC = p.TempC, Percent = p.Percent }));
        _curveEditor.SetEditable(editable);
    }

    private void SetCurveState(string text, bool editable)
    {
        if (_curveStateText == null) return;
        _curveStateText.Text = text;
        _curveStateText.Foreground = editable ? Cyan : Muted;
    }

    /// <summary>Режим выбран вручную, поэтому после игры профиль его уже не возвращает.</summary>
    private async void ApplyFanPolicy()
    {
        _profiles?.NotifyManualUiChange(fan: true);
        await _monitor.SetGpuFanPolicyAsync(GpuFanPolicy.From(_settings));
        RefreshFans();
    }

    private async Task SetPowerLimitAsync(int? percent)
    {
        if (_powerBusy) return;
        _powerBusy = true;
        RefreshPowerLimit();
        try
        {
            _profiles?.NotifyManualUiChange(powerLimit: true);
            await _monitor.SetGpuPowerLimitPercentAsync(percent);
        }
        finally
        {
            _powerBusy = false;
            RefreshPowerLimit();
        }
    }

    private void RefreshPowerLimit()
    {
        if (_powerLimitStatusText == null || _powerLimitButtons == null) return;
        var s = _monitor.Latest;
        int? now = MonitorService.CurrentPowerLimitPercent(s);
        _powerLimitButtons.IsEnabled = now.HasValue && !_powerBusy;
        string text = now is int percent
            ? Loc.Format("Сейчас действует {0:0} Вт — {1}% от штатного. Значение держится до перезагрузки компьютера или до выбора другого.", s.GpuPowerLimitW, percent)
            : Loc.T("Недоступно: лимит мощности меняется только на видеокартах NVIDIA, которые сообщают его драйверу.");
        var last = _monitor.GpuPowerLimitStatus;
        _powerLimitStatusText.Text = last.IsEmpty ? text : text + "\n" + last;
    }

    private void RefreshFans()
    {
        if (_fanCapText == null || _fanStatusText == null) return;
        var s = _monitor.Latest;
        var cap = _monitor.Gpu.GetFanControlCapability();
        string card = Loc.Format("Видеокарта: {0} · драйвер {1}", s.GpuOk ? s.GpuTitle : Loc.T("н/д"), string.IsNullOrWhiteSpace(s.GpuDriverVersion) ? Loc.T("н/д") : s.GpuDriverVersion);
        if (cap.Supported)
            _fanCapText.Text = card + "\n"
                + Loc.Format("Вентиляторов: {0} · диапазон {1}–{2}% · сейчас {3:0}% / {4:0} об/мин", cap.FanCount, cap.MinPercent, cap.MaxPercent, s.GpuFanPercent, s.GpuFanRpm) + "\n"
                + Loc.T(cap.CurrentPolicy == FanPolicy.Manual ? "Оборотами управляет программа" : "Оборотами управляет прошивка") + " · "
                + Loc.T(cap.AutoRestoreSupported ? "автоматический возврат прошивке поддерживается" : "драйвер не подтверждает автоматический возврат прошивке");
        else if (s.GpuOk)
            _fanCapText.Text = card + "\n" + Loc.Format("Управление кулером недоступно: {0}", cap.Message);
        else
            _fanCapText.Text = Loc.T("Видеокарта сейчас не отвечает. PulseEye повторит подключение сам, как только драйвер станет доступен.")
                + (s.GpuStatus.IsEmpty ? "" : "\n" + s.GpuStatus);
        _fanStatusText.Text = Loc.Format("Текущий режим: {0}", _monitor.GpuFanStatus)
            + (_profiles?.OverridesFan == true ? "\n" + Loc.T("Режим временно задан профилем игры. После выхода вернётся ваш.") : "");
        _fanStatusText.Foreground = _monitor.GpuFanMode == "auto" ? Good : Cyan;
        if (_fanSlider != null && cap.Supported) { _fanSlider.Minimum = Math.Max(0, cap.MinPercent); _fanSlider.Maximum = Math.Max(cap.MinPercent + 1, cap.MaxPercent); }
        if (_curveEditor != null)
        {
            double? gpu = s.GpuTempOk ? s.GpuTemp : null;
            var (temp, source) = _settings.FanTempSource switch
            {
                "gpu_hotspot" => (s.GpuHotspotC ?? gpu, "Hotspot"),
                "cpu" => (s.CpuTempC, "CPU"),
                "max_cpu_gpu" => (gpu is double g && s.CpuTempC is double c ? Math.Max(g, c) : gpu ?? s.CpuTempC, "Max"),
                _ => (gpu, "GPU"),
            };
            // У прошивки своя кривая, её значения драйвер не отдаёт: для «Авто» шаблон не выдаём за реальную цель.
            string previewMode = _fanModeBox?.SelectedValue as string ?? _settings.FanMode;
            _curveEditor.SetLiveTemperature(previewMode == "auto" ? null : temp, source);
        }
        RefreshPowerLimit();
        RefreshHardwareFans();
    }

    private void RefreshHardwareFans()
    {
        if (_lhmStatus == null || _lhmRows == null) return;
        var snap = _lhmFans.Snapshot;
        var devices = snap.Devices;
        bool helper = _monitor.Helper.IsConnected;
        string status;
        if (!helper)
            status = Loc.T("Помощник датчиков не запущен. Каналы платы и процессора появятся после его запуска, а видеокарта выше управляется напрямую.");
        else if (!_lhmFans.IsConnected)
            status = snap.Error.IsEmpty ? Loc.T("Подключение к помощнику…") : snap.Error;
        else if (devices.Count == 0)
            status = Loc.T("Помощник работает, но управляемых вентиляторов для этого оборудования не нашёл.");
        else
            status = Loc.Format("Подключено · режим: {0} · управляемых каналов: {1} из {2}", Loc.T(snap.Mode.ToDisplayName()), devices.Count(d => d.Available), devices.Count);
        var inventory = _monitor.Latest.HardwareInventory;
        if (inventory.Count > 0) status += "\n" + Loc.Format("Компоненты: {0}", string.Join(" · ", inventory.Select(ComponentLabel)));
        if (!_lhmMessage.IsEmpty) status += "\n" + _lhmMessage;
        _lhmStatus.Text = status;
        _lhmStatus.Foreground = helper && _lhmFans.IsConnected ? Ink : Muted;

        string sig = string.Join("|", devices.Select(d => $"{d.Id}^{d.Name}^{d.Available}^{d.MinPercent:0.#}^{d.MaxPercent:0.#}"));
        if (!string.Equals(sig, _lhmRowsSig, StringComparison.Ordinal))
        {
            _lhmRowsSig = sig;
            _lhmRows.Children.Clear();
            _lhmControls.Clear();
            foreach (var d in devices) _lhmRows.Children.Add(BuildHardwareFanRow(d));
        }
        foreach (var d in devices)
        {
            if (!_lhmControls.TryGetValue(d.Id, out var ctl)) continue;
            if (!d.Available)
            {
                ctl.State.Text = Loc.Format("только чтение · {0}", d.UnavailableReason.IsEmpty ? Loc.T("управление не поддерживается") : d.UnavailableReason.ToString());
                continue;
            }
            string mode = d.Mode switch
            {
                "software" => d.AppliedPercent is double applied ? Loc.Format("задано {0:0.#}%", applied) : Loc.T("задано программой"),
                "auto" => Loc.T("авто · прошивка"),
                "undefined" => Loc.T("прошивка · PulseEye не управлял"),
                _ => d.Mode,
            };
            string current = d.CurrentPercent is double cur ? $"{Fmt.N(cur, "0.#")}%" : Loc.T("нет датчика %");
            if (d.Rpm is double rpm) current += " · " + Loc.Format("{0:0} об/мин", rpm);
            ctl.State.Text = $"{current} · {mode}";
            if (ctl.Slider == null || _lhmPending.ContainsKey(d.Id)) continue;
            double want = Math.Clamp(d.AppliedPercent ?? d.CurrentPercent ?? ctl.Slider.Value, ctl.Slider.Minimum, ctl.Slider.Maximum);
            if (Math.Abs(ctl.Slider.Value - want) <= 0.01) continue;
            _syncingLhm = true;
            try { ctl.Slider.Value = want; } finally { _syncingLhm = false; }
        }
    }

    private static string ComponentLabel(string raw)
    {
        int bar = raw.IndexOf('|');
        string kind = bar > 0 ? raw[..bar] : "";
        string name = bar > 0 ? raw[(bar + 1)..] : raw;
        string label = kind switch
        {
            "Cpu" => Loc.T("процессор"),
            "Motherboard" => Loc.T("плата"),
            "GpuNvidia" or "GpuAmd" or "GpuIntel" => Loc.T("видеокарта"),
            "Storage" => Loc.T("накопитель"),
            _ => kind,
        };
        return label.Length > 0 ? $"{label}: {name}" : name;
    }

    private FrameworkElement BuildHardwareFanRow(FanDeviceInfo d)
    {
        var block = new StackPanel { Margin = new Thickness(0, 7, 0, 5) };
        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var state = new TextBlock { Foreground = Muted, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), MaxWidth = 560, TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(state, 1);
        head.Children.Add(new TextBlock { Text = d.Name, Foreground = Ink, FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        head.Children.Add(state);
        block.Children.Add(head);
        if (!d.Available)
        {
            _lhmControls[d.Id] = (null, state);
            return block;
        }
        var ctl = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 5, 0, 0) };
        double lo = Math.Max(d.MinPercent, _lhmFans.Options.MinimumManualPercent);
        double hi = Math.Max(lo + 1, d.MaxPercent);
        string id = d.Id;
        double start = _lhmPending.TryGetValue(id, out double pending) ? pending : d.AppliedPercent ?? d.CurrentPercent ?? 50;
        var slider = new Slider { Width = 250, Minimum = lo, Maximum = hi, TickFrequency = 1, IsSnapToTickEnabled = true, Value = Math.Clamp(start, lo, hi), VerticalAlignment = VerticalAlignment.Center };
        var value = new TextBlock { Text = $"{Math.Round(slider.Value)}%", Foreground = Ink, Width = 48, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        slider.ValueChanged += (_, _) =>
        {
            value.Text = $"{Math.Round(slider.Value)}%";
            // Выбранное, но ещё не применённое значение не сбрасываем показаниями датчика.
            if (!_syncingLhm) _lhmPending[id] = slider.Value;
        };
        var apply = MakeButton("Применить", (_, _) => _ = RunLhmAsync(async () =>
        {
            var r = await _lhmFans.ApplyManualAsync(id, Math.Round(slider.Value));
            if (r.Ok) _lhmPending.Remove(id);
            return r.Message;
        }));
        apply.Height = 28;
        apply.Margin = new Thickness(8, 0, 0, 0);
        ctl.Children.Add(slider);
        ctl.Children.Add(value);
        ctl.Children.Add(apply);
        block.Children.Add(ctl);
        _lhmControls[id] = (slider, state);
        return block;
    }

    private async Task RunLhmAsync(Func<Task<LocText>> command)
    {
        if (_lhmBusy) return;
        _lhmBusy = true;
        try { _lhmMessage = await command(); }
        catch (Exception ex) { _lhmMessage = new LocText("Ошибка управления вентиляторами: {0}", LocText.From(ex)); }
        finally { _lhmBusy = false; if (IsVisible) RefreshFans(); }
    }

    // ───────────────────────── HID batteries ─────────────────────────
    private string _batterySig = "";

    private FrameworkElement BuildBatteries()
    {
        var panel = new StackPanel();
        panel.Children.Add(PageTitle("Беспроводные батареи HID", "Logitech, Razer, SteelSeries, Corsair, Sony DualSense и DualShock 4, геймпады Xbox и Bluetooth-устройства — без фирменных программ."));
        _batteryStatus = new TextBlock { Foreground = Muted, FontSize = 12, Margin = new Thickness(2, 0, 0, 12), TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(_batteryStatus);
        _batteryRows = new StackPanel();
        panel.Children.Add(_batteryRows);
        return Scroll(panel);
    }

    private void RefreshBatteries()
    {
        if (_batteryRows == null || _batteryStatus == null) return;
        var devices = _monitor.Latest.WirelessBatteries is { Count: > 0 } live ? live : WirelessBatteryService.LatestDevices;
        _batteryStatus.Text = devices.Count == 0 && WirelessBatteryService.LatestRefreshUtc == DateTime.MinValue
            ? Loc.T("Поиск беспроводных мышей и клавиатур…")
            : Loc.Format("Устройств с зарядом: {0}. Опрос раз в 30 секунд.", devices.Count);
        string sig = string.Join("|", devices.Select(d => $"{d.DeviceId}^{d.Name}^{d.Percent}^{d.IsCharging}^{d.Status}"));
        if (_batteryRows.Children.Count > 0 && sig == _batterySig) return;
        _batterySig = sig;
        _batteryRows.Children.Clear();
        if (devices.Count == 0)
        {
            _batteryRows.Children.Add(EmptyCard("Устройств с известным уровнем заряда нет. Это нормально, если мышь или клавиатура подключены по проводу, выключены или не сообщают заряд. PulseEye не показывает такие устройства, чтобы не выводить выдуманные проценты."));
            return;
        }
        foreach (var d in devices) _batteryRows.Children.Add(BuildBatteryCard(d));
    }

    private static Border BuildBatteryCard(WirelessBatteryInfo d)
    {
        int? percent = d.ReportsLevel ? d.Percent : null;
        Brush color = percent switch { null => Muted, <= 15 => Bad, <= 35 => Amber, _ => Good };
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(new Border { Width = 48, Height = 48, CornerRadius = new CornerRadius(13), Background = Solid("#122C42"), Child = new TextBlock { Text = percent <= 15 ? "!" : "HID", Foreground = color, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 } });
        var mid = new StackPanel { Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        mid.Children.Add(new TextBlock { Text = d.Name, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Ink, TextTrimming = TextTrimming.CharacterEllipsis });
        string kind = d.DeviceKind switch
        {
            "keyboard" => Loc.T("Клавиатура"),
            "headphones" => Loc.T("Наушники"),
            "gamepad" => Loc.T("Геймпад"),
            _ => Loc.T("Мышь"),
        };
        string state = d.IsCharging == true ? Loc.T("заряжается") : d.Status switch
        {
            WirelessBatteryStatus.Ok => Loc.T("от батареи"),
            WirelessBatteryStatus.Sleeping => Loc.T("спит или выключена"),
            WirelessBatteryStatus.NotResponding => Loc.T("нет ответа"),
            _ => Loc.T("заряд неизвестен"),
        };
        mid.Children.Add(new TextBlock { Text = $"{kind} · {state}" + (string.IsNullOrWhiteSpace(d.Transport) ? "" : $" · {d.Transport}"), Foreground = Muted, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
        mid.Children.Add(new ProgressBar { Minimum = 0, Maximum = 100, Value = percent ?? 0, Height = 7, Width = 230, Foreground = color, Background = Solid("#1B3048"), BorderThickness = new Thickness(0), Margin = new Thickness(0, 7, 0, 0), HorizontalAlignment = HorizontalAlignment.Left });
        Grid.SetColumn(mid, 1);
        g.Children.Add(mid);
        var value = new TextBlock { Text = percent is int p ? $"{p}%" : "—", FontSize = 25, FontWeight = FontWeights.Bold, Foreground = color, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0), FontFamily = new FontFamily("Bahnschrift, Segoe UI") };
        Grid.SetColumn(value, 2);
        g.Children.Add(value);
        return new Border { Background = Panel, BorderBrush = Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(16, 13, 18, 13), Margin = new Thickness(0, 0, 0, 10), Child = g };
    }
    // ───────────────────────── Web SensorPanel, Profiles, Alerts & Taskbar ─────────────────────────
    private TextBlock? _webStatusText, _webUrlText, _webObsText, _webApiText, _webWarningText, _webNoteText, _webQrHint, _profileLiveText, _taskSchedStatusText, _taskResultText;
    private TextBox? _portBox, _pinBox;
    private Button? _openWebButton, _copyPhoneButton, _copyObsButton, _taskInstallButton, _taskRemoveButton;
    private System.Windows.Controls.Image? _qrImage;
    private StackPanel? _alertsFeed;
    private GameProfilesEditor? _profilesEditor;
    private (LocText Text, Brush Color) _webNote, _taskResult;
    private bool _taskBusy;
    /// <summary>Права на файлы программы проверяются при построении вкладки, а не каждую секунду.</summary>
    private (bool CanInstall, LocText Reason) _taskAvailability;
    private string _alertsSig = "";

    private FrameworkElement BuildWebAndProfiles()
    {
        var panel = new StackPanel();
        panel.Children.Add(PageTitle("Веб-экран, профили игр и уведомления", "Показатели на телефоне или мини-экране по QR-коду, прозрачный оверлей для OBS, свои режимы под каждую игру и предупреждения о перегреве."));
        panel.Children.Add(BuildWebCard());
        panel.Children.Add(BuildProfilesCard());
        panel.Children.Add(BuildSystemCard());
        panel.Children.Add(BuildAlertsCard());
        return Scroll(panel);
    }

    private FrameworkElement BuildWebCard()
    {
        var sp = new StackPanel();
        sp.Children.Add(Section("ВЕБ-ПАНЕЛЬ: ТЕЛЕФОН, МИНИ-ЭКРАН И OBS"));
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
        left.Children.Add(Toggle("Включить веб-панель на этом компьютере", () => _settings.WebPanelEnabled, v => _settings.WebPanelEnabled = v, RefreshWebAndProfiles));
        left.Children.Add(Toggle("Доступ из локальной сети (телефон, планшет)", () => _settings.WebPanelLanAccess, v => _settings.WebPanelLanAccess = v, RefreshWebAndProfiles));
        _webWarningText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        left.Children.Add(_webWarningText);

        var pinRow = FormRow("PIN-код для доступа по сети", 210);
        _pinBox = EditBox("pin", _settings.WebPanelToken, 120);
        _pinBox.MaxLength = WebPanelServer.MaxTokenLength;
        pinRow.Children.Add(_pinBox);
        pinRow.Children.Add(Margin(MakeButton("Сохранить", (_, _) => SavePin(_pinBox.Text.Trim())), 8, 0, 0, 0));
        pinRow.Children.Add(Margin(MakeButton("Новый PIN", (_, _) => SavePin(WebPanelServer.NewToken())), 8, 0, 0, 0));
        left.Children.Add(pinRow);

        var portRow = FormRow("Порт", 210);
        _portBox = EditBox("port", Invariant(_settings.WebPanelPort));
        portRow.Children.Add(_portBox);
        portRow.Children.Add(Margin(MakeButton("Применить", (_, _) =>
        {
            _settings.WebPanelPort = Math.Max(1, ReadInt(_portBox, _settings.WebPanelPort));
            SaveApply();
            Commit(_portBox, Invariant(_settings.WebPanelPort));
            RefreshWebAndProfiles();
        }), 8, 0, 0, 0));
        left.Children.Add(portRow);
        var themeRow = FormRow("Оформление страницы", 210);
        themeRow.Children.Add(Choice(140, () => _settings.WebPanelTheme, v => _settings.WebPanelTheme = (string)v, ("Horizon", "horizon"), ("Obsidian", "obsidian"), ("Ember", "ember"), ("Neon", "neon")));
        left.Children.Add(themeRow);

        _webStatusText = new TextBlock { Foreground = Cyan, FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 4) };
        left.Children.Add(_webStatusText);
        _webUrlText = new TextBlock { Foreground = Ink, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) };
        left.Children.Add(_webUrlText);
        _webObsText = new TextBlock { Foreground = Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) };
        left.Children.Add(_webObsText);
        _webApiText = new TextBlock { Foreground = Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) };
        left.Children.Add(_webApiText);
        _openWebButton = MakeButton("Открыть в браузере", (_, _) => { if (_webPanel is { IsRunning: true }) OpenUrl(_webPanel.BrowserUrl); });
        _copyPhoneButton = MakeButton("Копировать адрес для телефона", (_, _) => { if (_webPanel is { IsRunning: true }) CopyWebAddress(_webPanel.PhoneAccessUrl); });
        _copyObsButton = MakeButton("Копировать адрес для OBS", (_, _) => { if (_webPanel is { IsRunning: true }) CopyWebAddress(_webPanel.ObsUrl); });
        left.Children.Add(ButtonRow(8, _openWebButton, _copyPhoneButton, _copyObsButton));
        _webNoteText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        left.Children.Add(_webNoteText);
        grid.Children.Add(left);

        var qr = new Grid();
        _qrImage = new System.Windows.Controls.Image { Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(_qrImage, BitmapScalingMode.NearestNeighbor);
        _webQrHint = new TextBlock { Foreground = Solid("#475569"), FontSize = 11.5, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8) };
        qr.Children.Add(_qrImage);
        qr.Children.Add(_webQrHint);
        var qrBox = new Border { Width = 176, Height = 176, Background = Brushes.White, CornerRadius = new CornerRadius(12), Padding = new Thickness(8), VerticalAlignment = VerticalAlignment.Top, Child = qr };
        Grid.SetColumn(qrBox, 1);
        grid.Children.Add(qrBox);
        sp.Children.Add(grid);
        return Card(sp);
    }

    private void SavePin(string pin)
    {
        if (!WebPanelServer.IsValidToken(pin))
        {
            _webNote = (new LocText("PIN не сохранён: нужно от {0} до {1} латинских букв и цифр без пробелов.", WebPanelServer.MinTokenLength, WebPanelServer.MaxTokenLength), Bad);
            RefreshWebAndProfiles();
            return;
        }
        bool changed = pin != _settings.WebPanelToken;
        _settings.WebPanelToken = pin;
        SaveApply();
        Commit(_pinBox, _settings.WebPanelToken);
        if (changed) _webNote = ("PIN изменён. Подключённые телефоны и OBS нужно подключить заново: старый адрес больше не действует.", Good);
        RefreshWebAndProfiles();
    }

    private void CopyWebAddress(string url)
    {
        // Буфер обмена может быть занят другой программой — тогда Windows отвечает ошибкой, а не ждёт.
        try { Clipboard.SetDataObject(url, true); _webNote = ("Адрес скопирован.", Good); }
        catch (Exception) { _webNote = ("Не удалось скопировать: буфер обмена занят другой программой. Повторите ещё раз.", Amber); }
        RefreshWebAndProfiles();
    }

    private static void OpenUrl(string url)
    {
        try { using var _ = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private FrameworkElement BuildProfilesCard()
    {
        var sp = new StackPanel();
        sp.Children.Add(Section("ПРОФИЛИ ИГР"));
        _profileLiveText = new TextBlock { Foreground = Cyan, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        sp.Children.Add(_profileLiveText);
        sp.Children.Add(Toggle("Включать профили автоматически при запуске игры", () => _settings.GameProfilesEnabled, v => _settings.GameProfilesEnabled = v, RefreshWebAndProfiles));

        sp.Children.Add(SubSection("Для любой игры без своего профиля"));
        sp.Children.Add(Toggle("Сворачивать виджет в компактную полоску", () => _settings.AutoGameCompact, v => _settings.AutoGameCompact = v));
        sp.Children.Add(Toggle("Включать «клик-сквозь»", () => _settings.AutoGameClickThrough, v => _settings.AutoGameClickThrough = v));
        var fanRow = FormRow("Режим кулера GPU");
        fanRow.Children.Add(Choice(280, () => _settings.AutoGameFanMode, v => _settings.AutoGameFanMode = (string)v, GameProfilesEditor.FanOptions));
        sp.Children.Add(fanRow);
        var planRow = FormRow("Схема электропитания Windows");
        planRow.Children.Add(Choice(280, () => _settings.AutoGamePowerPlan, v => _settings.AutoGamePowerPlan = (string)v, GameProfilesEditor.PlanOptions));
        sp.Children.Add(planRow);

        sp.Children.Add(SubSection("Профили отдельных игр"));
        _profilesEditor = new GameProfilesEditor(_settings, SaveApply, _profilesEditor);
        sp.Children.Add(_profilesEditor);
        sp.Children.Add(Note("Профиль действует, пока игра запущена, а после выхода PulseEye возвращает прежние значения. Всё, что вы поменяли во время игры сами, остаётся как есть."));
        return Card(sp);
    }

    private FrameworkElement BuildSystemCard()
    {
        var sp = new StackPanel();
        sp.Children.Add(Section("ПАНЕЛЬ ЗАДАЧ, СЕТЬ И ЗАПУСК БЕЗ UAC"));
        sp.Children.Add(Toggle("Показывать мини-полоску на панели задач Windows", () => _settings.TaskbarStripEnabled, v => _settings.TaskbarStripEnabled = v));
        var stripStyleRow = FormRow("Стиль мини-полоски");
        stripStyleRow.Children.Add(Choice(300, () => _settings.TaskbarStripStyle, v => _settings.TaskbarStripStyle = (string)v,
            ("Aurora", "aurora"), ("Классика", "classic"), ("Моно", "mono"), ("С кривыми", "curve")));
        sp.Children.Add(stripStyleRow);
        sp.Children.Add(SubSection("ПОКАЗАТЕЛИ МИНИ-ПОЛОСКИ"));
        var stripMetricsPanel = new WrapPanel();
        foreach (var (kind, label) in new[] { ("cpu", "ЦП"), ("gpu", "ГП"), ("ram", "Память"), ("net", "Сеть"), ("ping", "Пинг"), ("fps", "FPS") })
        {
            var stripBox = CheckRow(label, _settings.TaskbarStripMetrics.Contains(kind, StringComparer.OrdinalIgnoreCase));
            stripBox.Margin = Th(0, 5, 16, 7);
            stripBox.Tag = kind;
            stripBox.Click += (_, _) =>
            {
                var next = new List<string>(_settings.TaskbarStripMetrics);
                if (stripBox.IsChecked == true)
                {
                    if (!next.Contains(kind, StringComparer.OrdinalIgnoreCase)) next.Add(kind);
                }
                else next.RemoveAll(v => string.Equals(v, kind, StringComparison.OrdinalIgnoreCase));
                _settings.TaskbarStripMetrics = next;
                SaveApply();
                _settings.Normalize();
                foreach (var child in stripMetricsPanel.Children.OfType<CheckBox>())
                    child.IsChecked = child.Tag is string tag && _settings.TaskbarStripMetrics.Contains(tag, StringComparer.OrdinalIgnoreCase);
            };
            stripMetricsPanel.Children.Add(stripBox);
        }
        sp.Children.Add(stripMetricsPanel);
        sp.Children.Add(Note("Отметьте показатели, которые должны быть видны в мини-полоске на панели задач. Aurora рисует их с градиентом, «Классика» — значки и цифры, «Моно» — одноцветный строгий вид, «С кривыми» — ещё и мини-графики ЦП и ГП. Если полоска не помещается в панель, последние показатели временно скрываются, но не удаляются из настроек."));
        sp.Children.Add(Toggle("Измерять пинг и потери пакетов (отправляет запросы на сервер ниже раз в несколько секунд)", () => _settings.PingEnabled, v =>
        {
            _settings.PingEnabled = v;
            _settings.SetEnabled(MetricKind.Ping, v);
        }));
        var pingRow = FormRow("Сервер для пинга");
        var pingBox = EditBox("pingHost", _settings.PingTargetHost, 170);
        pingRow.Children.Add(pingBox);
        pingRow.Children.Add(Margin(MakeButton("Сохранить", (_, _) =>
        {
            _settings.PingTargetHost = pingBox.Text;
            SaveApply();
            Commit(pingBox, _settings.PingTargetHost);
        }), 8, 0, 0, 0));
        sp.Children.Add(pingRow);

        _taskAvailability = (ScheduledTaskHelper.CanInstall(Environment.ProcessPath, out LocText reason), reason);
        sp.Children.Add(SubSection("Запуск помощника датчиков без окна UAC"));
        _taskSchedStatusText = new TextBlock { Foreground = Muted, FontSize = 12, Margin = new Thickness(0, 0, 0, 6), TextWrapping = TextWrapping.Wrap };
        sp.Children.Add(_taskSchedStatusText);
        _taskInstallButton = MakeButton("Включить запуск без UAC", (_, _) => _ = ChangeHelperTaskAsync(install: true));
        _taskRemoveButton = MakeButton("Удалить задачу Планировщика", (_, _) => _ = ChangeHelperTaskAsync(install: false));
        sp.Children.Add(ButtonRow(0, _taskInstallButton, _taskRemoveButton));
        _taskResultText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        sp.Children.Add(_taskResultText);
        return Card(sp);
    }

    private async Task ChangeHelperTaskAsync(bool install)
    {
        if (_taskBusy) return;
        _taskBusy = true;
        _taskResult = ("Ожидаем подтверждение UAC…", Muted);
        RefreshHelperTask();
        try
        {
            // Ждёт ответа пользователя в окне UAC, поэтому не на UI-потоке.
            var (ok, message) = await Task.Run(() =>
            {
                bool done = install ? ScheduledTaskHelper.Install(null, out LocText text) : ScheduledTaskHelper.Uninstall(out text);
                return (done, text);
            });
            _taskResult = (message, ok ? Good : Amber);
        }
        catch (Exception ex) { _taskResult = (LocText.From(ex), Bad); }
        finally
        {
            _taskBusy = false;
            RefreshHelperTask();
        }
    }

    private void RefreshHelperTask()
    {
        if (_taskSchedStatusText == null || _taskInstallButton == null || _taskRemoveButton == null || _taskResultText == null) return;
        var state = ScheduledTaskHelper.GetStateCached(TimeSpan.FromSeconds(15));
        bool installed = ScheduledTaskHelper.IsInstalledCached(TimeSpan.FromSeconds(15));
        var (canInstall, reason) = _taskAvailability;
        (_taskSchedStatusText.Text, _taskSchedStatusText.Foreground) = state switch
        {
            HelperTaskState.Unknown => (Loc.T("Проверяем Планировщик заданий…"), Muted),
            HelperTaskState.Ready => (Loc.T("Включено: помощник датчиков запускается без окна UAC."), Good),
            HelperTaskState.OtherCopy => (Loc.T("Задача в Планировщике относится к другой копии PulseEye, поэтому эта копия её не использует."), Amber),
            _ when !canInstall => (reason.ToString(), Amber),
            _ => (Loc.T("Выключено: при запуске помощника Windows показывает окно UAC."), Muted),
        };
        _taskInstallButton.IsEnabled = canInstall && !_taskBusy && state is HelperTaskState.NotInstalled or HelperTaskState.OtherCopy;
        _taskRemoveButton.IsEnabled = installed && !_taskBusy;
        ShowNote(_taskResultText, _taskResult);
    }

    private FrameworkElement BuildAlertsCard()
    {
        var sp = new StackPanel();
        sp.Children.Add(Section("УВЕДОМЛЕНИЯ О ПЕРЕГРЕВЕ И ЗАРЯДЕ"));
        sp.Children.Add(Toggle("Включить уведомления (перегрев, остановка кулера, низкий заряд)", () => _settings.AlertsEnabled, v => _settings.AlertsEnabled = v, RefreshWebAndProfiles));
        sp.Children.Add(Toggle("Предупреждать об остановке кулера GPU под нагрузкой", () => _settings.AlertFanZeroRpm, v => _settings.AlertFanZeroRpm = v));
        sp.Children.Add(Toggle("Звук при критических предупреждениях", () => _settings.AlertSound, v => _settings.AlertSound = v));
        var row = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        TextBox Threshold(string label, string key, int value)
        {
            var box = EditBox(key, Invariant(value), 56);
            var cell = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 14, 8) };
            cell.Children.Add(new TextBlock { Text = Loc.T(label), Foreground = Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
            cell.Children.Add(box);
            row.Children.Add(cell);
            return box;
        }
        var battery = Threshold("Заряд ≤ %", "alertBattery", _settings.AlertBatteryPercent);
        var gpu = Threshold("GPU ≥ °C", "alertGpu", _settings.AlertGpuTempC);
        var hotspot = Threshold("GPU Hotspot ≥ °C", "alertHotspot", _settings.AlertGpuHotspotC);
        var cpu = Threshold("CPU ≥ °C", "alertCpu", _settings.AlertCpuTempC);
        var ssd = Threshold("SSD ≥ °C", "alertSsd", _settings.AlertSsdTempC);
        row.Children.Add(Margin(MakeButton("Применить пороги", (_, _) =>
        {
            _settings.AlertBatteryPercent = Math.Max(1, ReadInt(battery, _settings.AlertBatteryPercent));
            _settings.AlertGpuTempC = Math.Max(1, ReadInt(gpu, _settings.AlertGpuTempC));
            _settings.AlertGpuHotspotC = Math.Max(1, ReadInt(hotspot, _settings.AlertGpuHotspotC));
            _settings.AlertCpuTempC = Math.Max(1, ReadInt(cpu, _settings.AlertCpuTempC));
            _settings.AlertSsdTempC = Math.Max(1, ReadInt(ssd, _settings.AlertSsdTempC));
            SaveApply();
            Commit(battery, Invariant(_settings.AlertBatteryPercent));
            Commit(gpu, Invariant(_settings.AlertGpuTempC));
            Commit(hotspot, Invariant(_settings.AlertGpuHotspotC));
            Commit(cpu, Invariant(_settings.AlertCpuTempC));
            Commit(ssd, Invariant(_settings.AlertSsdTempC));
        }), 0, 0, 0, 8));
        sp.Children.Add(row);
        _alertsFeed = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        sp.Children.Add(_alertsFeed);
        return Card(sp);
    }

    private void RefreshWebAndProfiles()
    {
        RefreshWebPanel();
        if (_profileLiveText != null && _profiles != null)
        {
            bool playing = _profiles.ActiveGame is { Length: > 0 };
            string text = playing ? Loc.Format("Сейчас действует профиль «{0}» для игры {1}.", _profiles.ActiveProfileName, _profiles.ActiveGame)
                : _settings.GameProfilesEnabled ? Loc.T("Сейчас ни один профиль не действует. Он включится сам, когда запустится подходящая игра.")
                : Loc.T("Профили выключены: список ниже сохраняется, но не применяется.");
            var warning = _profiles.Warning;
            _profileLiveText.Text = warning.IsEmpty ? text : text + "\n" + warning;
            _profileLiveText.Foreground = !warning.IsEmpty ? Amber : playing ? Good : Muted;
        }
        RefreshHelperTask();
        RefreshAlertsFeed();
    }

    private void RefreshWebPanel()
    {
        if (_webPanel == null || _webStatusText == null || _webUrlText == null || _webObsText == null || _webApiText == null
            || _webWarningText == null || _webNoteText == null || _webQrHint == null || _qrImage == null) return;
        bool running = _webPanel.IsRunning, lan = running && _webPanel.LanAccess;
        _webStatusText.Text = running ? $"{_webPanel.Status} · {Loc.Format("подключено экранов: {0}", _webPanel.ConnectedClients)}"
            : _settings.WebPanelEnabled ? _webPanel.Status.ToString()
            : Loc.T("Веб-панель выключена. Включите её переключателем выше.");
        _webStatusText.Foreground = running ? Good : _settings.WebPanelEnabled ? Bad : Muted;
        _webWarningText.Text = Loc.T(_settings.WebPanelLanAccess
            ? "Внимание: панель видна всем в вашей локальной сети. Открыть её может любой, кто знает PIN, а данные идут без шифрования. Не включайте доступ в чужих и общественных сетях Wi-Fi."
            : "Сейчас панель открывается только на этом компьютере. Для телефона нужен доступ из локальной сети: страницу защитит PIN-код.");
        _webWarningText.Foreground = _settings.WebPanelLanAccess ? Amber : Muted;

        string phoneUrl = lan ? _webPanel.PhoneAccessUrl : "";
        ShowLine(_webUrlText, lan ? Loc.Format("Телефон или планшет: {0}", phoneUrl) : "");
        ShowLine(_webObsText, running ? Loc.Format("Источник «Браузер» в OBS: {0}", _webPanel.ObsUrl) : "");
        ShowLine(_webApiText, running ? $"JSON API: {_webPanel.ApiUrl}" : "");
        if (_openWebButton != null) _openWebButton.IsEnabled = running;
        if (_copyPhoneButton != null) _copyPhoneButton.IsEnabled = lan;
        if (_copyObsButton != null) _copyObsButton.IsEnabled = running;
        ShowNote(_webNoteText, _webNote);

        _webQrHint.Text = lan ? "" : Loc.T("QR-код появится, когда веб-панель включена и открыт доступ из локальной сети.");
        if (phoneUrl == _lastQrUrl && (_qrImage.Source != null) == lan) return;
        _lastQrUrl = phoneUrl;
        try { _qrImage.Source = lan ? QrCodeGenerator.CreateWpfImage(phoneUrl) : null; }
        catch (Exception) { _qrImage.Source = null; }
    }

    private static void ShowLine(TextBlock target, string text)
    {
        target.Text = text;
        target.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static void ShowNote(TextBlock target, (LocText Text, Brush Color) note)
    {
        ShowLine(target, note.Text);
        if (note.Color != null) target.Foreground = note.Color;
    }

    private void RefreshAlertsFeed()
    {
        if (_alertsFeed == null || _alerts == null) return;
        var list = _alerts.RecentAlerts;
        string sig = $"{_settings.AlertsEnabled}|" + string.Join("|", list.Take(6).Select(e => $"{e.Key}@{e.Timestamp.Ticks}"));
        if (_alertsFeed.Children.Count > 0 && sig == _alertsSig) return;
        _alertsSig = sig;
        _alertsFeed.Children.Clear();
        if (list.Count == 0)
        {
            _alertsFeed.Children.Add(new TextBlock { Text = Loc.T(_settings.AlertsEnabled ? "Предупреждений пока не было." : "Уведомления выключены."), Foreground = Muted, FontSize = 12 });
            return;
        }
        foreach (var ev in list.Take(6))
            _alertsFeed.Children.Add(new TextBlock { Text = $"[{ev.Timestamp:HH:mm:ss}] {ev.Title} — {ev.Message}", Foreground = ev.Severity == AlertSeverity.Critical ? Bad : Amber, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) });
    }

    // ───────────────────────── Quick settings ─────────────────────────
    private (LocText Text, Brush Color) _hkNote;

    private FrameworkElement BuildQuickSettings()
    {
        var panel = new StackPanel();
        panel.Children.Add(PageTitle("Быстрые настройки", "Применяются сразу и сохраняются. Полный набор параметров — на вкладке «Настройки»."));
        var potato = new StackPanel();
        var potatoToggle = Toggle("Режим картошки · FPS, ЦП, ГП и температуры", () => _settings.PotatoMode, v => _settings.PotatoMode = v);
        potatoToggle.FontWeight = FontWeights.SemiBold;
        potato.Children.Add(potatoToggle);
        potato.Children.Add(new TextBlock { Text = Loc.T("Отключены датчики ОЗУ, дисков, сети и процессов. Используются только FPS, загрузка и температура ЦП/ГП. При выключении возвращается обычный набор показателей."), FontSize = 12, Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) });
        panel.Children.Add(Card(potato));
        panel.Children.Add(BuildUpdatesCard());

        var sp2 = new StackPanel();
        sp2.Children.Add(Section("ТРЕЙ И ГОРЯЧИЕ КЛАВИШИ"));
        var trayRow = FormRow("Значок в системном трее");
        trayRow.Children.Add(Choice(260, () => _settings.TrayIconMode, v => _settings.TrayIconMode = (string)v, ("Логотип PulseEye", "default"), ("Температура GPU", "gpu_temp"), ("Температура CPU", "cpu_temp"), ("Занятость RAM", "ram")));
        sp2.Children.Add(trayRow);
        sp2.Children.Add(Toggle("Глобальные горячие клавиши включены", () => _settings.HotkeysEnabled, v => _settings.HotkeysEnabled = v));
        sp2.Children.Add(HotkeyRow("Открыть настройки", () => _settings.HotkeySettings, v => _settings.HotkeySettings = v));
        sp2.Children.Add(HotkeyRow("Клик-сквозь", () => _settings.HotkeyClickThrough, v => _settings.HotkeyClickThrough = v));
        sp2.Children.Add(HotkeyRow("Компактная полоска", () => _settings.HotkeyToggleCompact, v => _settings.HotkeyToggleCompact = v));
        _hkStatus = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        ShowNote(_hkStatus, _hkNote);
        sp2.Children.Add(_hkStatus);
        panel.Children.Add(Card(sp2));

        var sp3 = new StackPanel();
        sp3.Children.Add(Section("ДИАГНОСТИКА И ДАННЫЕ"));
        var pollRow = FormRow("Обновление датчиков");
        pollRow.Children.Add(Choice(180, () => _settings.PollIntervalMs, v => _settings.PollIntervalMs = (int)v, ("250 мс · отзывчивее", 250), ("500 мс", 500), ("1 с · баланс", 1000), ("2 с · экономия", 2000)));
        sp3.Children.Add(pollRow);
        var historyRow = FormRow("История графиков в памяти");
        historyRow.Children.Add(Choice(180, () => _settings.HistoryMinutes, v => _settings.HistoryMinutes = (int)v, MinuteOptions(15, 30, 60, 120, 240, 720)));
        sp3.Children.Add(historyRow);
        sp3.Children.Add(Toggle("Включать выбранный режим кулера при старте PulseEye", () => _settings.FanApplyOnStart, v => _settings.FanApplyOnStart = v));
        var open = MakeButton("Открыть полные настройки", (_, _) => SelectPage(SettingsTabIndex));
        open.HorizontalAlignment = HorizontalAlignment.Left;
        open.Margin = new Thickness(0, 14, 0, 0);
        sp3.Children.Add(open);
        panel.Children.Add(Card(sp3));
        return Scroll(panel);
    }

    private static (string, object)[] MinuteOptions(params int[] minutes) =>
        minutes.Select(m => (Loc.Format("{0} мин", m), (object)m)).ToArray();

    private FrameworkElement BuildUpdatesCard()
    {
        var sp = new StackPanel();
        sp.Children.Add(Section("ОБНОВЛЕНИЯ PULSEEYE"));
        _updateStatus = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        sp.Children.Add(_updateStatus);
        _updateCheckButton = MakeButton("Проверить обновления", (_, _) => _ = CheckUpdatesAsync());
        _updateInstallButton = MakeButton("Скачать и установить", (_, _) => _ = InstallUpdateAsync());
        _updateInstallButton.Background = Solid("#0E3B4E");
        _updateInstallButton.BorderBrush = Cyan;
        _updateInstallButton.Foreground = Solid("#ECFEFF");
        _updateCancelButton = MakeButton("Отменить", (_, _) => _updateCancel?.Cancel());
        sp.Children.Add(ButtonRow(0, _updateCheckButton, _updateInstallButton, _updateCancelButton, MakeButton("Открыть релизы на GitHub", (_, _) => OpenUrl(ReleasePage()))));
        _updateNotes = new TextBlock { Foreground = Ink, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), LineHeight = 18 };
        sp.Children.Add(_updateNotes);
        RefreshUpdatesCard();
        return Card(sp);
    }

    /// <summary>Адрес релиза пришёл из ответа сервера, поэтому открываем его, только если он ведёт в наш репозиторий.</summary>
    private string ReleasePage() =>
        _updateInfo?.ReleaseUrl is { } url && url.StartsWith(UpdateService.ReleasesPage + "/", StringComparison.OrdinalIgnoreCase) ? url : UpdateService.ReleasesPage;

    private void RefreshUpdatesCard()
    {
        if (_updateStatus == null || _updateNotes == null || _updateCheckButton == null || _updateInstallButton == null || _updateCancelButton == null) return;
        var (text, color) = _updateState;
        _updateStatus.Text = text.IsEmpty ? Loc.Format("Установлена версия {0}. Кнопка проверит последний релиз на GitHub.", UpdateCheckResult.Format(UpdateService.CurrentVersion)) : text;
        _updateStatus.Foreground = color ?? Muted;
        bool available = _updateInfo is { Ok: true, UpdateAvailable: true };
        bool hasInstaller = available && _updateInfo!.Installer != null && _updateInfo.Checksums != null;
        bool canInstall = hasInstaller && UpdateService.IsInstalledCopy();
        _updateCheckButton.IsEnabled = !_updateBusy;
        _updateInstallButton.Visibility = canInstall ? Visibility.Visible : Visibility.Collapsed;
        _updateInstallButton.IsEnabled = !_updateBusy;
        if (canInstall) _updateInstallButton.Content = Loc.Format("Установить {0}", _updateInfo!.LatestText);
        _updateCancelButton.Visibility = _updateCancel != null ? Visibility.Visible : Visibility.Collapsed;
        if (!available) { ShowLine(_updateNotes, ""); return; }
        string about = Loc.T(canInstall ? "PulseEye скачает установщик с GitHub, проверит его по SHA-256, закроется, обновится и запустится снова."
            : hasInstaller ? "Эта копия работает без установки, поэтому сама не обновляется: скачайте новый архив со страницы релиза."
            : "К этому релизу ещё не приложен установщик. Загляните на страницу релиза.");
        string notes = UpdateService.NotesPreview(_updateInfo!);
        ShowLine(_updateNotes, string.IsNullOrWhiteSpace(notes) ? about : about + "\n\n" + Loc.T("Что нового:") + "\n" + notes);
    }

    private void SetUpdateState(LocText text, Brush color)
    {
        _updateState = (text, color);
        RefreshUpdatesCard();
    }

    private async Task CheckUpdatesAsync()
    {
        if (_updateBusy) return;
        _updateBusy = true;
        _updateInfo = null;
        SetUpdateState("Проверяем релизы на GitHub…", Muted);
        try
        {
            var info = await UpdateService.CheckAsync();
            _updateInfo = info;
            _updateState = (info.Message, !info.Ok ? Bad : info.UpdateAvailable ? Good : Muted);
        }
        catch (Exception ex) { _updateState = (new LocText("Ошибка проверки: {0}", LocText.From(ex)), Bad); }
        finally
        {
            _updateBusy = false;
            RefreshUpdatesCard();
        }
    }

    private async Task InstallUpdateAsync()
    {
        if (_updateBusy || _updateInfo is not { Ok: true, UpdateAvailable: true, Installer: not null } info) return;
        var answer = MessageBox.Show(this,
            Loc.Format("Скачать и установить PulseEye {0}?", info.LatestText) + "\n\n" + Loc.T("PulseEye закроется, установщик заменит файлы и запустит новую версию. Настройки сохранятся."),
            Loc.T("PulseEye · обновление"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes || _updateBusy) return;
        _updateBusy = true;
        using var cancel = new CancellationTokenSource();
        _updateCancel = cancel;
        bool started = false;
        try
        {
            SetUpdateState(new LocText("Скачиваем установщик… {0:0}%", 0), Cyan);
            var progress = new Progress<double>(percent =>
            {
                if (ReferenceEquals(_updateCancel, cancel)) SetUpdateState(new LocText("Скачиваем установщик… {0:0}%", percent), Cyan);
            });
            string path = await UpdateService.DownloadInstallerAsync(info, progress, cancel.Token);
            _updateCancel = null;
            SetUpdateState("Файл проверен по SHA-256. Запускаем установщик…", Good);
            if (_installUpdate != null) started = _installUpdate(path);
            else { UpdateService.ScheduleInstaller(path); started = true; }
            if (!started) _updateState = ("Установщик не запустился. Можно попробовать ещё раз.", Bad);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { _updateState = ("Загрузка отменена.", Muted); }
        catch (Exception ex) { _updateState = (new LocText("Не удалось установить обновление: {0}", LocText.From(ex)), Bad); }
        finally
        {
            _updateCancel = null;
            _updateBusy = started;
            RefreshUpdatesCard();
        }
    }

    private TextBlock? _hkStatus;
    private TextBlock? _updateStatus;
    private TextBlock? _updateNotes;
    private Button? _updateCheckButton, _updateInstallButton, _updateCancelButton;
    private UpdateCheckResult? _updateInfo;
    private (LocText Text, Brush? Color) _updateState;
    private CancellationTokenSource? _updateCancel;
    private bool _updateBusy;

    private FrameworkElement HotkeyRow(string label, Func<string> get, Action<string> set)
    {
        var row = FormRow(label);
        var box = EditBox("hotkey:" + label, get(), 160);
        row.Children.Add(box);
        row.Children.Add(Margin(MakeButton("Применить", (_, _) =>
        {
            if (!HotkeyBinding.TryParse(box.Text, out var parsed)) _hkNote = ("Такое сочетание не подходит. Пример: Ctrl+Alt+S", Bad);
            else if (parsed.Text != get() && new[] { _settings.HotkeySettings, _settings.HotkeyClickThrough, _settings.HotkeyToggleCompact }.Contains(parsed.Text))
                _hkNote = (new LocText("Сочетание {0} уже назначено другому действию PulseEye.", parsed.Text), Bad);
            else
            {
                set(parsed.Text);
                _settings.HotkeysEnabled = true;
                SaveApply();
                Commit(box, get());
                _hkNote = (new LocText("Сохранено: {0} — {1}.", new LocText(label), parsed.Text), Good);
            }
            if (_hkStatus != null) ShowNote(_hkStatus, _hkNote);
        }), 8, 0, 0, 0));
        return row;
    }

    private void SaveApply() { _settings.Normalize(); _apply(); }
    // ───────────────────────── Export ─────────────────────────
    private void ShowInfo(string text) => MessageBox.Show(this, text, "PulseEye", MessageBoxButton.OK, MessageBoxImage.Information);
    private void ShowSaveError(Exception ex) => MessageBox.Show(this, Loc.Format("Не удалось сохранить файл: {0}", LocText.From(ex)), "PulseEye", MessageBoxButton.OK, MessageBoxImage.Warning);

    private async Task ExportCsvAsync()
    {
        string? lastDirectory = string.IsNullOrWhiteSpace(_settings.LastCsvDirectory) ? null : Path.GetDirectoryName(_settings.LastCsvDirectory);
        var dlg = new SaveFileDialog
        {
            Title = Loc.T("Экспорт истории PulseEye"),
            Filter = Loc.T("Таблица CSV") + " (*.csv)|*.csv",
            FileName = $"PulseEye-history-{DateTime.Now:yyyyMMdd-HHmm}.csv",
            InitialDirectory = Directory.Exists(lastDirectory) ? lastDirectory : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            int count = _journal.Count;
            await _journal.ExportCsvToFileAsync(dlg.FileName);
            _settings.LastCsvDirectory = dlg.FileName;
            SaveApply();
            ShowInfo(Loc.Format("Сохранено записей: {0}.", count) + "\n" + dlg.FileName);
        }
        catch (Exception ex) { ShowSaveError(ex); }
    }

    private async Task ExportReportsAsync()
    {
        var dlg = new SaveFileDialog { Title = Loc.T("Экспорт отчётов PulseEye"), Filter = "Markdown (*.md)|*.md", FileName = $"PulseEye-sessions-{DateTime.Now:yyyyMMdd}.md" };
        if (dlg.ShowDialog(this) != true) return;
        var reps = _sessions.GetReports();
        try
        {
            await HistoryJournal.AtomicWriteAllTextAsync(dlg.FileName, BuildReportsMarkdown(reps, DateTime.Now));
            ShowInfo(Loc.Format("Сохранено отчётов: {0}.", reps.Count) + "\n" + dlg.FileName);
        }
        catch (Exception ex) { ShowSaveError(ex); }
    }

    internal static string BuildReportsMarkdown(IReadOnlyList<SessionReport> reps, DateTime now)
    {
        string none = Loc.T("н/д");
        string N(double? value) => value is double v ? Fmt.N(v, "0.0") : none;
        var sb = new StringBuilder();
        sb.AppendLine("# " + Loc.T("PulseEye · отчёты игровых сессий")).AppendLine();
        sb.AppendLine(Loc.Format("Сформировано: {0}. Отчётов: {1}.", now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), reps.Count)).AppendLine();
        foreach (var r in reps)
        {
            sb.AppendLine($"## {r.AppName} — {r.StartLocal.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} … {r.EndLocal.ToString("HH:mm", CultureInfo.InvariantCulture)}").AppendLine();
            sb.AppendLine("- " + Loc.Format("Длительность: {0}", Fmt.Duration(r.DurationSeconds)));
            sb.AppendLine("- " + Loc.Format("Средний FPS: {0}; худшая секунда: {1}; 1% low: {2}", N(r.AvgFps), N(r.MinFps), N(r.Low1Fps)));
            sb.AppendLine("- " + Loc.Format("Худший кадр: {0} мс; кадров: {1}; статтеров: {2}", N(r.WorstFrameMs), r.Frames, r.StutterCount));
            sb.AppendLine("- " + Loc.Format("GPU: макс. {0}°C, средняя {1}°C; CPU: макс. {2}°C", N(r.GpuTempMaxC), N(r.GpuTempAvgC), N(r.CpuTempMaxC)));
            string reasons = string.Join(", ", r.ThrottleReasons.Select(t => $"{Loc.T(t.Reason)}: {t.Events}"));
            sb.AppendLine("- " + Loc.Format("Троттлинг: {0} раз, {1}", r.ThrottleEvents, Fmt.Duration(r.ThrottleSeconds)) + (reasons.Length > 0 ? $" ({reasons})" : ""));
            if (r.AutopsySummary is { Count: > 0 })
            {
                sb.AppendLine("- " + Loc.T("Разбор сессии") + ":");
                foreach (var line in r.AutopsySummary) sb.AppendLine("  - " + line);
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static readonly System.Text.Json.JsonSerializerOptions ExportJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new LocTextPlainJsonConverter() },
    };

    private async Task ExportReportsJsonAsync()
    {
        var dlg = new SaveFileDialog { Title = Loc.T("Экспорт отчётов PulseEye"), Filter = "JSON (*.json)|*.json", FileName = $"PulseEye-sessions-{DateTime.Now:yyyyMMdd}.json" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var reps = _sessions.GetReports();
            await HistoryJournal.AtomicWriteAllTextAsync(dlg.FileName, System.Text.Json.JsonSerializer.Serialize(reps, ExportJson));
            ShowInfo(Loc.Format("Сохранено отчётов: {0}.", reps.Count) + "\n" + dlg.FileName);
        }
        catch (Exception ex) { ShowSaveError(ex); }
    }

    // ───────────────────────── UI helpers ─────────────────────────
    private static SolidColorBrush Solid(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
    private static Thickness Th(double l, double t, double r, double b) => new(l, t, r, b);
    private static new FrameworkElement Margin(FrameworkElement e, double l, double t, double r, double b) { e.Margin = Th(l, t, r, b); return e; }
    private static string Invariant(int value) => value.ToString(CultureInfo.InvariantCulture);
    /// <summary>Перевод прописными буквами по правилам языка: в турецком «i» становится «İ».</summary>
    private static string Upper(string text) => Loc.T(text).ToUpper(Loc.Culture);
    private static StackPanel PageTitle(string title, string subtitle)
    {
        var sp = new StackPanel { Margin = Th(2, 2, 2, 16) };
        sp.Children.Add(new TextBlock { Text = Loc.T(title), FontSize = 21, FontWeight = FontWeights.Bold, Foreground = Ink, TextWrapping = TextWrapping.Wrap });
        sp.Children.Add(new TextBlock { Text = Loc.T(subtitle), FontSize = 12, Foreground = Muted, Margin = Th(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap });
        return sp;
    }
    private static Border Card(UIElement child) => new() { Background = Grad("#121D36", "#181C3B", 20), BorderBrush = Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(18), Padding = Th(18, 15, 18, 15), Margin = Th(0, 0, 0, 12), Child = child };
    private static Border EmptyCard(string text) => new() { Background = Panel, BorderBrush = Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(18), Child = new TextBlock { Text = Loc.T(text), Foreground = Muted, TextWrapping = TextWrapping.Wrap } };
    private static TextBlock Section(string text) => new() { Text = Loc.T(text), FontSize = 11.5, FontWeight = FontWeights.Bold, Foreground = Cyan, TextWrapping = TextWrapping.Wrap, Margin = Th(0, 0, 0, 10) };
    private static TextBlock SubSection(string text) => new() { Text = Loc.T(text), FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Ink, TextWrapping = TextWrapping.Wrap, Margin = Th(0, 12, 0, 4) };
    private static TextBlock Note(string text) => new() { Text = Loc.T(text), Foreground = Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = Th(0, 12, 0, 0) };
    private static ScrollViewer Scroll(UIElement child) => new() { Content = child, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 8, 0) };
    /// <summary>Длинное значение уменьшается, чтобы не вылезать из своей ячейки.</summary>
    private static Viewbox Shrink(TextBlock text) => new() { Child = text, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left };
    internal static Button MakeButton(string text, RoutedEventHandler click)
    {
        var b = new Button { Content = Loc.T(text), Height = 32, Padding = Th(13, 0, 13, 0), FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = Ink, Background = Panel2, BorderBrush = Stroke, BorderThickness = new Thickness(1), Cursor = System.Windows.Input.Cursors.Hand, Template = ActionButtonTemplate };
        b.Click += click;
        return b;
    }
    /// <summary>Ряд кнопок, который переносится на новую строку, если подписи на выбранном языке длиннее.</summary>
    internal static WrapPanel ButtonRow(double top, params FrameworkElement[] buttons)
    {
        var row = new WrapPanel { Margin = Th(0, top, 0, 0) };
        foreach (var b in buttons) { b.Margin = Th(0, 0, 8, 8); row.Children.Add(b); }
        return row;
    }
    internal static CheckBox CheckRow(string text, bool value) => new()
    {
        Content = new TextBlock { Text = Loc.T(text), TextWrapping = TextWrapping.Wrap }, IsChecked = value, Foreground = Ink, FontSize = 13, Margin = Th(0, 5, 0, 7),
    };
    /// <summary>Переключатель настройки: сохраняет выбор и сам подхватывает изменения из трея, горячих клавиш и других вкладок.</summary>
    private CheckBox Toggle(string text, Func<bool> get, Action<bool> set, Action? after = null)
    {
        var cb = CheckRow(text, get());
        cb.Click += (_, _) => { set(cb.IsChecked == true); SaveApply(); after?.Invoke(); };
        _syncers.Add(() => { if (cb.IsChecked != get()) cb.IsChecked = get(); });
        return cb;
    }
    internal static StackPanel FormRow(string label, double labelWidth = 300)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = Th(0, 5, 0, 5) };
        row.Children.Add(new TextBlock { Text = Loc.T(label), Foreground = Ink, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Width = labelWidth - 12, Margin = Th(0, 0, 12, 0) });
        return row;
    }
    /// <summary>Список с переведёнными подписями. Ширина — не меньше заданной и достаточная для самой длинной подписи.</summary>
    internal static ComboBox Combo(double width, params (string Label, object Value)[] options)
    {
        var cb = new ComboBox { Height = 30, Background = Solid("#0A1626"), Foreground = Ink, BorderBrush = Stroke, BorderThickness = new Thickness(1), FontSize = 12.5, VerticalContentAlignment = VerticalAlignment.Center, SelectedValuePath = "Tag" };
        foreach (var (label, value) in options)
        {
            string text = Loc.T(label);
            width = Math.Max(width, Math.Min(420, TextWidth(text, 12.5) + 52));
            cb.Items.Add(new ComboBoxItem { Content = text, Tag = value });
        }
        cb.Width = width;
        return cb;
    }
    private static double TextWidth(string text, double size) =>
        Math.Ceiling(new FormattedText(text, Loc.Culture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, Brushes.White, 1.0).WidthIncludingTrailingWhitespace);
    /// <summary>Список, привязанный к настройке: выбор сразу сохраняется, а изменения из других мест подхватываются.</summary>
    private ComboBox Choice(double width, Func<object> get, Action<object> set, params (string Label, object Value)[] options)
    {
        var cb = Combo(width, options);
        cb.SelectedValue = get();
        cb.SelectionChanged += (_, _) =>
        {
            if (cb.SelectedValue is not { } value || Equals(value, get())) return;
            set(value);
            SaveApply();
        };
        _syncers.Add(() => { if (!cb.IsDropDownOpen && !Equals(cb.SelectedValue, get())) cb.SelectedValue = get(); });
        return cb;
    }
    internal static TextBox InputBox(string text, double width = 70) => new() { Text = text, Width = width, Height = 28, Background = Solid("#0A1626"), Foreground = Ink, CaretBrush = Cyan, BorderBrush = Stroke, BorderThickness = new Thickness(1), Padding = new Thickness(7, 3, 7, 3), VerticalContentAlignment = VerticalAlignment.Center };

    // Ввод, который ещё не применён кнопкой, не должен пропадать при смене языка, когда страницы строятся заново.
    private readonly List<Action> _syncers = new();
    private readonly Dictionary<string, Func<object?>> _edits = new();
    private Dictionary<string, object> _keptEdits = new();
    private T Kept<T>(string key, T saved) => _keptEdits.TryGetValue(key, out var value) && value is T kept ? kept : saved;
    /// <summary>Поле, значение которого применяет отдельная кнопка. В Tag — последнее сохранённое значение.</summary>
    private TextBox EditBox(string key, string saved, double width = 70)
    {
        var box = InputBox(Kept(key, saved), width);
        box.Tag = saved;
        _edits[key] = () => box.Text != (string)box.Tag ? box.Text : null;
        return box;
    }
    private static void Commit(TextBox? box, string saved)
    {
        if (box == null) return;
        box.Tag = saved;
        box.Text = saved;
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
        var check = (Style)System.Windows.Markup.XamlReader.Parse($@"
<Style {ns} TargetType='CheckBox'>
  <Setter Property='Cursor' Value='Hand'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='CheckBox'>
        <Grid Background='Transparent' SnapsToDevicePixels='True' UseLayoutRounding='True'>
          <Grid.ColumnDefinitions><ColumnDefinition Width='Auto'/><ColumnDefinition Width='*'/></Grid.ColumnDefinitions>
          <Border x:Name='Box' Width='20' Height='20' CornerRadius='6' Background='#0A1626' BorderBrush='#2B506E' BorderThickness='1.5' VerticalAlignment='Center' SnapsToDevicePixels='True' UseLayoutRounding='True'>
            <Path x:Name='Mark' Width='11' Height='11' HorizontalAlignment='Center' VerticalAlignment='Center' Stretch='Uniform' Data='M 4.2,9.6 L 7.8,13.2 L 13.2,6.4' Stroke='#06121C' StrokeThickness='2.1' StrokeStartLineCap='Round' StrokeEndLineCap='Round' StrokeLineJoin='Round' SnapsToDevicePixels='True' Visibility='Collapsed'/>
          </Border>
          <ContentPresenter Grid.Column='1' Margin='10,0,0,0' VerticalAlignment='Center' RecognizesAccessKey='False'/>
        </Grid>
        <ControlTemplate.Triggers>
          <Trigger Property='IsChecked' Value='True'>
            <Setter TargetName='Box' Property='Background' Value='#22D3EE'/>
            <Setter TargetName='Box' Property='BorderBrush' Value='#67E8F9'/>
            <Setter TargetName='Mark' Property='Visibility' Value='Visible'/>
          </Trigger>
          <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Box' Property='BorderBrush' Value='#7DD3FC'/></Trigger>
          <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='Box' Property='BorderBrush' Value='#F1F5F9'/></Trigger>
          <Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.5'/></Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>");
        Resources[typeof(ComboBoxItem)] = item;
        Resources[typeof(ComboBox)] = combo;
        Resources[typeof(CheckBox)] = check;
        Resources[typeof(ScrollBar)] = ScrollBarStyle();
        Resources[typeof(TextBox)] = (Style)System.Windows.Markup.XamlReader.Parse($@"
<Style {ns} TargetType='TextBox'>
  <Setter Property='SelectionBrush' Value='#22D3EE'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='TextBox'>
        <Border x:Name='Bd' Background='{{TemplateBinding Background}}' BorderBrush='{{TemplateBinding BorderBrush}}' BorderThickness='{{TemplateBinding BorderThickness}}' CornerRadius='7'>
          <ScrollViewer x:Name='PART_ContentHost' Focusable='False' Margin='{{TemplateBinding Padding}}' VerticalAlignment='Center' HorizontalScrollBarVisibility='Hidden' VerticalScrollBarVisibility='Hidden'/>
        </Border>
        <ControlTemplate.Triggers>
          <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Bd' Property='BorderBrush' Value='#3B6C91'/></Trigger>
          <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='Bd' Property='BorderBrush' Value='#22D3EE'/></Trigger>
          <Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.45'/></Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>");
        Resources[typeof(Slider)] = (Style)System.Windows.Markup.XamlReader.Parse($@"
<Style {ns} TargetType='Slider'>
  <Setter Property='Height' Value='24'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='Slider'>
        <Grid Background='Transparent'>
          <Border Height='5' CornerRadius='2.5' Background='#1B3048' VerticalAlignment='Center' Margin='4,0'/>
          <Track x:Name='PART_Track'>
            <Track.DecreaseRepeatButton>
              <RepeatButton Command='Slider.DecreaseLarge' Focusable='False'>
                <RepeatButton.Template>
                  <ControlTemplate TargetType='RepeatButton'>
                    <Grid Background='Transparent'><Border Height='5' CornerRadius='2.5' Background='#22D3EE' VerticalAlignment='Center' Margin='4,0,0,0'/></Grid>
                  </ControlTemplate>
                </RepeatButton.Template>
              </RepeatButton>
            </Track.DecreaseRepeatButton>
            <Track.IncreaseRepeatButton><RepeatButton Command='Slider.IncreaseLarge' Focusable='False' Opacity='0'/></Track.IncreaseRepeatButton>
            <Track.Thumb>
              <Thumb Width='18' Height='18' Cursor='Hand'>
                <Thumb.Template>
                  <ControlTemplate TargetType='Thumb'><Ellipse x:Name='Knob' Fill='#F1F5F9' Stroke='#22D3EE' StrokeThickness='3'/></ControlTemplate>
                </Thumb.Template>
              </Thumb>
            </Track.Thumb>
          </Track>
        </Grid>
        <ControlTemplate.Triggers><Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.45'/></Trigger></ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>");
    }

    /// <summary>Тонкая тёмная полоса прокрутки. Действует и на встроенную вкладку настроек: её стили остались в другом окне.</summary>
    private static Style ScrollBarStyle()
    {
        const string ns = "xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'";
        static string Template(bool vertical) => $@"
      <ControlTemplate TargetType='ScrollBar'>
        <Grid Background='Transparent'>
          <Track x:Name='PART_Track' IsDirectionReversed='{(vertical ? "True" : "False")}'>
            <Track.DecreaseRepeatButton><RepeatButton Command='ScrollBar.{(vertical ? "PageUpCommand" : "PageLeftCommand")}' Focusable='False' Opacity='0'/></Track.DecreaseRepeatButton>
            <Track.IncreaseRepeatButton><RepeatButton Command='ScrollBar.{(vertical ? "PageDownCommand" : "PageRightCommand")}' Focusable='False' Opacity='0'/></Track.IncreaseRepeatButton>
            <Track.Thumb>
              <Thumb>
                <Thumb.Template>
                  <ControlTemplate TargetType='Thumb'>
                    <Border x:Name='Body' Background='#33475F' CornerRadius='3' Margin='{(vertical ? "2,3" : "3,2")}'/>
                    <ControlTemplate.Triggers>
                      <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Body' Property='Background' Value='#5A7898'/></Trigger>
                      <Trigger Property='IsDragging' Value='True'><Setter TargetName='Body' Property='Background' Value='#38BDF8'/></Trigger>
                    </ControlTemplate.Triggers>
                  </ControlTemplate>
                </Thumb.Template>
              </Thumb>
            </Track.Thumb>
          </Track>
        </Grid>
      </ControlTemplate>";
        return (Style)System.Windows.Markup.XamlReader.Parse($@"
<Style {ns} TargetType='ScrollBar'>
  <Setter Property='Background' Value='Transparent'/>
  <Setter Property='Width' Value='10'/>
  <Setter Property='MinWidth' Value='10'/>
  <Setter Property='Template'><Setter.Value>{Template(true)}</Setter.Value></Setter>
  <Style.Triggers>
    <Trigger Property='Orientation' Value='Horizontal'>
      <Setter Property='Width' Value='Auto'/>
      <Setter Property='Height' Value='10'/>
      <Setter Property='MinHeight' Value='10'/>
      <Setter Property='Template'><Setter.Value>{Template(false)}</Setter.Value></Setter>
    </Trigger>
  </Style.Triggers>
</Style>");
    }

    /// <summary>Кнопка тёмной темы: стандартный шаблон при наведении и в недоступном виде закрашивает её белым.</summary>
    private static readonly ControlTemplate ActionButtonTemplate = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(@"
<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Button'>
  <Border x:Name='Bd' Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='{TemplateBinding BorderThickness}' CornerRadius='8'>
    <Border x:Name='Shade' Background='Transparent' CornerRadius='7' Padding='{TemplateBinding Padding}'>
      <ContentPresenter VerticalAlignment='Center' HorizontalAlignment='Center' RecognizesAccessKey='False'/>
    </Border>
  </Border>
  <ControlTemplate.Triggers>
    <Trigger Property='IsMouseOver' Value='True'>
      <Setter TargetName='Bd' Property='BorderBrush' Value='#A99BFF'/>
      <Setter TargetName='Shade' Property='Background' Value='#14FFFFFF'/>
    </Trigger>
    <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='Bd' Property='BorderBrush' Value='#7DD3FC'/></Trigger>
    <Trigger Property='IsPressed' Value='True'><Setter TargetName='Shade' Property='Background' Value='#28FFFFFF'/></Trigger>
    <Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.45'/></Trigger>
  </ControlTemplate.Triggers>
</ControlTemplate>");

    private static ControlTemplate NavButtonTemplate()
    {
        const string ns = "xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'";
        return (ControlTemplate)System.Windows.Markup.XamlReader.Parse($@"
<ControlTemplate {ns} TargetType='Button'>
  <Border x:Name='Bd' Background='{{TemplateBinding Background}}' BorderBrush='{{TemplateBinding BorderBrush}}' BorderThickness='{{TemplateBinding BorderThickness}}' CornerRadius='11' Padding='{{TemplateBinding Padding}}'>
    <ContentPresenter VerticalAlignment='Center' HorizontalAlignment='{{TemplateBinding HorizontalContentAlignment}}' RecognizesAccessKey='True'/>
  </Border>
  <ControlTemplate.Triggers>
    <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Bd' Property='Background' Value='#22305A'/></Trigger>
    <Trigger Property='IsPressed' Value='True'><Setter TargetName='Bd' Property='Background' Value='#2C3C6E'/></Trigger>
  </ControlTemplate.Triggers>
</ControlTemplate>");
    }
}
