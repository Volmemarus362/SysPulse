using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using Brush = System.Windows.Media.Brush;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using FontStyle = System.Windows.FontStyle;
using FontWeight = System.Windows.FontWeight;
using FontWeights = System.Windows.FontWeights;
using FontStretches = System.Windows.FontStretches;
using FlowDirection = System.Windows.FlowDirection;

namespace PulseEye.Themes;

public abstract class WidgetTheme
{
    /// <summary>Единый компактный вид для всех тем: только название и FPS / GPU / CPU.</summary>
    public const double CompactWidth = 660;
    public const double CompactHeight = 60;

    public abstract string Id { get; }
    public abstract string Name { get; }
    public abstract string Description { get; }
    public abstract double Width { get; }
    public abstract Color PreviewTop { get; }
    public abstract Color PreviewAccent { get; }
    /// <summary>Нижний цвет фона — для подложки, когда содержимое равномерно уменьшено внутри окна.</summary>
    public virtual Color PreviewBottom => PreviewTop;
    public virtual double PreviewCornerRadius => 18;

    /// <summary>Нужно ли окну виджета крутить таймер плавной анимации для этой темы.</summary>
    public virtual bool IsAnimated => false;

    /// <summary>Продвинуть анимацию на seconds секунд (вызывается только для IsAnimated-тем).</summary>
    public virtual void Advance(double seconds, SensorSnapshot s, AppSettings cfg) { }

    /// <summary>Логический размер до применения пользовательского масштаба.</summary>
    public virtual double LayoutWidth(AppSettings cfg) => cfg.Compact ? CompactWidth : Width;

    /// <summary>
    /// Множитель отрисовки после раскладки. Вертикальные темы и компактная полоска
    /// масштабируются целиком; горизонтальная панель при уменьшении перестраивает сетку.
    /// </summary>
    public virtual double RenderScale(AppSettings cfg) => cfg.Scale;

    /// <summary>Прямоугольник кнопки сворачивания в логических координатах темы (с учётом полей тени).</summary>
    public virtual Rect? ToggleButtonBounds(SensorSnapshot s, AppSettings cfg, double ppd) => null;
    /// <summary>Прямоугольник кнопки полного скрытия в язычок (null, если функция выключена).</summary>
    public virtual Rect? HideButtonBounds(SensorSnapshot s, AppSettings cfg, double ppd) => null;
    public virtual Rect? CenterButtonBounds(SensorSnapshot s, AppSettings cfg, double ppd) => null;
    /// <summary>Переключатель показа батареи HID в компактной полоске (null в развёрнутом окне).</summary>
    public virtual Rect? BatteryButtonBounds(SensorSnapshot s, AppSettings cfg, double ppd) => null;

    /// <summary>Подсказка с действующим сочетанием клик-сквозь; пусто, если горячие клавиши выключены.</summary>
    internal static string ClickThroughHint(AppSettings cfg) =>
        cfg.HotkeysEnabled ? Loc.T("Клик-сквозь") + " · " + cfg.HotkeyClickThrough : "";
    /// <summary>Подпись под названием: локализованный девиз и ненавязчивая подсказка горячей клавиши клик-сквозь.</summary>
    internal static string HeaderSubtitleWithHint(string subtitle, AppSettings cfg)
    {
        string hint = ClickThroughHint(cfg);
        return hint.Length == 0 ? Loc.T(subtitle) : Loc.T(subtitle) + "  ·  " + hint;
    }

    /// <summary>Единая кнопка в шапке (свернуть в полоску / спрятать в язычок).</summary>
    protected static void DrawHeaderButton(Painter p, double x, double y, double size, Color accent, bool light, bool hideGlyph)
    {
        p.RoundRect(Painter.Br(Painter.WithAlpha(accent, light ? (byte)18 : (byte)24)),
            Painter.Br(Painter.WithAlpha(accent, light ? (byte)70 : (byte)64)), 1, x, y, size, size, 7);
        double cx = x + size / 2, cy = y + size / 2;
        var stroke = Painter.Stroke(Painter.Br(light ? accent : accent), 1.7);
        if (hideGlyph)
        {
            p.Dc.DrawLine(stroke, new Point(cx - 4.2, cy), new Point(cx + 4.2, cy));
        }
        else
        {
            var chev = new StreamGeometry();
            using (var g = chev.Open())
            {
                g.BeginFigure(new Point(cx - 4, cy + 2), false, false);
                g.LineTo(new Point(cx, cy - 2.2), true, true);
                g.LineTo(new Point(cx + 4, cy + 2), true, true);
            }
            chev.Freeze();
            p.Dc.DrawGeometry(null, stroke, chev);
        }
    }

    /// <summary>Цвет уголка масштабирования в правом нижнем углу.</summary>
    public virtual Color GripColor => Color.FromArgb(165, 160, 178, 200);

    public abstract double Measure(SensorSnapshot s, AppSettings cfg);
    public abstract void Render(DrawingContext dc, double width, double height, SensorSnapshot s, AppSettings cfg, double ppd);
}

/// <summary>Небольшая обёртка над DrawingContext: быстрые примитивы и текст.</summary>
public sealed class Painter
{
    public DrawingContext Dc { get; }
    public double Ppd { get; }

    /// <summary>Для тестов: каждый нарисованный текст и прямоугольник его видимого контура.</summary>
    [ThreadStatic] internal static Action<FormattedText, Rect>? TextDrawn;

    public Painter(DrawingContext dc, double ppd)
    {
        Dc = dc;
        Ppd = ppd;
    }

    public static SolidColorBrush Br(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public static SolidColorBrush Br(byte r, byte g, byte b, byte a = 255) => Br(Color.FromArgb(a, r, g, b));

    public static Color Col(byte r, byte g, byte b, byte a = 255) => Color.FromArgb(a, r, g, b);

    public static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);

    public static Color Mix(Color a, Color b, double t)
    {
        t = Fmt.Clamp01(t);
        return Color.FromArgb(
            (byte)(a.A + (b.A - a.A) * t),
            (byte)(a.R + (b.R - a.R) * t),
            (byte)(a.G + (b.G - a.G) * t),
            (byte)(a.B + (b.B - a.B) * t));
    }

    public static Color TempColor(double temp)
    {
        var green = Col(52, 211, 153);
        var amber = Col(251, 191, 36);
        var red = Col(248, 113, 113);
        if (temp <= 55) return Mix(green, amber, Fmt.Clamp01((temp - 35) / 25.0));
        return Mix(amber, red, Fmt.Clamp01((temp - 60) / 30.0));
    }

