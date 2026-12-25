using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PulseEye.Services;
using Button = System.Windows.Controls.Button;

namespace PulseEye.Controls;

/// <summary>
/// Редактор профилей отдельных игр для Центра управления: форма и список сохранённых профилей.
/// Список в настройках всегда подменяется новым, потому что поток замеров в это время может читать прежний.
/// </summary>
internal sealed class GameProfilesEditor : StackPanel
{
    internal static readonly (string, object)[] FanOptions =
    {
        ("Не менять", ""), ("Авто · прошивка", "auto"), ("Тихий", "quiet"), ("Игровой", "game"), ("Своя кривая", "custom"), ("Максимум · 100%", "max"),
    };
    internal static readonly (string, object)[] PlanOptions =
    {
        ("Не менять", ""), ("Сбалансированная", "balanced"), ("Высокая производительность", "high_performance"), ("Максимальная производительность", "ultimate"),
    };
    private static readonly (string, object)[] PowerOptions =
    {
        ("Не менять", 0), ("65%", 65), ("80%", 80), ("100%", 100), ("110%", 110),
    };
    private static readonly (string, object)[] SwitchOptions = { ("Не менять", ""), ("Включить", "on"), ("Выключить", "off") };

    private static readonly Brush Ink = Frozen("#F1F5F9"), Muted = Frozen("#93A9C2"), Bad = Frozen("#F87171"), Good = Frozen("#34D399"), Line = Frozen("#223A54");

    private readonly AppSettings _settings;
    private readonly Action _save;
    private readonly TextBox _process, _name;
    private readonly ComboBox _fan, _plan, _power, _compact, _clickThrough;
    private readonly Button _submit, _cancel;
    private readonly TextBlock _note;
    private readonly StackPanel _list = new() { Margin = new Thickness(0, 6, 0, 0) };
    private GameProfileConfig? _editing;
    private (LocText Text, Brush Color) _message;

    /// <param name="previous">Прежний экземпляр: при смене языка страница строится заново, а введённое должно остаться.</param>
    public GameProfilesEditor(AppSettings settings, Action save, GameProfilesEditor? previous = null)
    {
        _settings = settings;
        _save = save;
        _process = ControlCenterWindow.InputBox("", 280);
        _name = ControlCenterWindow.InputBox("", 280);
        _name.MaxLength = 60;
        _fan = ControlCenterWindow.Combo(280, FanOptions);
        _plan = ControlCenterWindow.Combo(280, PlanOptions);
        _power = ControlCenterWindow.Combo(280, PowerOptions);
        _compact = ControlCenterWindow.Combo(280, SwitchOptions);
        _clickThrough = ControlCenterWindow.Combo(280, SwitchOptions);
        AddRow("Процесс игры", _process, Loc.T("Например, cs2. Несколько имён — через запятую, * — любая игра."));
        AddRow("Название (необязательно)", _name);
        AddRow("Режим кулера GPU", _fan);
        AddRow("Лимит мощности GPU", _power);
        AddRow("Схема электропитания Windows", _plan);
        AddRow("Компактная полоска", _compact);
        AddRow("Клик-сквозь", _clickThrough);
        _submit = ControlCenterWindow.MakeButton("Добавить профиль", (_, _) => Submit());
        _cancel = ControlCenterWindow.MakeButton("Отменить", (_, _) => { _message = default; Load(null); });
        Children.Add(ControlCenterWindow.ButtonRow(8, _submit, _cancel));
        _note = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        Children.Add(_note);
        Children.Add(_list);

        if (previous == null) Load(null);
        else
        {
            _editing = previous._editing;
            _message = previous._message;
            _process.Text = previous._process.Text;
            _name.Text = previous._name.Text;
            foreach (var (mine, old) in new[] { (_fan, previous._fan), (_plan, previous._plan), (_power, previous._power), (_compact, previous._compact), (_clickThrough, previous._clickThrough) })
                mine.SelectedValue = old.SelectedValue;
            ShowState();
        }
        RebuildList();
    }

    private void AddRow(string label, FrameworkElement input, string? hint = null)
    {
        var row = ControlCenterWindow.FormRow(label);
        row.Children.Add(input);
        Children.Add(row);
        if (hint != null) Children.Add(new TextBlock { Text = hint, Foreground = Muted, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(300, -1, 0, 4) });
    }

