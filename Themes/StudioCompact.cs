using System.Globalization;
using System.Windows;
using System.Windows.Media;
using SysPulse.Services;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using FontWeight = System.Windows.FontWeight;
using FontWeights = System.Windows.FontWeights;

namespace SysPulse.Themes;

/// <summary>
/// Компактная полоска-пилюля: от 340×40 до 660×60. Всё содержимое векторное и живое:
/// слева бренд (исчезает первым), затем плотная группа показателей, справа время и кнопки.
/// Никакого «равномерного растягивания» — расстояние между GPU и CPU остаётся минимальным.
/// </summary>
internal static class StudioCompact
{
    public static Rect? Toggle, Hide, Center;
    private static readonly Color CT = Painter.Col(45, 212, 191);
    private static readonly Color CB = Painter.Col(56, 189, 248);
    private static readonly Color CG = Painter.Col(52, 211, 153);

    private sealed class Metrics
    {
        public bool Fps, GpuLoad, GpuTemp, CpuLoad, CpuTemp, Hid;
        public bool Gpu => GpuLoad || GpuTemp;
        public bool Cpu => CpuLoad || CpuTemp;
        public bool Any => Fps || Gpu || Cpu || Hid;
    }

    private sealed class Layout
    {
        public double Tile, ValueFont, TempFont, LabelFont, Gap, IconGap, TempGap, Start, Total;
        public double FpsW, GpuW, CpuW, HidW;
        public List<(WirelessBatteryInfo Device, double Width)> Devices = new();
        public bool ShowClock, Brand;
        public double ClockX, ClockW, ContentRight;
    }

    private static Metrics Read(AppSettings cfg)
    {
        if (cfg.PotatoMode) return new Metrics { Fps = cfg.IsEnabled(MetricKind.Fps), GpuLoad = true, GpuTemp = true, CpuLoad = true, CpuTemp = true };
        return new Metrics
        {
            Fps = cfg.IsEnabled(MetricKind.Fps),
            GpuLoad = cfg.IsEnabled(MetricKind.GpuLoad), GpuTemp = cfg.CompactShowTemps && cfg.IsEnabled(MetricKind.GpuTemp),
            CpuLoad = cfg.IsEnabled(MetricKind.CpuLoad), CpuTemp = cfg.CompactShowTemps && cfg.IsEnabled(MetricKind.CpuTemp),
        };
    }

    private static string GpuMain(SensorSnapshot s, Metrics m)
    {
        if (m.GpuLoad) return s.GpuOk ? Fmt.N(Math.Round(s.GpuLoad)) + "%" : "—";
        return m.GpuTemp && s.GpuTempOk ? Fmt.N(s.GpuTemp) + "°C" : "—";
    }
    private static string CpuMain(SensorSnapshot s, Metrics m)
    {
        if (m.CpuLoad) return Fmt.N(Math.Round(s.CpuLoad)) + "%";
        return m.CpuTemp && s.CpuTempC.HasValue ? Fmt.N(s.CpuTempC.Value) + "°C" : "—";
    }
    private static string GpuTempText(SensorSnapshot s) => s.GpuTempOk ? Fmt.N(s.GpuTemp) + "°" : "—";
    private static string CpuTempText(SensorSnapshot s) => s.CpuTempC.HasValue ? Fmt.N(s.CpuTempC.Value) + "°" : "—";
    private static string FpsMain(SensorSnapshot s) => s.FpsOk ? Fmt.N(Math.Round(s.Fps)) : "—";
    private static string DeviceLabel(WirelessBatteryInfo device) => Loc.T(device.DeviceKind switch
    {
        "keyboard" => "КЛАВИАТУРА",
        "headphones" => "НАУШНИКИ",
        "gamepad" => "ГЕЙМПАД",
        _ => "МЫШЬ",
    });

    private static double TextW(Painter p, string text, double size, FontWeight w, string fam) => p.MakeText(text, size, Painter.Br(Colors.White), w, fam).Width;

