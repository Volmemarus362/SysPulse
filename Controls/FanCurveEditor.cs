using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SysPulse.Services.Fans;
using Color = System.Windows.Media.Color;
using Brush = System.Windows.Media.Brush;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using FontWeights = System.Windows.FontWeights;

namespace SysPulse.Controls;

/// <summary>
/// Интерактивный визуальный редактор кривой вентиляторов (°C → %).
/// ЛКМ — перетащить точку; двойной клик — добавить точку; ПКМ по точке — удалить.
/// Отображает текущую температуру выбранного датчика и расчётную цель % в реальном времени.
/// </summary>
public sealed class FanCurveEditor : FrameworkElement
{
    private const double MinTemp = 20;
    private const double MaxTemp = 95;
    private const double PadL = 44;
    private const double PadR = 16;
    private const double PadT = 18;
    private const double PadB = 28;
    private const int MaxPoints = 10;

    private List<FanCurvePointDto> _points = AppSettings.DefaultCustomFanCurve();
    private double? _liveTempC;
    private string _liveSourceLabel = "GPU";
    private int _dragIndex = -1;
    private int _hoverIndex = -1;
    private bool _editable = true;

    public event Action<List<FanCurvePointDto>>? CurveChanged;

    public FanCurveEditor()
    {
        Height = 230;
        Cursor = Cursors.Hand;
        Focusable = true;
    }

    public IReadOnlyList<FanCurvePointDto> Points => _points;
    public bool IsEditable => _editable;

    /// <summary>Редактировать можно только свою кривую. Пресет и «Авто» показываются как предпросмотр.</summary>
    public void SetEditable(bool editable)
    {
        if (_editable == editable) return;
        _editable = editable;
        _hoverIndex = -1;
        if (!editable)
        {
            _dragIndex = -1;
            if (IsMouseCaptured) ReleaseMouseCapture();
        }
        Cursor = editable ? Cursors.Hand : Cursors.Arrow;
        InvalidateVisual();
    }

    public void SetPoints(IEnumerable<FanCurvePointDto> points)
    {
        var next = points
            .Select(p => new FanCurvePointDto { TempC = Math.Clamp(Math.Round(p.TempC), MinTemp, MaxTemp), Percent = Math.Clamp(Math.Round(p.Percent), 0, 100) })
            .GroupBy(p => (int)p.TempC).Select(g => g.First())
            .OrderBy(p => p.TempC)
            .ToList();
        if (next.Count < 2) next = AppSettings.DefaultCustomFanCurve();
        _points = next;
        InvalidateVisual();
    }

    public void SetLiveTemperature(double? tempC, string sourceLabel)
    {
        _liveTempC = tempC;
        _liveSourceLabel = sourceLabel;
        InvalidateVisual();
    }

    private Rect PlotRect => new(PadL, PadT, Math.Max(40, ActualWidth - PadL - PadR), Math.Max(40, ActualHeight - PadT - PadB));

    private Point ToScreen(double tempC, double pct)
    {
        var r = PlotRect;
        double x = r.X + (Math.Clamp(tempC, MinTemp, MaxTemp) - MinTemp) / (MaxTemp - MinTemp) * r.Width;
        double y = r.Y + (1.0 - Math.Clamp(pct, 0, 100) / 100.0) * r.Height;
        return new Point(x, y);
    }

    private (double TempC, double Percent) FromScreen(Point pt)
    {
        var r = PlotRect;
        double t = MinTemp + Math.Clamp((pt.X - r.X) / r.Width, 0, 1) * (MaxTemp - MinTemp);
        double p = (1.0 - Math.Clamp((pt.Y - r.Y) / r.Height, 0, 1)) * 100.0;
        return (Math.Round(t), Math.Round(p));
    }

