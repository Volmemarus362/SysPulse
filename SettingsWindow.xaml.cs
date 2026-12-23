using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SysPulse.Services;
using SysPulse.Themes;

namespace SysPulse;

public partial class SettingsWindow : Window
{
    /// <summary>Когда окно встроено вкладкой в единый центр, его шапка управляет внешним окном.</summary>
    public bool IsEmbedded { get; private set; }
    public event Action? EmbeddedCloseRequested;
    public event Action? EmbeddedDragRequested;
    public void PrepareForEmbedding()
    {
        IsEmbedded = true;
        Title = Loc.T("SysPulse — Настройки");
        // В едином окне убираем внутреннюю «рамку в рамке» и её дублирующий заголовок.
        RootFrame.Margin = new Thickness(0);
        RootFrame.CornerRadius = new CornerRadius(0);
        RootFrame.BorderThickness = new Thickness(0);
        RootFrame.BorderBrush = null;
        RootFrame.Background = Brushes.Transparent;
        HeaderGrid.Visibility = Visibility.Collapsed;
        ((Grid)RootFrame.Child).RowDefinitions[0].Height = new GridLength(0);
        ContentRoot.Margin = new Thickness(2, 2, 4, 2);
    }
    /// <summary>Отдаёт корневой элемент настроек для вкладки и освежает данные из модели.</summary>
    public FrameworkElement TakeEmbeddedContent()
    {
        PrepareForEmbedding();
        var element = (FrameworkElement)Content;
        Content = null;
        ReloadFromSettings();
        return element;
    }
    public void RefreshFromModel() => ReloadFromSettings();
    private readonly AppSettings _settings;
    private readonly Action _onChanged;
    private readonly Action _onRequestHelper;
    private readonly IReadOnlyList<DiskMeta> _disks;
    private sealed record MetricRowControls(CheckBox Check, Button First, Button Up, Button Down, Button Last);
    private readonly Dictionary<MetricKind, MetricRowControls> _rows = new();
    private readonly Dictionary<string, Button> _themeCards = new();
    private readonly Dictionary<string, Button> _langButtons = new();
    private readonly DispatcherTimer _hidTimer;
    private bool _loading = true;
    private (LocText Text, bool Active, bool Busy) _helperState = ("Помощник не запущен", false, false);

    public SettingsWindow(AppSettings settings, Action onChanged, Action onRequestHelper, IReadOnlyList<DiskMeta>? disks = null)
    {
        _settings = settings;
        _onChanged = onChanged;
        _onRequestHelper = onRequestHelper;
        _disks = disks ?? Array.Empty<DiskMeta>();
        InitializeComponent();
        BuildLanguageButtons();
        _hidTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _hidTimer.Tick += (_, _) => UpdateHidStatus();
        _hidTimer.Start();
        Closed += (_, _) => _hidTimer.Stop();
        ApplyLanguage();
        Loaded += (_, _) => ReloadFromSettings();
    }

    private void ReloadFromSettings()
    {
        _loading = true;
        try
        {
            OpacitySlider.Value = Math.Round(Fmt.Clamp(_settings.BackgroundOpacity, 0.50, 1.0) * 100);
            OpacityValue.Text = $"{OpacitySlider.Value:0}%";
            ScaleSlider.Value = Math.Round(Fmt.Clamp(_settings.Scale, 0.60, 2.0) * 100);
            ScaleValueText.Text = $"{ScaleSlider.Value:0}%";
            TopmostCheck.IsChecked = _settings.Topmost;
            ShowClockCheck.IsChecked = _settings.ShowClock;
            ClickThroughCheck.IsChecked = _settings.ClickThrough;
            CompactCheck.IsChecked = _settings.Compact;
            CompactTempsCheck.IsChecked = _settings.CompactShowTemps;
            HideTongueCheck.IsChecked = _settings.HideTongueEnabled;
            if (ShowHidCheck != null) ShowHidCheck.IsChecked = _settings.ShowHidBattery;
            AutoStartCheck.IsChecked = AutoStartService.IsEnabled();
            UpdatePollButtons();
            UpdateLanguageButtons();
            UpdateFormatButtons();
            UpdateScalePresentation();
            BuildThemeCards();
            BuildMetricRows();
            BuildDiskRows();
            UpdateHidStatus();
        }
        finally
        {
            _loading = false;
        }
    }

    public void StopEmbeddedTimers() => _hidTimer.Stop();

