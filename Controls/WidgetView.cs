using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using PulseEye.Themes;

namespace PulseEye.Controls;

/// <summary>Полностью отрисовываемый виджет: тема рисует себя через DrawingContext, окно свободно тянется за любой край.</summary>
public sealed class WidgetView : FrameworkElement
{
    [Flags]
    private enum ResizeEdges { None = 0, Left = 1, Top = 2, Right = 4, Bottom = 8 }

    private SensorSnapshot _snapshot = new();
    private AppSettings _settings = new();
    private WidgetTheme _theme = ThemeRegistry.Get("graphite");

    private bool _dragging;
    private Native.POINT _dragStartCursor;
    private Native.RECT _dragStartRect;
    private IntPtr _dragHwnd;

    private bool _resizing;
    private ResizeEdges _resizeEdges;
    private Native.POINT _resizeStartCursor;
    private Native.RECT _resizeStartRect;

    // Края окна одновременно служат ручками изменения размера. 12 px — как у обычных
    // окон Windows: попасть курсором легко, а тень за краем виджета не мешает захвату.
    private const double EdgeZone = 12;
    private const double GripLogicalSize = 24;

    public event Action? DragCompleted;
    public event Action? RightClicked;
    public event Action? ToggleCompactRequested;
    public event Action? HideTongueRequested;
    public event Action? OpenControlCenterRequested;
    public event Action? BatteryToggleRequested;
    public event Action<int>? ZoomStepRequested;
    internal event Action<Native.RECT>? ResizeRectRequested;
    public event Action? ResizeCompleted;

    /// <summary>Геометрия последнего отрисованного состояния — по ней окно удерживает стрелку под курсором.</summary>
    public Rect? LastToggleRect { get; private set; }
    public double LastRenderScale { get; private set; } = 1.0;
    public double LastScaleX { get; private set; } = 1.0;
    public double LastScaleY { get; private set; } = 1.0;
    private double _viewOffsetX;
    private double _viewOffsetY;
    private bool _renderFaultReported;

    // Ручной режим позволяет свободно тянуть окно в любую сторону, как обычное окно Windows.
    private const double MinManualWidth = 140;
    private const double MinManualHeight = 110;
    private const double MinHorizontalHeight = 130;

    public WidgetView()
    {
        Focusable = false;
        ClipToBounds = false;
        SnapsToDevicePixels = false;
        UseLayoutRounding = false;
        IsHitTestVisible = true;
    }

    public void UpdateData(SensorSnapshot snapshot, AppSettings settings, WidgetTheme theme)
    {
        _snapshot = snapshot;
        _settings = settings;
        _theme = theme;
        InvalidateMeasure();
        InvalidateVisual();
    }

    public void RefreshLayout()
    {
        InvalidateMeasure();
        InvalidateVisual();
    }

    /// <summary>Продвинуть плавную анимацию темы и запросить перерисовку кадра.</summary>
    public void AdvanceAnimation(double seconds)
    {
        if (!_theme.IsAnimated || _settings.Compact) return;
        _theme.Advance(seconds, _snapshot, _settings);
        InvalidateVisual();
    }

    // Новые адаптивные темы рисуют себя прямо в размере окна: без старых фиксированных холстов,
    // уменьшения целиком и прозрачных полей вокруг сжатой картинки.
    private bool IsFluid => _theme is StudioCardTheme or StudioHorizonTheme;