    public static Pen Stroke(Brush brush, double thickness)
    {
        var p = new Pen(brush, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        p.Freeze();
        return p;
    }

    public void RoundRect(Brush? fill, Brush? stroke, double thickness, double x, double y, double w, double h, double r)
    {
        if (w <= 0 || h <= 0) return;
        Pen? pen = stroke == null || thickness <= 0 ? null : Stroke(stroke, thickness);
        r = Math.Min(r, Math.Min(w, h) / 2);
        Dc.DrawRoundedRectangle(fill, pen, new Rect(x, y, w, h), r, r);
    }

    public FormattedText MakeText(string text, double size, Brush brush, FontWeight weight, string family,
        double maxWidth = 0, FontStyle? style = null, FontStretch? stretch = null, double lineHeight = 0)
    {
        var tf = new Typeface(new FontFamily(family), style ?? FontStyles.Normal, weight, stretch ?? FontStretches.Normal);
        var ft = new FormattedText(Loc.T(text ?? ""), Loc.Culture, FlowDirection.LeftToRight, tf, size, brush, Ppd);
        if (maxWidth > 0)
        {
            ft.MaxTextWidth = maxWidth;
            ft.MaxLineCount = 1;
            ft.Trimming = TextTrimming.CharacterEllipsis;
        }
        if (lineHeight > 0) ft.LineHeight = lineHeight;
        return ft;
    }

    private void Draw(FormattedText ft, Point at)
    {
        Dc.DrawText(ft, at);
        TextDrawn?.Invoke(ft, ft.BuildGeometry(at).Bounds);
    }

    public double DrawText(string text, double x, double y, double size, Brush brush, FontWeight weight, string family,
        double maxWidth = 0, FontStyle? style = null, FontStretch? stretch = null)
    {
        var ft = MakeText(text, size, brush, weight, family, maxWidth, style, stretch);
        Draw(ft, new Point(x, y));
        return ft.Width;
    }

    public double DrawTextRight(string text, double right, double y, double size, Brush brush, FontWeight weight, string family,
        double maxWidth = 0, FontStyle? style = null)
    {
        if (maxWidth > 0)
        {
            var probe = MakeText(text, size, brush, weight, family, 0, style);
            if (probe.Width > maxWidth)
            {
                var clipped = MakeText(text, size, brush, weight, family, maxWidth, style);
                clipped.TextAlignment = TextAlignment.Right;
                Draw(clipped, new Point(right - maxWidth, y));
                return maxWidth;
            }
            Draw(probe, new Point(right - probe.Width, y));
            return probe.Width;
        }
        var ft = MakeText(text, size, brush, weight, family, 0, style);
        Draw(ft, new Point(right - ft.Width, y));
        return ft.Width;
    }

    public void DrawTextCentered(string text, double cx, double y, double size, Brush brush, FontWeight weight, string family,
        FontStretch? stretch = null)
    {
        var ft = MakeText(text, size, brush, weight, family, 0, null, stretch);
        Draw(ft, new Point(cx - ft.Width / 2, y));
    }

    public void DrawTextCenteredIn(string text, double cx, double cy, double size, Brush brush, FontWeight weight, string family,
        double maxWidth = 0, FontStretch? stretch = null)
    {
        DrawInkCentered(text, cx, cy, size, brush, weight, family, null, stretch, maxWidth);
    }

    /// <summary>
    /// Центрирует именно видимый контур глифов (ink bounds), а не строку FormattedText
    /// с её межстрочными интервалами и боковыми отступами. Так цифры стоят ровно в центре круга.
    /// </summary>
    public double DrawTextInkCentered(string text, double cx, double cy, double size, Brush brush, FontWeight weight, string family,
        FontStyle? style = null, FontStretch? stretch = null, double maxWidth = 0)
    {
        return DrawInkCentered(text, cx, cy, size, brush, weight, family, style, stretch, maxWidth);
    }

    /// <summary>
    /// Небольшая центрированная плашка с контрастной обводкой текста и (если доступна)
    /// иконкой приложения слева. Используется для подписи активного приложения в карточке FPS.
    /// </summary>
    public double DrawCaptionBadge(string? text, double cx, double cy, double size, Color accent, bool light,
        FontWeight weight, string family, ImageSource? icon = null, double maxWidth = 0, double height = 20)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var bright = light ? accent : Mix(accent, Colors.White, 0.58);
        double padX = 9, gap = 5;
        double iconSize = Math.Min(18, height - 2);
        var tf = new Typeface(new FontFamily(family), FontStyles.Normal, weight, FontStretches.Normal);
        Geometry MakeGeometry(string value)
        {
            var formatted = new FormattedText(value, Loc.Culture, FlowDirection.LeftToRight, tf, size, Br(Colors.White), Ppd);
            return formatted.BuildGeometry(new Point(0, 0));
        }
        string label = Loc.T(text.Trim());
        Geometry geo = MakeGeometry(label);
        Rect b = geo.Bounds;
        if (b.IsEmpty || b.Width <= 0 || b.Height <= 0 || double.IsNaN(b.Width) || double.IsNaN(b.Height)) return 0;

        double fixedWidth = 2 * padX + (icon != null ? iconSize + gap : 0);
        double available = maxWidth > 0 ? Math.Max(1, maxWidth - fixedWidth) : double.PositiveInfinity;
        // Длинное имя не мельчает до нечитаемого: обрезаем его многоточием, сохраняя кегль.
        if (b.Width > available && label.Length > 1)
        {
            int keep = label.Length - 1;
            while (keep > 0)
            {
                string candidate = label[..keep].TrimEnd() + "…";
                Geometry trimmed = MakeGeometry(candidate);
                Rect tb = trimmed.Bounds;
                if (!tb.IsEmpty && tb.Width <= available)
                {
                    geo = trimmed;
                    b = tb;
                    break;
                }
                keep--;
            }
        }
        double textWidth = b.Width;
        double pillW = textWidth + fixedWidth;
        if (maxWidth > 0) pillW = Math.Min(pillW, maxWidth);
        double pillX = cx - pillW / 2, pillY = cy - height / 2;

        // Мягкая цветная подложка и яркий контур отделяют имя приложения от фона карточки.
        RoundRect(Br(Color.FromArgb(light ? (byte)28 : (byte)48, accent.R, accent.G, accent.B)),
                  Br(Color.FromArgb(light ? (byte)155 : (byte)215, bright.R, bright.G, bright.B)),
                  light ? 1.0 : 1.1, pillX, pillY, pillW, height, height / 2);

        double left = pillX + padX;
        if (icon != null)
        {
            var ir = new Rect(left, cy - iconSize / 2, iconSize, iconSize);
            Dc.PushClip(new RectangleGeometry(ir, 4, 4));
            Dc.DrawImage(icon, ir);
            Dc.Pop();
            left += iconSize + gap;
        }

        int pushes = 0;
        Dc.PushTransform(new TranslateTransform(left + textWidth / 2, cy));
        pushes++;
        Dc.PushTransform(new TranslateTransform(-(b.Left + b.Width / 2), -(b.Top + b.Height / 2)));
        pushes++;
        // Тёмный/светлый ореол рисуется первым и не съедает яркую заливку глифов.
        var halo = light ? Color.FromArgb(235, 255, 255, 255) : Color.FromArgb(225, 5, 9, 16);
        Dc.DrawGeometry(null, Stroke(Br(halo), 2.1), geo);
        Dc.DrawGeometry(Br(bright), null, geo);
        for (int i = 0; i < pushes; i++) Dc.Pop();
        TextDrawn?.Invoke(MakeText(label, size, Br(bright), weight, family), new Rect(left, cy - b.Height / 2, textWidth, b.Height));
        return pillW;
    }