    private void UpdateHidStatus()
    {
        var devices = WirelessBatteryService.LatestDevices;
        if (HidSettingsStatus == null) return;
        if (devices.Count == 0)
        {
            HidSettingsStatus.Text = Loc.T("Нет подключённых HID-устройств с зарядом. Поддерживаются совместимые Bluetooth-аксессуары и беспроводные мыши/клавиатуры с HID-отчётом батареи.");
            return;
        }
        HidSettingsStatus.Text = string.Join("   ·   ", devices.Where(d => d.ReportsLevel).Select(d => $"{d.Name} — {d.Percent}%{(d.IsCharging == true ? " ⚡" : "")}"));
        HidTitleText.Text = Loc.T("БЕСПРОВОДНАЯ ПЕРИФЕРИЯ · HID");
    }

    // ───────────────────────── Темы ─────────────────────────

    private void BuildThemeCards()
    {
        ThemesPanel.Children.Clear();
        _themeCards.Clear();
        bool horizontal = _settings.Format == "horizontal";
        var active = ThemeRegistry.For(_settings);
        ThemeSectionLabel.Text = Loc.T(horizontal ? "ДИЗАЙН · ГОРИЗОНТАЛЬНЫЙ" : "ДИЗАЙН · ВЕРТИКАЛЬНЫЙ");
        var themes = horizontal ? ThemeRegistry.Horizontal : ThemeRegistry.Vertical;
        foreach (var theme in themes)
        {
            bool light = IsLight(theme.PreviewTop);
            var titleBrush = new SolidColorBrush(light ? Color.FromRgb(30, 41, 59) : Color.FromRgb(248, 250, 252));
            var subBrush = new SolidColorBrush(light ? Color.FromRgb(100, 116, 139) : Color.FromRgb(160, 174, 192));
            var accent = new LinearGradientBrush(Color.FromArgb(255, theme.PreviewAccent.R, theme.PreviewAccent.G, theme.PreviewAccent.B), Color.FromArgb(175, theme.PreviewAccent.R, theme.PreviewAccent.G, theme.PreviewAccent.B), 0);

            var preview = new Grid();
            preview.RowDefinitions.Add(new RowDefinition { Height = new GridLength(16) });
            preview.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            preview.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var swatches = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            swatches.Children.Add(new Border { Width = 40, Height = 7, CornerRadius = new CornerRadius(4), Background = accent, VerticalAlignment = VerticalAlignment.Center });
            swatches.Children.Add(new Border { Width = 22, Height = 5, CornerRadius = new CornerRadius(3), Background = new SolidColorBrush(light ? Color.FromArgb(40, 15, 23, 42) : Color.FromArgb(135, 255, 255, 255)), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            preview.Children.Add(swatches);

            var name = new TextBlock
            {
                Text = theme.Name,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = titleBrush,
                Margin = new Thickness(0, 0, 0, 2),
            };
            Grid.SetRow(name, 1);
            name.VerticalAlignment = VerticalAlignment.Bottom;
            preview.Children.Add(name);

            var desc = new TextBlock
            {
                Text = Loc.T(theme.Description),
                FontSize = 9.3,
                Foreground = subBrush,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 12.4,
                MaxHeight = 25,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetRow(desc, 2);
            preview.Children.Add(desc);

            var card = new Button
            {
                Style = (Style)FindResource("ThemeCard"),
                Content = preview,
                Background = new SolidColorBrush(theme.PreviewTop),
                Tag = theme.Id,
                BorderBrush = theme.Id == active.Id ? new SolidColorBrush(Color.FromRgb(56, 189, 248)) : new SolidColorBrush(Color.FromRgb(38, 53, 73)),
                ToolTip = Loc.T(theme.Description),
            };
            card.Click += ThemeCard_Click;
            _themeCards[theme.Id] = card;
            ThemesPanel.Children.Add(card);
        }
    }

    private void ThemeCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        _settings.Theme = id;
        if (_settings.Format == "horizontal") _settings.HorizontalTheme = id;
        else _settings.VerticalTheme = id;
        var selected = new SolidColorBrush(Color.FromRgb(56, 189, 248));
        var normal = new SolidColorBrush(Color.FromRgb(38, 53, 73));
        foreach (var (themeId, button) in _themeCards)
            button.BorderBrush = themeId == id ? selected : normal;
        _onChanged();
    }

    private void UpdateFormatButtons()
    {
        bool horizontal = _settings.Format == "horizontal";
        var onBg = ActiveFill();
        var onBorder = new SolidColorBrush(Color.FromRgb(125, 211, 252));
        var offBg = new SolidColorBrush(Color.FromRgb(16, 26, 43));
        var offBorder = new SolidColorBrush(Color.FromRgb(35, 51, 72));
        var offFg = new SolidColorBrush(Color.FromRgb(203, 216, 234));
        var onFg = new SolidColorBrush(Color.FromRgb(6, 18, 28));
        FormatVerticalButton.Background = horizontal ? offBg : onBg;
        FormatVerticalButton.BorderBrush = horizontal ? offBorder : onBorder;
        FormatVerticalButton.Foreground = horizontal ? offFg : onFg;
        FormatHorizontalButton.Background = horizontal ? onBg : offBg;
        FormatHorizontalButton.BorderBrush = horizontal ? onBorder : offBorder;
        FormatHorizontalButton.Foreground = horizontal ? onFg : offFg;
    }

    private void Format_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        string format = ReferenceEquals(sender, FormatHorizontalButton) ? "horizontal" : "vertical";
        if (_settings.Format == format) return;
        _settings.Format = format;
        _settings.Theme = format == "horizontal" ? _settings.HorizontalTheme : _settings.VerticalTheme;
        UpdateFormatButtons();
        UpdateScalePresentation();
        BuildThemeCards();
        _onChanged();
    }

    private void UpdatePollButtons()
    {
        int current = _settings.PollIntervalMs;
        Button[] buttons = { Poll250Button, Poll500Button, Poll1000Button, Poll2000Button };
        var onBg = ActiveFill();
        var onBorder = new SolidColorBrush(Color.FromRgb(125, 211, 252));
        var offBg = new SolidColorBrush(Color.FromRgb(16, 26, 43));
        var offBorder = new SolidColorBrush(Color.FromRgb(35, 51, 72));
        var offFg = new SolidColorBrush(Color.FromRgb(203, 216, 234));
        var onFg = new SolidColorBrush(Color.FromRgb(6, 18, 28));
        foreach (var button in buttons)
        {
            bool active = int.TryParse(button.Tag as string, out int ms) && ms == current;
            button.Background = active ? onBg : offBg;
            button.BorderBrush = active ? onBorder : offBorder;
            button.Foreground = active ? onFg : offFg;
        }
    }

    private void Poll_Click(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not Button { Tag: string tag } || !int.TryParse(tag, out int ms)) return;
        if (ms == _settings.PollIntervalMs) return;
        _settings.PollIntervalMs = ms;
        UpdatePollButtons();
        _onChanged();
    }