    private static Layout MeasureLayout(Painter p, StudioLook k, double h, StudioHeader hd, SensorSnapshot s, Metrics m,
        IReadOnlyList<WirelessBatteryInfo> batteries, int shown, int first, double scale, bool clockEnabled)
    {
        double tile = Math.Clamp(h * 0.485, 20.5, 28.5) * scale;
        double valFont = Math.Clamp(h * 0.30, 12.8, 17.2) * scale;
        double tempFont = Math.Max(8.2, valFont * 0.69);
        double labelFont = Math.Clamp(h * 0.132, 6.5, 8.0) * Math.Max(0.9, scale);
        double iconGap = Math.Clamp(h * 0.11, 4.2, 6.5) * Math.Max(0.86, scale);
        double tempGap = Math.Clamp(h * 0.055, 2.4, 3.8);
        double gap = Math.Clamp(h * 0.19, 8.0, 12.0) * Math.Max(0.78, scale);
        double W(string main, string label, string? temp)
        {
            double mainW = TextW(p, main, valFont, FontWeights.Bold, k.Num);
            double labelW = TextW(p, label, labelFont, FontWeights.SemiBold, "Segoe UI");
            double secW = temp != null ? tempGap + TextW(p, temp, tempFont, FontWeights.Bold, k.Num) : 0;
            return tile + iconGap + Math.Max(Math.Max(mainW + secW, labelW), 1);
        }
        double fpsW = m.Fps ? W(FpsMain(s), "FPS", null) : 0;
        string? gTemp = m.GpuLoad && m.GpuTemp ? GpuTempText(s) : null;
        string? ctemp = m.CpuLoad && m.CpuTemp ? CpuTempText(s) : null;
        double gpuW = m.Gpu ? W(GpuMain(s, m), "GPU", gTemp) : 0;
        double cpuW = m.Cpu ? W(CpuMain(s, m), "CPU", ctemp) : 0;
        var devices = new List<(WirelessBatteryInfo Device, double Width)>();
        double hidW = 0;
        if (m.Hid && batteries.Count == 0)
            hidW = W("—", "HID", null);
        else if (m.Hid && batteries.Count > 0)
        {
            for (int i = 0; i < shown; i++)
            {
                var device = batteries[(first + i) % batteries.Count];
                double dw = W((device.Percent ?? 0) + "%", DeviceLabel(device), null);
                devices.Add((device, dw));
                hidW += dw;
            }
        }
        int count = (m.Fps ? 1 : 0) + (m.Gpu ? 1 : 0) + (m.Cpu ? 1 : 0) + devices.Count + (m.Hid && batteries.Count == 0 ? 1 : 0);
        double total = fpsW + gpuW + cpuW + hidW + gap * Math.Max(0, count - 1);
        bool brand = hd.BrandRight > 0;
        // Справа теперь три кнопки (центр управления, компакт/развернуть, скрыть), поэтому
        // контент может занимать место только до левой из них.
        double rightLimit = (hd.Center?.X ?? hd.Toggle.X) - 8;
        double clockW = 55, clockGap = 7;
        double areaLeft = brand ? hd.BrandRight + 15 : hd.Pad;
        double availWithClock = rightLimit - areaLeft - clockW - clockGap;
        bool showClock = clockEnabled && availWithClock >= total;
        double areaRight = showClock ? rightLimit - clockW - clockGap : rightLimit;
        double areaW = Math.Max(1, areaRight - areaLeft);
        double start = brand ? areaLeft + 1 : areaLeft + Math.Max(0, (areaW - total) / 2);
        return new Layout
        {
            Tile = tile, ValueFont = valFont, TempFont = tempFont, LabelFont = labelFont, Gap = gap, IconGap = iconGap, TempGap = tempGap,
            FpsW = fpsW, GpuW = gpuW, CpuW = cpuW, HidW = hidW, Devices = devices, Total = total, Start = start, Brand = brand,
            ShowClock = showClock, ClockW = clockW, ClockX = rightLimit - clockW, ContentRight = rightLimit,
        };
    }