    private double DrawInkCentered(string text, double cx, double cy, double size, Brush brush, FontWeight weight, string family,
        FontStyle? style, FontStretch? stretch, double maxWidth)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var tf = new Typeface(new FontFamily(family), style ?? FontStyles.Normal, weight, stretch ?? FontStretches.Normal);
        var ft = new FormattedText(Loc.T(text), Loc.Culture, FlowDirection.LeftToRight, tf, size, brush, Ppd);
        Geometry geo = ft.BuildGeometry(new Point(0, 0));
        Rect b = geo.Bounds;
        if (b.IsEmpty || b.Width <= 0 || b.Height <= 0 || double.IsNaN(b.Width) || double.IsNaN(b.Height)) return 0;

        double scale = maxWidth > 0 && b.Width > maxWidth ? maxWidth / b.Width : 1.0;
        int pushes = 0;
        Dc.PushTransform(new TranslateTransform(cx, cy));
        pushes++;
        if (scale < 1.0)
        {
            Dc.PushTransform(new ScaleTransform(scale, scale));
            pushes++;
        }
        Dc.PushTransform(new TranslateTransform(-(b.Left + b.Width / 2), -(b.Top + b.Height / 2)));
        pushes++;
        Dc.DrawGeometry(brush, null, geo);
        for (int i = 0; i < pushes; i++) Dc.Pop();
        TextDrawn?.Invoke(ft, new Rect(cx - b.Width * scale / 2, cy - b.Height * scale / 2, b.Width * scale, b.Height * scale));
        return b.Width * scale;
    }

    public void Sparkline(double[] values, double x, double y, double w, double h, Color accent)
    {
        if (values.Length < 2 || w <= 1 || h <= 1) return;
        int n = values.Length;

        // Лёгкая направляющая линия.
        var guide = Br(Color.FromArgb(22, 255, 255, 255));
        Dc.DrawLine(Stroke(guide, 0.6), new Point(x, y + h / 2), new Point(x + w, y + h / 2));

        var pts = new Point[n];
        for (int i = 0; i < n; i++)
        {
            double v = Fmt.Clamp(values[i], 0, 100) / 100.0;
            pts[i] = new Point(x + w * i / (n - 1), y + h - h * v);
        }

        // Заливка под графиком.
        var area = new StreamGeometry();
        using (var g = area.Open())
        {
            g.BeginFigure(new Point(pts[0].X, y + h), true, true);
            g.PolyLineTo(pts, true, false);
            g.LineTo(new Point(pts[n - 1].X, y + h), true, false);
        }
        area.Freeze();
        var fill = new LinearGradientBrush(Color.FromArgb(95, accent.R, accent.G, accent.B), Color.FromArgb(0, accent.R, accent.G, accent.B), 90);
        fill.Freeze();
        Dc.DrawGeometry(fill, null, area);

        var line = new StreamGeometry();
        using (var g = line.Open())
        {
            g.BeginFigure(pts[0], false, false);
            g.PolyLineTo(pts, true, true);
        }
        line.Freeze();
        Dc.DrawGeometry(null, Stroke(Br(accent), 1.7), line);

        // Точка на конце графика.
        Dc.DrawEllipse(Br(accent), null, pts[n - 1], 2.1, 2.1);
    }

    public void SetClipRounded(double x, double y, double w, double h, double r)
    {
        Dc.PushClip(new RectangleGeometry(new Rect(x, y, w, h), r, r));
    }

    public void ClearClip() => Dc.Pop();
}

public sealed class ThemeSpec
{
    public string Id = "", Name = "", Description = "";
    public bool Light;
    public bool UppercaseLabels;
    public bool AccentStripe;
    public bool Shadow;
    public bool Glow;
    public bool Mono;
    public Color BgTop, BgBottom, Border, Card, CardBorder, Accent, Accent2, Text, Muted, Dim, Good, Warn, Bad, Chip;
    public double Radius = 18, CardRadius = 14;
    public string BodyFont = "Segoe UI", NumFont = "Bahnschrift";
    public FontWeight NumWeight = FontWeights.SemiBold;
    public FontWeight LabelWeight = FontWeights.SemiBold;
    public string HeaderTitle = "PulseEye", HeaderSubtitle = "СИСТЕМНЫЙ ПУЛЬС";
    public double Pad = 14, Gap = 8, CardPad = 12;
    public double ShadowMargin = 0;
}

/// <summary>Карточная тема: одна и та же структура, три разных характера (Graphite / Neon / Paper).</summary>
public sealed class CardTheme : WidgetTheme
{
    private readonly ThemeSpec _sp;
    private const double LogicalWidth = 344;
    private const double HeaderHeight = 36;
    private const double TopPad = 12;
    private const double BottomPad = 12;
    private const double CardTopPad = 10;
    private const double BadgeHeight = 18;
    private const double ContentWidth = LogicalWidth - 28;
    private const double InnerWidth = ContentWidth - 24;

    public CardTheme(ThemeSpec spec) { _sp = spec; }

    /// <summary>Палитра темы — её использует адаптивный рендерер нового поколения.</summary>
    public ThemeSpec Spec => _sp;