    private void BuildLanguageButtons()
    {
        if (LanguageButtonsPanel == null) return;
        LanguageButtonsPanel.Children.Clear();
        _langButtons.Clear();
        foreach (var (id, shortCode, nativeName) in Loc.Languages)
        {
            var btn = new Button
            {
                Style = (Style)FindResource("SegmentButton"),
                Content = shortCode,
                ToolTip = nativeName,
                Height = 32,
                Padding = new Thickness(2, 0, 2, 0),
                FontSize = 11,
                Margin = new Thickness(2.5),
                Tag = id,
            };
            btn.Click += Language_Click;
            _langButtons[id] = btn;
            LanguageButtonsPanel.Children.Add(btn);
        }
    }

    private void UpdateLanguageButtons()
    {
        var onBg = ActiveFill();
        var onBorder = new SolidColorBrush(Color.FromRgb(125, 211, 252));
        var offBg = new SolidColorBrush(Color.FromRgb(16, 26, 43));
        var offBorder = new SolidColorBrush(Color.FromRgb(35, 51, 72));
        var offFg = new SolidColorBrush(Color.FromRgb(203, 216, 234));
        var onFg = new SolidColorBrush(Color.FromRgb(6, 18, 28));
        foreach (var (id, button) in _langButtons)
        {
            bool active = string.Equals(id, Loc.Language, StringComparison.OrdinalIgnoreCase);
            button.Background = active ? onBg : offBg;
            button.BorderBrush = active ? onBorder : offBorder;
            button.Foreground = active ? onFg : offFg;
        }
    }

