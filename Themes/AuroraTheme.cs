using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using Brush = System.Windows.Media.Brush;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using FontWeight = System.Windows.FontWeight;
using FontWeights = System.Windows.FontWeights;

namespace SysPulse.Themes;

/// <summary>Aurora — тёмно-синее «стекло» с мягким свечением, кольцевыми шкалами и плитками 2×N.</summary>
public sealed class AuroraTheme : WidgetTheme
{
    private const double W = 360;
    private const double Pad = 12;
    private const double TopPad = 12;
    private const double HeaderH = 36;
    private const double HeaderGap = 8;
    private const double TileGap = 7;
    private const double ColGap = 7;
    private const double BottomPad = 12;
    private const double HalfH = 84;
    private const double HalfW = (W - 2 * Pad - ColGap) / 2;
    private const double WideW = W - 2 * Pad;

    private static readonly Color BgTop = Painter.Col(18, 30, 58);
    private static readonly Color BgBottom = Painter.Col(8, 14, 30);
    private static readonly Color Ink = Painter.Col(241, 245, 249);
    private static readonly Color Muted = Painter.Col(159, 179, 209);
    private static readonly Color Dim = Painter.Col(100, 121, 155);
    private static readonly Color Teal = Painter.Col(45, 212, 191);
    private static readonly Color Sky = Painter.Col(56, 189, 248);
    private static readonly Color Violet = Painter.Col(167, 139, 250);
    private static readonly Color Pink = Painter.Col(244, 114, 182);
    private static readonly Color Amber = Painter.Col(251, 191, 36);
    private static readonly Color Bad = Painter.Col(251, 113, 133);

    public override string Id => "aurora";
    public override string Name => "Aurora";
    public override string Description => "Глубокий синий · кольцевые шкалы";
    public override double Width => W;
    public override Color PreviewTop => BgTop;
    public override Color PreviewBottom => BgBottom;
    public override double PreviewCornerRadius => 26;
    public override Color PreviewAccent => Teal;
    private Rect? _toggleRect;
    private Rect? _hideRect;

    private enum TileKind { GpuLoad, GpuTemp, CpuLoad, CpuTemp, RamUsage, RamSpeed, Fps, Mobo, GpuMemory, GpuPower, CpuCores, Storage }

    private sealed record Tile(TileKind Kind, double X, double Y, double W, double H);
    private sealed record Row(double Y, double H, List<Tile> Tiles);
    private sealed record Layout(double Height, List<Row> Rows, bool Empty);

    private static bool On(AppSettings cfg, MetricKind k) => cfg.IsEnabled(k);

    private static int CoreRows(SensorSnapshot s)
    {
        int n = s.CpuCores.Length > 0 ? s.CpuCores.Length : 16;
        return (n + 7) / 8;
    }

    private static double CoresHeight(SensorSnapshot s) => 28 + CoreRows(s) * 21 + 8;
    private static List<DiskReading> VisibleDisks(SensorSnapshot s, AppSettings cfg) => s.Disks.Where(d => cfg.IsDiskVisible(d.Index)).ToList();
    private static double StorageHeight(SensorSnapshot s, AppSettings cfg) => 36 + Math.Max(1, VisibleDisks(s, cfg).Count) * 20;

