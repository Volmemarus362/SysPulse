using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace PulseEye.Controls;

/// <summary>
/// Крошечная закладка-язычок на верхней кромке монитора. Появляется, когда основное окно
/// полностью спрятано. Перетаскивается вдоль верхнего края, короткий клик возвращает виджет.
/// </summary>
public sealed class TongueWindow : Window
{
    private const double BookmarkWidth = 40;
    private const double BookmarkHeight = 26;

    private Color _accent = Color.FromRgb(56, 189, 248);
    private bool _hover;
    private bool _topmost;

    private bool _pressed;
    private bool _dragging;
    private Native.POINT _dragStartCursor;
    private Native.RECT _dragStartRect;
    private int _dragWidth;
    private int _currentLeft;
    private int _currentTop;

    public event Action? RestoreRequested;

    /// <summary>Новая позиция закладки после перетаскивания (экранные пиксели).</summary>
    public event Action<int, int>? PositionChanged;

    public TongueWindow()
    {
        Width = BookmarkWidth;
        Height = BookmarkHeight;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = 0;
        Top = 0;
        Cursor = Cursors.Hand;
        SnapsToDevicePixels = true;
        MouseEnter += (_, _) => { _hover = true; InvalidateVisual(); };
        MouseLeave += (_, _) => { if (!_pressed) _hover = false; InvalidateVisual(); };
        MouseLeftButtonDown += OnTongueMouseDown;
        MouseMove += OnTongueMouseMove;
        MouseLeftButtonUp += OnTongueMouseUp;
        LostMouseCapture += (_, _) => { _pressed = false; _dragging = false; };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        long ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
        ex |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
        Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));
    }

    private void OnTongueMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !Native.GetCursorPos(out _dragStartCursor)) return;
        if (!Native.GetWindowRect(hwnd, out _dragStartRect)) return;
        _dragWidth = Math.Max(1, _dragStartRect.Right - _dragStartRect.Left);
        _pressed = true;
        _dragging = false;
        CaptureMouse();
        e.Handled = true;
    }

    private void OnTongueMouseMove(object sender, MouseEventArgs e)
    {
        if (!_pressed) return;
        if (!Native.GetCursorPos(out var cursor)) return;
        int dx = cursor.X - _dragStartCursor.X;
        if (!_dragging && Math.Abs(dx) >= 3)
        {
            _dragging = true;
            Cursor = Cursors.SizeWE;
            _hover = true;
            InvalidateVisual();
        }
        if (!_dragging) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        // Ведём закладку за курсором по всей виртуальной рабочей области. На границе
        // мониторов она сама переезжает на верхнюю кромку того экрана, где сейчас курсор.
        var target = MonitorAtPointerX(cursor.X);
        var area = target.WorkingArea;
        int x = Math.Clamp(_dragStartRect.Left + dx, area.Left, Math.Max(area.Left, area.Right - _dragWidth));
        int y = area.Top;
        Native.SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        _currentLeft = x;
        _currentTop = y;
        e.Handled = true;
    }

    /// <summary>
    /// Экран выбирается по горизонтальной координате курсора, а не по строке заголовка окна:
    /// так закладка свободно проходит через стык дисплеев с разной высотой верхней кромки.
    /// </summary>
    private static System.Windows.Forms.Screen MonitorAtPointerX(int pointerX)
    {
        var screens = System.Windows.Forms.Screen.AllScreens;
        foreach (var screen in screens)
            if (pointerX >= screen.Bounds.Left && pointerX < screen.Bounds.Right) return screen;
        return screens
            .OrderBy(s => pointerX < s.Bounds.Left ? s.Bounds.Left - pointerX : pointerX >= s.Bounds.Right ? pointerX - s.Bounds.Right + 1 : 0)
            .First();
    }

    private void OnTongueMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_pressed) return;
        bool dragged = _dragging;
        _pressed = false;
        _dragging = false;
        ReleaseMouseCapture();
        Cursor = Cursors.Hand;
        e.Handled = true;
        if (dragged)
        {
            _hover = true;
            InvalidateVisual();
            PositionChanged?.Invoke(_currentLeft, _currentTop);
        }
        else
        {
            RestoreRequested?.Invoke();
        }
    }

    private static Color Mix(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromArgb((byte)(a.A + (b.A - a.A) * t), (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
    }

    private static Geometry BookmarkGeometry(double w, double h)
    {
        // Лента с вырезом «ласточкин хвост» снизу — силуэт классической закладки.
        // Верхний край совпадает с кромкой экрана, нижние уголки мягко скруглены.
        double notch = Math.Min(6.5, h * 0.27);
        double edge = Math.Min(1.2, w * 0.08);
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(new Point(0, 0), true, true);
            g.LineTo(new Point(w, 0), true, false);
            g.LineTo(new Point(w, h - edge), true, true);
            g.QuadraticBezierTo(new Point(w - 0.4, h - 0.1), new Point(w - 2.6, h - 1.2), true, true);
            g.LineTo(new Point(w / 2 + 1.25, h - notch), true, true);
            g.QuadraticBezierTo(new Point(w / 2, h - notch + 0.85), new Point(w / 2 - 1.25, h - notch), true, true);
            g.LineTo(new Point(2.6, h - 1.2), true, true);
            g.QuadraticBezierTo(new Point(0.4, h - 0.1), new Point(0, h - edge), true, true);
        }
        geometry.Freeze();
        return geometry;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));

        var shape = BookmarkGeometry(w, h);
        var darkTop = Color.FromRgb(8, 14, 27);
        var darkBottom = Color.FromRgb(5, 9, 19);
        double lit = (_hover || _dragging) ? 0.50 : 0.64;
        var topColor = Mix(darkTop, _accent, lit);
        var bottomColor = Mix(darkBottom, _accent, lit - 0.18);
        topColor.A = 248;
        bottomColor.A = 252;
        var fill = new LinearGradientBrush(topColor, bottomColor, 90);
        fill.Freeze();
        byte borderAlpha = (byte)((_hover || _dragging) ? 246 : 186);
        var border = new SolidColorBrush(Color.FromArgb(borderAlpha, _accent.R, _accent.G, _accent.B));
        border.Freeze();
        var borderPen = new Pen(border, 1.05) { LineJoin = PenLineJoin.Round };
        borderPen.Freeze();
        dc.DrawGeometry(fill, borderPen, shape);

        dc.PushClip(shape);
        // Мягкий блик у кромки экрана и тонкая световая полоска слева — объём маленькой ленты.
        var glow = new RadialGradientBrush(Color.FromArgb((byte)(_hover || _dragging ? 140 : 100), _accent.R, _accent.G, _accent.B), Color.FromArgb(0, _accent.R, _accent.G, _accent.B));
        glow.Freeze();
        dc.DrawEllipse(glow, null, new Point(w / 2, 1), w * 0.62, h * 0.78);
        var sheen = new Pen(new SolidColorBrush(Color.FromArgb((byte)(_hover || _dragging ? 105 : 62), 255, 255, 255)), 0.8) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        sheen.Freeze();
        dc.DrawLine(sheen, new Point(1.7, 3), new Point(1.7, h - 8));
        dc.DrawLine(sheen, new Point(w - 1.7, 3), new Point(w - 1.7, h - 8));
        dc.Pop();

        // Маленькая стрелка вниз: подсказка, что клик «вытянет» виджет обратно.
        double cx = w / 2, cy = h * 0.40;
        double arrow = w * 0.085;
        var chev = new StreamGeometry();
        using (var cg = chev.Open())
        {
            cg.BeginFigure(new Point(cx - arrow, cy - arrow * 0.48), false, false);
            cg.LineTo(new Point(cx, cy + arrow * 0.62), true, true);
            cg.LineTo(new Point(cx + arrow, cy - arrow * 0.48), true, true);
        }
        chev.Freeze();
        var chevPen = new Pen(new SolidColorBrush(Color.FromArgb(244, 245, 250, 255)), 1.65) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        chevPen.Freeze();
        dc.DrawGeometry(null, chevPen, chev);
    }

    /// <summary>
    /// Показать закладку. Сохранённая пользователем позиция имеет приоритет; при первом показе
    /// или если монитор исчез — по центру верхней кромки монитора с виджетом.
    /// </summary>
    public void ShowOnMonitor(int widgetLeft, int widgetTop, Color accent, bool topmost, int? savedLeft = null, int? savedTop = null)
    {
        _accent = accent;
        _topmost = topmost;
        var picks = new System.Drawing.Rectangle(widgetLeft - 20, widgetTop - 20, 220, 140);
        var screen = System.Windows.Forms.Screen.FromRectangle(picks);
        Topmost = topmost;
        if (!IsVisible) Show();
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        if (!Native.GetWindowRect(hwnd, out var r)) return;
        int width = Math.Max(1, r.Right - r.Left), height = Math.Max(1, r.Bottom - r.Top);

        int x = screen.WorkingArea.Left + (screen.WorkingArea.Width - width) / 2;
        int y = screen.WorkingArea.Top;
        bool restored = false;
        if (savedLeft.HasValue && savedTop.HasValue)
        {
            var savedScreen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(savedLeft.Value + width / 2, savedTop.Value + 1));
            var savedArea = savedScreen.WorkingArea;
            if (Math.Abs(savedTop.Value - savedArea.Top) <= 2 &&
                savedLeft.Value + width > savedArea.Left && savedLeft.Value < savedArea.Right)
            {
                x = Math.Clamp(savedLeft.Value, savedArea.Left, Math.Max(savedArea.Left, savedArea.Right - width));
                y = savedArea.Top;
                restored = true;
            }
        }
        if (!restored)
        {
            var area = screen.WorkingArea;
            x = Math.Clamp(x, area.Left, Math.Max(area.Left, area.Right - width));
            y = area.Top;
        }
        _currentLeft = x;
        _currentTop = y;
        Native.SetWindowPos(hwnd, topmost ? new IntPtr(Native.HWND_TOPMOST) : new IntPtr(Native.HWND_NOTOPMOST), x, y, width, height,
            Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
        _hover = false;
        _pressed = false;
        _dragging = false;
        Cursor = Cursors.Hand;
        InvalidateVisual();
    }

    public void UpdateAppearance(Color accent, bool topmost)
    {
        _accent = accent;
        _topmost = topmost;
        Topmost = topmost;
        InvalidateVisual();
    }
}
