using System.Windows;
using System.Windows.Media;
using PulseEye.Services;
using Color = System.Windows.Media.Color;
using FontWeight = System.Windows.FontWeight;
using FontWeights = System.Windows.FontWeights;
using Point = System.Windows.Point;

namespace PulseEye.Themes;

/// <summary>
/// Мини-полоска телеметрии на панели задач: четыре стиля (aurora, classic, mono, curve)
/// и набор показателей из настроек. Рисуется вектором, поэтому одинаково чёткая при любом DPI.
/// </summary>
public static class TaskbarStripView
{
    private const string NumFont = "Bahnschrift, Segoe UI";
    private const string LabelFont = "Segoe UI";

    private sealed class Cell
    {
        public string Key = "";
        public string Main = "";
        public string? Sec;
        public string Label = "";
        public double[]? History;
        public Color Accent;
        public double Width;
    }

    private static Color Accent(string key) => key switch
    {
        "gpu" => Painter.Col(45, 212, 191),
        "cpu" => Painter.Col(56, 189, 248),
        "ram" => Painter.Col(167, 139, 250),
        "net" => Painter.Col(52, 211, 153),
        "ping" => Painter.Col(251, 191, 36),
        _ => Painter.Col(244, 114, 182),
    };

    private static string Str(double value, string format = "0.#") => Fmt.N(value, format);