    private static Layout Compose(SensorSnapshot s, AppSettings cfg)
    {
        var rows = new List<Row>();
        double y = TopPad + HeaderH + HeaderGap;
        var halves = new List<TileKind>();
        if (On(cfg, MetricKind.GpuLoad)) halves.Add(TileKind.GpuLoad);
        if (On(cfg, MetricKind.GpuTemp)) halves.Add(TileKind.GpuTemp);
        if (On(cfg, MetricKind.CpuLoad)) halves.Add(TileKind.CpuLoad);
        if (On(cfg, MetricKind.CpuTemp)) halves.Add(TileKind.CpuTemp);
        if (On(cfg, MetricKind.RamUsage)) halves.Add(TileKind.RamUsage);
        if (On(cfg, MetricKind.RamSpeed)) halves.Add(TileKind.RamSpeed);
        if (On(cfg, MetricKind.Fps)) halves.Add(TileKind.Fps);
        if (On(cfg, MetricKind.MoboTemp)) halves.Add(TileKind.Mobo);
        if (On(cfg, MetricKind.GpuMemory)) halves.Add(TileKind.GpuMemory);
        if (On(cfg, MetricKind.GpuPower)) halves.Add(TileKind.GpuPower);

        for (int i = 0; i < halves.Count; i += 2)
        {
            var tiles = new List<Tile> { new(halves[i], Pad, y, HalfW, HalfH) };
            if (i + 1 < halves.Count) tiles.Add(new Tile(halves[i + 1], Pad + HalfW + ColGap, y, HalfW, HalfH));
            rows.Add(new Row(y, HalfH, tiles));
            y += HalfH + TileGap;
        }
        if (On(cfg, MetricKind.CpuCores))
        {
            double h = CoresHeight(s);
            rows.Add(new Row(y, h, new List<Tile> { new(TileKind.CpuCores, Pad, y, WideW, h) }));
            y += h + TileGap;
        }
        if ((On(cfg, MetricKind.SsdTemp) || On(cfg, MetricKind.SsdLoad)) && VisibleDisks(s, cfg).Count > 0)
        {
            double h = StorageHeight(s, cfg);
            rows.Add(new Row(y, h, new List<Tile> { new(TileKind.Storage, Pad, y, WideW, h) }));
            y += h + TileGap;
        }

        bool empty = rows.Count == 0;
        if (empty)
        {
            y = TopPad + HeaderH + HeaderGap + 70 + BottomPad;
        }
        else
        {
            y = y - TileGap + BottomPad;
        }
        return new Layout(y, rows, empty);
    }

    public override double Measure(SensorSnapshot s, AppSettings cfg) => cfg.Compact ? CompactHeight : Compose(s, cfg).Height;

    public override void Render(DrawingContext dc, double width, double height, SensorSnapshot s, AppSettings cfg, double ppd)
    {
        if (cfg.Compact)
        {
            CompactRenderer.Render(dc, width, height, s, cfg, ppd, new CompactPalette(
                BgTop, BgBottom, Painter.WithAlpha(Teal, 72), Ink, Muted, Dim,
                Teal, Violet, Teal, Sky, Violet, HeaderSubtitleWithHint("AURORA · SYSTEM PULSE", cfg)));
            return;
        }
        var p = new Painter(dc, ppd);
        var layout = Compose(s, cfg);
        DrawBackground(p, cfg, Math.Max(layout.Height, height));
        DrawHeader(p, s, cfg);
        if (layout.Empty)
        {
            double y = TopPad + HeaderH + HeaderGap;
            p.RoundRect(Painter.Br(Painter.Col(255, 255, 255, 20)), Painter.Br(Painter.Col(255, 255, 255, 32)), 1, Pad, y, WideW, 70, 18);
            p.DrawText("Нет выбранных показателей", Pad + 14, y + 15, 12, Painter.Br(Ink), FontWeights.SemiBold, "Segoe UI");
            p.DrawText("Откройте настройки и отметьте нужные датчики.", Pad + 14, y + 37, 9.2, Painter.Br(Muted), FontWeights.Normal, "Segoe UI");
            return;
        }
        foreach (var row in layout.Rows)
        {
            foreach (var tile in row.Tiles)
            {
                if (tile.Kind is TileKind.CpuCores or TileKind.Storage) DrawWideTile(p, tile, s, cfg);
                else DrawHalfTile(p, tile, s, cfg);
            }
        }
    }