    private void Language_Click(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not Button { Tag: string language }) return;
        string next = Loc.Normalize(language);
        if (next == Loc.Normalize(_settings.Language)) return;
        _settings.Language = next;
        _onChanged();
    }

    private static bool IsLight(Color c) => 0.299 * c.R + 0.587 * c.G + 0.114 * c.B > 150;

    /// <summary>Фирменная заливка выбранных сегментов: мягкий переход бирюзы в лазурь.</summary>
    private static LinearGradientBrush ActiveFill()
    {
        var brush = new LinearGradientBrush(Color.FromRgb(45, 212, 191), Color.FromRgb(59, 130, 246), 0);
        brush.Freeze();
        return brush;
    }

    // ───────────────────────── Показатели ─────────────────────────

    private static Color GroupColor(string group) => group switch
    {
        "gpu" => Color.FromRgb(14, 165, 233),
        "cpu" => Color.FromRgb(245, 158, 11),
        "ram" => Color.FromRgb(139, 92, 246),
        "fps" => Color.FromRgb(16, 185, 129),
        "storage" => Color.FromRgb(71, 95, 125),
        "board" => Color.FromRgb(244, 63, 94),
        "network" => Color.FromRgb(6, 182, 212),
        _ => Color.FromRgb(71, 95, 125),
    };

    private static Color GroupColorEnd(string group) => group switch
    {
        "gpu" => Color.FromRgb(37, 99, 235),
        "cpu" => Color.FromRgb(234, 88, 12),
        "ram" => Color.FromRgb(168, 85, 247),
        "fps" => Color.FromRgb(13, 148, 136),
        "storage" => Color.FromRgb(100, 116, 139),
        "board" => Color.FromRgb(225, 29, 72),
        "network" => Color.FromRgb(37, 99, 235),
        _ => Color.FromRgb(100, 116, 139),
    };

    private void BuildMetricRows()
    {
        _rows.Clear();
        MetricsPanel.Children.Clear();
        var titles = new SolidColorBrush(Color.FromRgb(240, 246, 253));
        var descs = new SolidColorBrush(Color.FromRgb(135, 157, 184));
        var sepBrush = new SolidColorBrush(Color.FromRgb(29, 45, 66));

        foreach (var metricName in _settings.MetricOrder)
        {
            if (!Enum.TryParse<MetricKind>(metricName, out var kind)) continue;
            var info = MetricCatalog.Get(kind);

            var wrap = new Grid { Margin = new Thickness(2, 0, 2, 0) };
            wrap.RowDefinitions.Add(new RowDefinition { Height = new GridLength(43) });
            wrap.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });

            var row = new Grid { Background = Brushes.Transparent };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var check = new CheckBox
            {
                Style = (Style)FindResource("CheckBoxBase"),
                IsChecked = _settings.IsEnabled(kind),
                Tag = kind,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                ToolTip = Loc.T(info.Description),
            };
            check.Checked += Metric_Changed;
            check.Unchecked += Metric_Changed;
            Grid.SetColumn(check, 0);
            row.Children.Add(check);

            var badge = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(8),
                Background = new LinearGradientBrush(GroupColor(info.Group), GroupColorEnd(info.Group), 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = info.Badge,
                    FontSize = info.Badge.Length >= 4 ? 7.2 : 8.6,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
            Grid.SetColumn(badge, 1);
            row.Children.Add(badge);

            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 4, 0) };
            textStack.Children.Add(new TextBlock { Text = Loc.T(info.Title), FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = titles });
            textStack.Children.Add(new TextBlock
            {
                Text = Loc.T(info.Description),
                FontSize = 10.1,
                Foreground = descs,
                Margin = new Thickness(0, 1, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = Loc.T(info.Description),
            });
            Grid.SetColumn(textStack, 2);
            row.Children.Add(textStack);

            var arrows = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var first = MakeArrowButton("⇑", Loc.T("Переместить в начало списка") + " · " + Loc.T(info.Title), Loc.T("В начало") + " · " + Loc.T(info.Title), "JumpTop_" + kind);
            var up = MakeArrowButton("▲", Loc.T("Переместить выше") + " · " + Loc.T(info.Title), Loc.T("Выше") + " · " + Loc.T(info.Title), "MoveUp_" + kind);
            var down = MakeArrowButton("▼", Loc.T("Переместить ниже") + " · " + Loc.T(info.Title), Loc.T("Ниже") + " · " + Loc.T(info.Title), "MoveDown_" + kind);
            var jumpBottom = MakeArrowButton("⇓", Loc.T("Переместить в конец списка") + " · " + Loc.T(info.Title), Loc.T("В конец") + " · " + Loc.T(info.Title), "JumpBottom_" + kind);
            first.Click += MoveFirst_Click;
            up.Click += MoveUp_Click;
            down.Click += MoveDown_Click;
            jumpBottom.Click += MoveLast_Click;
            first.Tag = kind;
            up.Tag = kind;
            down.Tag = kind;
            jumpBottom.Tag = kind;
            arrows.Children.Add(first);
            arrows.Children.Add(up);
            arrows.Children.Add(down);
            arrows.Children.Add(jumpBottom);
            Grid.SetColumn(arrows, 3);
            row.Children.Add(arrows);

            Grid.SetRow(row, 0);
            wrap.Children.Add(row);
            var sep = new Border { Height = 1, Background = sepBrush, Margin = new Thickness(2, 0, 2, 0) };
            Grid.SetRow(sep, 1);
            wrap.Children.Add(sep);
            MetricsPanel.Children.Add(wrap);

            _rows[kind] = new MetricRowControls(check, first, up, down, jumpBottom);
        }

        // Последний разделитель у нижнего края выглядит лишним — прячем его.
        if (MetricsPanel.Children.Count > 0 && MetricsPanel.Children[^1] is Grid last && last.Children.Count > 1 &&
            last.Children[1] is Border lastSep)
        {
            lastSep.Visibility = Visibility.Hidden;
        }
        UpdateArrowStates();
    }

    private Button MakeArrowButton(string glyph, string tip, string automationName, string automationId)
    {
        var b = new Button
        {
            Style = (Style)FindResource("IconButton"),
            Content = glyph,
            Width = 24,
            Height = 24,
            FontSize = 10.0,
            FontFamily = new FontFamily("Segoe UI Symbol"),
            ToolTip = tip,
            Margin = new Thickness(1, 0, 1, 0),
        };
        System.Windows.Automation.AutomationProperties.SetName(b, automationName);
        System.Windows.Automation.AutomationProperties.SetAutomationId(b, automationId);
        return b;
    }

    private void UpdateArrowStates()
    {
        var groups = OrderedGroups();
        for (int i = 0; i < _settings.MetricOrder.Count; i++)
        {
            if (!Enum.TryParse<MetricKind>(_settings.MetricOrder[i], out var kind)) continue;
            if (!_rows.TryGetValue(kind, out var parts)) continue;
            int groupIndex = groups.IndexOf(MetricCatalog.Get(kind).Group);
            SetArrowEnabled(parts.First, groupIndex > 0);
            SetArrowEnabled(parts.Up, groupIndex > 0);
            SetArrowEnabled(parts.Down, groupIndex >= 0 && groupIndex < groups.Count - 1);
            SetArrowEnabled(parts.Last, groupIndex >= 0 && groupIndex < groups.Count - 1);
        }
    }

    private static void SetArrowEnabled(Button button, bool enabled)
    {
        button.IsEnabled = enabled;
        button.Opacity = enabled ? 1.0 : 0.3;
        button.Foreground = new SolidColorBrush(enabled ? Color.FromRgb(147, 197, 253) : Color.FromRgb(71, 85, 105));
    }

    private void Metric_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (sender is not CheckBox { Tag: MetricKind kind } check) return;
        _settings.SetEnabled(kind, check.IsChecked == true);
        // Плитка пинга без самого измерения всегда была бы пустой, поэтому включаем их вместе.
        if (kind == MetricKind.Ping && check.IsChecked == true) _settings.PingEnabled = true;
        _onChanged();
    }

    private void MoveFirst_Click(object sender, RoutedEventArgs e) => MoveMetricToEdge(sender, toEnd: false);
    private void MoveLast_Click(object sender, RoutedEventArgs e) => MoveMetricToEdge(sender, toEnd: true);
    private void MoveUp_Click(object sender, RoutedEventArgs e) => MoveMetric(sender, -1);
    private void MoveDown_Click(object sender, RoutedEventArgs e) => MoveMetric(sender, +1);

    private void MoveMetricToEdge(object sender, bool toEnd)
    {
        if (sender is not Button { Tag: MetricKind kind }) return;
        var groups = OrderedGroups();
        string group = MetricCatalog.Get(kind).Group;
        int index = groups.IndexOf(group);
        if (index < 0 || (toEnd && index == groups.Count - 1) || (!toEnd && index == 0)) return;
        groups.RemoveAt(index);
        if (toEnd) groups.Add(group); else groups.Insert(0, group);
        ApplyGroupOrder(groups);
        BuildMetricRows();
        _onChanged();
    }

    private void MoveMetric(object sender, int delta)
    {
        if (sender is not Button { Tag: MetricKind kind }) return;
        var groups = OrderedGroups();
        string group = MetricCatalog.Get(kind).Group;
        int index = groups.IndexOf(group);
        int target = index + delta;
        if (index < 0 || target < 0 || target >= groups.Count) return;
        // Вертикальный вид рисует один показатель группой (ГП, ЦП, ОЗУ…), поэтому стрелка
        // перемещает весь аппаратный блок. Внутренний порядок строк блока сохраняется.
        groups.RemoveAt(index);
        groups.Insert(target, group);
        ApplyGroupOrder(groups);
        BuildMetricRows();
        _onChanged();
    }

    private List<string> OrderedGroups()
    {
        var result = new List<string>();
        foreach (string name in _settings.MetricOrder)
        {
            if (!Enum.TryParse<MetricKind>(name, out var kind)) continue;
            string group = MetricCatalog.Get(kind).Group;
            if (!result.Contains(group)) result.Add(group);
        }
        return result;
    }

    private void ApplyGroupOrder(List<string> groups)
    {
        var original = _settings.MetricOrder.ToList();
        var ordered = new List<string>(original.Count);
        foreach (string group in groups)
            foreach (string name in original)
                if (Enum.TryParse<MetricKind>(name, out var kind) && MetricCatalog.Get(kind).Group == group)
                    ordered.Add(name);
        foreach (string name in original)
            if (!ordered.Contains(name)) ordered.Add(name);
        _settings.MetricOrder.Clear();
        _settings.MetricOrder.AddRange(ordered);
    }

    // ───────────────────────── Накопители ─────────────────────────

    private static string DiskCaption(DiskMeta disk)
    {
        string letter = string.IsNullOrWhiteSpace(disk.Letter) ? disk.Letters : disk.Letter;
        if (string.IsNullOrWhiteSpace(letter)) return string.IsNullOrWhiteSpace(disk.Model) ? Loc.Format("Диск {0}", disk.Index) : disk.Model;
        string drive = letter.Contains(':') ? letter : letter + ":";
        return $"{drive}   {disk.Model}";
    }

    private void BuildDiskRows()
    {
        if (DisksPanel == null) return;
        DisksPanel.Children.Clear();
        if (_disks.Count == 0)
        {
            DisksPanel.Children.Add(new TextBlock
            {
                Text = Loc.T("Накопители не найдены или сведения ещё загружаются"),
                FontSize = 10.5,
                Foreground = new SolidColorBrush(Color.FromRgb(124, 141, 163)),
                Margin = new Thickness(4, 2, 0, 2),
            });
            return;
        }
        foreach (var disk in _disks.OrderBy(d => string.IsNullOrWhiteSpace(d.Letter) ? 1 : 0).ThenBy(d => d.Letter).ThenBy(d => d.Index))
        {
            var check = new CheckBox
            {
                Style = (Style)FindResource("CheckBoxBase"),
                Content = DiskCaption(disk),
                IsChecked = _settings.IsDiskVisible(disk.Index),
                Tag = disk.Index,
                FontSize = 11.6,
                Margin = new Thickness(4, 0, 0, 6),
                ToolTip = Loc.T("Показывать этот накопитель в блоке SSD"),
            };
            check.Checked += Disk_Changed;
            check.Unchecked += Disk_Changed;
            DisksPanel.Children.Add(check);
        }
    }

    private void Disk_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not CheckBox { Tag: int index } check) return;
        _settings.HiddenDisks.Remove(index);
        if (check.IsChecked != true) _settings.HiddenDisks.Add(index);
        _onChanged();
    }

    // ───────────────────────── Прочие настройки ─────────────────────────

    private void Opacity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (OpacityValue == null) return;
        OpacityValue.Text = $"{e.NewValue:0}%";
        if (_loading) return;
        _settings.BackgroundOpacity = Math.Round(e.NewValue) / 100.0;
        _onChanged();
    }

    private void Scale_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ScaleValueText == null) return;
        ScaleValueText.Text = $"{e.NewValue:0}%";
        if (_loading) return;
        _settings.Scale = Math.Round(e.NewValue / 5.0) * 5.0 / 100.0;
        _onChanged();
    }

    private void Topmost_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || TopmostCheck == null) return;
        _settings.Topmost = TopmostCheck.IsChecked == true;
        _onChanged();
    }

    private void ShowClock_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || ShowClockCheck == null) return;
        _settings.ShowClock = ShowClockCheck.IsChecked == true;
        _onChanged();
    }

    private void ClickThrough_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || ClickThroughCheck == null) return;
        _settings.ClickThrough = ClickThroughCheck.IsChecked == true;
        _onChanged();
    }

    private void Compact_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || CompactCheck == null) return;
        _settings.Compact = CompactCheck.IsChecked == true;
        _onChanged();
    }

    private void CompactTemps_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || CompactTempsCheck == null) return;
        _settings.CompactShowTemps = CompactTempsCheck.IsChecked == true;
        _onChanged();
    }

    private void HideTongue_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || HideTongueCheck == null) return;
        _settings.HideTongueEnabled = HideTongueCheck.IsChecked == true;
        _onChanged();
    }

    private void ShowHid_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || ShowHidCheck == null) return;
        _settings.ShowHidBattery = ShowHidCheck.IsChecked == true;
        _onChanged();
    }

    private void AutoStart_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || AutoStartCheck == null) return;
        bool wanted = AutoStartCheck.IsChecked == true;
        bool applied = AutoStartService.SetEnabled(wanted, out LocText error);
        _settings.AutoStart = AutoStartService.IsEnabled();
        if (!applied)
        {
            _loading = true;
            AutoStartCheck.IsChecked = _settings.AutoStart;
            _loading = false;
        }
        _onChanged();
        if (!applied) MessageBox.Show(Window.GetWindow(AutoStartCheck) ?? this, error, "SysPulse", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void CreateShortcut_Click(object sender, RoutedEventArgs e)
    {
        if (ShortcutService.TryCreateDesktopShortcut(out string? path, out string? error))
        {
            CreateShortcutStatusText.Text = Loc.T("Ярлык создан на рабочем столе");
            CreateShortcutStatusText.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
            CreateShortcutStatusText.ToolTip = path;
        }
        else
        {
            CreateShortcutStatusText.Text = Loc.Format("Не удалось создать ярлык: {0}", error);
            CreateShortcutStatusText.Foreground = new SolidColorBrush(Color.FromRgb(251, 113, 133));
            CreateShortcutStatusText.ToolTip = null;
        }
    }

    /// <summary>Для горизонтального формата ползунок задаёт ширину панели, а не сжатие картинки.</summary>
    private void UpdateScalePresentation()
    {
        if (ScaleTitleText == null || ScaleHintText == null) return;
        bool horizontal = _settings.Format == "horizontal";
        ScaleTitleText.Text = Loc.T(horizontal ? "МАСШТАБ ГОРИЗОНТАЛЬНОЙ ПАНЕЛИ" : "МАСШТАБ ВИДЖЕТА");
        ScaleHintText.Text = Loc.T(horizontal
            ? "60–200% · без сжатия текста · Ctrl + колесо или уголок справа внизу"
            : "60–200% · Ctrl + колесо мыши над виджетом или уголок справа внизу");
        ScaleSlider.ToolTip = horizontal
            ? Loc.T("Ширина горизонтальной панели. При уменьшении плитки переносятся на новые строки, текст и шкалы не сжимаются.")
            : Loc.T("Размер виджета. Также меняется колесом мыши с зажатым Ctrl над виджетом");
    }

    private void HelperButton_Click(object sender, RoutedEventArgs e) => _onRequestHelper();

    /// <summary>Синхронизирует переключатели после изменения настроек из трея.</summary>
    /// <summary>Сочетание клавиш настраивается, поэтому подпись показывает действующее, а не заводское.</summary>
    private void UpdateClickThroughLabel() =>
        ClickThroughCheck.Content = Loc.T("Клик-сквозь") + (_settings.HotkeysEnabled ? $"  ({_settings.HotkeyClickThrough})" : "");

    public void SyncTogglesFromSettings()
    {
        _loading = true;
        try
        {
            TopmostCheck.IsChecked = _settings.Topmost;
            ShowClockCheck.IsChecked = _settings.ShowClock;
            ClickThroughCheck.IsChecked = _settings.ClickThrough;
            UpdateClickThroughLabel();
            CompactCheck.IsChecked = _settings.Compact;
            CompactTempsCheck.IsChecked = _settings.CompactShowTemps;
            HideTongueCheck.IsChecked = _settings.HideTongueEnabled;
            ScaleSlider.Value = Math.Round(Fmt.Clamp(_settings.Scale, 0.60, 2.0) * 100);
            ScaleValueText.Text = $"{ScaleSlider.Value:0}%";
            AutoStartCheck.IsChecked = AutoStartService.IsEnabled();
            UpdatePollButtons();
            UpdateLanguageButtons();
            UpdateFormatButtons();
            UpdateScalePresentation();
            BuildThemeCards();
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>Вызывается приложением, чтобы показать состояние повышенного помощника. Последнее состояние переживает смену языка.</summary>
    public void SetHelperState(LocText text, bool active, bool busy)
    {
        _helperState = (text, active, busy);
        HelperStatusText.Text = text;
        HelperStatusText.Foreground = new SolidColorBrush(active ? Color.FromRgb(52, 211, 153) : Color.FromRgb(124, 141, 163));
        HelperButton.Content = Loc.T(busy ? "Запуск…" : active ? "Остановить помощника" : "Запустить с правами администратора");
        HelperButton.IsEnabled = !busy;
    }

    /// <summary>Переводит все подписи окна настроек и перестраивает динамические списки.</summary>
    public void ApplyLanguage()
    {
        _loading = true;
        try
        {
            Title = Loc.T("SysPulse — Настройки");
            HeaderTitleText.Text = Loc.T("Настройки SysPulse");
            HeaderSubtitleText.Text = Loc.T("Изменения применяются сразу — виджет обновляется на лету");
            CloseButton.ToolTip = Loc.T("Закрыть (Esc)");
            if (LanguageTitleText != null) LanguageTitleText.Text = Loc.T("ЯЗЫК ИНТЕРФЕЙСА");
            if (HidTitleText != null) HidTitleText.Text = Loc.T("БЕСПРОВОДНАЯ ПЕРИФЕРИЯ · HID");
            if (ShowHidCheck != null) ShowHidCheck.Content = Loc.T("Показывать заряд HID-батареи в окне мониторинга");
            MetricsTitleText.Text = Loc.T("ПОКАЗАТЕЛИ");
            MetricsHintText.Text = Loc.T("галочка — показывать · стрелки — порядок");
            FormatTitleText.Text = Loc.T("ФОРМАТ ОТОБРАЖЕНИЯ");
            FormatVerticalButton.Content = Loc.T("▥  Вертикальный · карточки");
            FormatHorizontalButton.Content = Loc.T("▤  Горизонтальный · стрелки");
            FormatVerticalButton.ToolTip = Loc.T("Компактные карточки с графиками и полосками");
            FormatHorizontalButton.ToolTip = Loc.T("Широкое табло с аналоговыми шкалами и стрелками");
            BackgroundTitleText.Text = Loc.T("ФОН ВИДЖЕТА");
            BehaviorTitleText.Text = Loc.T("ПОВЕДЕНИЕ");
            TopmostCheck.Content = Loc.T("Поверх всех окон");
            ShowClockCheck.Content = Loc.T("Показывать часы в шапке виджета");
            UpdateClickThroughLabel();
            CompactCheck.Content = Loc.T("Компактная полоска: FPS · ГП · ЦП");
            CompactCheck.ToolTip = Loc.T("Оставляет название и краткую сводку. Стрелка в заголовке разворачивает виджет обратно");
            CompactTempsCheck.Content = Loc.T("Температуры ГП и ЦП в компактной полоске");
            HideTongueCheck.Content = Loc.T("Язычок у верхнего края: полностью прятать виджет");
            HideTongueCheck.ToolTip = Loc.T("Маленькая вкладка остаётся на краю экрана. Нажмите на неё, чтобы вернуть виджет");
            AutoStartCheck.Content = Loc.T("Автозапуск при входе в Windows");
            CreateShortcutButton.Content = Loc.T("Создать ярлык на рабочем столе");
            CreateShortcutButton.ToolTip = Loc.T("Создаст ярлык SysPulse на рабочем столе текущего пользователя");
            CreateShortcutStatusText.Text = "";
            CreateShortcutStatusText.ToolTip = null;
            PollTitleText.Text = Loc.T("ЧАСТОТА ОБНОВЛЕНИЯ");
            Poll250Button.Content = Loc.T("250 мс");
            Poll500Button.Content = Loc.T("500 мс");
            Poll1000Button.Content = Loc.T("1 с");
            Poll2000Button.Content = Loc.T("2 с");
            PollHintText.Text = Loc.T("ГП, ЦП, ОЗУ и накопители. Меньше интервал — отзывчивее графики и выше нагрузка. FPS поступает от помощника примерно раз в секунду.");
            DisksTitleText.Text = Loc.T("НАКОПИТЕЛИ · ЧТО ПОКАЗЫВАТЬ");
            HelperTitleText.Text = Loc.T("ПОМОЩНИК ДАТЧИКОВ");
            HelperInfoText.Text = Loc.T("Это сам SysPulse, запущенный отдельно с правами администратора. Без этих прав Windows не отдаёт температуру процессора, платы и SSD, а также FPS в играх. Нажмите кнопку — подтвердите запрос UAC, и показатели появятся.");
            SetHelperState(_helperState.Text, _helperState.Active, _helperState.Busy);
            UpdateHidStatus();
            UpdateFormatButtons();
            UpdateScalePresentation();
            UpdatePollButtons();
            UpdateLanguageButtons();
            BuildThemeCards();
            BuildMetricRows();
            BuildDiskRows();
        }
        finally
        {
            _loading = false;
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not Button)
        {
            try { if (IsEmbedded) EmbeddedDragRequested?.Invoke(); else DragMove(); }
            catch { /* DragMove может бросить, если кнопка мыши уже отпущена */ }
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (IsEmbedded) EmbeddedCloseRequested?.Invoke();
        else Close();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (IsEmbedded) EmbeddedCloseRequested?.Invoke();
        else Close();
        e.Handled = true;
    }
}
