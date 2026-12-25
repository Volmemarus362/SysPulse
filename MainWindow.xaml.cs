using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using PulseEye.Controls;
using PulseEye.Services;
using PulseEye.Themes;
using WinForms = System.Windows.Forms;

namespace PulseEye;

/// <summary>Окно виджета: без рамки, не забирает фокус, перетаскивается мышью, позиция запоминается.</summary>
public partial class MainWindow : Window
{
    private const int HotkeySettings = 0x5A01;
    private const int HotkeyClickThrough = 0x5A02;
    private const int HotkeyToggleCompact = 0x5A03;

    private readonly MonitorService _monitor;
    private readonly AppSettings _settings;
    private readonly Action _save;
    private WidgetTheme _theme;
    private IntPtr _hwnd;
    private HwndSource? _source;
    private bool _positioned;
    private readonly DispatcherTimer _animationTimer;
    private long _lastAnimationTick;
    private string _lastFormat;
    private string _lastThemeId;
    private bool _lastCompact;
    private double _lastScale;
    private string _registeredHotkeys = "";

    private enum RepositionMode { KeepTopLeft = 0, KeepTopRight = 1, KeepCenter = 2, CenterScreen = 3, ClampTopLeft = 4, KeepCompactAnchor = 5 }
    private bool _repositionPending;
    private Native.RECT _pendingBefore;
    private RepositionMode _pendingMode;
    private Point? _pendingAnchorScreen;
    private bool _resizeActive;
    private bool _closing;
    private TongueWindow? _tongue;

    public event Action? SettingsRequested;
    public event Action? ControlCenterRequested;
    public event Action? ToggleClickThroughRequested;
    public event Action? ContextMenuRequested;
    public event Action? ToggleCompactRequested;
    public event Action? BatteryToggleRequested;
    public event Action<int>? ZoomStepRequested;
    public event Action? GripResizeCompleted;
    public event Action? HiddenStateChanged;
    /// <summary>Пользователь сам передвинул или растянул виджет (в отличие от перестановки после смены вида).</summary>
    public event Action? UserMoved;
    /// <summary>Сочетания клавиш, которые Windows не отдала: их уже держит другая программа.</summary>
    public event Action<string>? HotkeysUnavailable;

    public bool IsHiddenToTongue => _settings.HiddenToTongue;

