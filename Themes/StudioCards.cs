using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using Brush = System.Windows.Media.Brush;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using FontWeight = System.Windows.FontWeight;
using FontWeights = System.Windows.FontWeights;

namespace PulseEye.Themes;

internal enum StudioCardKind { Gpu, Cpu, Ram, Fps, Storage, Board, Network }

/// <summary>
/// Новое поколение вертикальных карточек. В отличие от прежнего движка контент рисуется
/// прямо в фактическом размере окна: строки получают всю высоту, колонки — всю ширину.
/// Когда карточки уже не помещаются читаемо, включается плотная плиточная сводка.
/// </summary>
internal sealed class StudioCardTheme : WidgetTheme
{
    private const double NaturalWidth = 344;
    private const double RowGap = 8;
    private readonly ThemeSpec _spec;
    private readonly StudioLook _k;
    private Rect? _toggle, _hide, _center, _battery;
    public StudioCardTheme(ThemeSpec spec)
    {
        _spec = spec;
        _k = StudioLook.From(spec);
    }

    public override string Id => _spec.Id;
    public override string Name => _spec.Name;
    public override string Description => _spec.Description;
    public override double Width => NaturalWidth;
    public override Color PreviewTop => _spec.BgTop;
    public override Color PreviewBottom => _spec.BgBottom;
    public override Color PreviewAccent => _spec.Accent;
    public override double PreviewCornerRadius => _spec.Radius;
    public override Color GripColor => _spec.Light ? Color.FromArgb(175, 100, 116, 139) : Color.FromArgb(165, 203, 213, 225);
    public override Rect? ToggleButtonBounds(SensorSnapshot s, AppSettings cfg, double ppd) => _toggle;
    public override Rect? HideButtonBounds(SensorSnapshot s, AppSettings cfg, double ppd) => _hide;
    public override Rect? CenterButtonBounds(SensorSnapshot s, AppSettings cfg, double ppd) => _center;
    public override Rect? BatteryButtonBounds(SensorSnapshot s, AppSettings cfg, double ppd) => _battery;

    private sealed record Group(StudioCardKind Kind, double NaturalHeight, int Priority, int Flags);

    private static bool On(AppSettings cfg, MetricKind k) => cfg.IsEnabled(k);

    private sealed class Plan
    {
        public List<Group> Groups = new();
    }

    private Plan Build(SensorSnapshot s, AppSettings cfg)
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
        int Bits(params (MetricKind K, int Bit)[] items)
        {
            int bits = 0;
            foreach (var (mk, b) in items) if (On(cfg, mk)) bits |= b;
            return bits;
        }