    public static void Render(Painter p, double w, double h, SensorSnapshot s, AppSettings cfg, StudioLook k)
    {
        Toggle = null; Hide = null; Center = null;
        StudioDraw.Backdrop(p, k, w, h, cfg);
        var hd = StudioDraw.Header(p, k, w, h, s, cfg, compact: true);
        Toggle = hd.Toggle; Hide = hd.Hide; Center = hd.Center;
        var m = Read(cfg);
        // Заряд — полноценный слот полоски, наравне с FPS/ГП/ЦП. Если данных ещё нет,
        // показываем «—» и сохраняем место стабильным. Часы и бренд уступают ему первыми.
        m.Hid = cfg.ShowHidBattery;
        if (!m.Any) return;
        Layout? lay = null;
        var batteries = cfg.ShowHidBattery
            ? s.WirelessBatteries.Where(b => b.ReportsLevel).Take(3).ToList()
            : new List<WirelessBatteryInfo>();
        Layout? fallback = null;
        foreach (double scale in new[] { 1.0, 0.96, 0.92, 0.88, 0.85, 0.82, 0.79, 0.76, 0.73, 0.70 })
        {
            int maxShown = Math.Max(1, batteries.Count);
            // Если все устройства не помещаются, показываем столько, сколько влезает,
            // и медленно меняем их местами. У каждого — своя иконка (мышь/клавиатура/наушники) и свой процент.
            int rotatingFirst = batteries.Count > 1 ? (int)((Environment.TickCount64 / 4000) % batteries.Count) : 0;
            for (int shown = maxShown; shown >= 1; shown--)
            {
                int first = shown >= batteries.Count ? 0 : rotatingFirst;
                var cand = MeasureLayout(p, k, h, hd, s, m, batteries, shown, first, scale, cfg.ShowClock);
                double area = cand.ContentRight - (cand.Brand ? hd.BrandRight + 15 : hd.Pad) - (cand.ShowClock ? cand.ClockW + 9 : 0);
                if (cand.Total <= area + 0.5) { lay = cand; break; }
                fallback = cand;
            }
            if (lay != null) break;
        }
        // В очень узкой полоске HID-слот уступает первым: заряд не должен заезжать
        // на кнопку «Центр управления». На 340 DIP FPS/ГП/ЦП при этом остаются.
        if (lay == null && m.Hid)
        {
            m.Hid = false;
            fallback = null;
            foreach (double scale in new[] { 1.0, 0.96, 0.92, 0.88, 0.85, 0.82, 0.79, 0.76, 0.73, 0.70 })
            {
                var cand = MeasureLayout(p, k, h, hd, s, m, batteries, 1, 0, scale, cfg.ShowClock);
                double area = cand.ContentRight - (cand.Brand ? hd.BrandRight + 15 : hd.Pad) - (cand.ShowClock ? cand.ClockW + 9 : 0);
                if (cand.Total <= area + 0.5) { lay = cand; break; }
                fallback = cand;
            }
        }
        // Последний резерв для экстремально узкого окна: оставляем ГП и ЦП.
        if (lay == null && m.Fps)
        {
            m.Fps = false;
            fallback = null;
            foreach (double scale in new[] { 1.0, 0.96, 0.92, 0.88, 0.85, 0.82, 0.79, 0.76, 0.73, 0.70 })
            {
                var cand = MeasureLayout(p, k, h, hd, s, m, batteries, 1, 0, scale, cfg.ShowClock);
                double area = cand.ContentRight - (cand.Brand ? hd.BrandRight + 15 : hd.Pad) - (cand.ShowClock ? cand.ClockW + 9 : 0);
                if (cand.Total <= area + 0.5) { lay = cand; break; }
                fallback = cand;
            }
        }
        lay ??= fallback;
        if (lay == null) return;
        double cy = h / 2;
        double x = lay.Start;
        if (m.Fps)
        {
            DrawMetric(p, k, x, cy, lay.Tile, lay.IconGap, lay.ValueFont, lay.TempFont, lay.LabelFont, lay.Gap, "speedo", k.Tone(3));
            DrawMetricText(p, k, x + lay.Tile + lay.IconGap, cy, lay.ValueFont, lay.LabelFont, FpsMain(s), null, "FPS",
                s.FpsOk ? k.Text : k.Dim, k.Tone(3), null);
            x += lay.FpsW + lay.Gap;
        }
        if (m.Gpu)
        {
            DrawMetric(p, k, x, cy, lay.Tile, lay.IconGap, lay.ValueFont, lay.TempFont, lay.LabelFont, lay.Gap, "gpu", k.Horizon ? k.Accent : k.Tone(0));
            string main = GpuMain(s, m);
            string? sec = m.GpuLoad && m.GpuTemp ? GpuTempText(s) : null;
            Color mainColor = m.GpuLoad ? (s.GpuOk ? k.Text : k.Dim) : (s.GpuTempOk ? Painter.TempColor(s.GpuTemp) : k.Dim);
            Color? secColor = sec != null ? (s.GpuTempOk ? Painter.TempColor(s.GpuTemp) : k.Dim) : null;
            DrawMetricText(p, k, x + lay.Tile + lay.IconGap, cy, lay.ValueFont, lay.LabelFont, main, sec, "GPU", mainColor, k.Horizon ? k.Accent : k.Tone(0), secColor, lay.TempFont, lay.TempGap);
            x += lay.GpuW + lay.Gap;
        }
        if (m.Cpu)
        {
            DrawMetric(p, k, x, cy, lay.Tile, lay.IconGap, lay.ValueFont, lay.TempFont, lay.LabelFont, lay.Gap, "cpu", k.Horizon ? k.Accent2 : k.Tone(1));
            string main = CpuMain(s, m);
            string? sec = m.CpuLoad && m.CpuTemp ? CpuTempText(s) : null;
            Color mainColor = m.CpuLoad ? k.Text : (s.CpuTempC.HasValue ? Painter.TempColor(s.CpuTempC.Value) : k.Dim);
            Color? secColor = sec != null ? (s.CpuTempC.HasValue ? Painter.TempColor(s.CpuTempC.Value) : k.Dim) : null;
            DrawMetricText(p, k, x + lay.Tile + lay.IconGap, cy, lay.ValueFont, lay.LabelFont, main, sec, "CPU", mainColor, k.Horizon ? k.Accent2 : k.Tone(1), secColor, lay.TempFont, lay.TempGap);
            x += lay.CpuW + lay.Gap;
        }
        if (m.Hid && batteries.Count == 0)
        {
            DrawMetric(p, k, x, cy, lay.Tile, lay.IconGap, lay.ValueFont, lay.TempFont, lay.LabelFont, lay.Gap, "hid", k.Tone(4));
            DrawMetricText(p, k, x + lay.Tile + lay.IconGap, cy, lay.ValueFont, lay.LabelFont, "—", null, "HID",
                k.Text, k.Tone(4), null);
        }
        foreach (var (device, deviceW) in lay.Devices)
        {
            int pct = Math.Clamp(device.Percent ?? 0, 0, 100);
            Color tone = pct <= 15 ? Color.FromRgb(248, 113, 113) : pct <= 30 ? Color.FromRgb(251, 191, 36) : k.Tone(4);
            if (k.Light) tone = Painter.Mix(tone, Colors.Black, 0.24);
            DrawMetric(p, k, x, cy, lay.Tile, lay.IconGap, lay.ValueFont, lay.TempFont, lay.LabelFont, lay.Gap, device.DeviceKind, tone);
            DrawMetricText(p, k, x + lay.Tile + lay.IconGap, cy, lay.ValueFont, lay.LabelFont, pct + "%", null, DeviceLabel(device),
                k.Text, tone, null);
            x += deviceW + lay.Gap;
        }
        if (lay.ShowClock)
        {
            double chipH = Math.Clamp(h * 0.34, 18, 21);
            p.RoundRect(StudioDraw.Gradient(StudioDraw.A(k.Accent2, (byte)(k.Light ? 24 : 30)), StudioDraw.A(k.Accent, (byte)(k.Light ? 18 : 24)), 25), Painter.Br(StudioDraw.A(k.Accent, (byte)(k.Light ? 135 : 125))), 1, lay.ClockX, cy - chipH / 2, lay.ClockW, chipH, chipH * 0.32);
            p.DrawTextCenteredIn(s.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture), lay.ClockX + lay.ClockW / 2, cy - 0.1, Math.Clamp(h * 0.165, 9.0, 10.0), Painter.Br(k.Text), FontWeights.Bold, "Bahnschrift", lay.ClockW - 4);
        }
    }

    private static void DrawMetricText(Painter p, StudioLook k, double x, double cy, double valFont, double labelFont, string main, string? secondary, string label,
        Color mainColor, Color accent, Color? secondaryColor, double tempFont = 0, double tempGap = 0)
    {
        double mainW = p.MakeText(main, valFont, Painter.Br(mainColor), FontWeights.Bold, k.Num).Width;
        double labelH = labelFont * 1.20;
        double blockH = valFont * 1.02 + 1.0 + labelH;
        double top = cy - blockH / 2 + 0.1;
        p.DrawText(main, x, top, valFont, Painter.Br(mainColor), FontWeights.Bold, k.Num);
        if (secondary != null)
        {
            // Температура — цветной акцент справа от нагрузки, на одной оптической линии.
            double secY = top + (valFont - tempFont) * 0.92 + 0.4;
            p.DrawText(secondary, x + mainW + tempGap, secY, tempFont, Painter.Br(secondaryColor ?? k.Dim), FontWeights.Bold, k.Num);
        }
        Color lac = k.Light ? Painter.Mix(accent, Colors.Black, 0.26) : Painter.Mix(accent, Colors.White, 0.08);
        p.DrawText(label, x + 0.25, top + valFont * 1.02 + 1.0, labelFont, Painter.Br(Painter.Mix(lac, k.Muted, 0.45)), FontWeights.SemiBold, "Segoe UI");
    }

    private static void DrawMetric(Painter p, StudioLook k, double x, double cy, double tile, double iconGap, double valFont, double tempFont, double labelFont, double gap, string kind, Color accent)
    {
        double ty = cy - tile / 2;
        var top = Painter.Mix(accent, k.BgTop, 0.10);
        var bottom = k.Light ? Painter.Mix(accent, k.BgTop, 0.06) : Painter.Mix(accent, k.BgTop, 0.52);
        p.RoundRect(StudioDraw.Gradient(StudioDraw.A(top, (byte)(k.Light ? 34 : 42)), StudioDraw.A(bottom, (byte)(k.Light ? 22 : 72)), 60),
            Painter.Br(StudioDraw.A(accent, (byte)(k.Light ? 130 : 135))), 1.05, x, ty, tile, tile, tile * 0.29);
        Color ink = k.Light ? Painter.Mix(accent, Colors.Black, 0.25) : Painter.Mix(accent, Colors.White, 0.22);
        var pen = Painter.Stroke(Painter.Br(ink), Math.Max(1.3, tile * 0.068));
        double cx = x + tile / 2, cyy = cy;
        if (kind == "speedo")
        {
            // Спидометр: дуга и стрелка.
            double r = tile * 0.24;
            var geo = new StreamGeometry();
            using (var g = geo.Open())
            {
                g.BeginFigure(new Point(cx - r, cyy + r * 0.42), false, false);
                g.ArcTo(new Point(cx + r, cyy + r * 0.42), new Size(r * 1.03, r * 1.03), 0, true, SweepDirection.Clockwise, true, true);
            }
            geo.Freeze();
            p.Dc.DrawGeometry(null, pen, geo);
            p.Dc.DrawLine(pen, new Point(cx, cyy + r * 0.26), new Point(cx + r * 0.55, cyy - r * 0.42));
        }
        else if (kind == "gpu")
        {
            double bw = tile * 0.56, bh = tile * 0.38;
            double bx = cx - bw / 2, by = cyy - tile * 0.235;
            var rp = new RectangleGeometry(new Rect(bx, by, bw, bh), tile * 0.075, tile * 0.075);
            p.Dc.DrawGeometry(null, pen, rp);
            // Небольшой индикатор видеокарты внутри.
            double r2 = tile * 0.06;
            p.Dc.DrawEllipse(Painter.Br(ink), null, new Point(cx - bw * 0.24, cyy - tile * 0.02), r2, r2);
            p.Dc.DrawLine(pen, new Point(cx - bw * 0.06, cyy - tile * 0.045), new Point(cx + bw * 0.26, cyy - tile * 0.045));
            p.Dc.DrawLine(pen, new Point(cx, by + bh), new Point(cx, by + bh + tile * 0.075));
            p.Dc.DrawLine(pen, new Point(bx + bw * 0.32, by + bh + tile * 0.075), new Point(bx + bw * 0.68, by + bh + tile * 0.075));
        }
        else if (kind is "mouse" or "keyboard" or "headphones" or "gamepad")
        {
            // В компактной полоске устройство узнаётся по своей форме: мышь, клавиатура или наушники.
            StudioDraw.DrawDeviceIcon(p, kind, ink, cx, cyy + 0.3);
        }
        else if (kind == "hid")
        {
            // Батарея: контур с выступом и заполнением.
            double bw = tile * 0.54, bh = tile * 0.30;
            double r = Math.Max(1, tile * 0.055);
            p.Dc.DrawRoundedRectangle(null, pen, new Rect(cx - bw / 2, cyy - bh / 2, bw - r, bh), r, r);
            p.Dc.DrawRoundedRectangle(Painter.Br(ink), null, new Rect(cx - bw / 2 + bw - r + 1.2, cyy - bh * 0.22, r, bh * 0.44), r * 0.4, r * 0.4);
            double fill = Math.Max(0, (bw - r - tile * 0.14) * 0.78);
            p.Dc.DrawRoundedRectangle(Painter.Br(ink), null, new Rect(cx - bw / 2 + tile * 0.07, cyy - bh / 2 + tile * 0.065, Math.Max(tile * 0.07, fill), bh - tile * 0.13), r * 0.6, r * 0.6);
        }
        else
        {
            double s = tile * 0.39;
            var rp = new RectangleGeometry(new Rect(cx - s / 2, cyy - s / 2, s, s), tile * 0.07, tile * 0.07);
            p.Dc.DrawGeometry(null, pen, rp);
            double i = s * 0.38;
            p.RoundRect(Painter.Br(ink), null, 0, cx - i / 2, cyy - i / 2, i, i, tile * 0.03);
            double off = s / 2, step = s / 4, pinLen = tile * 0.075;
            for (int j = 0; j < 3; j++)
            {
                double d = -off + j * step;
                p.Dc.DrawLine(pen, new Point(cx + d, cyy - off), new Point(cx + d, cyy - off - pinLen));
                p.Dc.DrawLine(pen, new Point(cx + d, cyy + off), new Point(cx + d, cyy + off + pinLen));
                p.Dc.DrawLine(pen, new Point(cx - off, cyy + d), new Point(cx - off - pinLen, cyy + d));
                p.Dc.DrawLine(pen, new Point(cx + off, cyy + d), new Point(cx + off + pinLen, cyy + d));
            }
        }
    }
}
