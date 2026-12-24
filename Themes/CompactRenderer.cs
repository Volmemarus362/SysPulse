using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using FontWeights = System.Windows.FontWeights;

namespace SysPulse.Themes;

/// <summary>Цвета и шрифт компактной полоски — берутся из активного дизайна формата.</summary>
public sealed record CompactPalette(
    Color BgTop, Color BgBottom, Color Border, Color Text, Color Muted, Color Dim,
    Color Accent, Color Accent2, Color Gpu, Color Cpu, Color Fps,
    string Subtitle, string NumFont = "Bahnschrift");

/// <summary>
/// Компактная полоска: название, FPS / загрузка GPU / загрузка CPU и по желанию температуры.
/// Ширина и высота переменные: полоску можно свободно растягивать за края окна.
/// </summary>
public static class CompactRenderer
{
    /// <summary>Минимум полоски: температурные слоты теперь обязательны, поэтому прежний «узкий» порог не используется.</summary>
    public const double MinWidth = 340;
    public const double MinHeight = 40;
    private const double LogoZone = 176;

    public static double WidthFor(AppSettings cfg) => 380;

    /// <summary>Актуальные координаты кнопок последнего кадра (в логических пикселях темы).</summary>
    public static Rect ToggleRect { get; private set; } = new(WidgetTheme.CompactWidth - 68, 17, 24, 24);
    public static Rect HideRect { get; private set; } = Rect.Empty;

