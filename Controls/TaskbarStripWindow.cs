using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using PulseEye.Themes;
using Rectangle = System.Drawing.Rectangle;
using DrawingPoint = System.Drawing.Point;
using DrawingSize = System.Drawing.Size;

namespace PulseEye.Controls;

/// <summary>
/// Лёгкая мини-полоска телеметрии прямо на панели задач Windows (аналог TrafficMonitor без инжекта в Explorer):
/// автоматически прижимается слева от области системного трея (TrayNotifyWnd), не перехватывает фокус,
/// показывает выбранные в настройках показатели в одном из стилей (aurora / classic / mono / curve)
/// и открывает Центр управления по клику. Прячется вместе с автоскрытой панелью задач и под полноэкранными окнами.
/// </summary>
public sealed class TaskbarStripWindow : Window
{
    private readonly StripElement _view;
    private readonly DispatcherTimer _dockTimer;
    private IntPtr _hwnd;
    private bool _docking;

    public event Action? Clicked;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Native.POINT point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);

    private const uint GaRoot = 2;

    public TaskbarStripWindow(AppSettings settings)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        // До первой привязки к панели задач окно остаётся за пределами экрана.
        Left = Top = -10000;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Width;
        Height = 30;
        Cursor = System.Windows.Input.Cursors.Hand;

        _view = new StripElement(settings);
        Content = _view;

        MouseLeftButtonUp += (_, _) => Clicked?.Invoke();
        SourceInitialized += OnSourceInitialized;
        _dockTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _dockTimer.Tick += (_, _) => RepositionOnTaskbar();
        Loaded += (_, _) => { RepositionOnTaskbar(); _dockTimer.Start(); };
        // Длинный текст растит окно вправо, на значки трея, поэтому сдвигаем его сразу, не дожидаясь таймера.
        SizeChanged += (_, _) => { if (_dockTimer.IsEnabled) RepositionOnTaskbar(); };
        Closed += (_, _) => _dockTimer.Stop();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Dispatcher.BeginInvoke(new Action(() => { if (_dockTimer.IsEnabled) RepositionOnTaskbar(); }));
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        long ex = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64();
        Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE));
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_MOUSEACTIVATE) { handled = true; return new IntPtr(Native.MA_NOACTIVATE); }
        return IntPtr.Zero;
    }

    public void UpdateSnapshot(SensorSnapshot s) => _view.SetSnapshot(s);

    /// <summary>Настройки стиля и набора показателей поменялись — перерисовать и заново прижаться к трею.</summary>
    public void ApplySettings()
    {
        _view.InvalidateMeasure();
        _view.InvalidateVisual();
        if (_dockTimer.IsEnabled) RepositionOnTaskbar();
    }

    private sealed class StripElement : FrameworkElement
    {
        private readonly AppSettings _settings;
        private SensorSnapshot _snapshot = new();
        private double _h = 30;

        public StripElement(AppSettings settings) => _settings = settings;

        public double H
        {
            get => _h;
            set { if (Math.Abs(_h - value) > 0.01) { _h = value; InvalidateMeasure(); InvalidateVisual(); } }
        }

        public void SetSnapshot(SensorSnapshot s)
        {
            _snapshot = s;
            InvalidateMeasure();
            InvalidateVisual();
        }

        private double Ppd => VisualTreeHelper.GetDpi(this).PixelsPerDip;

        protected override Size MeasureOverride(Size availableSize)
        {
            double w;
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
                w = TaskbarStripView.Render(new Painter(dc, Ppd), _h, _snapshot, _settings);
            return new Size(Math.Ceiling(w), _h);
        }

        protected override void OnRender(DrawingContext dc)
        {
            double h = ActualHeight > 0.5 ? ActualHeight : _h;
            TaskbarStripView.Render(new Painter(dc, Ppd), h, _snapshot, _settings);
        }
    }

    /// <summary>
    /// Место полоски в физических пикселях или null, если панель задач скрыта. На горизонтальной панели —
    /// слева от трея, у вертикальной — рядом с ней, у нижнего края: внутрь узкой колонки полоска не помещается.
    /// </summary>
    internal static Rectangle? Place(Rectangle bar, Rectangle tray, IEnumerable<Rectangle> monitors, double scale, DrawingSize strip, int appRight = 0)
    {
        var touched = monitors.Where(m => m.IntersectsWith(bar)).ToList();
        // Видимая панель целиком лежит на одном мониторе; автоскрытая заходит на соседний или за край экрана.
        if (touched.Count != 1) return null;
        var monitor = touched[0];
        var shown = Rectangle.Intersect(bar, monitor);
        bool vertical = bar.Height > bar.Width;
        int thickness = vertical ? bar.Width : bar.Height;
        if (thickness < 16 || (vertical ? shown.Width : shown.Height) < thickness * 3 / 4) return null;

        int pad = (int)Math.Round(10 * scale);
        int x, y;
        if (vertical)
        {
            bool atLeft = bar.Left - monitor.Left < monitor.Right - bar.Right;
            x = atLeft ? bar.Right + pad : bar.Left - strip.Width - pad;
            y = bar.Bottom - strip.Height - pad;
        }
        else
        {
            int edge = tray.Width > 0 && tray.Left > bar.Left ? tray.Left : bar.Right;
            int minLeft = bar.Left + pad;
            // Кнопки запущенных приложений в Win11 живут в центре панели, и трогать их нельзя:
            // если полоска шире свободного коридора, она прижимается к правому краю приложений,
            // а не заезжает на них.
            if (appRight > bar.Left && appRight < edge) minLeft = Math.Max(minLeft, appRight + pad);
            x = Math.Max(minLeft, edge - strip.Width - pad);
            y = bar.Top + (bar.Height - strip.Height) / 2;
        }
        x = Math.Max(monitor.Left, Math.Min(x, monitor.Right - strip.Width));
        y = Math.Max(monitor.Top, Math.Min(y, monitor.Bottom - strip.Height));
        return new Rectangle(x, y, strip.Width, strip.Height);
    }

    /// <summary>
    /// Правый край группы кнопок запущенных приложений в физических пикселях (0 — неизвестен).
    /// В Win11 центральная группа (Start + приложения) симметрична относительно центра панели,
    /// поэтому правый край = 2·центр − левый край скрытого окна Start. Для левой панели
    /// (Windows 10, выравнивание влево) возвращаем 0 — полоска, как и раньше, прижимается к трею.
    /// </summary>
    internal static int AppBandRight(IntPtr taskbar, Rectangle bar)
    {
        if (bar.Height <= bar.Width) return 0;
        IntPtr start = FindWindowEx(taskbar, IntPtr.Zero, "Start", null);
        if (start == IntPtr.Zero || !TryGetBounds(start, out var s) || s.Width <= 0) return 0;
        int center = bar.Left + bar.Width / 2;
        if (s.Left <= bar.Left + bar.Width / 4 || s.Left >= bar.Left + bar.Width * 3 / 4) return 0;
        int mirrored = center * 2 - s.Left;
        return mirrored > bar.Left && mirrored < bar.Right ? mirrored : 0;
    }

    /// <summary>Точка самой панели рядом с полоской: по ней видно, не закрыта ли панель другим окном.</summary>
    internal static DrawingPoint BarProbe(Rectangle bar, Rectangle strip) => bar.Height > bar.Width
        ? new DrawingPoint(bar.Left + bar.Width / 2, strip.Top + strip.Height / 2)
        : new DrawingPoint(Math.Max(bar.Left, strip.Left - 4), bar.Top + bar.Height / 2);

    public void RepositionOnTaskbar()
    {
        if (_hwnd == IntPtr.Zero || _docking) return;
        _docking = true;
        try { Dock(); }
        catch { }
        finally { _docking = false; }
    }

    private void Dock()
    {
        // Дескриптор ищем каждый раз: после перезапуска Проводника у панели задач новое окно.
        IntPtr taskbar = FindWindow("Shell_TrayWnd", null);
        Rectangle? place = null;
        if (taskbar != IntPtr.Zero && TryGetBounds(taskbar, out var bar))
        {
            var tray = Rectangle.Empty;
            IntPtr trayWindow = FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
            if (trayWindow != IntPtr.Zero && TryGetBounds(trayWindow, out var trayBounds)) tray = trayBounds;

            double scale = VisualTreeHelper.GetDpi(this).DpiScaleY;
            int maxHeight = bar.Height > bar.Width ? 32 : (int)Math.Clamp(Math.Round(bar.Height / scale - 8), 24, 36);
            int minHeight = bar.Height > bar.Width ? 32 : 24;
            int appRight = bar.Height > bar.Width ? 0 : AppBandRight(taskbar, bar);
            int pad = (int)Math.Round(10 * scale);
            int edge = tray.Width > 0 && tray.Left > bar.Left ? tray.Left : bar.Right;
            int freeLeft = appRight > bar.Left ? appRight + pad : bar.Left + pad;
            int free = edge - pad - freeLeft;
            double height = maxHeight;
            DrawingSize size = default;
            // Ширина Classic растёт с высотой полоски. Если все показатели не помещаются
            // в коридор между приложениями и треем, аккуратно уменьшаем высоту до 24 DIP,
            // чтобы не потерять ни один показатель и ничего не перекрыть.
            for (int h = maxHeight; h >= minHeight; h--)
            {
                height = h;
                if (Math.Abs(Height - height) > 0.5) Height = height;
                _view.H = height;
                if (IsVisible) UpdateLayout();
                size = new DrawingSize((int)Math.Ceiling(ActualWidth * scale), (int)Math.Round(height * scale));
                if (size.Width <= free || h == minHeight) break;
            }
            var monitors = System.Windows.Forms.Screen.AllScreens.Select(m => m.Bounds).ToList();
            place = Place(bar, tray, monitors, scale, size, appRight);
            if (place is { } spot && CoveredByFullScreen(taskbar, BarProbe(bar, spot), monitors)) place = null;
        }
        if (place is not { } target)
        {
            if (IsVisible) Hide();
            return;
        }

        bool appearing = !IsVisible;
        // Поверх панели поднимаемся, только если она закрыла полоску: иначе полоска вставала бы и над меню, и над подсказками.
        bool raise = appearing || RootAt(new DrawingPoint(target.Left + target.Width / 2, target.Top + target.Height / 2)) == taskbar;
        if (raise || !TryGetBounds(_hwnd, out var current) || current.Location != target.Location)
            Native.SetWindowPos(_hwnd, new IntPtr(Native.HWND_TOPMOST), target.Left, target.Top, 0, 0,
                Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | (raise ? 0 : Native.SWP_NOZORDER));
        // Именно Show() WPF: показанное в обход него окно остаётся пустым.
        if (appearing) Show();
    }

    private bool CoveredByFullScreen(IntPtr taskbar, DrawingPoint probe, List<Rectangle> monitors)
    {
        IntPtr top = RootAt(probe);
        return top != IntPtr.Zero && top != taskbar && top != _hwnd && TryGetBounds(top, out var cover)
            && monitors.Any(m => m.Contains(probe) && cover.Contains(m));
    }

    private static IntPtr RootAt(DrawingPoint p)
    {
        IntPtr hit = WindowFromPoint(new Native.POINT { X = p.X, Y = p.Y });
        return hit == IntPtr.Zero ? hit : GetAncestor(hit, GaRoot);
    }

    private static bool TryGetBounds(IntPtr window, out Rectangle bounds)
    {
        bool ok = Native.GetWindowRect(window, out var r);
        bounds = ok ? Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom) : Rectangle.Empty;
        return ok;
    }
}
