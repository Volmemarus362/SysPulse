using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using FontWeights = System.Windows.FontWeights;

namespace PulseEye.Themes;

internal enum DenseVisual { Value, Cores }
internal sealed record DenseItem(string Label, string Value, Color ValueColor, Color Accent, DenseVisual Visual = DenseVisual.Value, double[]? Cores = null);

/// <summary>
/// Плотная плиточная сводка. Включается, когда классические карточки уже не помещаются
/// в окно без обрезки. Каждая плитка перерисовывается в своём реальном размере, сетка
/// занимает всю доступную площадь — без полей-пустот и уменьшенных скриншотов внутри окна.
/// </summary>
internal static class StudioDense
{
    private static List<DenseItem> Build(SensorSnapshot s, AppSettings cfg, StudioLook k)
    {
        var items = new List<DenseItem>();
        foreach (var metric in cfg.MetricOrder)
        {
            if (!Enum.TryParse<MetricKind>(metric, out var kind) || !cfg.IsEnabled(kind)) continue;
            switch (kind)
            {
                case MetricKind.GpuLoad:
                    items.Add(new(Loc.T("ГП · ЗАГРУЗКА"), s.GpuOk ? Fmt.N(Math.Round(s.GpuLoad)) + "%" : "—", s.GpuOk ? k.Text : k.Dim, k.Tone(0)));
                    break;
                case MetricKind.GpuTemp:
                    items.Add(new(Loc.T("ГП · ТЕМП."), s.GpuTempOk ? Fmt.N(s.GpuTemp) + "°C" : "—", s.GpuTempOk ? Painter.TempColor(s.GpuTemp) : k.Dim, k.Tone(0)));
                    break;
                case MetricKind.GpuHotspot:
                    items.Add(new(Loc.T("ГП · HOTSPOT"), s.GpuHotspotC.HasValue ? Fmt.N(s.GpuHotspotC.Value) + "°C" : "—", s.GpuHotspotC.HasValue ? Painter.TempColor(s.GpuHotspotC.Value) : k.Dim, k.Tone(6)));
                    break;
                case MetricKind.GpuMemory:
                    items.Add(new(Loc.T("ВИДЕОПАМЯТЬ"), s.GpuOk && s.GpuMemTotalMb > 0 ? Loc.Format("{0} ГБ", Fmt.N(s.GpuMemUsedMb / 1024.0, "0.0")) : "—", s.GpuOk && s.GpuMemTotalMb > 0 ? k.Text : k.Dim, k.Tone(0)));
                    break;
                case MetricKind.GpuPower:
                    items.Add(new(Loc.T("ГП · МОЩНОСТЬ"), s.GpuPowerW > 0 ? Loc.Format("{0} Вт", Fmt.N(s.GpuPowerW)) : "—", s.GpuPowerW > 0 ? k.Text : k.Dim, Painter.Col(251, 146, 60)));
                    break;
                case MetricKind.CpuLoad:
                    items.Add(new(Loc.T("ЦП · ЗАГРУЗКА"), Fmt.N(Math.Round(s.CpuLoad)) + "%", k.Text, k.Tone(1)));
                    break;
                case MetricKind.CpuTemp:
                    items.Add(new(Loc.T("ЦП · ТЕМП."), s.CpuTempC.HasValue ? Fmt.N(s.CpuTempC.Value) + "°C" : "—", s.CpuTempC.HasValue ? Painter.TempColor(s.CpuTempC.Value) : k.Dim, k.Tone(1)));
                    break;
                case MetricKind.CpuCores:
                    double avg = s.CpuCores.Length > 0 ? s.CpuCores.Average() : s.CpuLoad;
                    items.Add(new(Loc.T("ЦП · ЯДРА"), Fmt.N(Math.Round(avg)) + "%", k.Text, k.Horizon ? k.Accent2 : k.Tone(2), DenseVisual.Cores, s.CpuCores.Length > 0 ? s.CpuCores : null));
                    break;
                case MetricKind.RamUsage:
                    items.Add(new(Loc.T("ОЗУ · ЗАНЯТО"), Fmt.N(Math.Round(s.RamLoadPercent)) + "%", k.Text, k.Tone(2)));
                    break;
                case MetricKind.RamSpeed:
                    string sp = s.RamSpeedText.Replace(" MT/s", "", StringComparison.OrdinalIgnoreCase);
                    items.Add(new(Loc.T("ОЗУ · MT/S"), string.IsNullOrWhiteSpace(sp) ? "—" : sp, string.IsNullOrWhiteSpace(sp) ? k.Dim : k.Text, k.Tone(2)));
                    break;
                case MetricKind.Fps:
                    items.Add(new("FPS", s.FpsOk ? Fmt.N(Math.Round(s.Fps)) : "—", s.FpsOk ? k.Text : k.Dim, k.Tone(3)));
                    break;
                case MetricKind.MoboTemp:
                    items.Add(new(Loc.T("ПЛАТА · ТЕМП."), s.BoardTempC.HasValue ? Fmt.N(s.BoardTempC.Value) + "°C" : "—", s.BoardTempC.HasValue ? Painter.TempColor(s.BoardTempC.Value) : k.Dim, k.Tone(5)));
                    break;
                case MetricKind.Network:
                    items.Add(new(Loc.T("СЕТЬ · МБИТ/С"), s.NetOk ? $"↓{Fmt.N(s.NetDownMbps, "0.#")} ↑{Fmt.N(s.NetUpMbps, "0.#")}" : "—", s.NetOk ? k.Text : k.Dim, k.Tone(1)));
                    break;
                case MetricKind.Ping:
                    Color pCol = !s.PingOk || !s.PingMs.HasValue ? k.Dim : s.PacketLossPercent >= 3 || s.PingMs.Value >= 120 ? k.Bad : s.PingMs.Value >= 65 ? k.Warn : k.Good;
                    items.Add(new(Loc.T("ПИНГ"), s.PingOk && s.PingMs.HasValue ? Loc.Format("{0} мс", Fmt.N(Math.Round(s.PingMs.Value))) : "—", pCol, k.Tone(3)));
                    break;
            }
        }
        var disks = s.Disks.Where(d => cfg.IsDiskVisible(d.Index)).ToList();
        for (int d = 0; d < disks.Count; d++)
        {
            var disk = disks[d];
            string letter = string.IsNullOrWhiteSpace(disk.Letter) ? (d + 1).ToString(CultureInfo.InvariantCulture) : disk.Letter.Trim().TrimEnd(':');
            Color accent = (d % 3) == 0 ? k.Tone(4) : (d % 3 == 1 ? k.Tone(3) : k.Tone(0));
            if (cfg.IsEnabled(MetricKind.SsdLoad))
                items.Add(new($"{letter} · SSD", disk.ActivityPercent.HasValue ? Fmt.N(Math.Round(disk.ActivityPercent.Value)) + "%" : "—", disk.ActivityPercent.HasValue ? (disk.ActivityPercent.Value >= 85 ? k.Warn : k.Text) : k.Dim, accent));
            if (cfg.IsEnabled(MetricKind.SsdTemp))
                items.Add(new(letter + " · " + Loc.T("ТЕМП."), disk.TempC.HasValue ? Fmt.N(disk.TempC.Value) + "°C" : "—", disk.TempC.HasValue ? Painter.TempColor(disk.TempC.Value) : k.Dim, accent));
        }
        // Порядок дисковых датчиков сохраняет порядок пользователя: активность раньше температуры,
        // если обе включены; это единый компактный список без пустых плиток.
        return items;
    }

    public static void Render(Painter p, StudioLook k, double x0, double y0, double availW, double availH, SensorSnapshot s, AppSettings cfg)
    {
        var items = Build(s, cfg, k);
        int n = items.Count;
        if (n == 0)
        {
            p.DrawTextCenteredIn(Loc.T("Нет выбранных показателей"), x0 + availW / 2, y0 + availH / 2, 10, Painter.Br(k.Muted), FontWeights.SemiBold, "Segoe UI", availW);
            return;
        }
        int maxCols = Math.Min(n, 16);
        int bestC = 1;
        double bestScore = -1;
        for (int c = 1; c <= maxCols; c++)
        {
            int rows = (int)Math.Ceiling(n / (double)c);
            double gap = Math.Clamp(Math.Min(availW / c, availH / rows) * 0.10, 2.2, 9);
            double cw = (availW - gap * (c - 1)) / c;
            double ch = (availH - gap * (rows - 1)) / rows;
            if (cw <= 2 || ch <= 2) continue;
            double aspect = cw / ch;
            double penalty = aspect > 2.15 ? Math.Pow(aspect / 2.15, 1.15) : aspect < 0.68 ? Math.Pow(0.68 / aspect, 0.8) : 1.0;
            double waste = (double)c * rows / n;
            double score = cw * ch / (Math.Pow(waste, 0.9) * penalty);
            if (cw < 38 || ch < 26) score *= 0.03;
            if (score > bestScore) { bestScore = score; bestC = c; }
        }
        int cols = bestC, totalRows = (int)Math.Ceiling(n / (double)cols);
        double g = Math.Clamp(Math.Min(availW / cols, availH / totalRows) * 0.10, 2.2, 9);
        double baseCh = (availH - g * (totalRows - 1)) / totalRows;
        double baseCw = (availW - g * (cols - 1)) / cols;
        for (int i = 0; i < n; i++)
        {
            int r = i / cols, c = i % cols;
            int inRow = Math.Min(cols, n - r * cols);
            double cw = inRow == cols ? baseCw : (availW - g * (inRow - 1)) / inRow;
            double tx = x0 + c * (cw + g), ty = y0 + r * (baseCh + g);
            DrawTile(p, k, items[i], tx, ty, cw, baseCh);
        }
    }

    private static void DrawTile(Painter p, StudioLook k, DenseItem item, double x, double y, double w, double h)
    {
        bool tiny = h < 28;
        double radius = Math.Clamp(Math.Min(w, h) * 0.17, 5.5, 14);
        StudioDraw.Card(p, k, x, y, w, h, item.Accent, radius, false);
        double padX = Math.Clamp(w * 0.10, 4, 11), padY = Math.Clamp(h * 0.11, 2.4, 9);
        double left = x + padX, top = y + padY, innerW = Math.Max(2, w - 2 * padX), innerH = Math.Max(2, h - 2 * padY);
        if (tiny)
        {
            double ts = Math.Clamp(h * 0.54, 6.4, 13.5);
            ts = StudioDraw.FitSize(p, item.Value, innerW, ts, Math.Min(ts, 5.8), FontWeights.Bold, k.Num);
            p.DrawTextCenteredIn(item.Value, left + innerW / 2, top + innerH / 2, ts, Painter.Br(item.ValueColor), FontWeights.Bold, k.Num, innerW);
            return;
        }
        double labelSize = Math.Clamp(Math.Min(h * 0.17, w * 0.155), 6.0, 8.4);
        Color labelColor = k.Light ? Painter.Mix(item.Accent, Colors.Black, 0.20) : Painter.Mix(item.Accent, Colors.White, 0.26);
        bool dot = innerW >= 48 && labelSize >= 6.4;
        double dotSpace = dot ? labelSize * 0.88 : 0;
        if (dot)
        {
            p.Dc.DrawEllipse(Painter.Br(StudioDraw.A(item.Accent, 235)), null, new Point(left + 2.2, top + labelSize * 0.62), Math.Max(1.25, labelSize * 0.2), Math.Max(1.25, labelSize * 0.2));
        }
        // Длинный перевод сначала мельчает и только потом обрезается многоточием.
        double textSize = StudioDraw.FitSize(p, item.Label, innerW - dotSpace, labelSize, Math.Min(labelSize, 5.6), FontWeights.Bold, "Segoe UI");
        p.DrawText(item.Label, left + dotSpace, top + (labelSize - textSize) * 0.66, textSize, Painter.Br(labelColor), FontWeights.Bold, "Segoe UI", innerW - dotSpace);

        if (item.Visual == DenseVisual.Cores && item.Cores is { Length: > 0 } cores && h >= 58)
        {
            DrawMicroCores(p, k, cores, item.Accent, left, top + labelSize * 1.48, innerW, y + h - padY - (top + labelSize * 1.48), innerW >= 155 ? 16 : 8);
            return;
        }
        double maxVal = Math.Clamp(h * 0.37, 10.0, 28.0);
        double valSize = StudioDraw.FitSize(p, item.Value, innerW, maxVal, Math.Min(maxVal, 7.4), FontWeights.Bold, k.Num);
        double labelBlock = labelSize * 1.36;
        double valH = valSize * 1.22;
        double vy = top + labelBlock + Math.Max(0, (innerH - labelBlock - valH) / 2);
        p.DrawText(item.Value, left, vy, valSize, Painter.Br(item.ValueColor), FontWeights.Bold, k.Num, innerW);
    }

    private static void DrawMicroCores(Painter p, StudioLook k, double[] cores, Color accent, double x, double y, double w, double h, int cols)
    {
        if (h <= 3 || w <= 3) return;
        int n = cores.Length;
        cols = Math.Min(cols, n);
        int rows = (int)Math.Ceiling(n / (double)cols);
        double cw = w / cols, rh = h / rows;
        double gapX = Math.Max(1.1, cw * 0.32), gapY = Math.Max(1.6, rh * 0.12);
        double bw = Math.Max(1.2, cw - gapX), bh = Math.Max(2, rh - gapY);
        for (int i = 0; i < n; i++)
        {
            int c = i % cols, r = i / cols;
            double bx = x + c * cw + gapX / 2, by = y + r * rh;
            double v = Math.Clamp(cores[i], 0, 100) / 100.0;
            double rr = Math.Min(bw / 2, 2.4);
            p.RoundRect(Painter.Br(StudioDraw.A(k.Text, (byte)(k.Light ? 22 : 30))), null, 0, bx, by, bw, bh, rr);
            double fh = Math.Max(0, bh * v);
            if (fh > 0.3)
            {
                Color col = v >= 0.85 ? k.Warn : Painter.Mix(k.Horizon ? accent : Color.FromArgb(255, 56, 189, 248), accent, k.Horizon ? 0.3 : 0.42);
                p.RoundRect(StudioDraw.Gradient(Painter.Mix(col, Colors.White, 0.08), col, 90), null, 0, bx, by + bh - fh, bw, Math.Max(fh, Math.Min(bh, 1.3)), rr);
            }
        }
    }
}