    public static void Render(DrawingContext dc, double width, double height, SensorSnapshot s, AppSettings cfg, double ppd, CompactPalette pal)
    {
        var p = new Painter(dc, ppd);
        double w = Math.Max(WidthFor(cfg), width);
        double h = Math.Max(MinHeight, height);
        double dy = (h - WidgetTheme.CompactHeight) / 2.0;
        byte alpha = (byte)Math.Round(255 * Fmt.Clamp(cfg.BackgroundOpacity, 0.35, 1.0));

        var bg = new LinearGradientBrush(Painter.WithAlpha(pal.BgTop, alpha), Painter.WithAlpha(pal.BgBottom, alpha), 85);
        bg.Freeze();
        p.RoundRect(bg, null, 0, 0, 0, w, h, Math.Min(18, h / 2));
        p.SetClipRounded(0, 0, w, h, Math.Min(18, h / 2));
        var glow = new RadialGradientBrush(Painter.WithAlpha(pal.Accent, 38), Painter.WithAlpha(pal.Accent, 0));
        glow.Freeze();
        p.Dc.DrawEllipse(glow, null, new Point(150, h / 2), 190, 74);
        var glow2 = new RadialGradientBrush(Painter.WithAlpha(pal.Accent2, 34), Painter.WithAlpha(pal.Accent2, 0));
        glow2.Freeze();
        p.Dc.DrawEllipse(glow2, null, new Point(w - 40, -8), 160, 70);
        p.ClearClip();
        p.RoundRect(null, Painter.Br(pal.Border), 1, 0.5, 0.5, w - 1, h - 1, Math.Max(1, Math.Min(17.5, h / 2 - 0.5)));

        bool hideEnabled = cfg.HideTongueEnabled;
        double toggleX = hideEnabled ? w - 68 : w - 38;
        ToggleRect = new Rect(toggleX, dy + 17, 24, 24);
        HideRect = hideEnabled ? new Rect(w - 38, dy + 17, 24, 24) : Rect.Empty;

        // Весь контент центрируется по высоте, если полоску растянули выше стандартных 60 px.
        dc.PushTransform(new TranslateTransform(0, dy));

        var valueBrush = Painter.Br(pal.Text);
        var dimBrush = Painter.Br(pal.Dim);
        var mutedBrush = Painter.Br(Painter.WithAlpha(pal.Muted, 215));

        // Сначала отдаём место показателям. Брендинг — первое, что исчезает при сужении полоски.
        // Температуры ЦП и ГП в компактной полоске не отключаются: место под них выделяется всегда.
        bool temps = true;
        double reserve = hideEnabled ? 74 : 46;
        double usableEnd = w - reserve;
        double fpsW = temps ? 86 : 88;
        double gpuW = temps ? 126 : 122;
        double cpuW = 128;
        double total = fpsW + gpuW + cpuW;
        double brandThreshold = LogoZone + total + reserve;
        bool branded = w >= brandThreshold;
        double areaX = branded ? LogoZone : 12;
        double avail = usableEnd - areaX;
        double fpsX = areaX, gpuX = fpsX + fpsW, cpuX = gpuX + gpuW;
        if (avail >= total)
        {
            // Свободное место мягко распределяем между ячейками, не растягивая их бесконечно.
            double per = Math.Min(26, (avail - total) / 3.0);
            fpsW += per; gpuW += per; cpuW += per;
            fpsX = branded ? areaX : areaX + (avail - total - 3 * per) / 2.0;
            gpuX = fpsX + fpsW; cpuX = gpuX + gpuW;
            DrawMetrics();
        }
        else
        {
            // На минимальной ширине показатели чуть сжимаются целиком, оставаясь читаемыми.
            double ms = Math.Max(0.5, avail / total);
            dc.PushTransform(new TranslateTransform(areaX, 30));
            dc.PushTransform(new ScaleTransform(ms, ms));
            dc.PushTransform(new TranslateTransform(-areaX, -30));
            DrawMetrics();
            dc.Pop(); dc.Pop(); dc.Pop();
        }

        if (branded)
        {
            // Логотип-пульс и название остаются, пока показателям не нужна эта ширина.
            var logo = new LinearGradientBrush(pal.Accent, pal.Accent2, 45);
            logo.Freeze();
            p.RoundRect(logo, null, 0, 14, 15, 30, 30, 9.5);
            var pulse = new Pen(Painter.Br(Painter.Col(255, 255, 255)), 2.1)
            { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            pulse.Freeze();
            var geo = new StreamGeometry();
            using (var g = geo.Open())
            {
                g.BeginFigure(new Point(20, 30), false, false);
                g.PolyLineTo(new[]
                {
                    new Point(24, 30), new Point(26.5, 23), new Point(30, 37.5),
                    new Point(33.5, 21), new Point(36, 30), new Point(39, 30),
                }, true, true);
            }
            geo.Freeze();
            p.Dc.DrawGeometry(null, pulse, geo);
            p.DrawText("SysPulse", 52, 10.5, 15.5, Painter.Br(pal.Text), FontWeights.SemiBold, "Segoe UI");
            p.DrawText(WidgetTheme.ClickThroughHint(cfg), 52.5, 29.5, 7.0, Painter.Br(Painter.WithAlpha(pal.Muted, 225)), FontWeights.SemiBold, "Segoe UI", 116);
        }

        void DrawMetrics()
        {
            DrawMetric(p, fpsX, fpsW, s.FpsOk, s.FpsOk ? Fmt.N(Math.Round(s.Fps)) : "—", "FPS", pal.Fps, pal, CompactIcon.Fps, valueBrush, dimBrush, mutedBrush);
            DrawMetric(p, gpuX, gpuW, s.GpuOk, s.GpuOk ? $"{Fmt.N(Math.Round(s.GpuLoad))}%" : "—", "GPU", pal.Gpu, pal, CompactIcon.Gpu, valueBrush, dimBrush, mutedBrush,
                temps, s.GpuOk && s.GpuTemp > 0 ? $"{Fmt.N(s.GpuTemp)}°" : "—", s.GpuOk && s.GpuTemp > 0 ? Painter.Br(Painter.TempColor(s.GpuTemp)) : dimBrush);
            DrawMetric(p, cpuX, cpuW, true, $"{Fmt.N(Math.Round(s.CpuLoad))}%", "CPU", pal.Cpu, pal, CompactIcon.Cpu, valueBrush, dimBrush, mutedBrush,
                temps, s.CpuTempC.HasValue ? $"{Fmt.N(s.CpuTempC.Value)}°" : "—", s.CpuTempC.HasValue ? Painter.Br(Painter.TempColor(s.CpuTempC.Value)) : dimBrush);
        }

        // Управление справа. Время стоит слева от кнопок и больше не заходит на них.
        var tb = ToggleRect;
        double bx = tb.X, by = tb.Y - dy;
        p.RoundRect(Painter.Br(Painter.WithAlpha(pal.Accent, 26)), Painter.Br(Painter.WithAlpha(pal.Accent, 86)), 1, bx, by, 24, 24, 8);
        double cx = bx + 12, cy = by + 12;
        var chev = new StreamGeometry();
        using (var g = chev.Open())
        {
            g.BeginFigure(new Point(cx - 4.4, cy - 2.1), false, false);
            g.LineTo(new Point(cx, cy + 2.5), true, true);
            g.LineTo(new Point(cx + 4.4, cy - 2.1), true, true);
        }
        chev.Freeze();
        p.Dc.DrawGeometry(null, Painter.Stroke(Painter.Br(pal.Accent), 1.8), chev);

        if (hideEnabled)
        {
            var hb = HideRect;
            p.RoundRect(Painter.Br(Painter.WithAlpha(pal.Accent, 26)), Painter.Br(Painter.WithAlpha(pal.Accent, 86)), 1, hb.X, hb.Y - dy, 24, 24, 8);
            p.Dc.DrawLine(Painter.Stroke(Painter.Br(pal.Accent), 1.8), new Point(hb.X + 8, hb.Y - dy + 12), new Point(hb.X + 16, hb.Y - dy + 12));
        }
        p.DrawTextRight(s.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture), usableEnd, 33.5, 9.4, Painter.Br(pal.Muted), FontWeights.Normal, "Bahnschrift");
        dc.Pop();
    }