    public override string Id => _sp.Id;
    public override string Name => _sp.Name;
    public override string Description => _sp.Description;
    public override double Width => LogicalWidth + 2 * _sp.ShadowMargin;
    public override Color PreviewTop => _sp.BgTop;
    public override Color PreviewBottom => _sp.BgBottom;
    public override double PreviewCornerRadius => _sp.Radius;
    public override Color PreviewAccent => _sp.Accent;
    public override Color GripColor => _sp.Light ? Color.FromArgb(175, 100, 116, 139) : Color.FromArgb(165, 203, 213, 225);
    private Rect? _toggleRect;
    private Rect? _hideRect;

    private enum CardKind { Gpu, Cpu, Ram, Fps, Storage, Board }

    private sealed record CardPlan(CardKind Kind, double Height, int Priority);

    private static bool On(AppSettings cfg, MetricKind k) => cfg.IsEnabled(k);

    private List<CardPlan> BuildPlans(SensorSnapshot s, AppSettings cfg)
    {
        int PriorityFor(params MetricKind[] kinds)
        {
            int best = int.MaxValue;
            foreach (var k in kinds)
            {
                if (!cfg.IsEnabled(k)) continue;
                if (cfg.MetricOrderIndex.TryGetValue(k.ToString(), out int idx)) best = Math.Min(best, idx);
            }
            return best;
        }

        var plans = new List<CardPlan>();

        bool gLoad = On(cfg, MetricKind.GpuLoad), gTemp = On(cfg, MetricKind.GpuTemp), gMem = On(cfg, MetricKind.GpuMemory), gPow = On(cfg, MetricKind.GpuPower);
        if (gLoad || gTemp || gMem || gPow)
        {
            bool main = gLoad || gTemp;
            double h = CardTopPad + BadgeHeight + (main ? 4 + 42 : 0) + ((gMem || gPow) ? (main ? 6 : 4) + 17 : 0) + CardTopPad;
            plans.Add(new CardPlan(CardKind.Gpu, h, PriorityFor(MetricKind.GpuLoad, MetricKind.GpuTemp, MetricKind.GpuMemory, MetricKind.GpuPower)));
        }

        bool cLoad = On(cfg, MetricKind.CpuLoad), cTemp = On(cfg, MetricKind.CpuTemp), cCores = On(cfg, MetricKind.CpuCores);
        if (cLoad || cTemp || cCores)
        {
            bool main = cLoad || cTemp;
            double h = CardTopPad + BadgeHeight + (main ? 4 + 42 : 0) + (cCores ? (main ? 6 : 4) + 42 : 0) + CardTopPad;
            plans.Add(new CardPlan(CardKind.Cpu, h, PriorityFor(MetricKind.CpuLoad, MetricKind.CpuTemp, MetricKind.CpuCores)));
        }

        bool rUse = On(cfg, MetricKind.RamUsage), rSpeed = On(cfg, MetricKind.RamSpeed);
        if (rUse || rSpeed)
        {
            double h = CardTopPad + BadgeHeight + (rUse ? 4 + 26 + 6 + 6 : 0) + (rSpeed ? (rUse ? 6 + 16 : 4 + 28) : 0) + CardTopPad;
            plans.Add(new CardPlan(CardKind.Ram, h, PriorityFor(MetricKind.RamUsage, MetricKind.RamSpeed)));
        }

        if (On(cfg, MetricKind.Fps))
        {
            // Нижняя строка — центрированная плашка с иконкой и именем активного приложения.
            plans.Add(new CardPlan(CardKind.Fps, CardTopPad + BadgeHeight + 4 + 28 + 4 + 20 + 8, PriorityFor(MetricKind.Fps)));
        }

        bool sTemp = On(cfg, MetricKind.SsdTemp), sLoad = On(cfg, MetricKind.SsdLoad);
        if (sTemp || sLoad)
        {
            int visibleDisks = s.Disks.Count(d => cfg.IsDiskVisible(d.Index));
            if (visibleDisks > 0)
                plans.Add(new CardPlan(CardKind.Storage, CardTopPad + BadgeHeight + 4 + visibleDisks * 21 + CardTopPad, PriorityFor(MetricKind.SsdTemp, MetricKind.SsdLoad)));
        }

        if (On(cfg, MetricKind.MoboTemp))
        {
            plans.Add(new CardPlan(CardKind.Board, CardTopPad + BadgeHeight + 4 + 24 + CardTopPad, PriorityFor(MetricKind.MoboTemp)));
        }

        return plans.OrderBy(p => p.Priority).ThenBy(p => (int)p.Kind).ToList();
    }

    public override double Measure(SensorSnapshot s, AppSettings cfg)
    {
        if (cfg.Compact) return CompactHeight;
        var plans = BuildPlans(s, cfg);
        double h = TopPad + HeaderHeight;
        if (plans.Count > 0)
        {
            h += _sp.Gap;
            foreach (var p in plans) h += p.Height;
            h += (plans.Count - 1) * _sp.Gap;
        }
        h += BottomPad;
        return h + 2 * _sp.ShadowMargin;
    }

    private string Lab(string text) => _sp.UppercaseLabels ? text.ToUpper(Loc.Culture) : text;

    public override void Render(DrawingContext dc, double width, double height, SensorSnapshot s, AppSettings cfg, double ppd)
    {
        if (cfg.Compact)
        {
            CompactRenderer.Render(dc, width, height, s, cfg, ppd, new CompactPalette(
                _sp.BgTop, _sp.BgBottom, _sp.Border, _sp.Text, _sp.Muted, _sp.Dim,
                _sp.Accent, _sp.Accent2, _sp.Accent, _sp.Accent2, _sp.Good,
                HeaderSubtitleWithHint(_sp.HeaderSubtitle, cfg), _sp.Mono ? "Consolas" : _sp.NumFont));
            return;
        }
        var p = new Painter(dc, ppd);
        var plans = BuildPlans(s, cfg);
        double m = _sp.ShadowMargin;
        dc.PushTransform(new TranslateTransform(m, m));
        double h = height - 2 * m;

        DrawBackground(p, cfg, h);
        double y = TopPad;
        DrawHeader(p, s, cfg, y);
        y += HeaderHeight;
        if (plans.Count > 0) y += _sp.Gap;
        foreach (var plan in plans)
        {
            DrawCardBackground(p, y, plan.Height);
            switch (plan.Kind)
            {
                case CardKind.Gpu: DrawGpu(p, s, cfg, y); break;
                case CardKind.Cpu: DrawCpu(p, s, cfg, y); break;
                case CardKind.Ram: DrawRam(p, s, cfg, y); break;
                case CardKind.Fps: DrawFps(p, s, y); break;
                case CardKind.Storage: DrawStorage(p, s, cfg, y); break;
                case CardKind.Board: DrawBoard(p, s, y); break;
            }
            y += plan.Height + _sp.Gap;
        }
        dc.Pop();
    }