    private int HitTestPoint(Point pos)
    {
        for (int i = 0; i < _points.Count; i++)
        {
            var sp = ToScreen(_points[i].TempC, _points[i].Percent);
            if ((sp - pos).Length <= 11) return i;
        }
        return -1;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!_editable) return;
        var pos = e.GetPosition(this);
        if (e.ClickCount == 2)
        {
            if (_points.Count < MaxPoints && PlotRect.Contains(pos))
            {
                var (t, p) = FromScreen(pos);
                if (!_points.Any(x => Math.Abs(x.TempC - t) < 2))
                {
                    _points.Add(new FanCurvePointDto { TempC = t, Percent = p });
                    _points = _points.OrderBy(x => x.TempC).ToList();
                    InvalidateVisual();
                    RaiseChanged();
                }
            }
            return;
        }

        int hit = HitTestPoint(pos);
        if (hit >= 0)
        {
            _dragIndex = hit;
            CaptureMouse();
            InvalidateVisual();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_editable) return;
        var pos = e.GetPosition(this);
        if (_dragIndex >= 0 && e.LeftButton != MouseButtonState.Pressed)
        {
            EndDrag();
            return;
        }
        if (_dragIndex >= 0 && _dragIndex < _points.Count)
        {
            var (t, p) = FromScreen(pos);
            double minT = _dragIndex > 0 ? _points[_dragIndex - 1].TempC + 2 : MinTemp;
            double maxT = _dragIndex < _points.Count - 1 ? _points[_dragIndex + 1].TempC - 2 : MaxTemp;
            // Между соседями ближе 4 °C сдвигать точку некуда — меняется только процент.
            if (maxT >= minT) _points[_dragIndex].TempC = Math.Clamp(t, minT, maxT);
            _points[_dragIndex].Percent = Math.Clamp(p, 0, 100);
            InvalidateVisual();
            return;
        }
        int hover = HitTestPoint(pos);
        if (hover != _hoverIndex)
        {
            _hoverIndex = hover;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        EndDrag();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        EndDrag();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoverIndex < 0) return;
        _hoverIndex = -1;
        InvalidateVisual();
    }

    private void EndDrag()
    {
        if (_dragIndex < 0) return;
        _dragIndex = -1;
        ReleaseMouseCapture();
        InvalidateVisual();
        RaiseChanged();
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        if (!_editable) return;
        if (_dragIndex >= 0 || _points.Count <= 2) return;
        int hit = HitTestPoint(e.GetPosition(this));
        if (hit >= 0)
        {
            _points.RemoveAt(hit);
            _hoverIndex = -1;
            InvalidateVisual();
            RaiseChanged();
        }
    }

    private void RaiseChanged()
    {
        CurveChanged?.Invoke(_points.Select(p => new FanCurvePointDto { TempC = p.TempC, Percent = p.Percent }).ToList());
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 80 || h < 80) return;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        var bg = new LinearGradientBrush(Color.FromRgb(10, 21, 36), Color.FromRgb(7, 15, 27), 90);
        var stroke = new SolidColorBrush(Color.FromRgb(34, 58, 84));
        dc.DrawRoundedRectangle(bg, new Pen(stroke, 1), new Rect(0, 0, w, h), 12, 12);

        var r = PlotRect;
        var gridPen = new Pen(new SolidColorBrush(Color.FromRgb(25, 45, 68)), 1) { DashStyle = new DashStyle(new double[] { 3, 4 }, 0) };
        var axisBrush = new SolidColorBrush(Color.FromRgb(138, 168, 198));
        var cyan = new SolidColorBrush(Color.FromRgb(34, 211, 238));
        var amber = new SolidColorBrush(Color.FromRgb(251, 191, 36));
        var ink = new SolidColorBrush(Color.FromRgb(241, 245, 249));

        // Горизонтальная сетка (% оборотов)
        for (int pct = 0; pct <= 100; pct += 20)
        {
            var pt = ToScreen(MinTemp, pct);
            dc.DrawLine(gridPen, new Point(r.Left, pt.Y), new Point(r.Right, pt.Y));
            var ft = new FormattedText($"{pct}%", Loc.Culture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 10.5, axisBrush, dpi);
            dc.DrawText(ft, new Point(r.Left - ft.Width - 6, pt.Y - ft.Height / 2));
        }
        // Вертикальная сетка (°C)
        for (int t = 20; t <= 90; t += 10)
        {
            var pt = ToScreen(t, 0);
            dc.DrawLine(gridPen, new Point(pt.X, r.Top), new Point(pt.X, r.Bottom));
            var ft = new FormattedText($"{t}°", Loc.Culture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 10.5, axisBrush, dpi);
            dc.DrawText(ft, new Point(pt.X - ft.Width / 2, r.Bottom + 6));
        }

        if (_points.Count >= 2)
        {
            var line = new StreamGeometry();
            var area = new StreamGeometry();
            using (var lg = line.Open())
            using (var ag = area.Open())
            {
                var pFirst = ToScreen(MinTemp, _points[0].Percent);
                lg.BeginFigure(pFirst, false, false);
                ag.BeginFigure(new Point(r.Left, r.Bottom), true, true);
                ag.LineTo(pFirst, true, false);
                foreach (var pt in _points)
                {
                    var sp = ToScreen(pt.TempC, pt.Percent);
                    lg.LineTo(sp, true, true);
                    ag.LineTo(sp, true, true);
                }
                var pLast = ToScreen(MaxTemp, _points[^1].Percent);
                lg.LineTo(pLast, true, true);
                ag.LineTo(pLast, true, true);
                ag.LineTo(new Point(r.Right, r.Bottom), true, false);
            }
            area.Freeze();
            line.Freeze();
            var fill = new LinearGradientBrush(Color.FromArgb(95, 34, 211, 238), Color.FromArgb(5, 34, 211, 238), 90);
            dc.DrawGeometry(fill, null, area);
            dc.DrawGeometry(null, new Pen(cyan, 2.2) { LineJoin = PenLineJoin.Round }, line);
        }

        // Текущая живая температура и целевой % на кривой
        if (_liveTempC is double lt && double.IsFinite(lt) && _points.Count >= 2)
        {
            var curve = new FanCurve(_points.Select(p => new FanCurvePoint(p.TempC, p.Percent)));
            double targetPct = curve.Evaluate(lt);
            var cur = ToScreen(lt, targetPct);
            var livePen = new Pen(amber, 1.3) { DashStyle = new DashStyle(new double[] { 4, 3 }, 0) };
            dc.DrawLine(livePen, new Point(cur.X, r.Top), new Point(cur.X, r.Bottom));
            dc.DrawEllipse(amber, new Pen(ink, 1.5), cur, 5, 5);
            var badge = new FormattedText($"{Loc.T(_liveSourceLabel)} {Fmt.N(lt)}°C → {Fmt.N(targetPct)}%", Loc.Culture,
                FlowDirection.LeftToRight, new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal), 10.5, amber, dpi);
            double bx = Math.Max(r.Left + 2, Math.Min(cur.X - badge.Width / 2, r.Right - badge.Width - 2));
            dc.DrawText(badge, new Point(bx, r.Top - 15));
        }

        // Точки управления
        for (int i = 0; i < _points.Count; i++)
        {
            var pt = _points[i];
            var sp = ToScreen(pt.TempC, pt.Percent);
            bool active = _editable && (i == _dragIndex || i == _hoverIndex);
            double rad = active ? 6.5 : 5.0;
            if (_editable)
                dc.DrawEllipse(active ? cyan : ink, new Pen(cyan, active ? 2.2 : 1.6), sp, rad, rad);
            else
                dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(10, 24, 40)), new Pen(cyan, 1.8), sp, rad, rad);
            if (active)
            {
                string tip = $"{Fmt.N(pt.TempC)}°C · {Fmt.N(pt.Percent)}%";
                var ft = new FormattedText(tip, Loc.Culture, FlowDirection.LeftToRight,
                    new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal), 10.5, ink, dpi);
                double tx = Math.Max(r.Left + 2, Math.Min(sp.X - ft.Width / 2, r.Right - ft.Width - 2));
                double ty = sp.Y - ft.Height - 10;
                if (ty < r.Top + 2) ty = sp.Y + 10;
                dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(220, 12, 27, 45)), new Pen(cyan, 1), new Rect(tx - 5, ty - 2, ft.Width + 10, ft.Height + 4), 5, 5);
                dc.DrawText(ft, new Point(tx, ty));
            }
        }
    }
}