    /// <summary>Рисует полоску слева направо от (0,0) и возвращает её требуемую ширину в DIP.</summary>
    public static double Render(Painter p, double h, SensorSnapshot s, AppSettings cfg)
    {
        string style = cfg.TaskbarStripStyle is "classic" or "mono" or "curve" ? cfg.TaskbarStripStyle : "aurora";
        bool mono = style == "mono";
        bool classic = style == "classic";
        bool charts = style == "curve";
        bool stacked = !classic;
        var keys = TaskbarStripCatalog.Normalize(cfg.TaskbarStripMetrics);

        double valSize = Math.Clamp(h * (classic ? 0.40 : 0.42), 9.5, 14.0);
        double labelSize = Math.Clamp(h * 0.24, 6.6, 8.2);
        double secSize = Math.Max(8.0, valSize * 0.66);
        double gap = classic ? 12 : 11;
        double pad = classic ? 11 : 12;
        double chartW = charts ? Math.Clamp(h * 1.5, 34, 52) : 0;
        double chartH = charts ? h * 0.52 : 0;
        double chartGap = charts ? 6 : 0;

        var cells = new List<Cell>();
        foreach (string key in keys)
        {
            string main, label;
            string? sec = null;
            double[]? hist = null;
            switch (key)
            {
                case "cpu":
                    main = Str(Math.Round(s.CpuLoad)) + "%";
                    sec = s.CpuTempC.HasValue ? Str(s.CpuTempC.Value) + "°" : null;
                    label = "CPU"; hist = s.CpuHistory; break;
                case "gpu":
                    main = s.GpuOk ? Str(Math.Round(s.GpuLoad)) + "%" : "—";
                    sec = s.GpuTempOk ? Str(s.GpuTemp) + "°" : null;
                    label = "GPU"; hist = s.GpuHistory; break;
                case "ram":
                    main = Str(Math.Round(s.RamLoadPercent)) + "%"; label = "RAM"; break;
                case "net":
                    main = s.NetOk ? "↓" + Str(s.NetDownMbps) : "—";
                    sec = s.NetOk ? "↑" + Str(s.NetUpMbps) : null;
                    label = "NET"; break;
                case "ping":
                    main = s.PingOk && s.PingMs.HasValue ? Str(Math.Round(s.PingMs.Value)) + " ms" : "—";
                    label = "PING"; break;
                case "fps":
                    main = s.FpsOk ? Str(Math.Round(s.Fps)) : "—"; label = "FPS"; break;
                default: continue;
            }
            Color accent = mono ? Painter.Col(229, 231, 235) : Accent(key);
            var cell = new Cell { Key = key, Main = main, Sec = sec, Label = label, History = hist, Accent = accent };
            if (classic)
            {
                string text = label + " " + main + (sec != null ? " " + sec : "");
                cell.Width = p.MakeText(text, valSize, Painter.Br(Colors.White), FontWeights.SemiBold, NumFont).Width;
            }
            else
            {
                var mainFt = p.MakeText(main, valSize, Painter.Br(Colors.White), FontWeights.Bold, NumFont);
                var secFt = sec != null ? p.MakeText(sec, secSize, Painter.Br(Colors.White), FontWeights.Bold, NumFont) : null;
                var labelFt = p.MakeText(label, labelSize, Painter.Br(Colors.White), FontWeights.SemiBold, LabelFont);
                double textW = Math.Max(labelFt.Width, mainFt.Width + (secFt != null ? 4 + secFt.Width : 0));
                cell.Width = textW + (HasChart(charts, key) ? chartW + chartGap : 0);
            }
            cells.Add(cell);
        }

        double width = cells.Count == 0
            ? pad * 2 + 14
            : pad * 2 + cells.Sum(c => c.Width) + gap * (cells.Count - 1);

        // Подложка: у каждого стиля свой характер — градиентная «aurora», строгая тёмная
        // «classic», полностью монохромная «mono» и тёмная панель с графиками «curve».
        Brush fill = style switch
        {
            "aurora" => AuroraFill(),
            "classic" => Painter.Br(Painter.Col(11, 22, 39, 238)),
            "mono" => Painter.Br(Painter.Col(18, 19, 22, 240)),
            _ => Painter.Br(Painter.Col(9, 17, 29, 240)),
        };
        Color border = style switch
        {
            "aurora" => Painter.Col(45, 212, 191, 120),
            "classic" => Painter.Col(58, 74, 96),
            "mono" => Painter.Col(52, 56, 64),
            _ => Painter.Col(45, 66, 96),
        };
        double radius = classic || mono ? 6 : 8;
        p.RoundRect(fill, Painter.Br(border), 1, 0.5, 1, width - 1, h - 2, radius);

        double x = pad, cy = h / 2;
        for (int i = 0; i < cells.Count; i++)
        {
            var c = cells[i];
            if (classic)
            {
                string text = c.Label + " " + c.Main + (c.Sec != null ? " " + c.Sec : "");
                Color color = mono ? Painter.Col(229, 231, 235) : c.Accent;
                var ft = p.MakeText(text, valSize, Painter.Br(color), FontWeights.SemiBold, NumFont);
                p.DrawText(text, x, cy - ft.Height / 2, valSize, Painter.Br(color), FontWeights.SemiBold, NumFont);
                if (i < cells.Count - 1)
                {
                    double sx = x + c.Width + gap / 2;
                    p.Dc.DrawLine(Painter.Stroke(Painter.Br(Painter.Col(148, 163, 184, 70)), 1),
                        new Point(sx, h * 0.27), new Point(sx, h * 0.73));
                }
                x += c.Width + gap;
                continue;
            }

            double tx = x;
            if (HasChart(charts, c.Key))
            {
                double chartY = cy - chartH / 2;
                p.RoundRect(Painter.Br(Painter.Col(255, 255, 255, 16)), Painter.Br(Painter.WithAlpha(c.Accent, 70)), 0.8,
                    x, chartY, chartW, chartH, 4);
                if (c.History is { Length: >= 2 } hist)
                    p.Sparkline(hist, x + 3, chartY + 2, chartW - 6, chartH - 4, c.Accent);
                tx = x + chartW + chartGap;
            }
            var mainFt = p.MakeText(c.Main, valSize, Painter.Br(Colors.White), FontWeights.Bold, NumFont);
            var labelFt = p.MakeText(c.Label, labelSize, Painter.Br(Colors.White), FontWeights.SemiBold, LabelFont);
            var secFt = c.Sec != null ? p.MakeText(c.Sec!, secSize, Painter.Br(Colors.White), FontWeights.Bold, NumFont) : null;
            double totalH = mainFt.Height + labelFt.Height - 2.5;
            double topText = cy - totalH / 2;
            p.DrawText(c.Main, tx, topText, valSize, Painter.Br(Colors.White), FontWeights.Bold, NumFont);
            if (secFt != null)
            {
                Color secColor;
                if (c.Key == "gpu")
                    secColor = s.GpuTempOk ? Painter.TempColor(s.GpuTemp) : Painter.Col(138, 148, 162);
                else if (c.Key == "cpu")
                    secColor = s.CpuTempC.HasValue ? Painter.TempColor(s.CpuTempC.Value) : Painter.Col(138, 148, 162);
                else
                    secColor = mono ? Painter.Col(160, 166, 176) : c.Accent;
                if (mono && c.Key is not ("cpu" or "gpu")) secColor = Painter.Col(160, 166, 176);
                double secY = topText + mainFt.Baseline - secFt.Baseline;
                p.DrawText(c.Sec!, tx + mainFt.Width + 4, secY, secSize, Painter.Br(secColor), FontWeights.Bold, NumFont);
            }
            Color labelColor = mono ? Painter.Col(160, 166, 176) : Painter.WithAlpha(Painter.Mix(c.Accent, Colors.White, 0.2), 228);
            p.DrawText(c.Label, tx, topText + mainFt.Height - 2.5, labelSize, Painter.Br(labelColor), FontWeights.SemiBold, LabelFont);
            x += c.Width + gap;
        }
        return width;
    }

    // Мини-график есть только у ЦП и ГП: для остальных показателей истории нет,
    // и пустая рамка выглядела бы как сломанный виджет.
    private static bool HasChart(bool charts, string key) => charts && key is "cpu" or "gpu";

    private static Brush AuroraFill()
    {
        var brush = new LinearGradientBrush(
            Painter.Col(30, 48, 82, 236), Painter.Col(10, 24, 44, 244), 0);
        brush.Freeze();
        return brush;
    }
}