    public override Rect? ToggleButtonBounds(SensorSnapshot s, AppSettings cfg, double ppd)
        => cfg.Compact ? CompactRenderer.ToggleRect : _toggleRect;
    public override Rect? HideButtonBounds(SensorSnapshot s, AppSettings cfg, double ppd)
        => cfg.Compact ? (cfg.HideTongueEnabled ? CompactRenderer.HideRect : null) : (cfg.HideTongueEnabled ? _hideRect : null);

    private void DrawBackground(Painter p, AppSettings cfg, double h)
    {
        var dc = p.Dc;
        if (_sp.Shadow)
        {
            for (int i = 5; i >= 1; i--)
            {
                double grow = i * 1.4;
                byte a = (byte)(3 + (6 - i) * 2.4);
                p.RoundRect(Painter.Br(Color.FromArgb(a, 20, 16, 8)), null, 0, -grow, -grow + i * 1.1, LogicalWidth + 2 * grow, h + 2 * grow, _sp.Radius + grow);
            }
        }

        byte alpha = (byte)Math.Round(255 * Fmt.Clamp(cfg.BackgroundOpacity, 0.35, 1.0));
        var top = Painter.WithAlpha(_sp.BgTop, alpha);
        var bottom = Painter.WithAlpha(_sp.BgBottom, alpha);
        var grad = new LinearGradientBrush(top, bottom, 90);
        grad.Freeze();
        p.RoundRect(grad, null, 0, 0, 0, LogicalWidth, h, _sp.Radius);

        // Мягкие цветные пятна и лёгкие штрихи внутри фона.
        p.SetClipRounded(0, 0, LogicalWidth, h, _sp.Radius);
        if (_sp.Glow)
        {
            DrawGlow(p, 262, 6, 190, 150, _sp.Accent, 48);
            DrawGlow(p, 40, 120, 210, 170, _sp.Accent2, 30);
            if (_sp.Id == "neon")
            {
                // Едва заметные горизонтальные линии «развёртки».
                var scan = Painter.Br(Color.FromArgb(9, 255, 255, 255));
                for (double yy = 2; yy < h; yy += 4)
                    p.Dc.DrawLine(new Pen(scan, 0.6), new Point(0, yy), new Point(LogicalWidth, yy));
            }
        }
        p.ClearClip();
        p.RoundRect(null, Painter.Br(_sp.Border), 1, 0.5, 0.5, LogicalWidth - 1, h - 1, _sp.Radius);
        if (_sp.Id == "neon")
        {
            // Неоновая кромка сверху.
            var g2 = new LinearGradientBrush(Painter.WithAlpha(_sp.Accent, 200), Painter.WithAlpha(_sp.Accent2, 0), 0);
            g2.Freeze();
            p.Dc.DrawLine(new Pen(g2, 1.4), new Point(16, 0.7), new Point(LogicalWidth - 16, 0.7));
        }
    }

    private static void DrawGlow(Painter p, double cx, double cy, double rx, double ry, Color c, byte a)
    {
        var rg = new RadialGradientBrush(Color.FromArgb(a, c.R, c.G, c.B), Color.FromArgb(0, c.R, c.G, c.B));
        rg.Freeze();
        p.Dc.DrawEllipse(rg, null, new Point(cx, cy), rx, ry);
    }

    private void DrawHeader(Painter p, SensorSnapshot s, AppSettings cfg, double y)
    {
        double x = _sp.Pad;
        // Логотип: градиентный квадрат с линией пульса.
        var lg = new LinearGradientBrush(_sp.Accent, _sp.Accent2, 45);
        lg.Freeze();
        p.RoundRect(lg, null, 0, x, y + 3, 28, 28, _sp.Mono ? 6 : 9);
        var pulsePen = new Pen(_sp.Light ? Painter.Br(255, 255, 255) : Painter.Br(255, 255, 255), 2.1)
        { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        pulsePen.Freeze();
        var pts = new[]
        {
            new Point(x + 6, y + 18), new Point(x + 10.5, y + 18), new Point(x + 13, y + 11.5),
            new Point(x + 16.5, y + 23.5), new Point(x + 19.5, y + 8.5), new Point(x + 22, y + 18), new Point(x + 25.5, y + 18),
        };
        p.Dc.DrawGeometry(null, pulsePen, Polyline(pts));

        double tx = x + 36;
        double right = LogicalWidth - _sp.Pad;
        var titleBrush = Painter.Br(_sp.Text);
        var mutedBrush = Painter.Br(_sp.Muted);
        double titleW = p.DrawText(_sp.HeaderTitle, tx, y + 1, 15.5, titleBrush, FontWeights.Bold, _sp.BodyFont);
        p.DrawText(HeaderSubtitleWithHint(_sp.HeaderSubtitle, cfg), tx + 0.5, y + 21, 7.8, Painter.Br(Painter.WithAlpha(_sp.Muted, 205)), FontWeights.SemiBold, _sp.BodyFont, right - tx - 4);

        // Справа: две компактные кнопки, а время — слева от них на верхней строке, чтобы не перекрывать кнопки.
        double bs = 22, gap = 6, by = y + 0.5;
        double leftButtonX = right - bs - (cfg.HideTongueEnabled ? bs + gap : 0);
        p.DrawTextRight(s.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture), leftButtonX - 8, y + 6.4, 9.2, Painter.Br(_sp.Muted), FontWeights.Normal, _sp.Mono ? "Consolas" : "Bahnschrift");
        double bx = right - bs;
        _hideRect = null;
        if (cfg.HideTongueEnabled)
        {
            _hideRect = new Rect(_sp.ShadowMargin + bx, _sp.ShadowMargin + by, bs, bs);
            DrawHeaderButton(p, bx, by, bs, _sp.Accent2, _sp.Light, hideGlyph: true);
            bx -= bs + gap;
        }
        _toggleRect = new Rect(_sp.ShadowMargin + bx, _sp.ShadowMargin + by, bs, bs);
        DrawHeaderButton(p, bx, by, bs, _sp.Accent2, _sp.Light, hideGlyph: false);
    }

