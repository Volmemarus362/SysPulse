using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Color = System.Windows.Media.Color;
using Brush = System.Windows.Media.Brush;
using FontFamily = System.Windows.Media.FontFamily;
using Rectangle = System.Drawing.Rectangle;
using DrawingPoint = System.Drawing.Point;
using DrawingSize = System.Drawing.Size;

namespace SysPulse.Controls;

/// <summary>
/// Лёгкая мини-полоска телеметрии прямо на панели задач Windows (аналог TrafficMonitor без инжекта в Explorer):
/// автоматически прижимается слева от области системного трея (TrayNotifyWnd), не перехватывает фокус,
/// показывает GPU / CPU / RAM / NET (или FPS) и открывает Центр управления по клику.
/// Прячется вместе с автоскрытой панелью задач и под полноэкранными окнами.
/// </summary>
public sealed class TaskbarStripWindow : Window
{
    private readonly TextBlock _gpuText;
    private readonly TextBlock _cpuText;
    private readonly TextBlock _ramText;
    private readonly TextBlock _extraText;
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

    public TaskbarStripWindow()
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
        Height = 32;
        Cursor = System.Windows.Input.Cursors.Hand;

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _gpuText = MakeCell("GPU —", Color.FromRgb(45, 212, 191));
        _cpuText = MakeCell("CPU —", Color.FromRgb(56, 189, 248));
        _ramText = MakeCell("RAM —", Color.FromRgb(167, 139, 250));
        _extraText = MakeCell("NET —", Color.FromRgb(52, 211, 153));
        row.Children.Add(_gpuText);
        row.Children.Add(Sep());
        row.Children.Add(_cpuText);
        row.Children.Add(Sep());
        row.Children.Add(_ramText);
        row.Children.Add(Sep());
        row.Children.Add(_extraText);

        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(228, 11, 22, 39)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(140, 45, 212, 191)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(9, 2, 9, 2),
            Child = row,
        };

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

    public void UpdateSnapshot(SensorSnapshot s)
    {
        string gTemp = s.GpuTempOk ? $" {Fmt.N(s.GpuTemp)}°" : "";
        _gpuText.Text = s.GpuOk ? $"G {Fmt.N(s.GpuLoad)}%{gTemp}" : "G —";
        string cTemp = s.CpuTempC.HasValue ? $" {Fmt.N(s.CpuTempC.Value)}°" : "";
        _cpuText.Text = $"C {Fmt.N(s.CpuLoad)}%{cTemp}";
        _ramText.Text = $"R {Fmt.N(s.RamLoadPercent)}%";
        if (s.FpsOk)
            _extraText.Text = $"{Fmt.N(s.Fps)} FPS";
        else if (s.PingOk && s.PingMs.HasValue)
            _extraText.Text = $"↓{Fmt.N(s.NetDownMbps, "0.#")} · " + Loc.Format("{0} мс", Fmt.N(s.PingMs.Value));
        else
            _extraText.Text = $"↓{Fmt.N(s.NetDownMbps, "0.#")} ↑{Fmt.N(s.NetUpMbps, "0.#")}";
    }

    /// <summary>
    /// Место полоски в физических пикселях или null, если панель задач скрыта. На горизонтальной панели —
    /// слева от трея, у вертикальной — рядом с ней, у нижнего края: внутрь узкой колонки полоска не помещается.
    /// </summary>
    internal static Rectangle? Place(Rectangle bar, Rectangle tray, IEnumerable<Rectangle> monitors, double scale, DrawingSize strip)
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
            x = Math.Max(bar.Left + pad, edge - strip.Width - pad);
            y = bar.Top + (bar.Height - strip.Height) / 2;
        }
        x = Math.Max(monitor.Left, Math.Min(x, monitor.Right - strip.Width));
        y = Math.Max(monitor.Top, Math.Min(y, monitor.Bottom - strip.Height));
        return new Rectangle(x, y, strip.Width, strip.Height);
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
            double height = bar.Height > bar.Width ? 32 : Math.Clamp(Math.Round(bar.Height / scale - 8), 24, 36);
            if (Math.Abs(Height - height) > 0.5) Height = height;
            if (IsVisible) UpdateLayout();
            var size = new DrawingSize((int)Math.Ceiling(ActualWidth * scale), (int)Math.Round(height * scale));
            var monitors = System.Windows.Forms.Screen.AllScreens.Select(m => m.Bounds).ToList();
            place = Place(bar, tray, monitors, scale, size);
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

    private static TextBlock MakeCell(string text, Color accent) => new()
    {
        Text = text,
        Foreground = new SolidColorBrush(accent),
        FontFamily = new FontFamily("Bahnschrift, Segoe UI"),
        FontSize = 12,
        FontWeight = FontWeights.SemiBold,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static Border Sep() => new()
    {
        Width = 1,
        Height = 12,
        Margin = new Thickness(7, 0, 7, 0),
        Background = new SolidColorBrush(Color.FromArgb(70, 148, 163, 184)),
        VerticalAlignment = VerticalAlignment.Center,
    };
}