    private static void DrawBackground(Painter p, AppSettings cfg, double h)
    {
        byte alpha = (byte)Math.Round(255 * Fmt.Clamp(cfg.BackgroundOpacity, 0.35, 1.0));
        var grad = new LinearGradientBrush(Painter.WithAlpha(BgTop, alpha), Painter.WithAlpha(BgBottom, alpha), 90);
        grad.Freeze();
        p.RoundRect(grad, null, 0, 0, 0, W, h, 26);
        p.SetClipRounded(0, 0, W, h, 26);
        // Аврора: три мягких цветных облака.
        Glow(p, 20, 20, 240, 190, Teal, 70);
        Glow(p, 360, 120, 230, 250, Violet, 80);
        Glow(p, 90, h * 0.72, 260, 200, Sky, 45);
        Glow(p, 300, h - 10, 190, 150, Pink, 32);
        p.ClearClip();
        p.RoundRect(null, Painter.Br(Painter.Col(255, 255, 255, 44)), 1, 0.5, 0.5, W - 1, h - 1, 26);
        // Верхний блик.
        var sheen = new LinearGradientBrush(Painter.Col(255, 255, 255, 70), Painter.Col(255, 255, 255, 0), 0);
        sheen.Freeze();
        p.Dc.DrawLine(new Pen(sheen, 1), new Point(40, 1.2), new Point(W - 40, 1.2));
    }

    private static void Glow(Painter p, double cx, double cy, double rx, double ry, Color c, byte a)
    {
        var rg = new RadialGradientBrush(Color.FromArgb(a, c.R, c.G, c.B), Color.FromArgb(0, c.R, c.G, c.B));
        rg.Freeze();
        p.Dc.DrawEllipse(rg, null, new Point(cx, cy), rx, ry);
    }

    private void DrawHeader(Painter p, SensorSnapshot s, AppSettings cfg)
    {
        double x = Pad, y = TopPad;
        var grad = new LinearGradientBrush(Teal, Violet, 45);
        grad.Freeze();
        p.RoundRect(grad, null, 0, x, y + 5, 26, 26, 9);
        var pen = new Pen(Painter.Br(Painter.Col(255, 255, 255)), 2.0) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        pen.Freeze();
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            g.BeginFigure(new Point(x + 5.5, y + 18), false, false);
            g.PolyLineTo(new[]
            {
                new Point(x + 9.5, y + 18), new Point(x + 12, y + 12), new Point(x + 15, y + 23.2),
                new Point(x + 18, y + 10), new Point(x + 20.5, y + 18), new Point(x + 24, y + 18),
            }, true, true);
        }
        geo.Freeze();
        p.Dc.DrawGeometry(null, pen, geo);