    private enum CompactIcon { Fps, Gpu, Cpu }

    private static void DrawMetric(Painter p, double x, double cellW, bool ok, string value, string caption, Color color, CompactPalette pal,
        CompactIcon icon, Brush valueBrush, Brush dimBrush, Brush mutedBrush, bool showTemp = false, string? temp = null, Brush? tempBrush = null)
    {
        const double cy = 30;
        p.RoundRect(Painter.Br(Painter.WithAlpha(color, 32)), Painter.Br(Painter.WithAlpha(color, 76)), 1, x, 15, 30, 30, 9.5);
        double cx = x + 15;
        var pen = Painter.Stroke(Painter.Br(ok ? color : Painter.WithAlpha(pal.Muted, 170)), 1.65);
        var dc = p.Dc;
        switch (icon)
        {
            case CompactIcon.Cpu:
                p.RoundRect(null, pen.Brush, 1.65, cx - 6.5, cy - 6.5, 13, 13, 2.6);
                p.RoundRect(Painter.Br(ok ? color : Painter.WithAlpha(pal.Muted, 120)), null, 0, cx - 2.7, cy - 2.7, 5.4, 5.4, 1.1);
                for (int i = -1; i <= 1; i++)
                {
                    double o = i * 3.8;
                    dc.DrawLine(pen, new Point(cx + o, cy - 10.2), new Point(cx + o, cy - 6.7));
                    dc.DrawLine(pen, new Point(cx + o, cy + 6.7), new Point(cx + o, cy + 10.2));
                    dc.DrawLine(pen, new Point(cx - 10.2, cy + o), new Point(cx - 6.7, cy + o));
                    dc.DrawLine(pen, new Point(cx + 6.7, cy + o), new Point(cx + 10.2, cy + o));
                }
                break;
            case CompactIcon.Gpu:
                p.RoundRect(null, pen.Brush, 1.65, cx - 10.3, cy - 6.3, 19.2, 12.6, 2.7);
                dc.DrawEllipse(null, pen, new Point(cx - 4.5, cy), 3.0, 3.0);
                dc.DrawEllipse(Painter.Br(ok ? color : Painter.WithAlpha(pal.Muted, 120)), null, new Point(cx - 4.5, cy), 1.1, 1.1);
                dc.DrawLine(pen, new Point(cx + 1.3, cy - 1.3), new Point(cx + 6.5, cy - 1.3));
                dc.DrawLine(pen, new Point(cx + 1.3, cy + 1.5), new Point(cx + 5, cy + 1.5));
                dc.DrawLine(pen, new Point(cx - 6.5, cy + 6.4), new Point(cx - 6.5, cy + 9.4));
                dc.DrawLine(pen, new Point(cx + 3.5, cy + 6.4), new Point(cx + 3.5, cy + 9.4));
                break;
            default:
            {
                double gy = cy + 4.2;
                var arc = new StreamGeometry();
                using (var g = arc.Open())
                {
                    g.BeginFigure(Polar(cx, gy, 8.8, 142), false, false);
                    g.ArcTo(Polar(cx, gy, 8.8, 398), new Size(8.8, 8.8), 0, true, SweepDirection.Clockwise, true, false);
                }
                arc.Freeze();
                dc.DrawGeometry(null, pen, arc);
                var tip = Polar(cx, gy, 6.3, 322);
                dc.DrawLine(pen, new Point(cx, gy), tip);
                dc.DrawEllipse(Painter.Br(ok ? color : Painter.WithAlpha(pal.Muted, 170)), null, new Point(cx, gy), 1.9, 1.9);
                break;
            }
        }

        double valueWidth = p.DrawText(value, x + 38, 12, showTemp ? 18 : 19, ok ? valueBrush : dimBrush, FontWeights.SemiBold, pal.NumFont, 62);
        if (showTemp && temp != null)
        {
            // Температура идёт вплотную к значению, чтобы было сразу понятно, к какому показателю она относится.
            p.DrawText(temp, x + 38 + valueWidth + 6, 17.5, 12.2, tempBrush ?? mutedBrush, FontWeights.SemiBold, pal.NumFont);
        }
        p.DrawText(caption, x + 39, 36.5, 7.1, mutedBrush, FontWeights.SemiBold, "Segoe UI");
    }

    private static Point Polar(double cx, double cy, double radius, double angleDeg)
    {
        double a = angleDeg * Math.PI / 180.0;
        return new Point(cx + radius * Math.Cos(a), cy + radius * Math.Sin(a));
    }
}