    private static StreamGeometry Polyline(IReadOnlyList<Point> pts)
    {
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            g.BeginFigure(pts[0], false, false);
            g.PolyLineTo(pts.Skip(1).ToList(), true, true);
        }
        geo.Freeze();
        return geo;
    }

    private void DrawCardBackground(Painter p, double y, double h)
    {
        double x = _sp.Pad, w = ContentWidth;
        p.RoundRect(Painter.Br(_sp.Card), Painter.Br(_sp.CardBorder), 1, x, y, w, h, _sp.CardRadius);
        if (_sp.AccentStripe)
        {
            var g = new LinearGradientBrush(_sp.Accent, _sp.Accent2, 90);
            g.Freeze();
            p.RoundRect(g, null, 0, x + 0.5, y + 11, 2.2, h - 22, 1.1);
        }
    }

    private void DrawBadge(Painter p, double x, double y, string text, Color color)
    {
        var ft = p.MakeText(text, 8.2, Painter.Br(_sp.Light ? Color.FromArgb(255, color.R, color.G, color.B) : color), FontWeights.Bold, _sp.BodyFont);
        double w = Math.Round(ft.Width) + 12;
        if (_sp.AccentStripe)
        {
            // Neon: контурный бейдж.
            p.RoundRect(Painter.Br(Color.FromArgb(22, color.R, color.G, color.B)), Painter.Br(Color.FromArgb(150, color.R, color.G, color.B)), 1, x, y, w, BadgeHeight, 4);
        }
        else
        {
            p.RoundRect(Painter.Br(Color.FromArgb(_sp.Light ? (byte)26 : (byte)36, color.R, color.G, color.B)), null, 0, x, y, w, BadgeHeight, _sp.Light ? 9 : 6);
        }
        p.Dc.DrawText(ft, new Point(x + 6, y + 3.2));
    }

    private double DrawCardHeader(Painter p, double y, string badge, string title, Color? badgeColor = null)
    {
        double ix = _sp.Pad + _sp.CardPad;
        var bcol = badgeColor ?? _sp.Accent;
        var ft = p.MakeText(badge, 8.2, Painter.Br(bcol), FontWeights.Bold, _sp.BodyFont);
        double bw = Math.Round(ft.Width) + 12;
        DrawBadge(p, ix, y + CardTopPad, badge, bcol);
        p.DrawText(title, ix + bw + 8, y + CardTopPad + 2.2, 10.3, Painter.Br(Painter.WithAlpha(_sp.Text, 205)), _sp.Id == "neon" ? FontWeights.Bold : FontWeights.SemiBold, _sp.BodyFont,
            InnerWidth - bw - 8);
        return y + CardTopPad + BadgeHeight;
    }

    private void DrawGpu(Painter p, SensorSnapshot s, AppSettings cfg, double y)
    {
        bool load = On(cfg, MetricKind.GpuLoad), temp = On(cfg, MetricKind.GpuTemp), mem = On(cfg, MetricKind.GpuMemory), pow = On(cfg, MetricKind.GpuPower);
        double ix = _sp.Pad + _sp.CardPad, right = ix + InnerWidth;
        double cy = DrawCardHeader(p, y, "GPU", s.GpuTitle);
        bool ok = s.GpuOk;
        var text = Painter.Br(_sp.Text);
        var muted = Painter.Br(_sp.Muted);
        var dim = Painter.Br(_sp.Dim);
        string numFamily = _sp.NumFont;
        var numWeight = _sp.NumWeight;

        if (load || temp)
        {
            cy += 4;
            double top = cy;
            if (load && temp)
            {
                string val = ok ? $"{Fmt.N(s.GpuLoad)}%" : "—";
                p.DrawText(val, ix, top - 3, 27, ok ? text : dim, numWeight, numFamily);
                p.Sparkline(s.GpuHistory, ix + 88, top + 6, InnerWidth - 88 - 82, 32, _sp.Accent);
                p.DrawTextRight(Lab("Температура"), right, top + 1, 8.4, muted, FontWeights.Medium, _sp.BodyFont);
                string tv = ok ? $"{Fmt.N(s.GpuTemp)}°C" : "—";
                p.DrawTextRight(tv, right, top + 12, 19.5, ok ? Painter.Br(Painter.TempColor(s.GpuTemp)) : dim, numWeight, numFamily);
            }
            else if (load)
            {
                p.DrawText(ok ? $"{Fmt.N(s.GpuLoad)}%" : "—", ix, top - 3, 27, ok ? text : dim, numWeight, numFamily);
                p.Sparkline(s.GpuHistory, ix + 96, top + 6, InnerWidth - 96, 32, _sp.Accent);
            }
            else
            {
                string tv = ok ? $"{Fmt.N(s.GpuTemp)}°C" : "—";
                var tc = ok ? Painter.TempColor(s.GpuTemp) : _sp.Dim;
                p.DrawText(tv, ix, top - 3, 27, Painter.Br(tc), numWeight, numFamily);
                double bx = ix + 100, by = top + 17, bw = InnerWidth - 100;
                p.RoundRect(Painter.Br(Painter.WithAlpha(_sp.Text, _sp.Light ? (byte)22 : (byte)28)), null, 0, bx, by, bw, 6, 3);
                double frac = ok ? Fmt.Clamp01((s.GpuTemp - 30) / 70.0) : 0;
                if (frac > 0.005) p.RoundRect(Painter.Br(tc), null, 0, bx, by, Math.Max(6, bw * frac), 6, 3);
            }
            cy += 42;
        }

        if (mem || pow)
        {
            cy += (load || temp) ? 6 : 4;
            double x = ix;
            if (mem)
            {
                string t = ok && s.GpuMemTotalMb > 0 ? "VRAM " + Loc.Format("{0} / {1} ГБ", Fmt.N(s.GpuMemUsedMb / 1024.0, "0.0"), Fmt.N(s.GpuMemTotalMb / 1024.0, "0.0")) : "VRAM —";
                x += DrawChip(p, x, cy, t);
            }
            if (pow)
            {
                string t = Loc.Format("{0} Вт", ok ? Fmt.N(s.GpuPowerW) : "—");
                DrawChip(p, x, cy, t);
            }
        }
    }

    private double DrawChip(Painter p, double x, double y, string text)
    {
        var ft = p.MakeText(text, 8.8, Painter.Br(Painter.WithAlpha(_sp.Text, 215)), FontWeights.Medium, _sp.BodyFont);
        double w = ft.Width + 14;
        p.RoundRect(Painter.Br(_sp.Chip), null, 0, x, y, w, 17, 8.5);
        p.Dc.DrawText(ft, new Point(x + 7, y + 3));
        return w + 6;
    }

    private void DrawCpu(Painter p, SensorSnapshot s, AppSettings cfg, double y)
    {
        bool load = On(cfg, MetricKind.CpuLoad), temp = On(cfg, MetricKind.CpuTemp), cores = On(cfg, MetricKind.CpuCores);
        double ix = _sp.Pad + _sp.CardPad;
        double cy = DrawCardHeader(p, y, "CPU", s.CpuName);
        double right = ix + InnerWidth;
        var text = Painter.Br(_sp.Text);
        var muted = Painter.Br(_sp.Muted);
        var dim = Painter.Br(_sp.Dim);
        bool tempOk = s.CpuTempC.HasValue;
        double tempValue = s.CpuTempC ?? 0;
        if (load || temp)
        {
            cy += 4;
            double top = cy;
            if (load && temp)
            {
                p.DrawText($"{Fmt.N(s.CpuLoad)}%", ix, top - 3, 27, text, _sp.NumWeight, _sp.NumFont);
                p.Sparkline(s.CpuHistory, ix + 88, top + 6, InnerWidth - 88 - 78, 32, _sp.Accent);
                p.DrawTextRight(Lab("Температура"), right, top + 1, 8.4, muted, FontWeights.Medium, _sp.BodyFont);
                p.DrawTextRight(tempOk ? $"{Fmt.N(tempValue)}°C" : "—", right, top + 12, 19.5,
                    tempOk ? Painter.Br(Painter.TempColor(tempValue)) : dim, _sp.NumWeight, _sp.NumFont);
            }
            else if (load)
            {
                p.DrawText($"{Fmt.N(s.CpuLoad)}%", ix, top - 3, 27, text, _sp.NumWeight, _sp.NumFont);
                p.Sparkline(s.CpuHistory, ix + 100, top + 6, InnerWidth - 100, 32, _sp.Accent);
            }
            else
            {
                p.DrawText(tempOk ? $"{Fmt.N(tempValue)}°C" : "—", ix, top - 3, 27,
                    tempOk ? Painter.Br(Painter.TempColor(tempValue)) : dim, _sp.NumWeight, _sp.NumFont);
                double bx = ix + 100, by = top + 17, bw = InnerWidth - 100;
                p.RoundRect(Painter.Br(Painter.WithAlpha(_sp.Text, _sp.Light ? (byte)22 : (byte)28)), null, 0, bx, by, bw, 6, 3);
                double frac = tempOk ? Fmt.Clamp01((tempValue - 30) / 70.0) : 0;
                if (frac > 0.005) p.RoundRect(Painter.Br(Painter.TempColor(tempValue)), null, 0, bx, by, Math.Max(6, bw * frac), 6, 3);
            }
            cy += 42;
        }
        if (cores)
        {
            cy += (load || temp) ? 6 : 4;
            DrawCoreBars(p, s, ix, cy);
            cy += 42;
        }
    }

    private void DrawCoreBars(Painter p, SensorSnapshot s, double x, double top)
    {
        int n = s.CpuCores.Length;
        if (n == 0) n = 16;
        const int cols = 8;
        int rows = (n + cols - 1) / cols;
        double cellW = InnerWidth / cols;
        double barW = cellW - 7;
        double rowH = rows > 0 ? 42.0 / rows : 21;
        var track = Painter.Br(Painter.WithAlpha(_sp.Text, _sp.Light ? (byte)18 : (byte)26));
        var accent = Painter.Br(_sp.Accent);
        var num = Painter.Br(_sp.Muted);
        for (int i = 0; i < n; i++)
        {
            int row = i / cols, col = i % cols;
            double bx = x + col * cellW, by = top + row * rowH;
            double v = i < s.CpuCores.Length ? Fmt.Clamp(s.CpuCores[i], 0, 100) : 0;
            p.RoundRect(track, null, 0, bx, by, barW, 5, 2.5);
            if (v > 0.5)
            {
                double fw = Math.Max(2.2, barW * v / 100.0);
                var barColor = v >= 90 ? _sp.Warn : _sp.Accent;
                p.RoundRect(Painter.Br(barColor), null, 0, bx, by, fw, 5, 2.5);
            }
            p.DrawText(Fmt.N(v), bx, by + 7, 8.0, num, FontWeights.Medium, _sp.BodyFont);
        }
    }

    private void DrawRam(Painter p, SensorSnapshot s, AppSettings cfg, double y)
    {
        bool usage = On(cfg, MetricKind.RamUsage), speed = On(cfg, MetricKind.RamSpeed);
        double ix = _sp.Pad + _sp.CardPad, right = ix + InnerWidth;
        double cy = DrawCardHeader(p, y, "RAM", Lab("Оперативная память"));
        var text = Painter.Br(_sp.Text);
        var muted = Painter.Br(_sp.Muted);
        if (usage)
        {
            cy += 4;
            double top = cy;
            p.DrawText($"{Fmt.N(s.RamLoadPercent)}%", ix, top - 2, 26, text, _sp.NumWeight, _sp.NumFont);
            p.DrawTextRight(Loc.Format("{0} / {1} ГБ", Fmt.N(s.RamUsedGb, "0.0"), Fmt.N(s.RamTotalGb, "0.0")), right, top + 9, 10.5, muted, FontWeights.SemiBold, _sp.BodyFont);
            cy += 26 + 6;
            p.RoundRect(Painter.Br(Painter.WithAlpha(_sp.Text, _sp.Light ? (byte)18 : (byte)28)), null, 0, ix, cy, InnerWidth, 6, 3);
            double fw = Math.Max(6, InnerWidth * Fmt.Clamp(s.RamLoadPercent, 0, 100) / 100.0);
            var g = new LinearGradientBrush(_sp.Accent, _sp.Accent2, 0);
            g.Freeze();
            p.RoundRect(g, null, 0, ix, cy, fw, 6, 3);
            cy += 6;
        }
        if (speed)
        {
            cy += usage ? 6 : 4;
            if (usage)
            {
                p.DrawText(Lab("Скорость памяти"), ix, cy + 2, 8.8, muted, FontWeights.Medium, _sp.BodyFont);
                p.DrawTextRight($"{s.RamSpeedText} · {s.RamConfigText}".TrimEnd(' ', '·'), right, cy + 1, 9.2, Painter.Br(Painter.WithAlpha(_sp.Text, 225)), FontWeights.SemiBold, _sp.BodyFont);
                cy += 16;
            }
            else
            {
                p.DrawText(s.RamSpeedText, ix, cy - 4, 24, text, _sp.NumWeight, _sp.NumFont);
                p.DrawTextRight(s.RamConfigText, right, cy + 8, 9.2, muted, FontWeights.Medium, _sp.BodyFont);
                cy += 28;
            }
        }
    }

    private void DrawFps(Painter p, SensorSnapshot s, double y)
    {
        double ix = _sp.Pad + _sp.CardPad, right = ix + InnerWidth;
        double cy = DrawCardHeader(p, y, "FPS", Lab("FPS в игре"), _sp.Accent2);
        cy += 4;
        if (s.FpsOk)
        {
            p.DrawText($"{Fmt.N(s.Fps)} FPS", ix, cy - 2, 24, Painter.Br(_sp.Text), _sp.NumWeight, _sp.NumFont);
            string app = string.IsNullOrWhiteSpace(s.FpsLabel) ? "Активное приложение" : s.FpsLabel;
            p.DrawCaptionBadge(app, ix + InnerWidth / 2, cy + 28 + 4 + 10, 10.8, _sp.Accent2, _sp.Light,
                FontWeights.Bold, _sp.BodyFont, s.FpsAppIcon, InnerWidth, 20);
        }
        else
        {
            p.DrawText("—", ix, cy - 2, 24, Painter.Br(_sp.Dim), _sp.NumWeight, _sp.NumFont);
            p.DrawCaptionBadge(string.IsNullOrWhiteSpace(s.FpsStatus) ? "нет данных" : s.FpsStatus,
                ix + InnerWidth / 2, cy + 28 + 4 + 10, 10.4, _sp.Dim, _sp.Light,
                FontWeights.SemiBold, _sp.BodyFont, null, InnerWidth, 20);
        }
    }

    private void DrawStorage(Painter p, SensorSnapshot s, AppSettings cfg, double y)
    {
        bool temp = On(cfg, MetricKind.SsdTemp), load = On(cfg, MetricKind.SsdLoad);
        double ix = _sp.Pad + _sp.CardPad, right = ix + InnerWidth;
        double cy = DrawCardHeader(p, y, "SSD", Lab("Накопители"));
        cy += 4;
        var disks = s.Disks.Where(d => cfg.IsDiskVisible(d.Index)).ToList();
        if (disks.Count == 0)
        {
            p.DrawText("Накопители не найдены", ix, cy + 3, 10, Painter.Br(_sp.Muted), FontWeights.Normal, _sp.BodyFont);
            return;
        }
        var letterColors = new[] { _sp.Accent, _sp.Accent2, _sp.Good, _sp.Warn };
        for (int i = 0; i < disks.Count; i++)
        {
            var d = disks[i];
            double top = cy + i * 21;
            var lc = letterColors[i % letterColors.Length];
            p.RoundRect(Painter.Br(lc), null, 0, ix, top + 1, 18, 18, 5);
            p.DrawTextCenteredIn(d.Letter, ix + 9, top + 10, 9.2, Painter.Br(Color.FromArgb(255, 255, 255, 255)), FontWeights.Bold, _sp.BodyFont);
            double modelX = ix + 25;
            double modelRight = right;
            double tempLeft = right;
            if (temp)
            {
                string tt = d.TempC.HasValue ? $"{Fmt.N(d.TempC.Value)}°C" : "н/д";
                var tb = d.TempC.HasValue ? Painter.Br(Painter.TempColor(d.TempC.Value)) : Painter.Br(_sp.Dim);
                p.DrawTextRight(tt, right, top + 4, 9.6, tb, FontWeights.SemiBold, _sp.NumFont);
                tempLeft = right - 48;
                modelRight = tempLeft - 6;
            }
            if (load)
            {
                double rightEdge = tempLeft - 8;
                p.DrawTextRight(d.ActivityPercent.HasValue ? $"{Fmt.N(d.ActivityPercent.Value)}%" : "—", rightEdge, top + 4, 9.4,
                    Painter.Br(Painter.WithAlpha(_sp.Text, 230)), FontWeights.SemiBold, _sp.NumFont);
                double barW = 52, barX = rightEdge - 31 - 6 - barW, barY = top + 8;
                p.RoundRect(Painter.Br(Painter.WithAlpha(_sp.Text, _sp.Light ? (byte)18 : (byte)26)), null, 0, barX, barY, barW, 5, 2.5);
                if (d.ActivityPercent.HasValue && d.ActivityPercent.Value > 0.3)
                {
                    double fw = Math.Max(2.2, barW * Fmt.Clamp(d.ActivityPercent.Value, 0, 100) / 100.0);
                    p.RoundRect(Painter.Br(lc), null, 0, barX, barY, fw, 5, 2.5);
                }
                modelRight = barX - 8;
            }
            p.DrawText(d.ShortModel, modelX, top + 4, 9.4, Painter.Br(Painter.WithAlpha(_sp.Text, 215)), FontWeights.Medium, _sp.BodyFont, Math.Max(30, modelRight - modelX));
        }
    }

    private void DrawBoard(Painter p, SensorSnapshot s, double y)
    {
        double ix = _sp.Pad + _sp.CardPad, right = ix + InnerWidth;
        double cy = DrawCardHeader(p, y, "MB", Lab("Материнская плата"));
        cy += 4;
        if (s.BoardTempC.HasValue)
        {
            p.DrawText($"{Fmt.N(s.BoardTempC.Value, "0.0")}°C", ix, cy - 2, 23, Painter.Br(Painter.TempColor(s.BoardTempC.Value)), _sp.NumWeight, _sp.NumFont);
            p.DrawTextRight(s.BoardStatus, right, cy + 6, 9.2, Painter.Br(_sp.Muted), FontWeights.Medium, _sp.BodyFont, 180);
        }
        else
        {
            p.DrawText("н/д", ix, cy, 20, Painter.Br(_sp.Dim), FontWeights.SemiBold, _sp.BodyFont);
            p.DrawTextRight(s.BoardStatus, right, cy + 7, 9.2, Painter.Br(_sp.Dim), FontWeights.Medium, _sp.BodyFont, 190);
        }
    }
}