        double right = W - Pad;
        double bs = 22, by = y + 1;
        p.DrawText("SysPulse", x + 34, y + 1, 15.5, Painter.Br(Ink), FontWeights.SemiBold, "Segoe UI");
        p.DrawText(HeaderSubtitleWithHint("AURORA · SYSTEM PULSE", cfg), x + 34.5, y + 21, 7.6, Painter.Br(Painter.WithAlpha(Muted, 215)), FontWeights.SemiBold, "Segoe UI", right - x - 4);
        double leftButtonX = right - bs - (cfg.HideTongueEnabled ? bs + 6 : 0);
        p.DrawTextRight(s.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture), leftButtonX - 8, y + 6.4, 9.2, Painter.Br(Muted), FontWeights.Normal, "Bahnschrift");
        double bx = right - bs;
        _hideRect = null;
        if (cfg.HideTongueEnabled)
        {
            _hideRect = new Rect(bx, by, bs, bs);
            DrawHeaderButton(p, bx, by, bs, Teal, light: false, hideGlyph: true);
            bx -= bs + 6;
        }
        _toggleRect = new Rect(bx, by, bs, bs);
        DrawHeaderButton(p, bx, by, bs, Teal, light: false, hideGlyph: false);
    }

    public override Rect? ToggleButtonBounds(SensorSnapshot s, AppSettings cfg, double ppd)
        => cfg.Compact ? CompactRenderer.ToggleRect : _toggleRect;
    public override Rect? HideButtonBounds(SensorSnapshot s, AppSettings cfg, double ppd)
        => cfg.Compact ? (cfg.HideTongueEnabled ? CompactRenderer.HideRect : null) : (cfg.HideTongueEnabled ? _hideRect : null);

    private static void DrawTileBackground(Painter p, Tile t, double radius = 18)
    {
        p.RoundRect(Painter.Br(Painter.Col(255, 255, 255, 21)), Painter.Br(Painter.Col(255, 255, 255, 34)), 1, t.X, t.Y, t.W, t.H, radius);
    }

    private static string Up(string t) => t.ToUpper(Loc.Culture);

    private void DrawHalfTile(Painter p, Tile t, SensorSnapshot s, AppSettings cfg)
    {
        DrawTileBackground(p, t);
        double x = t.X, y = t.Y, w = t.W;
        var ink = Painter.Br(Ink);
        var muted = Painter.Br(Muted);
        var dim = Painter.Br(Dim);
        double lx = x + 12, ly = y + 10;

        void Label(string text) => p.DrawText(Up(text), lx, ly, 8.0, Painter.Br(Painter.WithAlpha(Muted, 215)), FontWeights.SemiBold, "Segoe UI", w - 24);
        void Value(string text, Brush brush, double size = 21.5, double yy = 32) => p.DrawText(text, lx, y + yy, size, brush, FontWeights.SemiBold, "Bahnschrift", w - 22);
        void Sub(string text, Brush? brush = null) => p.DrawText(text, lx, y + 58, 8.3, brush ?? Painter.Br(Painter.WithAlpha(Muted, 205)), FontWeights.Medium, "Segoe UI", w - 24);

        switch (t.Kind)
        {
            case TileKind.GpuLoad:
                Label("Загрузка GPU");
                Ring(p, x + w / 2, y + 49, 20.5, 5, s.GpuOk ? s.GpuLoad / 100.0 : 0, Teal, s.GpuOk ? $"{Fmt.N(s.GpuLoad)}%" : "—", s.GpuOk ? ink : dim);
                break;
            case TileKind.CpuLoad:
                Label("Загрузка CPU");
                Ring(p, x + w / 2, y + 49, 20.5, 5, s.CpuLoad / 100.0, Sky, $"{Fmt.N(s.CpuLoad)}%", ink);
                break;
            case TileKind.CpuTemp:
                Label("Темп. CPU");
                if (s.CpuTempC.HasValue)
                {
                    Value($"{Fmt.N(s.CpuTempC.Value)}°C", Painter.Br(Painter.TempColor(s.CpuTempC.Value)), 22);
                    Sub(s.CpuTempStatus, Painter.Br(Painter.TempColor(s.CpuTempC.Value)));
                }
                else { Value("н/д", dim, 19); Sub(s.CpuTempStatus); }
                break;
            case TileKind.RamUsage:
                Label("Занято ОЗУ");
                Ring(p, x + w / 2, y + 49, 20.5, 5, s.RamLoadPercent / 100.0, Violet, $"{Fmt.N(s.RamLoadPercent)}%", ink);
                break;
            case TileKind.GpuTemp:
                Label("Температура GPU");
                if (s.GpuOk)
                {
                    Value($"{Fmt.N(s.GpuTemp)}°C", Painter.Br(Painter.TempColor(s.GpuTemp)), 22);
                    Sub(s.GpuClockMhz > 0 ? Loc.Format("{0} МГц · кулер {1}%", Fmt.N(s.GpuClockMhz), Fmt.N(s.GpuFanPercent)) : "");
                }
                else { Value("—", dim, 22); Sub("нет данных"); }
                break;
            case TileKind.RamSpeed:
                Label("Скорость ОЗУ");
                Value(s.RamSpeedText, ink, 18.5);
                Sub(s.RamConfigText);
                break;
            case TileKind.Fps:
                Label("FPS в игре");
                if (s.FpsOk)
                {
                    Value($"{Fmt.N(s.Fps)} FPS", ink, 19, 28);
                    p.DrawCaptionBadge(string.IsNullOrWhiteSpace(s.FpsLabel) ? "Активное приложение" : s.FpsLabel,
                        x + w / 2, y + 64, 10.4, Teal, false, FontWeights.Bold, "Segoe UI",
                        s.FpsAppIcon, w - 12, 20);
                }
                else
                {
                    Value("—", dim, 20, 28);
                    p.DrawCaptionBadge(string.IsNullOrWhiteSpace(s.FpsStatus) ? "нет данных" : s.FpsStatus,
                        x + w / 2, y + 64, 10.0, Dim, false, FontWeights.SemiBold, "Segoe UI",
                        null, w - 12, 20);
                }
                break;
            case TileKind.Mobo:
                Label("Темп. платы");
                if (s.BoardTempC.HasValue)
                {
                    Value($"{Fmt.N(s.BoardTempC.Value, "0.0")}°C", Painter.Br(Painter.TempColor(s.BoardTempC.Value)), 22);
                    Sub(string.IsNullOrWhiteSpace(s.BoardStatus) ? Loc.T("датчик платы") : Loc.T(s.BoardStatus));
                }
                else { Value("н/д", dim, 19); Sub(s.BoardStatus); }
                break;
            case TileKind.GpuMemory:
                Label("Видеопамять");
                if (s.GpuOk && s.GpuMemTotalMb > 0)
                {
                    Value(Loc.Format("{0} / {1} ГБ", Fmt.N(s.GpuMemUsedMb / 1024.0, "0.0"), Fmt.N(s.GpuMemTotalMb / 1024.0, "0.0")), ink, 17);
                    Sub(Loc.Format("занято {0}%", Fmt.N(s.GpuMemUsedMb * 100 / s.GpuMemTotalMb)));
                }
                else { Value("—", dim, 22); Sub("нет данных"); }
                break;
            case TileKind.GpuPower:
                Label("Питание GPU");
                if (s.GpuOk) { Value(Loc.Format("{0} Вт", Fmt.N(s.GpuPowerW)), ink, 21); Sub("энергопотребление"); }
                else { Value("—", dim, 22); Sub("нет данных"); }
                break;
        }
    }

    private static Point OnCircle(double cx, double cy, double r, double angleDeg)
    {
        double a = angleDeg * Math.PI / 180.0;
        return new Point(cx + r * Math.Cos(a), cy + r * Math.Sin(a));
    }

    private static void Ring(Painter p, double cx, double cy, double radius, double thickness, double frac, Color accent, string text, Brush textBrush)
    {
        frac = Fmt.Clamp01(frac);
        var center = new Point(cx, cy);
        var trackPen = new Pen(Painter.Br(Painter.Col(255, 255, 255, 40)), thickness);
        trackPen.Freeze();
        p.Dc.DrawEllipse(null, trackPen, center, radius, radius);
        if (frac > 0.004)
        {
            double sweep = Math.Min(359.7, 360 * frac);
            var geo = new StreamGeometry();
            using (var g = geo.Open())
            {
                g.BeginFigure(OnCircle(cx, cy, radius, -90), false, false);
                g.ArcTo(OnCircle(cx, cy, radius, -90 + sweep), new Size(radius, radius), 0, sweep > 180, SweepDirection.Clockwise, true, false);
            }
            geo.Freeze();
            var glowPen = new Pen(Painter.Br(Color.FromArgb(50, accent.R, accent.G, accent.B)), thickness + 5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            glowPen.Freeze();
            p.Dc.DrawGeometry(null, glowPen, geo);
            var pen = new Pen(Painter.Br(accent), thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            pen.Freeze();
            p.Dc.DrawGeometry(null, pen, geo);
        }
        p.DrawTextCenteredIn(text, cx, cy, 12.5, textBrush, FontWeights.SemiBold, "Bahnschrift", radius * 1.8);
    }

    private void DrawWideTile(Painter p, Tile t, SensorSnapshot s, AppSettings cfg)
    {
        DrawTileBackground(p, t);
        var ink = Painter.Br(Ink);
        var muted = Painter.Br(Muted);
        var dim = Painter.Br(Dim);
        if (t.Kind == TileKind.CpuCores)
        {
            p.DrawText(Up("Загрузка по ядрам"), t.X + 12, t.Y + 10, 8.2, Painter.Br(Painter.WithAlpha(Muted, 215)), FontWeights.SemiBold, "Segoe UI");
            p.DrawTextRight(Loc.Format("{0} ПОТОКОВ", s.CpuCores.Length), t.X + t.W - 12, t.Y + 10, 8.0, Painter.Br(Painter.WithAlpha(Dim, 240)), FontWeights.SemiBold, "Segoe UI");
            int n = s.CpuCores.Length > 0 ? s.CpuCores.Length : 16;
            const int cols = 8;
            double inner = t.W - 24;
            double cellW = inner / cols;
            double barW = cellW - 7;
            var track = Painter.Br(Painter.Col(255, 255, 255, 34));
            for (int i = 0; i < n; i++)
            {
                int row = i / cols, col = i % cols;
                double bx = t.X + 12 + col * cellW;
                double by = t.Y + 28 + row * 21;
                double v = i < s.CpuCores.Length ? Fmt.Clamp(s.CpuCores[i], 0, 100) : 0;
                p.RoundRect(track, null, 0, bx, by, barW, 5, 2.5);
                if (v > 0.5)
                {
                    var col1 = v >= 90 ? Amber : Teal;
                    var g = new LinearGradientBrush(col1, Violet, 0);
                    g.Freeze();
                    p.RoundRect(g, null, 0, bx, by, Math.Max(2.2, barW * v / 100.0), 5, 2.5);
                }
                p.DrawText(Fmt.N(v), bx, by + 7, 8.0, muted, FontWeights.Medium, "Segoe UI");
            }
            return;
        }

        // Накопители.
        bool temp = On(cfg, MetricKind.SsdTemp), load = On(cfg, MetricKind.SsdLoad);
        p.DrawText(Up("Накопители · SSD"), t.X + 12, t.Y + 10, 8.2, Painter.Br(Painter.WithAlpha(Muted, 215)), FontWeights.SemiBold, "Segoe UI");
        double right = t.X + t.W - 12;
        var palette = new[] { Teal, Violet, Sky, Pink };
        var disks = VisibleDisks(s, cfg);
        for (int i = 0; i < disks.Count; i++)
        {
            var d = disks[i];
            double top = t.Y + 27 + i * 20;
            var lc = palette[i % palette.Length];
            p.RoundRect(Painter.Br(lc), null, 0, t.X + 12, top + 1.5, 16, 16, 5);
            p.DrawTextCenteredIn(d.Letter, t.X + 20, top + 9.5, 8.6, Painter.Br(Painter.Col(8, 15, 30)), FontWeights.Bold, "Segoe UI");
            double modelX = t.X + 35;
            double modelRight = right;
            double tempLeft = right;
            if (temp)
            {
                string tt = d.TempC.HasValue ? $"{Fmt.N(d.TempC.Value)}°C" : "н/д";
                var tb = d.TempC.HasValue ? Painter.Br(Painter.TempColor(d.TempC.Value)) : dim;
                p.DrawTextRight(tt, right, top + 4, 9.4, tb, FontWeights.SemiBold, "Bahnschrift");
                tempLeft = right - 46;
                modelRight = tempLeft - 6;
            }
            if (load)
            {
                double rightEdge = tempLeft - 8;
                p.DrawTextRight(d.ActivityPercent.HasValue ? $"{Fmt.N(d.ActivityPercent.Value)}%" : "—", rightEdge, top + 4, 9.2, Painter.Br(Painter.WithAlpha(Ink, 235)), FontWeights.SemiBold, "Bahnschrift");
                double barW = 52, barX = rightEdge - 31 - 6 - barW, barY = top + 8;
                p.RoundRect(Painter.Br(Painter.Col(255, 255, 255, 34)), null, 0, barX, barY, barW, 4.6, 2.3);
                if (d.ActivityPercent.HasValue && d.ActivityPercent.Value > 0.3)
                {
                    p.RoundRect(Painter.Br(lc), null, 0, barX, barY, Math.Max(2.2, barW * Fmt.Clamp(d.ActivityPercent.Value, 0, 100) / 100.0), 4.6, 2.3);
                }
                modelRight = barX - 8;
            }
            p.DrawText(d.ShortModel, modelX, top + 4, 9.2, Painter.Br(Painter.WithAlpha(Ink, 228)), FontWeights.Medium, "Segoe UI", Math.Max(30, modelRight - modelX));
        }
    }
}