    /// <param name="save">Записать настройки. Как именно — решает приложение: временные значения профиля игры в файл не попадают.</param>
    public MainWindow(MonitorService monitor, AppSettings settings, Action save)
    {
        _monitor = monitor;
        _settings = settings;
        _save = save;
        _theme = ThemeRegistry.For(settings);
        _lastFormat = settings.Format;
        _lastThemeId = _theme.Id;
        _lastCompact = settings.Compact;
        _lastScale = settings.Scale;
        InitializeComponent();
        Opacity = 0;

        _monitor.Updated += OnSnapshotUpdated;
        View.DragCompleted += OnDragCompleted;
        View.RightClicked += () => ContextMenuRequested?.Invoke();
        View.ToggleCompactRequested += () => ToggleCompactRequested?.Invoke();
        View.BatteryToggleRequested += () => BatteryToggleRequested?.Invoke();
        View.ZoomStepRequested += steps => ZoomStepRequested?.Invoke(steps);
        View.ResizeRectRequested += OnResizeRectRequested;
        View.ResizeCompleted += OnResizeCompleted;
        View.HideTongueRequested += HideToTongue;
        View.OpenControlCenterRequested += () => ControlCenterRequested?.Invoke();
        View.UpdateData(_monitor.Latest, _settings, _theme);
        _animationTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        _animationTimer.Tick += OnAnimationTick;
        SyncAnimationTimer();

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private void OnSnapshotUpdated(SensorSnapshot snapshot)
    {
        if (Dispatcher.CheckAccess())
        {
            View.UpdateData(snapshot, _settings, _theme);
        }
        else
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() => View.UpdateData(snapshot, _settings, _theme)));
        }
    }

    /// <summary>Заряд HID-периферии обновляется реже датчиков; перерисовываем виджет без ожидания нового опроса.</summary>
    public void NotifyWirelessBatteries()
    {
        if (_monitor.Latest != null) View.UpdateData(_monitor.Latest, _settings, _theme);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);
        ApplyExtendedStyles();
        RegisterConfiguredHotkeys();
    }

    /// <summary>Перерегистрирует глобальные сочетания, если они изменились. О занятой комбинации сообщаем один раз.</summary>
    private void RegisterConfiguredHotkeys()
    {
        if (_hwnd == IntPtr.Zero) return;
        string wanted = _settings.HotkeysEnabled
            ? string.Join("|", _settings.HotkeySettings, _settings.HotkeyClickThrough, _settings.HotkeyToggleCompact) : "off";
        if (wanted == _registeredHotkeys) return;
        _registeredHotkeys = wanted;
        Native.UnregisterHotKey(_hwnd, HotkeySettings);
        Native.UnregisterHotKey(_hwnd, HotkeyClickThrough);
        Native.UnregisterHotKey(_hwnd, HotkeyToggleCompact);
        if (!_settings.HotkeysEnabled) return;
        var taken = new List<string>();
        void Add(int id, string text)
        {
            if (HotkeyBinding.TryParse(text, out var h) && !Native.RegisterHotKey(_hwnd, id, h.Modifiers | Native.MOD_NOREPEAT, h.VirtualKey))
                taken.Add(h.Text);
        }
        Add(HotkeySettings, _settings.HotkeySettings);
        Add(HotkeyClickThrough, _settings.HotkeyClickThrough);
        Add(HotkeyToggleCompact, _settings.HotkeyToggleCompact);
        // Окно ещё создаётся — подписчики и значок в трее появятся чуть позже.
        if (taken.Count > 0) Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => HotkeysUnavailable?.Invoke(string.Join(", ", taken))));
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            UpdateLayout();
            PositionWindow(forceDefault: false);
            KeepOutOfTaskbar();
            _positioned = true;
            Opacity = 1;
            if (_settings.HiddenToTongue)
            {
                if (_settings.HideTongueEnabled)
                {
                    // HideToTongue сам выставляет и сохраняет флаг. При запуске из сохранённого
                    // состояния он уже true, поэтому сначала снимаем его и прячем окно штатно.
                    _settings.HiddenToTongue = false;
                    HideToTongue();
                }
                else
                {
                    _settings.HiddenToTongue = false;
                    _save();
                }
            }
        }));
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closing = true;
        if (_tongue != null)
        {
            _tongue.RestoreRequested -= OnTongueRestore;
            _tongue.PositionChanged -= OnTongueMoved;
            _tongue.Close();
            _tongue = null;
        }
        _monitor.Updated -= OnSnapshotUpdated;
        _animationTimer.Stop();
        _animationTimer.Tick -= OnAnimationTick;
        try { _source?.RemoveHook(WndProc); } catch { }
        if (_hwnd != IntPtr.Zero)
        {
            Native.UnregisterHotKey(_hwnd, HotkeySettings);
            Native.UnregisterHotKey(_hwnd, HotkeyClickThrough);
            Native.UnregisterHotKey(_hwnd, HotkeyToggleCompact);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_MOUSEACTIVATE)
        {
            handled = true;
            return new IntPtr(Native.MA_NOACTIVATE);
        }
        if (msg == Native.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == HotkeySettings) SettingsRequested?.Invoke();
            else if (id == HotkeyClickThrough) ToggleClickThroughRequested?.Invoke();
            else if (id == HotkeyToggleCompact) ToggleCompactRequested?.Invoke();
            handled = true;
            return IntPtr.Zero;
        }
        return IntPtr.Zero;
    }

    /// <summary>Таймер анимации работает только для тем со стрелками (Horizon); остальные темы не тратят кадры впустую.</summary>
    private void SyncAnimationTimer()
    {
        if (_theme.IsAnimated && !_settings.Compact)
        {
            if (!_animationTimer.IsEnabled)
            {
                _lastAnimationTick = Stopwatch.GetTimestamp();
                _animationTimer.Start();
            }
        }
        else if (_animationTimer.IsEnabled)
        {
            _animationTimer.Stop();
        }
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        long now = Stopwatch.GetTimestamp();
        double dt = (now - _lastAnimationTick) / (double)Stopwatch.Frequency;
        _lastAnimationTick = now;
        if (!_theme.IsAnimated || _settings.Compact || dt <= 0) return;
        View.AdvanceAnimation(Math.Min(dt, 0.05));
    }

    private void ApplyExtendedStyles()
    {
        if (_hwnd == IntPtr.Zero) return;
        long ex = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64();
        long want = ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_LAYERED;
        if (_settings.ClickThrough) want |= Native.WS_EX_TRANSPARENT;
        else want &= ~unchecked((long)(uint)Native.WS_EX_TRANSPARENT);
        if (want != ex)
        {
            Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(want));
        }
        if (Topmost != _settings.Topmost) Topmost = _settings.Topmost;
        Native.SetWindowPos(_hwnd, _settings.Topmost ? new IntPtr(Native.HWND_TOPMOST) : new IntPtr(Native.HWND_NOTOPMOST),
            0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
    }

    private WinForms.Screen PickInitialScreen()
    {
        // Второй монитор может быть выключен или стоять за спиной, поэтому первый раз виджет появляется на основном.
        return WinForms.Screen.PrimaryScreen ?? WinForms.Screen.AllScreens.First();
    }

    private static bool IsVisibleOnSomeScreen(int left, int top, int w, int h)
    {
        foreach (var s in WinForms.Screen.AllScreens)
        {
            var b = s.Bounds;
            int iw = Math.Min(left + w, b.Right) - Math.Max(left, b.Left);
            int ih = Math.Min(top + h, b.Bottom) - Math.Max(top, b.Top);
            // Маленькая полоска при уменьшенном масштабе сама ниже 40 пикселей — для неё достаточно половины.
            if (iw >= Math.Min(70, w / 2) && ih >= Math.Min(40, h / 2)) return true;
        }
        return false;
    }

    private void PositionWindow(bool forceDefault)
    {
        if (_hwnd == IntPtr.Zero) return;
        Native.GetWindowRect(_hwnd, out var r);
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        int left, top;
        if (!forceDefault && _settings.WindowLeft.HasValue && _settings.WindowTop.HasValue &&
            IsVisibleOnSomeScreen((int)_settings.WindowLeft.Value, (int)_settings.WindowTop.Value, w, h))
        {
            left = (int)_settings.WindowLeft.Value;
            top = (int)_settings.WindowTop.Value;
        }
        else
        {
            var screen = PickInitialScreen();
            var wa = screen.WorkingArea;
            left = wa.Right - w - 16;
            top = wa.Top + Math.Max(6, (wa.Height - h) / 2);
            if (left < wa.Left) left = wa.Left;
            if (forceDefault)
            {
                _settings.WindowLeft = left;
                _settings.WindowTop = top;
                _save();
            }
        }
        Native.SetWindowPos(_hwnd, IntPtr.Zero, left, top, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    /// <summary>Вернуть виджет на исходный монитор (DISPLAY2) с исходным отступом.</summary>
    public void ResetToDefaultMonitor()
    {
        UpdateLayout();
        PositionWindow(forceDefault: true);
    }

    private static int ClampAxis(int value, int min, int max) => max < min ? min : Math.Clamp(value, min, max);

    private static WinForms.Screen ScreenForRect(Native.RECT r)
    {
        int cx = (r.Left + r.Right) / 2, cy = (r.Top + r.Bottom) / 2;
        return WinForms.Screen.FromPoint(new System.Drawing.Point(cx, cy));
    }

    private void ScheduleReposition(Native.RECT before, RepositionMode mode, Point? anchorScreen = null)
    {
        if (!_repositionPending)
        {
            _repositionPending = true;
            _pendingBefore = before;
            _pendingMode = mode;
            _pendingAnchorScreen = anchorScreen;
        }
        else
        {
            if (mode > _pendingMode)
            {
                _pendingMode = mode;
                _pendingAnchorScreen = anchorScreen;
            }
            else if (mode == RepositionMode.KeepCompactAnchor && _pendingMode == mode)
            {
                _pendingAnchorScreen = anchorScreen;
            }
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!_repositionPending) return;
            _repositionPending = false;
            RepositionAfterLayout(_pendingBefore, _pendingMode);
        }));
    }

    /// <summary>Живое изменение размера за любой край: как у обычного окна Windows, без «сплющивания» содержимого.</summary>
    private void OnResizeRectRequested(Native.RECT target)
    {
        if (_hwnd == IntPtr.Zero) return;
        _resizeActive = true;
        int w = target.Right - target.Left, h = target.Bottom - target.Top;
        Native.SetWindowPos(_hwnd, IntPtr.Zero, target.Left, target.Top, w, h, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        var dpi = VisualTreeHelper.GetDpi(View);
        double wd = w / dpi.DpiScaleX, hd = h / dpi.DpiScaleY;
        if (_settings.Compact)
        {
            _settings.CompactWidth = wd;
            _settings.CompactHeight = hd;
        }
        else
        {
            _settings.WindowWidth = wd;
            _settings.WindowHeight = hd;
        }
        View.RefreshLayout();
    }

    private void OnResizeCompleted()
    {
        _resizeActive = false;
        if (_hwnd != IntPtr.Zero && Native.GetWindowRect(_hwnd, out var r))
        {
            var dpi = VisualTreeHelper.GetDpi(View);
            double wd = (r.Right - r.Left) / dpi.DpiScaleX, hd = (r.Bottom - r.Top) / dpi.DpiScaleY;
            if (_settings.Compact)
            {
                _settings.CompactWidth = wd;
                _settings.CompactHeight = hd;
            }
            else
            {
                _settings.WindowWidth = wd;
                _settings.WindowHeight = hd;
            }
            _settings.WindowLeft = r.Left;
            _settings.WindowTop = r.Top;
            UpdateLayout();
            View.RefreshLayout();
            UserMoved?.Invoke();
            _save();
        }
        GripResizeCompleted?.Invoke();
    }

    private Color CurrentAccent() => _theme.PreviewAccent;

    private void OnTongueRestore() => RestoreFromTongue();

    private void OnTongueMoved(int left, int top)
    {
        _settings.TongueLeft = left;
        _settings.TongueTop = top;
        _save();
    }

    /// <summary>Полностью спрятать виджет; у верхнего края монитора остаётся только маленький язычок.</summary>
    public void HideToTongue()
    {
        if (_closing || _hwnd == IntPtr.Zero || !_settings.HideTongueEnabled || _settings.HiddenToTongue) return;
        if (!Native.GetWindowRect(_hwnd, out var r)) return;
        _settings.WindowLeft = r.Left;
        _settings.WindowTop = r.Top;
        _settings.HiddenToTongue = true;
        _save();
        if (_tongue == null)
        {
            _tongue = new TongueWindow();
            _tongue.RestoreRequested += OnTongueRestore;
            _tongue.PositionChanged += OnTongueMoved;
        }
        Opacity = 0;
        Hide();
        _tongue.ShowOnMonitor(r.Left, r.Top, CurrentAccent(), _settings.Topmost, _settings.TongueLeft, _settings.TongueTop);
        HiddenStateChanged?.Invoke();
    }

    /// <summary>Вернуть виджет из язычка: прежняя позиция, размеры и формат сохранены.</summary>
    public void RestoreFromTongue()
    {
        if (_closing) return;
        bool wasHidden = _settings.HiddenToTongue;
        _tongue?.Hide();
        _settings.HiddenToTongue = false;
        if (wasHidden) _save();
        if (!IsVisible) Show();
        Opacity = 0;
        if (_hwnd == IntPtr.Zero) return;
        _theme = ThemeRegistry.For(_settings);
        _lastFormat = _settings.Format;
        _lastThemeId = _theme.Id;
        _lastCompact = _settings.Compact;
        _lastScale = _settings.Scale;
        View.UpdateData(_monitor.Latest, _settings, _theme);
        SyncAnimationTimer();
        ApplyExtendedStyles();
        UpdateLayout();
        PositionWindow(forceDefault: false);
        Opacity = 1;
        _positioned = true;
        if (wasHidden) HiddenStateChanged?.Invoke();
    }

    /// <summary>Переключить полное скрытие из меню трея.</summary>
    public void ToggleHiddenFromTray()
    {
        if (_settings.HiddenToTongue) RestoreFromTongue();
        else HideToTongue();
    }

    /// <summary>
    /// После изменения формата/масштаба/темы окно могло вылезти за экран. Центрируем его
    /// (при смене формата — по центру текущего монитора) и сохраняем новую позицию.
    /// </summary>
    private void RepositionAfterLayout(Native.RECT before, RepositionMode mode)
    {
        if (_hwnd == IntPtr.Zero || !_positioned) return;
        UpdateLayout();
        if (!Native.GetWindowRect(_hwnd, out var now)) return;
        int w = now.Right - now.Left, h = now.Bottom - now.Top;
        if (w <= 0 || h <= 0) return;
        var screen = ScreenForRect(before);
        var wa = screen.WorkingArea;
        int left, top;
        switch (mode)
        {
            case RepositionMode.CenterScreen:
                left = wa.Left + (wa.Width - w) / 2;
                top = wa.Top + (wa.Height - h) / 2;
                left = ClampAxis(left, wa.Left, wa.Right - w);
                top = ClampAxis(top, wa.Top, wa.Bottom - h);
                break;
            case RepositionMode.KeepCenter:
            case RepositionMode.KeepTopRight:
                double ocx, ocy;
                if (mode == RepositionMode.KeepTopRight)
                {
                    ocx = before.Right - (before.Right - before.Left) / 2.0;
                    ocy = before.Top + (before.Bottom - before.Top) / 2.0;
                    left = before.Right - w;
                    top = before.Top;
                }
                else
                {
                    ocx = (before.Left + before.Right) / 2.0;
                    ocy = (before.Top + before.Bottom) / 2.0;
                    left = (int)Math.Round(ocx - w / 2.0);
                    top = (int)Math.Round(ocy - h / 2.0);
                }
                left = ClampAxis(left, wa.Left, wa.Right - w);
                top = ClampAxis(top, wa.Top, wa.Bottom - h);
                break;
            case RepositionMode.ClampTopLeft:
                left = ClampAxis(before.Left, wa.Left, wa.Right - w);
                top = ClampAxis(before.Top, wa.Top, wa.Bottom - h);
                break;
            case RepositionMode.KeepCompactAnchor:
                // Свёртывание/развёртывание не должно «уводить» кнопку из-под курсора:
                // центр стрелки до и после перестроения обязан совпасть в экранных координатах.
                if (_pendingAnchorScreen is Point anchor && View.LastToggleRect is Rect toggle)
                {
                    // LastToggleRect хранится в логических координатах темы. LogicalToView
                    // учитывает и масштаб, и центрирующее смещение ручного режима.
                    var center = View.LogicalToView(new Point(toggle.X + toggle.Width / 2.0, toggle.Y + toggle.Height / 2.0));
                    Point nowAnchor = View.PointToScreen(center);
                    left = before.Left + (int)Math.Round(anchor.X - nowAnchor.X);
                    top = before.Top + (int)Math.Round(anchor.Y - nowAnchor.Y);
                    var anchorScreen = WinForms.Screen.FromPoint(new System.Drawing.Point((int)anchor.X, (int)anchor.Y));
                    var area = anchorScreen.WorkingArea;
                    left = ClampAxis(left, area.Left, area.Right - w);
                    top = ClampAxis(top, area.Top, area.Bottom - h);
                }
                else
                {
                    left = ClampAxis(before.Right - w, wa.Left, wa.Right - w);
                    top = ClampAxis(before.Top, wa.Top, wa.Bottom - h);
                }
                break;
            default:
                left = before.Left;
                top = before.Top;
                break;
        }
        if (left == before.Left && top == before.Top && w == before.Right - before.Left && h == before.Bottom - before.Top) return;
        Native.SetWindowPos(_hwnd, IntPtr.Zero, left, top, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        _settings.WindowLeft = left;
        _settings.WindowTop = top;
        _save();
    }

    private void OnDragCompleted()
    {
        if (_hwnd == IntPtr.Zero) return;
        KeepOutOfTaskbar();
        if (Native.GetWindowRect(_hwnd, out var r))
        {
            _settings.WindowLeft = r.Left;
            _settings.WindowTop = r.Top;
            UserMoved?.Invoke();
            _save();
        }
    }

    /// <summary>
    /// Панель задач зарезервирована в WorkingArea. После перетаскивания и при запуске
    /// возвращаем окно в рабочую область, чтобы topmost-полоска не закрывала значки и вкладки панели задач.
    /// </summary>
    private void KeepOutOfTaskbar()
    {
        if (_hwnd == IntPtr.Zero || !Native.GetWindowRect(_hwnd, out var r)) return;
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        var screen = WinForms.Screen.FromRectangle(new System.Drawing.Rectangle(r.Left, r.Top, Math.Max(1, w), Math.Max(1, h)));
        var wa = screen.WorkingArea;
        int left = ClampAxis(r.Left, wa.Left, wa.Right - w);
        int top = ClampAxis(r.Top, wa.Top, wa.Bottom - h);
        if (left == r.Left && top == r.Top) return;
        Native.SetWindowPos(_hwnd, IntPtr.Zero, left, top, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    /// <summary>Применить изменившиеся настройки (тема, показатели, прозрачность, клик-сквозь).</summary>
    /// <param name="restorePosition">Поставить окно туда, где записано в настройках, а не подгонять от текущего места.</param>
    public void RefreshFromSettings(bool restorePosition = false)
    {
        RegisterConfiguredHotkeys();
        if (_settings.HiddenToTongue)
        {
            // Пока окно спрятано, меняем только оформление язычка; позицию окна не трогаем.
            if (!_settings.HideTongueEnabled)
            {
                RestoreFromTongue();
            }
            else
            {
                _theme = ThemeRegistry.For(_settings);
                _lastFormat = _settings.Format;
                _lastThemeId = _theme.Id;
                _lastCompact = _settings.Compact;
                _lastScale = _settings.Scale;
                View.UpdateData(_monitor.Latest, _settings, _theme);
                SyncAnimationTimer();
                ApplyExtendedStyles();
                _tongue?.UpdateAppearance(CurrentAccent(), _settings.Topmost);
                return;
            }
        }
        Native.RECT before = default;
        bool hadRect = _hwnd != IntPtr.Zero && _positioned && Native.GetWindowRect(_hwnd, out before);
        _theme = ThemeRegistry.For(_settings);
        bool formatChanged = _lastFormat != _settings.Format;
        bool compactChanged = _lastCompact != _settings.Compact;
        bool themeChanged = _lastThemeId != _theme.Id;
        bool scaleChanged = Math.Abs(_lastScale - _settings.Scale) > 1e-9;
        Point? compactAnchor = null;
        if (hadRect && compactChanged && View.LastToggleRect is Rect oldToggle)
        {
            compactAnchor = View.PointToScreen(View.LogicalToView(new Point(oldToggle.X + oldToggle.Width / 2.0, oldToggle.Y + oldToggle.Height / 2.0)));
        }
        _lastFormat = _settings.Format;
        _lastThemeId = _theme.Id;
        _lastCompact = _settings.Compact;
        _lastScale = _settings.Scale;
        // Ручной размер принадлежит конкретному формату/масштабу. Смена формата или ползунка
        // возвращает автоматическую раскладку, а размеры компактной полоски запоминаются отдельно.
        if (scaleChanged && !_resizeActive)
        {
            _settings.WindowWidth = null;
            _settings.WindowHeight = null;
            _settings.CompactWidth = null;
            _settings.CompactHeight = null;
        }
        if (formatChanged && !_settings.Compact)
        {
            _settings.WindowWidth = null;
            _settings.WindowHeight = null;
        }
        View.UpdateData(_monitor.Latest, _settings, _theme);
        SyncAnimationTimer();
        ApplyExtendedStyles();
        if (_hwnd == IntPtr.Zero) return;
        UpdateLayout();
        if (hadRect && restorePosition)
        {
            _repositionPending = false;
            PositionWindow(forceDefault: false);
        }
        else if (hadRect)
        {
            RepositionMode mode = _resizeActive ? RepositionMode.ClampTopLeft
                : formatChanged ? RepositionMode.CenterScreen
                : compactChanged ? RepositionMode.KeepCompactAnchor
                : (themeChanged || scaleChanged) ? RepositionMode.KeepCenter
                : RepositionMode.KeepTopLeft;
            ScheduleReposition(before, mode, mode == RepositionMode.KeepCompactAnchor ? compactAnchor : null);
        }
    }

    public (int W, int H) GetPhysicalSize()
    {
        if (_hwnd != IntPtr.Zero && Native.GetWindowRect(_hwnd, out var r)) return (r.Right - r.Left, r.Bottom - r.Top);
        return (0, 0);
    }
}