    private (double W, double H) BaseLayout()
    {
        double w = _theme.LayoutWidth(_settings);
        double h = _theme.Measure(_snapshot, _settings);
        return (Math.Max(1, w), Math.Max(1, h));
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_settings.HasManualSize)
        {
            // Режим обычного окна Windows: размер задаёт пользователь, содержимое заполняет его целиком.
            double mw = _settings.Compact ? _settings.CompactWidth!.Value : _settings.WindowWidth!.Value;
            double mh = _settings.Compact ? _settings.CompactHeight!.Value : _settings.WindowHeight!.Value;
            if (IsFluid)
            {
                if (_settings.Compact)
                {
                    mw = Math.Clamp(mw, _settings.ShowHidBattery ? 400 : 320, WidgetTheme.CompactWidth);
                    mh = Math.Clamp(mh, 40, WidgetTheme.CompactHeight);
                }
                return new Size(Math.Round(Math.Max(1, mw)), Math.Round(Math.Max(1, mh)));
            }
            double manualScale = RenderScale();
            if (_settings.Compact)
            {
                mw = Math.Max(mw, CompactRenderer.WidthFor(_settings) * manualScale);
                mh = Math.Max(mh, CompactRenderer.MinHeight * manualScale);
            }
            else
            {
                mw = Math.Max(mw, MinManualWidth);
                mh = Math.Max(mh, _theme is HorizonTheme ? MinHorizontalHeight : MinManualHeight);
            }
            return new Size(Math.Round(Math.Max(1, mw)), Math.Round(Math.Max(1, mh)));
        }
        var (w, h) = BaseLayout();
        double s = RenderScale();
        return new Size(Math.Ceiling(w * s), Math.Ceiling(h * s));
    }

    private double RenderScale()
    {
        double s = _theme.RenderScale(_settings);
        return double.IsFinite(s) && s > 0.05 ? s : 1.0;
    }

    /// <summary>Минимальная ширина окна в DIP для текущего формата и темы.</summary>
    public double MinimumWindowWidth()
    {
        if (IsFluid) return _settings.Compact ? (_settings.ShowHidBattery ? 400 : 320) : MinManualWidth;
        if (_settings.Compact) return CompactRenderer.WidthFor(_settings) * RenderScale();
        if (_theme is HorizonTheme) return MinManualWidth + 90;
        return MinManualWidth;
    }

    /// <summary>Минимальная высота окна при заданной ширине: горизонтальная сетка переносит плитки.</summary>
    public double MinimumWindowHeight(double widthDip)
    {
        if (IsFluid) return _settings.Compact ? 40 : MinManualHeight;
        if (_settings.Compact) return CompactRenderer.MinHeight * RenderScale();
        return _theme is HorizonTheme ? MinHorizontalHeight : MinManualHeight;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        double ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (IsFluid)
        {
            if (ActualWidth > 0 && ActualHeight > 0)
            {
                _viewOffsetX = 0;
                _viewOffsetY = 0;
                try { _theme.Render(dc, ActualWidth, ActualHeight, _snapshot, _settings, ppd); }
                catch (Exception ex)
                {
                    // Исключение из OnRender заставляет WPF перерисовывать окно без остановки,
                    // поэтому об ошибке темы сообщаем один раз через общий обработчик.
                    if (!_renderFaultReported)
                    {
                        _renderFaultReported = true;
                        Dispatcher.BeginInvoke(new Action(() => ExceptionDispatchInfo.Throw(ex)));
                    }
                }
                LastToggleRect = _theme.ToggleButtonBounds(_snapshot, _settings, ppd);
                LastRenderScale = 1.0;
                LastScaleX = 1.0;
                LastScaleY = 1.0;
                DrawResizeGrip(dc);
            }
            return;
        }
        var (bw, bh) = BaseLayout();
        bool manual = _settings.HasManualSize;
        double sx = RenderScale();
        double sy = sx;
        if (!double.IsFinite(sx) || sx <= 0) sx = 1.0;
        _viewOffsetX = 0;
        _viewOffsetY = 0;
        if (manual)
        {
            if (_settings.Compact)
            {
                // Полоска переменной ширины: содержимое не сжимается по обеим осям, а перестраивается.
                double lw = Math.Max(CompactRenderer.WidthFor(_settings), ActualWidth / sx);
                double lh = Math.Max(CompactRenderer.MinHeight, ActualHeight / sx);
                dc.PushTransform(new ScaleTransform(sx, sx));
                _theme.Render(dc, lw, lh, _snapshot, _settings, ppd);
                LastToggleRect = _theme.ToggleButtonBounds(_snapshot, _settings, ppd);
                LastRenderScale = sx;
                LastScaleX = sx;
                LastScaleY = sx;
                dc.Pop();
                DrawResizeGrip(dc);
                return;
            }
            if (_theme is HorizonTheme horizon)
            {
                // Горизонтальный пульт: в обычном размере сетка перекладывается по ширине.
                // Если окно стало меньше допустимого размера раскладки — пульт целиком
                // равномерно вписывается и центрируется, сохраняя читаемость плиток.
                double baseW = ActualWidth / sx;
                double baseH = ActualHeight / sx;
                double lw = Math.Max(horizon.MinimumLayoutWidth(_settings), baseW);
                double lh = horizon.MeasureAtWidth(_snapshot, _settings, lw);
                double fit = Math.Min(1.0, Math.Min(baseW / lw, baseH / lh));
                if (fit >= 0.9999)
                {
                    dc.PushTransform(new ScaleTransform(sx, sx));
                    horizon.Render(dc, lw, Math.Max(lh, baseH), _snapshot, _settings, ppd);
                    LastToggleRect = horizon.ToggleButtonBounds(_snapshot, _settings, ppd);
                    LastRenderScale = sx;
                    LastScaleX = sx;
                    LastScaleY = sx;
                    dc.Pop();
                }
                else
                {
                    DrawAmbientBackdrop(dc, ActualWidth, ActualHeight, ppd);
                    double total = sx * Math.Max(0.02, fit);
                    double cw = lw * total, ch = lh * total;
                    _viewOffsetX = (ActualWidth - cw) / 2.0;
                    _viewOffsetY = (ActualHeight - ch) / 2.0;
                    dc.PushTransform(new TranslateTransform(_viewOffsetX, _viewOffsetY));
                    dc.PushTransform(new ScaleTransform(total, total));
                    horizon.Render(dc, lw, lh, _snapshot, _settings, ppd);
                    LastToggleRect = horizon.ToggleButtonBounds(_snapshot, _settings, ppd);
                    LastRenderScale = total;
                    LastScaleX = total;
                    LastScaleY = total;
                    dc.Pop();
                    dc.Pop();
                }
                DrawResizeGrip(dc);
                return;
            }
            // Вертикальные карточки и Aurora: ручной размер меняет общий масштаб как у обычного окна.
            // Контент всегда вписывается целиком: ни одна карточка не обрезается и не схлопывается.
            double vertW = ActualWidth / sx, vertH = ActualHeight / sx;
            double vertFit = Math.Min(vertW / bw, vertH / bh);
            if (!double.IsFinite(vertFit) || vertFit <= 0.02) vertFit = 0.02;
            double vertTotal = sx * vertFit;
            double contentW = bw * vertTotal, contentH = bh * vertTotal;
            _viewOffsetX = (ActualWidth - contentW) / 2.0;
            _viewOffsetY = (ActualHeight - contentH) / 2.0;
            if (vertFit < 0.9999 || Math.Abs(_viewOffsetX) > 0.5 || Math.Abs(_viewOffsetY) > 0.5)
                DrawAmbientBackdrop(dc, ActualWidth, ActualHeight, ppd);
            dc.PushTransform(new TranslateTransform(_viewOffsetX, _viewOffsetY));
            dc.PushTransform(new ScaleTransform(vertTotal, vertTotal));
            _theme.Render(dc, bw, bh, _snapshot, _settings, ppd);
            LastToggleRect = _theme.ToggleButtonBounds(_snapshot, _settings, ppd);
            LastRenderScale = vertTotal;
            LastScaleX = vertTotal;
            LastScaleY = vertTotal;
            dc.Pop();
            dc.Pop();
            DrawResizeGrip(dc);
            return;
        }
        dc.PushTransform(new ScaleTransform(sx, sy));
        _theme.Render(dc, bw, bh, _snapshot, _settings, ppd);
        LastToggleRect = _theme.ToggleButtonBounds(_snapshot, _settings, ppd);
        LastRenderScale = sx;
        LastScaleX = sx;
        LastScaleY = sy;
        dc.Pop();
        DrawResizeGrip(dc);
    }

    /// <summary>Мягкая подложка на весь ручной размер окна: фон, скругление и акцент текущего дизайна.</summary>
    private void DrawAmbientBackdrop(DrawingContext dc, double w, double h, double ppd)
    {
        if (w <= 0 || h <= 0) return;
        var p = new Painter(dc, ppd);
        byte alpha = (byte)Math.Round(255 * Fmt.Clamp(_settings.BackgroundOpacity, 0.35, 1.0));
        double radius = Math.Max(0, Math.Min(_theme.PreviewCornerRadius, Math.Min(w, h) / 2.0));
        var grad = new LinearGradientBrush(Painter.WithAlpha(_theme.PreviewTop, alpha), Painter.WithAlpha(_theme.PreviewBottom, alpha), 90);
        grad.Freeze();
        p.RoundRect(grad, null, 0, 0, 0, w, h, radius);
        var glow = new RadialGradientBrush(Painter.WithAlpha(_theme.PreviewAccent, 28), Painter.WithAlpha(_theme.PreviewAccent, 0));
        glow.Freeze();
        dc.DrawEllipse(glow, null, new Point(w * 0.16, 0), Math.Max(w * 0.45, 90), Math.Max(h * 0.35, 60));
    }

    private void DrawResizeGrip(DrawingContext dc)
    {
        // Ненавязчивый уголок-насечка: за него (как и за любой другой край) можно менять размер окна.
        var pen = new Pen(new SolidColorBrush(_theme.GripColor), 1.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        double aw = ActualWidth, ah = ActualHeight;
        dc.DrawLine(pen, new Point(aw - 15, ah - 6), new Point(aw - 6, ah - 15));
        dc.DrawLine(pen, new Point(aw - 9, ah - 6), new Point(aw - 6, ah - 9));
    }

    protected override HitTestResult HitTestCore(PointHitTestParameters hitTestParameters) => new PointHitTestResult(this, hitTestParameters.HitPoint);
    protected override GeometryHitTestResult? HitTestCore(GeometryHitTestParameters hitTestParameters) => null;

    private Rect ToViewRect(Rect logical) => new(_viewOffsetX + logical.X * LastScaleX, _viewOffsetY + logical.Y * LastScaleY, logical.Width * LastScaleX, logical.Height * LastScaleY);

    public Point LogicalToView(Point logical) => new(_viewOffsetX + logical.X * LastScaleX, _viewOffsetY + logical.Y * LastScaleY);

    private ResizeEdges EdgesAt(Point p)
    {
        if (p.X < 0 || p.Y < 0 || p.X > ActualWidth || p.Y > ActualHeight) return ResizeEdges.None;
        double z = EdgeZone;
        bool left = p.X <= z, right = p.X >= ActualWidth - z;
        bool top = p.Y <= z, bottom = p.Y >= ActualHeight - z;
        var edges = ResizeEdges.None;
        if (left && !right) edges |= ResizeEdges.Left;
        if (right && !left) edges |= ResizeEdges.Right;
        if (top && !bottom) edges |= ResizeEdges.Top;
        if (bottom && !top) edges |= ResizeEdges.Bottom;
        return edges;
    }

    private static Cursor CursorFor(ResizeEdges edges)
    {
        bool l = edges.HasFlag(ResizeEdges.Left), r = edges.HasFlag(ResizeEdges.Right);
        bool t = edges.HasFlag(ResizeEdges.Top), b = edges.HasFlag(ResizeEdges.Bottom);
        if ((l && t) || (r && b)) return Cursors.SizeNWSE;
        if ((r && t) || (l && b)) return Cursors.SizeNESW;
        if (l || r) return Cursors.SizeWE;
        if (t || b) return Cursors.SizeNS;
        return Cursors.Arrow;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_settings.ClickThrough) return;
        var win = Window.GetWindow(this);
        if (win == null) return;
        double ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var pos = e.GetPosition(this);
        var hide = _theme.HideButtonBounds(_snapshot, _settings, ppd);
        if (hide.HasValue && ToViewRect(hide.Value).Contains(pos))
        {
            HideTongueRequested?.Invoke();
            e.Handled = true;
            return;
        }
        var toggle = _theme.ToggleButtonBounds(_snapshot, _settings, ppd);
        if (toggle.HasValue && ToViewRect(toggle.Value).Contains(pos))
        {
            ToggleCompactRequested?.Invoke();
            e.Handled = true;
            return;
        }
        var center = _theme.CenterButtonBounds(_snapshot, _settings, ppd);
        if (center.HasValue && ToViewRect(center.Value).Contains(pos))
        {
            OpenControlCenterRequested?.Invoke();
            e.Handled = true;
            return;
        }
        var battery = _theme.BatteryButtonBounds(_snapshot, _settings, ppd);
        if (battery.HasValue && ToViewRect(battery.Value).Contains(pos))
        {
            BatteryToggleRequested?.Invoke();
            e.Handled = true;
            return;
        }
        _dragHwnd = new System.Windows.Interop.WindowInteropHelper(win).Handle;
        if (_dragHwnd == IntPtr.Zero) return;
        var edges = EdgesAt(pos);
        if (edges != ResizeEdges.None && Native.GetWindowRect(_dragHwnd, out _resizeStartRect))
        {
            _resizeEdges = edges;
            Native.GetCursorPos(out _resizeStartCursor);
            _resizing = true;
            CaptureMouse();
            e.Handled = true;
            return;
        }
        Native.GetCursorPos(out _dragStartCursor);
        Native.GetWindowRect(_dragHwnd, out _dragStartRect);
        _dragging = true;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_resizing)
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                EndResize();
                return;
            }
            Native.GetCursorPos(out var rpt);
            int dx = rpt.X - _resizeStartCursor.X;
            int dy = rpt.Y - _resizeStartCursor.Y;
            var r = _resizeStartRect;
            // Размер меняется как у обычного окна Windows. Горизонтальная сетка сама переносит плитки,
            // поэтому при сужении ширины минимально допустимая высота пересчитывается.
            var dpi = VisualTreeHelper.GetDpi(this);
            int minW = (int)Math.Ceiling(MinimumWindowWidth() * dpi.DpiScaleX);
            // Дальше предела полоски MeasureOverride окно не растянет: без ограничения оно бы просто уезжало за курсором.
            bool strip = IsFluid && _settings.Compact;
            int maxW = strip ? (int)Math.Round(WidgetTheme.CompactWidth * dpi.DpiScaleX) : 4000;
            int maxH = strip ? (int)Math.Round(WidgetTheme.CompactHeight * dpi.DpiScaleY) : 3000;
            int left = r.Left, top = r.Top, right = r.Right, bottom = r.Bottom;
            if (_resizeEdges.HasFlag(ResizeEdges.Left)) left = Math.Clamp(r.Left + dx, r.Right - maxW, r.Right - minW);
            if (_resizeEdges.HasFlag(ResizeEdges.Right)) right = Math.Clamp(r.Right + dx, r.Left + minW, r.Left + maxW);
            int widthDip = Math.Max(1, right - left);
            int minH = (int)Math.Ceiling(MinimumWindowHeight(widthDip / dpi.DpiScaleX) * dpi.DpiScaleY);
            if (_resizeEdges.HasFlag(ResizeEdges.Top))
                top = Math.Clamp(r.Top + dy, r.Bottom - maxH, r.Bottom - Math.Min(minH, maxH));
            else if (_resizeEdges.HasFlag(ResizeEdges.Bottom))
                bottom = Math.Clamp(r.Bottom + dy, r.Top + Math.Min(minH, maxH), r.Top + maxH);
            else
                bottom = Math.Max(r.Bottom, r.Top + Math.Min(minH, maxH));
            var target = new Native.RECT { Left = left, Top = top, Right = right, Bottom = bottom };
            ResizeRectRequested?.Invoke(target);
            e.Handled = true;
            return;
        }
        if (_dragging)
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                EndDrag();
                return;
            }
            Native.GetCursorPos(out var pt);
            int dx = pt.X - _dragStartCursor.X;
            int dy = pt.Y - _dragStartCursor.Y;
            if (dx != 0 || dy != 0)
            {
                Native.SetWindowPos(_dragHwnd, IntPtr.Zero, _dragStartRect.Left + dx, _dragStartRect.Top + dy, 0, 0,
                    Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            }
            e.Handled = true;
            return;
        }
        UpdateHoverCursor(e.GetPosition(this));
    }

    private void UpdateHoverCursor(Point pos)
    {
        if (_settings.ClickThrough)
        {
            Cursor = Cursors.Arrow;
            return;
        }
        double ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var hide = _theme.HideButtonBounds(_snapshot, _settings, ppd);
        var toggle = _theme.ToggleButtonBounds(_snapshot, _settings, ppd);
        var center = _theme.CenterButtonBounds(_snapshot, _settings, ppd);
        var battery = _theme.BatteryButtonBounds(_snapshot, _settings, ppd);
        if ((hide.HasValue && ToViewRect(hide.Value).Contains(pos)) || (toggle.HasValue && ToViewRect(toggle.Value).Contains(pos)) || (center.HasValue && ToViewRect(center.Value).Contains(pos)) || (battery.HasValue && ToViewRect(battery.Value).Contains(pos)))
        {
            Cursor = Cursors.Hand;
            return;
        }
        var edges = EdgesAt(pos);
        Cursor = edges == ResizeEdges.None ? Cursors.Arrow : CursorFor(edges);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_resizing)
        {
            EndResize();
            e.Handled = true;
            return;
        }
        if (!_dragging) return;
        EndDrag();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_resizing)
        {
            _resizing = false;
            ResizeCompleted?.Invoke();
        }
        if (_dragging) EndDrag();
    }

    private void EndResize()
    {
        if (!_resizing) return;
        _resizing = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        ResizeCompleted?.Invoke();
    }

    private void EndDrag()
    {
        if (!_dragging) return;
        _dragging = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        DragCompleted?.Invoke();
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        if (_settings.ClickThrough) return;
        RightClicked?.Invoke();
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_settings.ClickThrough || e.Delta == 0) return;
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
        ZoomStepRequested?.Invoke(Math.Sign(e.Delta));
        e.Handled = true;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (!_dragging && !_resizing) Cursor = Cursors.Arrow;
    }
}