    private void Load(GameProfileConfig? profile)
    {
        _editing = profile;
        _process.Text = profile?.MatchProcess ?? "";
        _name.Text = profile?.Name ?? "";
        _fan.SelectedValue = profile?.FanMode ?? "";
        _plan.SelectedValue = profile?.WindowsPowerPlan ?? "";
        int limit = profile?.GpuPowerLimitPercent ?? 0;
        // Значение, вписанное в settings.json вручную, показываем как есть, а не теряем при сохранении.
        if (!PowerOptions.Any(o => Equals(o.Item2, limit)) && !_power.Items.OfType<ComboBoxItem>().Any(i => Equals(i.Tag, limit)))
            _power.Items.Add(new ComboBoxItem { Content = $"{limit}%", Tag = limit });
        _power.SelectedValue = limit;
        _compact.SelectedValue = SwitchKey(profile?.SwitchToCompact);
        _clickThrough.SelectedValue = SwitchKey(profile?.ClickThrough);
        ShowState();
    }

    private static string SwitchKey(bool? value) => value switch { true => "on", false => "off", _ => "" };
    private static bool? SwitchValue(ComboBox box) => box.SelectedValue switch { "on" => true, "off" => false, _ => null };

    private void ShowState()
    {
        _submit.Content = Loc.T(_editing == null ? "Добавить профиль" : "Сохранить профиль");
        _cancel.Visibility = _editing == null ? Visibility.Collapsed : Visibility.Visible;
        _note.Text = _message.Text;
        _note.Visibility = _message.Text.IsEmpty ? Visibility.Collapsed : Visibility.Visible;
        if (_message.Color != null) _note.Foreground = _message.Color;
    }

    private void Submit()
    {
        var profile = new GameProfileConfig
        {
            Name = _name.Text,
            MatchProcess = string.Join(",", _process.Text.Split(',', ';').Select(ProcessName)),
            Enabled = _editing?.Enabled ?? true,
            FanMode = _fan.SelectedValue as string ?? "",
            WindowsPowerPlan = _plan.SelectedValue as string ?? "",
            GpuPowerLimitPercent = _power.SelectedValue is int limit and > 0 ? limit : null,
            SwitchToCompact = SwitchValue(_compact),
            ClickThrough = SwitchValue(_clickThrough),
        };
        profile.Normalize();
        var problem = Validate(profile, _settings.GameProfiles.Where(p => !ReferenceEquals(p, _editing)).ToList());
        if (!problem.IsEmpty)
        {
            _message = (problem, Bad);
            ShowState();
            return;
        }
        // Пока форма была открыта, правившийся профиль могли удалить — тогда он добавляется как новый.
        bool replacing = _editing != null && _settings.GameProfiles.Contains(_editing);
        Store(replacing
            ? _settings.GameProfiles.Select(p => ReferenceEquals(p, _editing) ? profile : p)
            : _settings.GameProfiles.Append(profile));
        _message = (new LocText(replacing ? "Профиль «{0}» сохранён." : "Профиль «{0}» добавлен.", TitleOf(profile)), Good);
        Load(null);
    }

    /// <summary>Из полного пути берётся имя файла: пользователь мог вставить путь к exe целиком.</summary>
    private static string ProcessName(string raw)
    {
        string name = GameProfileService.CleanName(raw);
        int slash = name.LastIndexOfAny(new[] { '\\', '/' });
        return slash >= 0 ? name[(slash + 1)..] : name;
    }

    /// <summary>Почему профиль нельзя сохранить; пустой текст — можно.</summary>
    internal static LocText Validate(GameProfileConfig profile, IReadOnlyList<GameProfileConfig> others)
    {
        var names = NamesOf(profile);
        if (names.Length == 0) return "Укажите процесс игры, например cs2.";
        var wrong = names.FirstOrDefault(n => n != "*" && n.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0);
        if (wrong != null) return new LocText("Имя процесса «{0}» содержит недопустимые символы.", wrong);
        if (profile.FanMode.Length == 0 && profile.WindowsPowerPlan.Length == 0 && profile.GpuPowerLimitPercent == null && profile.SwitchToCompact == null && profile.ClickThrough == null)
            return "Профиль ничего не меняет: выберите хотя бы одно действие.";
        var taken = names.FirstOrDefault(n => others.Any(p => NamesOf(p).Contains(n, StringComparer.OrdinalIgnoreCase)));
        if (taken != null) return new LocText("Для «{0}» профиль уже есть: измените или удалите его в списке ниже.", taken);
        return others.Count >= GameProfileConfig.MaxProfiles ? new LocText("Можно сохранить не больше {0} профилей.", GameProfileConfig.MaxProfiles) : LocText.Empty;
    }