        var plan = new Plan();
        // Флаги карточек: для каждой группы младшие биты — основные показатели, старшие — дополнительные.
        bool gMain = On(cfg, MetricKind.GpuLoad) || On(cfg, MetricKind.GpuTemp);
        bool gExtra = On(cfg, MetricKind.GpuMemory) || On(cfg, MetricKind.GpuPower) || On(cfg, MetricKind.GpuHotspot);
        if (gMain || gExtra)
        {
            int bits = Bits((MetricKind.GpuLoad, 1), (MetricKind.GpuTemp, 2), (MetricKind.GpuMemory, 4), (MetricKind.GpuPower, 8), (MetricKind.GpuHotspot, 16));
            double h = 90 + (gMain && gExtra ? 20 : 0) + (gMain ? 0 : 4);
            plan.Groups.Add(new Group(StudioCardKind.Gpu, h, PriorityFor(MetricKind.GpuLoad, MetricKind.GpuTemp, MetricKind.GpuHotspot, MetricKind.GpuMemory, MetricKind.GpuPower), bits));
        }
        bool cMain = On(cfg, MetricKind.CpuLoad) || On(cfg, MetricKind.CpuTemp);
        bool cCores = On(cfg, MetricKind.CpuCores);
        if (cMain || cCores)
        {
            int bits = Bits((MetricKind.CpuLoad, 1), (MetricKind.CpuTemp, 2), (MetricKind.CpuCores, 4));
            double h = 90 + (cMain && cCores ? 56 : 0) + (cCores && !cMain ? 6 : 0);
            plan.Groups.Add(new Group(StudioCardKind.Cpu, h, PriorityFor(MetricKind.CpuLoad, MetricKind.CpuTemp, MetricKind.CpuCores), bits));
        }
        bool rUse = On(cfg, MetricKind.RamUsage), rSpeed = On(cfg, MetricKind.RamSpeed);
        if (rUse || rSpeed)
        {
            int bits = Bits((MetricKind.RamUsage, 1), (MetricKind.RamSpeed, 2));
            double h = rUse && rSpeed ? 104 : (rUse ? 88 : 78);
            plan.Groups.Add(new Group(StudioCardKind.Ram, h, PriorityFor(MetricKind.RamUsage, MetricKind.RamSpeed), bits));
        }
        if (On(cfg, MetricKind.Fps))
            plan.Groups.Add(new Group(StudioCardKind.Fps, 90, PriorityFor(MetricKind.Fps), 1));
        bool sTemp = On(cfg, MetricKind.SsdTemp), sLoad = On(cfg, MetricKind.SsdLoad);
        if (sTemp || sLoad)
        {
            int disks = s.Disks.Count(d => cfg.IsDiskVisible(d.Index));
            // Если накопителей ещё нет в первом снимке, место под карточку всё равно резервируем.
            double rowsHeight = 46 + 22 * (disks == 0 ? 1 : disks);
            plan.Groups.Add(new Group(StudioCardKind.Storage, Math.Min(170, Math.Max(82, rowsHeight)), PriorityFor(MetricKind.SsdTemp, MetricKind.SsdLoad), Bits((MetricKind.SsdTemp, 1), (MetricKind.SsdLoad, 2))));
        }
        if (On(cfg, MetricKind.MoboTemp))
            plan.Groups.Add(new Group(StudioCardKind.Board, 76, PriorityFor(MetricKind.MoboTemp), 1));
        bool nNet = On(cfg, MetricKind.Network), nPing = On(cfg, MetricKind.Ping);
        if (nNet || nPing)
            plan.Groups.Add(new Group(StudioCardKind.Network, nNet && nPing ? 92 : 76, PriorityFor(MetricKind.Network, MetricKind.Ping), Bits((MetricKind.Network, 1), (MetricKind.Ping, 2))));
        return plan;
    }

    public override double Measure(SensorSnapshot s, AppSettings cfg)
    {
        if (cfg.Compact) return CompactHeight;
        var groups = Build(s, cfg).Groups.OrderBy(g => g.Priority).ThenBy(g => (int)g.Kind).ToList();
        double sum = groups.Sum(g => g.NaturalHeight) + RowGap * Math.Max(0, groups.Count - 1);
        return StudioDraw.ExpandedMeasure(sum, s, cfg);
    }

    public override void Render(DrawingContext dc, double width, double height, SensorSnapshot s, AppSettings cfg, double ppd)
    {
        var p = new Painter(dc, ppd);
        if (cfg.Compact)
        {
            StudioCompact.Render(p, width, height, s, cfg, _k);
            _toggle = StudioCompact.Toggle;
            _hide = StudioCompact.Hide;
            _center = StudioCompact.Center;
            _battery = StudioCompact.Battery;
            return;
        }
        StudioDraw.Backdrop(p, _k, width, height, cfg);
        var header = StudioDraw.Header(p, _k, width, height, s, cfg);
        _toggle = header.Toggle;
        _hide = header.Hide;
        _center = header.Center;
        _battery = null;
        var groups = Build(s, cfg).Groups.OrderBy(g => g.Priority).ThenBy(g => (int)g.Kind).ToList();
        double x0 = header.Pad, y0 = header.ContentTop, w = width - 2 * header.Pad, h = height - header.ContentTop - header.Bottom;
        if (w < 40 || h < 24) return;
        if (groups.Count == 0)
        {
            p.DrawTextCenteredIn("Нет выбранных показателей", width / 2, y0 + h / 2, 11, Painter.Br(_k.Muted), FontWeights.SemiBold, "Segoe UI", Math.Max(20, w));
            return;
        }

        int cols = Math.Clamp((int)Math.Floor((w + RowGap) / 324), 1, groups.Count);
        int rows = (int)Math.Ceiling(groups.Count / (double)cols);
        double[] rowNat = new double[rows];
        for (int r = 0; r < rows; r++)
        {
            double m = 0;
            for (int c = 0; c < cols; c++)
            {
                int idx = r * cols + c;
                if (idx < groups.Count) m = Math.Max(m, groups[idx].NaturalHeight);
            }
            rowNat[r] = m;
        }
        double sumNat = rowNat.Sum();
        double freeH = h - RowGap * (rows - 1);
        // Запас 16% нужен для читаемых подписей. Если его нет — плиточная сводка заполнит окно целиком.
        if (freeH < sumNat * 0.84 || freeH < rows * 54)
        {
            StudioDense.Render(p, _k, x0, y0, w, h, s, cfg);
            return;
        }

        double scale = freeH / sumNat;
        double y = y0;
        for (int r = 0; r < rows; r++)
        {
            double rh = rowNat[r] * scale;
            int start = r * cols;
            int count = Math.Min(cols, groups.Count - start);
            double cw = (w - RowGap * (count - 1)) / count;
            double x = x0;
            for (int c = 0; c < count; c++)
            {
                var g = groups[start + c];
                var card = new Rect(x, y, cw, rh);
                switch (g.Kind)
                {
                    case StudioCardKind.Gpu: DrawGpu(p, card, s, cfg, g.Flags); break;
                    case StudioCardKind.Cpu: DrawCpu(p, card, s, cfg, g.Flags); break;
                    case StudioCardKind.Ram: DrawRam(p, card, s, cfg, g.Flags); break;
                    case StudioCardKind.Fps: DrawFps(p, card, s, cfg); break;
                    case StudioCardKind.Storage: DrawStorage(p, card, s, cfg, g.Flags == 0 ? 3 : g.Flags); break;
                    case StudioCardKind.Board: DrawBoard(p, card, s, cfg); break;
                    case StudioCardKind.Network: DrawNetwork(p, card, s, cfg, g.Flags); break;
                }
                x += cw + RowGap;
            }
            y += rh + RowGap;
        }
    }

    // ---------- helpers ----------
    private (Brush primary, Brush muted, Brush dim) Ink => (Painter.Br(_k.Text), Painter.Br(_k.Muted), Painter.Br(_k.Dim));
    private static string MemoryText(double used, double total) => Loc.Format("{0} / {1} ГБ", Fmt.N(used, "0.0"), Fmt.N(total, "0.0"));
    private static string TempText(double value) => Fmt.N(value) + "°C";
    private static Color Series(StudioLook k, Color accent, Color accent2)
    {
        var c = Painter.Mix(accent, accent2, 0.25);
        return k.Light ? Painter.Mix(c, Colors.Black, 0.08) : Painter.Mix(c, Colors.White, 0.08);
    }
    private void BadgeLabel(Painter p, Rect card, SensorSnapshot s, AppSettings cfg, double pad, Color accent, string badge, string title)
    {
        double x = card.X + pad, y = card.Y + Math.Min(pad, 10);
        // Компактная цветная плашка группы — как маленький жетон устройства.
        var tf = p.MakeText(badge, _k.Horizon ? 7.6 : 8.1, Painter.Br(_k.Light ? Painter.Mix(accent, Colors.Black, 0.22) : Painter.Mix(accent, Colors.White, 0.45)), FontWeights.Bold, "Segoe UI");
        double bw = Math.Min(48, Math.Max(25, tf.Width + 11)), bh = _k.Horizon ? 16.5 : 17;
        p.RoundRect(StudioDraw.Gradient(StudioDraw.A(accent, (byte)(_k.Light ? 30 : 46)), StudioDraw.A(_k.Accent2, (byte)(_k.Light ? 18 : 24)), 35), Painter.Br(StudioDraw.A(accent, (byte)(_k.Light ? 95 : 100))), 1, x, y, bw, bh, 5.5);
        p.DrawTextCenteredIn(badge, x + bw / 2, y + bh / 2, _k.Horizon ? 7.6 : 8.1, Painter.Br(_k.Light ? Painter.Mix(accent, Colors.Black, 0.22) : Painter.Mix(accent, Colors.White, 0.45)), FontWeights.Bold, "Segoe UI", bw - 4);
        double tx = x + bw + 7;
        var titleBrush = Painter.Br(_k.Text);
        double ts = _k.Horizon ? 11.0 : 12.0;
        bool dots = card.Width >= 250 && !_k.Light;
        p.DrawText(title, tx, y + (bh - ts * 1.32) / 2, ts, titleBrush, FontWeights.Bold, "Segoe UI", Math.Max(8, card.Right - pad - tx - (dots ? 24 : 0)));
        // Декор: три затухающие точки в правом верхнем углу карточки.
        if (dots)
            StudioDraw.Dots(p, card.Right - pad - 10, y + bh / 2, 22, accent, _k.Accent2);
    }

    // ---------- GPU ----------
    private void DrawGpu(Painter p, Rect card, SensorSnapshot s, AppSettings cfg, int bits)
    {
        bool gLoad = (bits & 1) != 0, gTemp = (bits & 2) != 0, gMem = (bits & 4) != 0, gPow = (bits & 8) != 0, gHot = (bits & 16) != 0;
        bool main = gLoad || gTemp;
        double pad = _k.Horizon ? 13 : 14, topPad = Math.Clamp(card.Height * 0.11, 6, 11);
        var accent = Painter.Col(45, 212, 191);
        StudioDraw.Card(p, _k, card.X, card.Y, card.Width, card.Height, accent, Math.Min(_k.CardRadius, card.Width * 0.14), true);
        double x = card.X + pad, right = card.Right - pad, bottom = card.Bottom - topPad;
        double cy = card.Y + topPad + 25;
        BadgeLabel(p, card, s, cfg, pad, accent, "GPU", s.GpuTitle);
        if (!main)
        {
            DrawExtras(p, x, card.Y + topPad + 30, card.Width - 2 * pad, bottom - card.Y - topPad - 30, s, gMem, gPow, gHot, (gMem ? 1 : 0) + (gPow ? 1 : 0) + (gHot ? 1 : 0) >= 2 ? 1 : 0);
            return;
        }
        double extrasH = (gMem || gPow || gHot) ? 20 : 0;
        double mainBottom = bottom - (extrasH > 0 ? extrasH + 5 : 0);
        double avail = Math.Max(8, mainBottom - cy);
        double bigSize = Math.Clamp(avail * 0.66, 18, 29);
        double numRight = x;
        if (gLoad)
        {
            string text = s.GpuOk ? Fmt.N(Math.Round(s.GpuLoad)) + "%" : "—";
            var brush = Painter.Br(s.GpuOk ? _k.Text : _k.Dim);
            numRight = x + p.DrawText(text, x, cy - 2, bigSize, brush, FontWeights.Bold, _k.Num);
        }
        if (gTemp)
        {
            bool ok = s.GpuTempOk;
            string lab = ok ? Loc.T("Температура") : s.GpuOk ? Loc.T("датчик недоступен") : Loc.T(s.GpuStatus);
            var labBrush = Painter.Br(_k.Muted);
            double labY = cy + 1;
            p.DrawTextRight(lab, right, labY, _k.Horizon ? 8.4 : 8.0, labBrush, FontWeights.SemiBold, "Segoe UI", right - Math.Max(x, numRight + 12));
            string val = ok ? TempText(s.GpuTemp) : "—";
            var vc = ok ? Painter.TempColor(s.GpuTemp) : _k.Dim;
            p.DrawTextRight(val, right, cy + 14, Math.Clamp(bigSize * 0.72, 15, 20.5), Painter.Br(vc), FontWeights.Bold, _k.Num);
        }
        if (gLoad)
        {
            // График нагрузки занимает свободную середину карточки и подстраивается под её ширину.
            double graphLeft = Math.Max(x + bigSize * (gLoad ? 1.55 : 0), numRight + 14);
            double graphRight = gTemp ? right - 92 : right - 4;
            if (graphRight - graphLeft >= 38)
            {
                double gh = Math.Clamp(avail * 0.62, 10, 31);
                double gy = cy + (avail - gh) / 2 + 2;
                if (s.GpuOk && s.GpuHistory.Length >= 2)
                    p.Sparkline(s.GpuHistory, graphLeft, gy, graphRight - graphLeft, gh, accent);
                else
                    p.Dc.DrawLine(Painter.Stroke(Painter.Br(_k.Dim), 1.2), new Point(graphLeft, gy + gh / 2), new Point(graphRight, gy + gh / 2));
            }
        }
        if (extrasH > 0)
            DrawExtras(p, x, bottom - extrasH + 1, card.Width - 2 * pad, extrasH, s, gMem, gPow, gHot, 0);
    }

    private void DrawExtras(Painter p, double x, double y, double w, double h, SensorSnapshot s, bool gMem, bool gPow, bool gHot, int mode)
    {
        if (!gMem && !gPow && !gHot) return;
        double gap = 7;
        bool hotOk = s.GpuHotspotC.HasValue;
        Color hotColor = hotOk ? Painter.TempColor(s.GpuHotspotC!.Value) : _k.Dim;
        if (mode == 1)
        {
            int n = (gMem ? 1 : 0) + (gPow ? 1 : 0) + (gHot ? 1 : 0);
            double cw = (w - gap * (n - 1)) / Math.Max(1, n);
            int col = 0;
            if (gMem) { DrawInfo(p, x + col++ * (cw + gap), y, cw, h, Loc.T("Видеопамять"), s.GpuMemTotalMb > 0 ? MemoryText(s.GpuMemUsedMb / 1024.0, s.GpuMemTotalMb / 1024.0) : "—", _k.Text, 0.45); }
            if (gHot) { DrawInfo(p, x + col++ * (cw + gap), y, cw, h, "GPU Hotspot", hotOk ? TempText(s.GpuHotspotC!.Value) : "—", hotOk ? hotColor : _k.Dim, 0.45); }
            if (gPow) { DrawInfo(p, x + col * (cw + gap), y, cw, h, Loc.T("Питание ГП"), s.GpuPowerW > 0 ? Loc.Format("{0} Вт", Fmt.N(s.GpuPowerW)) : "—", _k.Text, 0.45); }
            return;
        }
        int extraCount = (gMem ? 1 : 0) + (gPow ? 1 : 0) + (gHot ? 1 : 0);
        // Видеопамяти нужна чуть большая капсула, остальные делят оставшееся место поровну.
        double memW = gMem ? (extraCount == 1 ? Math.Min(w, 178) : extraCount == 2 ? Math.Min(w, 142) : Math.Min(118, w * 0.39)) : 0;
        int others = extraCount - (gMem ? 1 : 0);
        double restW = w - (gMem ? memW + (others > 0 ? gap : 0) : 0);
        double smallW = others > 0 ? (restW - gap * (others - 1)) / others : 0;
        double xPos = x;
        if (gMem)
        {
            string text = s.GpuMemTotalMb > 0 ? MemoryText(s.GpuMemUsedMb / 1024.0, s.GpuMemTotalMb / 1024.0) : "—";
            p.RoundRect(Painter.Br(StudioDraw.A(_k.Text, (byte)(_k.Light ? 15 : 22))), Painter.Br(StudioDraw.A(accent_teal, (byte)(_k.Light ? 70 : 70))), 0.9, xPos, y, memW, h, 6);
            p.DrawText("VRAM", xPos + 7, y + (h - 8.1 * 1.3) / 2, 7.6, Painter.Br(_k.Light ? Painter.Mix(accent_teal, Colors.Black, 0.3) : Painter.Mix(accent_teal, Colors.White, 0.3)), FontWeights.Bold, "Segoe UI");
            p.DrawTextRight(text, xPos + memW - 7, y + (h - 8.5 * 1.3) / 2, 8.5, Painter.Br(s.GpuMemTotalMb > 0 ? _k.Text : _k.Dim), FontWeights.SemiBold, "Bahnschrift", memW - 45);
            xPos += memW + gap;
        }
        if (gHot && smallW > 20)
        {
            Color edge = hotOk ? hotColor : _k.Muted;
            p.RoundRect(Painter.Br(StudioDraw.A(_k.Text, (byte)(_k.Light ? 15 : 22))), Painter.Br(StudioDraw.A(edge, (byte)82)), 0.9, xPos, y, smallW, h, 6);
            p.DrawText("HOT", xPos + 6, y + (h - 7.6 * 1.3) / 2, 7.3, Painter.Br(_k.Light ? Painter.Mix(edge, Colors.Black, 0.25) : Painter.Mix(edge, Colors.White, 0.25)), FontWeights.Bold, "Segoe UI");
            string val = hotOk ? Fmt.N(s.GpuHotspotC!.Value) + "°" : "—";
            p.DrawTextRight(val, xPos + smallW - 6, y + (h - 9.2 * 1.3) / 2, 9.2, Painter.Br(hotOk ? hotColor : _k.Dim), FontWeights.Bold, "Bahnschrift", smallW - 32);
            xPos += smallW + gap;
        }
        if (gPow && smallW > 20)
        {
            double avail = Math.Min(smallW, x + w - xPos);
            p.RoundRect(Painter.Br(StudioDraw.A(_k.Text, (byte)(_k.Light ? 15 : 22))), Painter.Br(StudioDraw.A(_k.Warn, (byte)75)), 0.9, xPos, y, avail, h, 6);
            string val = s.GpuPowerW > 0 ? Loc.Format("{0} Вт", Fmt.N(s.GpuPowerW)) : "—";
            p.DrawTextCenteredIn(val, xPos + avail / 2, y + h / 2, 9.2, Painter.Br(s.GpuPowerW > 0 ? _k.Text : _k.Dim), FontWeights.SemiBold, "Bahnschrift", avail - 10);
        }
    }
    private Color accent_teal => _k.Tone(0);
    private Color accent_gpuBlue => _k.Tone(1);
    private Color accent_violet => _k.Tone(2);
    private Color accent_green => _k.Tone(3);
    private Color accent_indigo => _k.Tone(4);
    private Color accent_pink => _k.Tone(5);

    private void DrawInfo(Painter p, double x, double y, double w, double h, string label, string value, Color valueColor, double valueFraction = 0.5)
    {
        double labelSize = StudioDraw.FitSize(p, label, w, 8.8, 7, FontWeights.SemiBold, "Segoe UI");
        p.DrawText(label, x, y, labelSize, Painter.Br(_k.Muted), FontWeights.SemiBold, "Segoe UI", w);
        double size = StudioDraw.FitSize(p, value, w - 6, Math.Clamp(h * valueFraction, 14, 29), 9, FontWeights.Bold, _k.Num);
        p.DrawText(value, x, y + 15, size, Painter.Br(valueColor), FontWeights.Bold, _k.Num, w);
    }

    // ---------- CPU ----------
    private void DrawCpu(Painter p, Rect card, SensorSnapshot s, AppSettings cfg, int bits)
    {
        bool cLoad = (bits & 1) != 0, cTemp = (bits & 2) != 0, cCores = (bits & 4) != 0;
        bool main = cLoad || cTemp;
        double pad = _k.Horizon ? 13 : 14, topPad = Math.Clamp(card.Height * 0.11, 6, 11);
        var accent = accent_gpuBlue;
        StudioDraw.Card(p, _k, card.X, card.Y, card.Width, card.Height, accent, Math.Min(_k.CardRadius, card.Width * 0.14), true);
        double x = card.X + pad, right = card.Right - pad, bottom = card.Bottom - topPad;
        double cy = card.Y + topPad + 25;
        BadgeLabel(p, card, s, cfg, pad, accent, "CPU", string.IsNullOrWhiteSpace(s.CpuName) ? Loc.T("Процессор") : s.CpuName);
        bool showCores = cCores && (main ? card.Height >= 102 : card.Height >= 68);
        if (!main && !showCores) return;
        double coresH = showCores ? (main ? Math.Clamp(card.Height * 0.27, 32, 41) : bottom - cy) : 0;
        double mainBottom = bottom - (coresH > 0 && main ? coresH + 4 : 0);
        double avail = Math.Max(8, mainBottom - cy);
        double bigSize = Math.Clamp(avail * 0.66, 18, 29);
        if (main)
        {
            double numRight = x;
            if (cLoad)
            {
                string text = Fmt.N(Math.Round(s.CpuLoad)) + "%";
                numRight = x + p.DrawText(text, x, cy - 2, bigSize, Painter.Br(_k.Text), FontWeights.Bold, _k.Num);
            }
            if (cTemp)
            {
                bool ok = s.CpuTempC.HasValue;
                string lab = ok ? Loc.T("Температура") : Loc.T(s.CpuTempStatus);
                p.DrawTextRight(lab, right, cy + 1, _k.Horizon ? 8.4 : 8.0, Painter.Br(_k.Muted), FontWeights.SemiBold, "Segoe UI", right - Math.Max(x, numRight + 10));
                double valSize = Math.Clamp(bigSize * 0.72, 15, 20.5);
                string val = ok ? TempText(s.CpuTempC!.Value) : "—";
                var vc = ok ? Painter.TempColor(s.CpuTempC!.Value) : _k.Dim;
                p.DrawTextRight(val, right, cy + 14, valSize, Painter.Br(vc), FontWeights.Bold, _k.Num);
            }
            if (cLoad)
            {
                double graphLeft = Math.Max(x + bigSize * 1.55, numRight + 14);
                double graphRight = cTemp ? right - 92 : right - 4;
                if (graphRight - graphLeft >= 38)
                {
                    double gh = Math.Clamp(avail * 0.62, 10, 31);
                    double gy = cy + (avail - gh) / 2 + 2;
                    if (s.CpuHistory.Length >= 2)
                        p.Sparkline(s.CpuHistory, graphLeft, gy, graphRight - graphLeft, gh, accent);
                    else
                        p.Dc.DrawLine(Painter.Stroke(Painter.Br(_k.Dim), 1.2), new Point(graphLeft, gy + gh / 2), new Point(graphRight, gy + gh / 2));
                }
            }
        }
        if (showCores)
            DrawCoreBars(p, x, bottom - coresH, card.Width - 2 * pad, coresH, s.CpuCores);
    }

    private void DrawCoreBars(Painter p, double x, double y, double w, double h, double[] cores)
    {
        if (cores.Length == 0) cores = Enumerable.Repeat(0.0, 16).ToArray();
        int n = cores.Length;
        int cols = w >= 230 ? 8 : 4;
        // Ниже этой высоты строки цифры попадают на полосы следующего ряда.
        const double numberRow = 9.5;
        while (cols < 16 && h / Math.Ceiling(n / (double)cols) < numberRow && w / (cols * 2) >= 14) cols *= 2;
        int rows = (int)Math.Ceiling(n / (double)cols);
        double rowH = h / Math.Max(1, rows);
        double cellW = w / cols;
        double numSize = Math.Clamp(rowH * 0.35, 6.2, 7.6);
        for (int i = 0; i < n; i++)
        {
            int col = i % cols, row = i / cols;
            double cx = x + col * cellW, ry = y + row * rowH;
            double v = Math.Clamp(cores[i], 0, 100);
            Color c = v >= 85 ? _k.Warn : v >= 60 ? Painter.Mix(accent_gpuBlue, accent_violet, 0.36) : accent_gpuBlue;
            double trackY = ry + rowH * 0.17, barH = Math.Max(2.2, Math.Min(4.6, rowH * 0.20));
            StudioDraw.Bar(p, cx, trackY, Math.Max(2, cellW - 3), barH, v / 100.0, accent_gpuBlue, _k.Horizon ? _k.Accent2 : accent_violet, StudioDraw.A(_k.Text, (byte)(_k.Light ? 24 : 24)));
            if (rowH < numberRow) continue;
            p.DrawText(Fmt.N(Math.Round(v)), cx + 0.2, ry + rowH * 0.17 + barH + Math.Max(1.2, rowH * 0.08), numSize, Painter.Br(v >= 85 ? _k.Warn : _k.Muted), FontWeights.SemiBold, "Bahnschrift", Math.Max(4, cellW - 2.5));
        }
    }

    // ---------- RAM ----------
    private void DrawRam(Painter p, Rect card, SensorSnapshot s, AppSettings cfg, int bits)
    {
        bool use = (bits & 1) != 0, speed = (bits & 2) != 0;
        double pad = _k.Horizon ? 13 : 14, topPad = Math.Clamp(card.Height * 0.11, 6, 11);
        var accent = accent_violet;
        StudioDraw.Card(p, _k, card.X, card.Y, card.Width, card.Height, accent, Math.Min(_k.CardRadius, card.Width * 0.14), true);
        double x = card.X + pad, right = card.Right - pad, bottom = card.Bottom - topPad;
        double cy = card.Y + topPad + 25;
        BadgeLabel(p, card, s, cfg, pad, accent, "RAM", "Оперативная память");
        if (!use && !speed) return;
        if (use)
        {
            bool both = speed;
            double bigSize = Math.Clamp((bottom - cy) * (both ? 0.57 : 0.66), 21, 29);
            p.DrawText(Fmt.N(Math.Round(s.RamLoadPercent)) + "%", x, cy - 2, bigSize, Painter.Br(_k.Text), FontWeights.Bold, _k.Num);
            p.DrawTextRight(MemoryText(s.RamUsedGb, s.RamTotalGb), right, cy + Math.Max(4, bigSize * 0.30), 9.1, Painter.Br(_k.Muted), FontWeights.Regular, "Segoe UI", right - x - bigSize * 1.75);
            double barY = bottom - (both ? 23 : 8);
            double barH = both ? 6 : 6;
            StudioDraw.Bar(p, x, barY, card.Width - 2 * pad, barH, s.RamLoadPercent / 100.0,
                _k.Horizon ? _k.Accent2 : accent, _k.Horizon ? _k.GlowB : _k.Accent2, StudioDraw.A(_k.Text, (byte)(_k.Light ? 20 : 30)));
            if (both)
            {
                string cfgLine = s.RamSpeedText;
                if (!string.IsNullOrWhiteSpace(s.RamConfigText)) cfgLine += " · " + s.RamConfigText;
                double inner = card.Width - 2 * pad;
                double lineW = p.DrawTextRight(cfgLine, right, bottom - 11.8, 9.0, Painter.Br(_k.Text), FontWeights.SemiBold, "Segoe UI", Math.Max(30, inner * 0.66));
                p.DrawText(Loc.T("Скорость памяти"), x, bottom - 11.2, 8.4, Painter.Br(_k.Muted), FontWeights.Regular, "Segoe UI", Math.Max(20, inner - lineW - 8));
            }
        }
        else
        {
            double bigSize = Math.Clamp((bottom - cy) * 0.66, 21, 29);
            p.DrawText(s.RamSpeedText, x, cy - 2, bigSize, Painter.Br(_k.Text), FontWeights.Bold, _k.Num);
            p.DrawTextRight(s.RamConfigText, right, bottom - 12, 9.2, Painter.Br(_k.Muted), FontWeights.SemiBold, "Segoe UI", card.Width - 2 * pad);
        }
    }

    // ---------- FPS ----------
    private void DrawFps(Painter p, Rect card, SensorSnapshot s, AppSettings cfg)
    {
        double pad = _k.Horizon ? 13 : 14, topPad = Math.Clamp(card.Height * 0.11, 6, 11);
        var accent = accent_green;
        StudioDraw.Card(p, _k, card.X, card.Y, card.Width, card.Height, accent, Math.Min(_k.CardRadius, card.Width * 0.14), true);
        double x = card.X + pad, right = card.Right - pad, bottom = card.Bottom - topPad;
        double cy = card.Y + topPad + 25;
        BadgeLabel(p, card, s, cfg, pad, accent, "FPS", Loc.T("FPS в игре"));
        double avail = Math.Max(8, bottom - cy);
        double bigSize = Math.Clamp(avail * 0.68, 20, 31);
        string val = s.FpsOk ? Fmt.N(Math.Round(s.Fps)) : "—";
        double numW = p.DrawText(val, x, cy - 2, bigSize, Painter.Br(s.FpsOk ? _k.Text : _k.Dim), FontWeights.Bold, _k.Num);
        if (s.FpsOk)
        {
            // Единица стоит на базовой линии числа, чтобы не касаться строки с 1% low под ним.
            double unitSize = Math.Clamp(bigSize * 0.34, 8.4, 10.8);
            double baseline = p.MakeText(val, bigSize, Painter.Br(_k.Text), FontWeights.Bold, _k.Num).Baseline
                - p.MakeText("FPS", unitSize, Painter.Br(_k.Muted), FontWeights.SemiBold, "Segoe UI").Baseline;
            p.DrawText("FPS", x + numW + 5, cy - 2 + baseline, unitSize, Painter.Br(_k.Muted), FontWeights.SemiBold, "Segoe UI");
            // Показываем живой 1% low, фреймтайм и вердикт ботлнека (GPU/CPU) прямо в карточке FPS.
            var subParts = new List<string>();
            if (s.Low1Fps.HasValue) subParts.Add($"1% {Fmt.N(Math.Round(s.Low1Fps.Value))}");
            if (s.FrametimeMs.HasValue) subParts.Add(Loc.Format("{0} мс", Fmt.N(s.FrametimeMs.Value, "0.0")));
            if (!string.IsNullOrEmpty(s.BottleneckLabel)) subParts.Add(Loc.T(s.BottleneckLabel));
            if (subParts.Count > 0 && bottom - (cy + bigSize) >= 12)
                p.DrawText(string.Join(" · ", subParts), x, bottom - 11.5, 7.8, Painter.Br(_k.Muted), FontWeights.SemiBold, "Segoe UI", card.Width - 2 * pad);
        }
        double innerW = card.Width - 2 * pad;
        double largest = Math.Min(180, innerW - numW - (s.FpsOk ? 44 : 12));
        if (largest >= 64)
        {
            string? label = s.FpsOk ? s.FpsLabel : Loc.T(s.FpsStatus);
            if (string.IsNullOrWhiteSpace(label)) label = s.FpsStatus;
            var acc = s.FpsOk ? accent : _k.Dim;
            double by = cy + avail / 2 + 1;
            p.DrawCaptionBadge(label, right - largest / 2, by, largest >= 120 ? 9.1 : 8.3, acc, _k.Light,
                FontWeights.SemiBold, "Segoe UI", s.FpsOk ? s.FpsAppIcon : null, largest, Math.Clamp(card.Height * 0.20, 18, 22));
        }
    }

    // ---------- Storage ----------
    private void DrawStorage(Painter p, Rect card, SensorSnapshot s, AppSettings cfg, int bits)
    {
        bool showTemp = (bits & 1) != 0, showLoad = (bits & 2) != 0;
        double pad = _k.Horizon ? 13 : 14, topPad = Math.Clamp(card.Height * 0.105, 6, 11);
        var accent = accent_indigo;
        StudioDraw.Card(p, _k, card.X, card.Y, card.Width, card.Height, accent, Math.Min(_k.CardRadius, card.Width * 0.14), true);
        var disks = s.Disks.Where(d => cfg.IsDiskVisible(d.Index)).ToList();
        double x = card.X + pad, right = card.Right - pad, bottom = card.Bottom - topPad;
        bool condensed = card.Height < 86;
        double cy;
        if (condensed)
        {
            // В сжатой карточке оставляем тонкий заголовок без плашки — строки дисков получают всё место.
            p.DrawText("SSD", x, card.Y + topPad - 1, 8.2, Painter.Br(Painter.Mix(accent, _k.Light ? Colors.Black : Colors.White, _k.Light ? 0.1 : 0.25)), FontWeights.Bold, "Segoe UI");
            if (card.Width > 190) p.DrawTextRight(string.Join("  ·  ", disks.Select(d => string.IsNullOrWhiteSpace(d.Letter) ? d.ShortModel : d.Letter)), right, card.Y + topPad - 1, 8.0, Painter.Br(_k.Dim), FontWeights.SemiBold, "Bahnschrift", card.Width * 0.55);
            cy = card.Y + topPad + 13;
        }
        else
        {
            BadgeLabel(p, card, s, cfg, pad, accent, "SSD", Loc.T("Накопители"));
            cy = card.Y + topPad + 25;
        }
        if (disks.Count == 0)
        {
            p.DrawTextCenteredIn(Loc.T("Нет данных о накопителях"), (x + right) / 2, (cy + bottom) / 2, 9.2, Painter.Br(_k.Dim), FontWeights.Regular, "Segoe UI", card.Width - 2 * pad);
            return;
        }
        double rowH = Math.Max(8, (bottom - cy) / disks.Count);
        Color[] palette = { accent, _k.Accent2, accent_teal, _k.Warn };
        bool showBar = !condensed && card.Width >= 240 && showLoad;
        for (int i = 0; i < disks.Count; i++)
        {
            var d = disks[i];
            double ry = cy + i * rowH;
            double cyRow = ry + rowH / 2;
            var col = palette[i % palette.Length];
            double tile = Math.Clamp(rowH - 4, 13, 19);
            if (tile < 13.5) tile = 13.5;
            double tileY = cyRow - tile / 2;
            var grad = StudioDraw.Gradient(Painter.Mix(col, Colors.White, 0.05), Painter.Mix(col, _k.Accent2, 0.32), 45);
            p.RoundRect(grad, null, 0, x, tileY, tile, tile, tile * 0.30);
            string letter = string.IsNullOrWhiteSpace(d.Letter) ? (i + 1).ToString(CultureInfo.InvariantCulture) : d.Letter.Trim().TrimEnd(':');
            if (letter.Length > 1) letter = letter[..1];
            p.DrawTextCenteredIn(letter, x + tile / 2, cyRow, Math.Clamp(tile * 0.50, 6.4, 8.6), Painter.Br(Colors.White), FontWeights.Bold, "Segoe UI");

            double fs = Math.Clamp(rowH * 0.40, 7.0, 9.3);
            double ty = cyRow - fs * 0.66;
            double tempReserve = showTemp ? Math.Clamp(card.Width * 0.125, 30, 40) : 0;
            double loadReserve = showLoad ? Math.Clamp(card.Width * 0.085, 24, 32) : 0;
            double barReserve = showBar ? Math.Clamp(card.Width * 0.14, 30, 48) : 0;
            double modelX = x + tile + 7;
            double modelRight = right - tempReserve - loadReserve - (loadReserve > 0 ? 7 : 0) - barReserve - (barReserve > 0 ? 7 : 0);
            string model = string.IsNullOrWhiteSpace(d.Model) ? d.ShortModel : d.Model;
            p.DrawText(model, modelX, ty, fs, Painter.Br(_k.Text), FontWeights.SemiBold, "Segoe UI", Math.Max(8, modelRight - modelX));

            double cursor = right;
            if (showTemp)
            {
                string tv = d.TempC.HasValue ? TempText(d.TempC.Value) : Loc.T("н/д");
                Color tc = d.TempC.HasValue ? Painter.TempColor(d.TempC.Value) : _k.Dim;
                p.DrawTextRight(tv, right, ty, fs, Painter.Br(tc), FontWeights.SemiBold, "Bahnschrift", tempReserve);
                cursor -= tempReserve + 4;
            }
            if (showLoad)
            {
                string lv = d.ActivityPercent.HasValue ? Fmt.N(Math.Round(d.ActivityPercent.Value)) + "%" : "—";
                bool hot = d.ActivityPercent.HasValue && d.ActivityPercent.Value >= 85;
                p.DrawTextRight(lv, cursor, ty, fs, Painter.Br(hot ? _k.Warn : _k.Text), FontWeights.SemiBold, "Bahnschrift", loadReserve);
                double valueLeft = cursor - loadReserve;
                if (showBar)
                {
                    double bw = barReserve - 5;
                    double bx = valueLeft - 6 - bw;
                    double fr = d.ActivityPercent.HasValue ? d.ActivityPercent.Value / 100.0 : 0;
                    StudioDraw.Bar(p, bx, cyRow - 2.2, bw, 4.4, fr, accent_teal, _k.Accent2, StudioDraw.A(_k.Text, (byte)(_k.Light ? 22 : 26)));
                    if (fr > 0)
                        p.Dc.DrawEllipse(Painter.Br(Painter.Mix(col, Colors.White, _k.Light ? 0.0 : 0.25)), null, new Point(bx + bw * Math.Clamp(fr, 0, 1), cyRow), 2.3, 2.3);
                }
            }
        }
    }

    // ---------- Board ----------
    private void DrawBoard(Painter p, Rect card, SensorSnapshot s, AppSettings cfg)
    {
        double pad = _k.Horizon ? 13 : 14, topPad = Math.Clamp(card.Height * 0.11, 6, 11);
        var accent = accent_pink;
        StudioDraw.Card(p, _k, card.X, card.Y, card.Width, card.Height, accent, Math.Min(_k.CardRadius, card.Width * 0.14), true);
        double x = card.X + pad, right = card.Right - pad, bottom = card.Bottom - topPad;
        double cy = card.Y + topPad + 25;
        BadgeLabel(p, card, s, cfg, pad, accent, "MB", Loc.T("Материнская плата"));
        double avail = Math.Max(8, bottom - cy);
        bool ok = s.BoardTempC.HasValue;
        double bigSize = Math.Clamp(avail * 0.69, 19, 25);
        p.DrawText(ok ? TempText(s.BoardTempC!.Value) : Loc.T("н/д"), x, cy - 1, bigSize, Painter.Br(ok ? Painter.TempColor(s.BoardTempC!.Value) : _k.Dim), ok ? FontWeights.Bold : FontWeights.SemiBold, ok ? _k.Num : "Segoe UI");
        string status = ok ? Loc.T("Датчик материнской платы") : Loc.T(s.BoardStatus);
        p.DrawTextRight(status, right, cy + Math.Max(5, avail * 0.40), 8.4, Painter.Br(_k.Muted), FontWeights.Regular, "Segoe UI", card.Width * 0.56);
    }

    // ---------- Network & Ping ----------
    private void DrawNetwork(Painter p, Rect card, SensorSnapshot s, AppSettings cfg, int bits)
    {
        bool showNet = (bits & 1) != 0, showPing = (bits & 2) != 0;
        double pad = _k.Horizon ? 13 : 14, topPad = Math.Clamp(card.Height * 0.11, 6, 11);
        var accent = _k.Tone(1);
        StudioDraw.Card(p, _k, card.X, card.Y, card.Width, card.Height, accent, Math.Min(_k.CardRadius, card.Width * 0.14), false);
        double x = card.X + pad, right = card.Right - pad, bottom = card.Bottom - topPad;
        double cy = card.Y + topPad + 25;
        string title = !string.IsNullOrWhiteSpace(s.NetAdapterName) ? s.NetAdapterName : Loc.T("Сеть и пинг");
        BadgeLabel(p, card, s, cfg, pad, accent, "NET", title);
        double avail = Math.Max(8, bottom - cy);
        double bigSize = Math.Clamp(avail * 0.56, 15, 22);
        double uploadW = 0;
        if (showNet)
        {
            string dl = s.NetOk ? $"↓ {Fmt.N(s.NetDownMbps, s.NetDownMbps >= 100 ? "0" : "0.0")}" : "↓ —";
            string ul = "↑ " + (s.NetOk ? Loc.Format("{0} Мбит/с", Fmt.N(s.NetUpMbps, s.NetUpMbps >= 100 ? "0" : "0.0")) : "—");
            p.DrawText(dl, x, cy, bigSize, Painter.Br(s.NetOk ? _k.Text : _k.Dim), FontWeights.Bold, _k.Num);
            uploadW = p.DrawText(ul, x, cy + bigSize * 1.15, Math.Clamp(bigSize * 0.56, 9, 12), Painter.Br(_k.Muted), FontWeights.SemiBold, _k.Num, right - x);
        }
        if (showPing)
        {
            string pVal = s.PingOk && s.PingMs.HasValue ? Loc.Format("{0} мс", Fmt.N(Math.Round(s.PingMs.Value))) : "—";
            string quality = Loc.Format("±{0} мс · потери {1}%", Fmt.N(s.JitterMs ?? 0, "0.0"), Fmt.N(s.PacketLossPercent, "0.#"));
            Color pCol = !s.PingOk || !s.PingMs.HasValue ? _k.Dim
                : s.PacketLossPercent >= 3 || s.PingMs.Value >= 120 ? _k.Bad
                : s.PacketLossPercent > 0 || s.PingMs.Value >= 65 ? _k.Warn : _k.Good;
            if (showNet)
            {
                p.DrawTextRight(pVal, right, cy, bigSize, Painter.Br(pCol), FontWeights.Bold, _k.Num);
                string sub = s.PingOk ? quality : s.PingHost;
                p.DrawTextRight(sub, right, cy + bigSize * 1.15, Math.Clamp(bigSize * 0.50, 8.2, 10.5), Painter.Br(_k.Muted), FontWeights.SemiBold, "Segoe UI", Math.Max(20, right - x - uploadW - 10));
            }
            else
            {
                p.DrawText(pVal, x, cy, bigSize, Painter.Br(pCol), FontWeights.Bold, _k.Num);
                string sub = s.PingOk ? s.PingHost + " · " + quality : s.PingHost;
                p.DrawTextRight(sub, right, cy + Math.Max(4, avail * 0.35), 8.6, Painter.Br(_k.Muted), FontWeights.SemiBold, "Segoe UI", card.Width * 0.62);
            }
        }
    }
}