    private static string[] NamesOf(GameProfileConfig p) => p.MatchProcess.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private void Store(IEnumerable<GameProfileConfig> profiles)
    {
        _settings.GameProfiles = profiles.ToList();
        _save();
        RebuildList();
    }

    private static string TitleOf(GameProfileConfig p) => p.Name.Length > 0 ? p.Name : p.MatchProcess == "*" ? Loc.T("Любая игра") : p.MatchProcess;

    /// <summary>Краткое описание действий профиля для списка.</summary>
    internal static string Describe(GameProfileConfig p)
    {
        static string Label((string, object)[] options, object value) => Loc.T(options.FirstOrDefault(o => Equals(o.Item2, value)).Item1 ?? value.ToString()!);
        var parts = new List<string>();
        if (p.FanMode.Length > 0) parts.Add(Loc.Format("кулер: {0}", Label(FanOptions, p.FanMode)));
        if (p.GpuPowerLimitPercent is int limit) parts.Add(Loc.Format("лимит GPU: {0}%", limit));
        if (p.WindowsPowerPlan.Length > 0) parts.Add(Loc.Format("питание: {0}", Label(PlanOptions, p.WindowsPowerPlan)));
        if (p.SwitchToCompact is bool compact) parts.Add(Loc.T(compact ? "компактная полоска" : "полный виджет"));
        if (p.ClickThrough is bool click) parts.Add(Loc.T(click ? "клик-сквозь включён" : "клик-сквозь выключен"));
        return string.Join(" · ", parts);
    }

    private void RebuildList()
    {
        _list.Children.Clear();
        if (_settings.GameProfiles.Count == 0)
        {
            _list.Children.Add(new TextBlock { Text = Loc.T("Своих профилей пока нет."), Foreground = Muted, FontSize = 12 });
            return;
        }
        foreach (var profile in _settings.GameProfiles) _list.Children.Add(BuildRow(profile));
    }

    private Border BuildRow(GameProfileConfig profile)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var enabled = new CheckBox { IsChecked = profile.Enabled, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0), ToolTip = Loc.T("Профиль включён") };
        enabled.Click += (_, _) =>
        {
            var changed = Copy(profile);
            changed.Enabled = enabled.IsChecked == true;
            if (ReferenceEquals(_editing, profile)) _editing = changed;
            Store(_settings.GameProfiles.Select(p => ReferenceEquals(p, profile) ? changed : p));
        };
        grid.Children.Add(enabled);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Opacity = profile.Enabled ? 1 : 0.55 };
        string title = TitleOf(profile);
        text.Children.Add(new TextBlock { Text = title == profile.MatchProcess ? title : $"{title}  ({profile.MatchProcess})", Foreground = Ink, FontSize = 13, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        text.Children.Add(new TextBlock { Text = Describe(profile), Foreground = Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var edit = ControlCenterWindow.MakeButton("Изменить", (_, _) => { _message = default; Load(profile); _process.Focus(); });
        var delete = ControlCenterWindow.MakeButton("✕", (_, _) =>
        {
            if (ReferenceEquals(_editing, profile)) Load(null);
            Store(_settings.GameProfiles.Where(p => !ReferenceEquals(p, profile)));
            _message = (new LocText("Профиль «{0}» удалён.", title), Muted);
            ShowState();
        });
        delete.ToolTip = Loc.T("Удалить профиль");
        System.Windows.Automation.AutomationProperties.SetName(delete, Loc.T("Удалить профиль"));
        edit.Margin = new Thickness(10, 0, 8, 0);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        buttons.Children.Add(edit);
        buttons.Children.Add(delete);
        Grid.SetColumn(buttons, 2);
        grid.Children.Add(buttons);
        return new Border { Child = grid, BorderBrush = Line, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 8, 0, 8) };
    }

    private static GameProfileConfig Copy(GameProfileConfig p) => new()
    {
        Name = p.Name, MatchProcess = p.MatchProcess, Enabled = p.Enabled, SwitchToCompact = p.SwitchToCompact, ClickThrough = p.ClickThrough,
        FanMode = p.FanMode, GpuPowerLimitPercent = p.GpuPowerLimitPercent, WindowsPowerPlan = p.WindowsPowerPlan,
    };

    private static Brush Frozen(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}
