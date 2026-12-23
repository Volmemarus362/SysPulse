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

/// <summary>Палитра горизонтального пульта со стрелками.</summary>
public sealed record HorizonPalette(
    string Id, string Name, string Description, string Subtitle,
    Color BgTop, Color BgBottom, Color Ink, Color Muted, Color Dim,
    Color Teal, Color Sky, Color Violet, Color Pink, Color Amber,
    Color DeepHub, Color LogoA, Color LogoB, Color Border, Color TileBorder, Color Sheen, Color LabelColor);

/// <summary>
/// Horizon — горизонтальный аналоговый пульт. Каждый ресурс показан круговой шкалой
/// со стрелкой; значения плавно догоняют реальные показания (пружинная анимация).
/// </summary>
public sealed class HorizonTheme : WidgetTheme
{
    private const double W = 960;
    private const double Pad = 14;
    private const double TopPad = 12;
    private const double HeaderH = 32;
    private const double HeaderGap = 10;
    private const double BottomPad = 14;
    private const double TileH = 164;
    private const int Cols = 7;
    private const double ColGap = 8;
    private const double RowGap = 8;
    private const double BaseW = (W - 2 * Pad - (Cols - 1) * ColGap) / Cols;
    // Нижняя граница ширины одной колонки при перекладке. Текст и шкалы не уменьшаются:
    // если колонки перестают помещаться, плитки переносятся на следующую строку.
    private const double MinUnit = 120;
    private const double MinPanelWidth = 232;
    private const double NaturalMinWidth = 280;
    private const double EmptyPanelWidth = 430;
    private const double StartY = TopPad + HeaderH + HeaderGap;
    private const double GaugeStart = 150;
    private const double GaugeSweep = 240;

    private readonly Color BgTop, BgBottom, Ink, Muted, Dim, Teal, Sky, Violet, Pink, Amber, DeepHub, LogoA, LogoB, BorderColor, TileBorder, Sheen, LabelColor;
    private readonly string _id, _name, _description, _subtitle;

    public static readonly HorizonPalette AzurePalette = new(
        "horizon", "Horizon", "Горизонтальный пульт · шкалы со стрелками", "HORIZON · ANALOG TELEMETRY",
        Painter.Col(11, 22, 42), Painter.Col(4, 9, 20), Painter.Col(241, 246, 252), Painter.Col(159, 181, 212), Painter.Col(100, 124, 158),
        Painter.Col(45, 212, 191), Painter.Col(56, 189, 248), Painter.Col(167, 139, 250), Painter.Col(244, 114, 182), Painter.Col(251, 191, 36),
        Painter.Col(8, 18, 33, 245), Painter.Col(34, 211, 238), Painter.Col(99, 102, 241),
        Painter.Col(166, 202, 255, 52), Painter.Col(166, 204, 255, 34), Painter.Col(210, 233, 255, 92), Painter.Col(174, 198, 226));

    public static readonly HorizonPalette ObsidianPalette = new(
        "horizon-obsidian", "Obsidian", "Горизонтальный · холодное серебро", "OBSIDIAN · STEEL TELEMETRY",
        Painter.Col(14, 16, 21), Painter.Col(3, 4, 7), Painter.Col(241, 245, 249), Painter.Col(148, 163, 184), Painter.Col(100, 116, 139),
        Painter.Col(125, 211, 252), Painter.Col(186, 200, 216), Painter.Col(203, 213, 225), Painter.Col(148, 163, 184), Painter.Col(226, 232, 240),
        Painter.Col(8, 10, 14, 245), Painter.Col(203, 213, 225), Painter.Col(71, 85, 105),
        Painter.Col(148, 163, 184, 64), Painter.Col(148, 163, 184, 34), Painter.Col(226, 232, 240, 86), Painter.Col(178, 195, 216));

    public static readonly HorizonPalette EmberPalette = new(
        "horizon-ember", "Ember", "Горизонтальный · закатный янтарь", "EMBER · WARM ANALOG TELEMETRY",
        Painter.Col(35, 17, 19), Painter.Col(13, 6, 9), Painter.Col(255, 243, 232), Painter.Col(226, 178, 152), Painter.Col(160, 117, 99),
        Painter.Col(251, 146, 60), Painter.Col(251, 191, 36), Painter.Col(244, 114, 182), Painter.Col(251, 113, 133), Painter.Col(253, 224, 71),
        Painter.Col(26, 12, 14, 245), Painter.Col(251, 146, 60), Painter.Col(190, 24, 93),
        Painter.Col(255, 190, 140, 58), Painter.Col(255, 200, 165, 34), Painter.Col(255, 226, 190, 92), Painter.Col(244, 198, 176));

    public HorizonTheme() : this(AzurePalette) { }

    public HorizonTheme(HorizonPalette p)
    {
        Palette = p;
        _id = p.Id; _name = p.Name; _description = p.Description; _subtitle = p.Subtitle;
        BgTop = p.BgTop; BgBottom = p.BgBottom; Ink = p.Ink; Muted = p.Muted; Dim = p.Dim;
        Teal = p.Teal; Sky = p.Sky; Violet = p.Violet; Pink = p.Pink; Amber = p.Amber;
        DeepHub = p.DeepHub; LogoA = p.LogoA; LogoB = p.LogoB;
        BorderColor = p.Border; TileBorder = p.TileBorder; Sheen = p.Sheen; LabelColor = p.LabelColor;
    }

    /// <summary>Исходная палитра шкал — используется адаптивным горизонтальным пультом.</summary>
    public HorizonPalette Palette { get; }

    /// <summary>Пружина с лёгким перерегулированием: стрелка приходит к цели живо, но без резких рывков.</summary>
    private sealed class Spring
    {
        public double Value;
        public double Velocity;
        public double Target;

        public Spring(double value)
        {
            Value = value;
            Target = value;
        }

        public void Step(double dt)
        {
            const double stiffness = 115.0;
            const double damping = 18.5;
            // Два полушага делают интегратор устойчивым даже при подтормаживании UI-потока.
            double h = dt * 0.5;
            for (int i = 0; i < 2; i++)
            {
                double accel = stiffness * (Target - Value) - damping * Velocity;
                Velocity += accel * h;
                Value += Velocity * h;
            }
            if (Math.Abs(Target - Value) < 0.004 && Math.Abs(Velocity) < 0.004)
            {
                Value = Target;
                Velocity = 0;
            }
        }
    }

    private readonly Dictionary<string, Spring> _springs = new();

    public override string Id => _id;
    public override string Name => _name;
    public override string Description => _description;
    public override double Width => W;
    public override Color PreviewTop => BgTop;
    public override Color PreviewAccent => Teal;
    public override bool IsAnimated => true;

    private enum TileKind { GpuLoad, GpuTemp, CpuLoad, CpuTemp, RamUsage, RamSpeed, Fps, Mobo, GpuMemory, GpuPower, CpuCores, Storage }

    private sealed record Tile(TileKind Kind, double X, double Y, double W, double H, int Span = 1);
    private sealed record Layout(double Height, List<Tile> Tiles, bool Empty);

    private static bool On(AppSettings cfg, MetricKind k) => cfg.IsEnabled(k);

    private static int CoreCount(SensorSnapshot s) => s.CpuCores.Length > 0 ? s.CpuCores.Length : 16;
    private static int CoreRows(SensorSnapshot s) => (CoreCount(s) + 7) / 8;
    private static double CoresHeight(SensorSnapshot s)
    {
        int rows = CoreRows(s);
        return Math.Max(TileH, 54 + (rows - 1) * 56 + 43 + 12);
    }
    private static List<DiskReading> VisibleDisks(SensorSnapshot s, AppSettings cfg) => s.Disks.Where(d => cfg.IsDiskVisible(d.Index)).ToList();
    private static double StorageHeight(SensorSnapshot s, AppSettings cfg) => Math.Max(TileH, 78 + (Math.Max(1, VisibleDisks(s, cfg).Count) - 1) * 40);

    private static int Span(TileKind kind) => kind is TileKind.CpuCores or TileKind.Storage ? 3 : 1;

    private static double WidthForColumns(int columns) => 2 * Pad + columns * BaseW + (columns - 1) * ColGap;

    private static List<TileKind> BuildItems(AppSettings cfg)
    {
        var items = new List<TileKind>();
        bool storageAdded = false;
        foreach (var name in cfg.MetricOrder)
        {
            if (!Enum.TryParse<MetricKind>(name, out var kind) || !cfg.IsEnabled(kind)) continue;
            switch (kind)
            {
                case MetricKind.GpuLoad: items.Add(TileKind.GpuLoad); break;
                case MetricKind.GpuTemp: items.Add(TileKind.GpuTemp); break;
                case MetricKind.GpuMemory: items.Add(TileKind.GpuMemory); break;
                case MetricKind.GpuPower: items.Add(TileKind.GpuPower); break;
                case MetricKind.CpuLoad: items.Add(TileKind.CpuLoad); break;
                case MetricKind.CpuTemp: items.Add(TileKind.CpuTemp); break;
                case MetricKind.CpuCores: items.Add(TileKind.CpuCores); break;
                case MetricKind.RamUsage: items.Add(TileKind.RamUsage); break;
                case MetricKind.RamSpeed: items.Add(TileKind.RamSpeed); break;
                case MetricKind.Fps: items.Add(TileKind.Fps); break;
                case MetricKind.MoboTemp: items.Add(TileKind.Mobo); break;
                case MetricKind.SsdTemp:
                case MetricKind.SsdLoad:
                    // Ширина панели не должна зависеть от того, успел ли уже прийти список дисков.
                    if (!storageAdded)
                    {
                        items.Add(TileKind.Storage);
                        storageAdded = true;
                    }
                    break;
            }
        }
        return items;
    }

    private static double NaturalWidth(AppSettings cfg)
    {
        var items = BuildItems(cfg);
        if (items.Count == 0) return EmptyPanelWidth;
        int units = items.Sum(Span);
        int maxSpan = items.Max(Span);
        int columns = Math.Max(maxSpan, Math.Min(units, Cols));
        return Math.Max(NaturalMinWidth, WidthForColumns(columns));
    }

    // Насыщенный пульт нельзя дробить до одной-двух колонок: он стал бы башней выше экрана.
    // Для 8+ условных колонок оставляем минимум 5 — этого достаточно, чтобы высокие карточки
    // (ядра, накопители) не раздували высоту, а ширина всё равно уменьшалась с 960 до 660 px.
    private static int BalancedMinColumns(List<TileKind> items, int baseCols, int maxSpan)
    {
        int units = items.Sum(Span);
        return baseCols == Cols && units >= 8 ? Math.Min(baseCols, 5) : maxSpan;
    }

    private static double MinimumWidthFor(AppSettings cfg)
    {
        var items = BuildItems(cfg);
        if (items.Count == 0) return EmptyPanelWidth;
        int maxSpan = items.Max(Span);
        int units = items.Sum(Span);
        int baseCols = Math.Max(maxSpan, Math.Min(units, Cols));
        int columns = BalancedMinColumns(items, baseCols, maxSpan);
        double needed = 2 * Pad + columns * MinUnit + (columns - 1) * ColGap;
        return Math.Max(MinPanelWidth, needed);
    }

    /// <summary>
    /// Ширина раскладки. До 100% панель реально сужается и перекладывает плитки,
    /// выше 100% раскладка остаётся естественной, а увеличивается всё изображение целиком.
    /// </summary>
    public override double LayoutWidth(AppSettings cfg)
    {
        if (cfg.Compact) return CompactWidth;
        // Пустое состояние не сжимаем — иначе подсказка перестанет помещаться.
        if (BuildItems(cfg).Count == 0) return EmptyPanelWidth;
        double natural = NaturalWidth(cfg);
        double scale = double.IsFinite(cfg.Scale) ? Math.Clamp(cfg.Scale, 0.60, 2.0) : 1.0;
        if (scale > 1.0) return natural;
        return Math.Max(MinimumWidthFor(cfg), natural * scale);
    }

    public override double RenderScale(AppSettings cfg)
    {
        if (cfg.Compact) return cfg.Scale;
        return cfg.Scale > 1.0 ? cfg.Scale : 1.0;
    }

    /// <summary>Минимальная логическая ширина, при которой сетка ещё помещается без обрезки.</summary>
    public double MinimumLayoutWidth(AppSettings cfg) => cfg.Compact ? WidgetTheme.CompactWidth : MinimumWidthFor(cfg);

    /// <summary>Высота раскладки после переноса плиток при заданной ширине.</summary>
    public double MeasureAtWidth(SensorSnapshot s, AppSettings cfg, double width)
        => cfg.Compact ? CompactHeight : Compose(s, cfg, Math.Max(MinimumLayoutWidth(cfg), width)).Height;

    private static Layout Compose(SensorSnapshot s, AppSettings cfg, double width)
    {
        var items = BuildItems(cfg);
        if (VisibleDisks(s, cfg).Count == 0) items.RemoveAll(i => i == TileKind.Storage);
        var tiles = new List<Tile>();
        if (items.Count == 0) return new Layout(StartY + 72 + BottomPad, tiles, true);

        int units = items.Sum(Span);
        int maxSpan = items.Max(Span);
        int baseCols = Math.Max(maxSpan, Math.Min(units, Cols));
        int capacity = (int)Math.Floor((Math.Max(0, width - 2 * Pad) + ColGap) / (MinUnit + ColGap));
        int minCols = BalancedMinColumns(items, baseCols, maxSpan);
        int columns = Math.Clamp(capacity, minCols, baseCols);
        double unit = (width - 2 * Pad - (columns - 1) * ColGap) / columns;

        // Сначала раскладываем по строкам. Ширина всех колонок одинаковая, поэтому
        // отключение показателей уменьшает само окно, а не растягивает соседей на пустоту.
        var rows = new List<List<(int Col, int Span, TileKind Kind, double Height)>>();
        var row = new List<(int Col, int Span, TileKind Kind, double Height)>();
        int col = 0;
        foreach (var kind in items)
        {
            int span = Span(kind);
            if (col + span > columns)
            {
                rows.Add(row);
                row = new List<(int Col, int Span, TileKind Kind, double Height)>();
                col = 0;
            }
            double h = kind switch
            {
                TileKind.CpuCores => CoresHeight(s),
                TileKind.Storage => StorageHeight(s, cfg),
                _ => TileH,
            };
            row.Add((col, span, kind, h));
            col += span;
        }
        if (row.Count > 0) rows.Add(row);

        double y = StartY;
        foreach (var current in rows)
        {
            int used = current.Max(e => e.Col + e.Span);
            double rowH = current.Max(e => e.Height);
            // Неполную строку центрируем: плитки сохраняют читаемый размер и не растягиваются.
            double offset = (columns - used) * (unit + ColGap) / 2.0;
            foreach (var e in current)
            {
                double w = e.Span * (unit + ColGap) - ColGap;
                double x = Pad + offset + e.Col * (unit + ColGap);
                tiles.Add(new Tile(e.Kind, x, y, w, e.Height, e.Span));
            }
            y += rowH + RowGap;
        }
        return new Layout(y - RowGap + BottomPad, tiles, false);
    }

    public override double Measure(SensorSnapshot s, AppSettings cfg)
        => cfg.Compact ? CompactHeight : Compose(s, cfg, LayoutWidth(cfg)).Height;

    // ───────────────────────── Анимация ─────────────────────────

    private void Target(string key, double target)
    {
        if (!_springs.TryGetValue(key, out var spring))
            _springs[key] = new Spring(target);
        else
            spring.Target = target;
    }

    private double Current(string key, double target)
    {
        Target(key, target);
        return _springs[key].Value;
    }

    private static double VramPercent(SensorSnapshot s) =>
        s.GpuOk && s.GpuMemTotalMb > 0 ? Fmt.Clamp(s.GpuMemUsedMb * 100.0 / s.GpuMemTotalMb, 0, 100) : 0;

    private void SetTargets(SensorSnapshot s, AppSettings cfg)
    {
        Target("gpu_load", s.GpuOk ? Fmt.Clamp(s.GpuLoad, 0, 100) : 0);
        Target("gpu_temp", s.GpuOk && s.GpuTemp > 0 ? s.GpuTemp : 0);
        Target("cpu_load", Fmt.Clamp(s.CpuLoad, 0, 100));
        Target("cpu_temp", s.CpuTempC.HasValue ? s.CpuTempC.Value : 0);
        Target("ram_usage", Fmt.Clamp(s.RamLoadPercent, 0, 100));
        Target("vram", VramPercent(s));

        int n = CoreCount(s);
        for (int i = 0; i < n; i++)
        {
            double v = i < s.CpuCores.Length ? Fmt.Clamp(s.CpuCores[i], 0, 100) : 0;
            Target($"core{i}", v);
        }
        foreach (var d in s.Disks)
            Target($"disk{d.Index}", d.ActivityPercent.HasValue ? Fmt.Clamp(d.ActivityPercent.Value, 0, 100) : 0);
    }

    public override void Advance(double seconds, SensorSnapshot s, AppSettings cfg)
    {
        double dt = Fmt.Clamp(seconds, 0, 0.05);
        if (dt <= 0) return;
        SetTargets(s, cfg);
        foreach (var spring in _springs.Values) spring.Step(dt);
    }

    // ───────────────────────── Отрисовка ─────────────────────────

    private Color AccentFor(TileKind kind, SensorSnapshot s) => kind switch
    {
        TileKind.GpuLoad => Teal,
        TileKind.GpuTemp => s.GpuOk && s.GpuTemp > 0 ? Painter.TempColor(s.GpuTemp) : Teal,
        TileKind.CpuLoad => Sky,
        TileKind.CpuTemp => s.CpuTempC.HasValue ? Painter.TempColor(s.CpuTempC.Value) : Amber,
        TileKind.RamUsage => Violet,
        TileKind.RamSpeed => Pink,
        TileKind.Fps => Teal,
        TileKind.Mobo => s.BoardTempC.HasValue ? Painter.TempColor(s.BoardTempC.Value) : Amber,
        TileKind.GpuMemory => Pink,
        TileKind.GpuPower => Amber,
        TileKind.CpuCores => Sky,
        _ => Teal,
    };

    public override void Render(DrawingContext dc, double width, double height, SensorSnapshot s, AppSettings cfg, double ppd)
    {
        if (cfg.Compact)
        {
            CompactRenderer.Render(dc, width, height, s, cfg, ppd, new CompactPalette(
                BgTop, BgBottom, Painter.WithAlpha(Teal, 92), Ink, Muted, Dim,
                Teal, LogoB, Teal, Sky, Violet, HeaderSubtitleWithHint(_subtitle, cfg)));
            return;
        }
        var p = new Painter(dc, ppd);
        var layout = Compose(s, cfg, width);
        double canvasHeight = Math.Max(layout.Height, height);
        DrawBackground(p, cfg, canvasHeight, width);
        DrawHeader(p, s, cfg, width);
        // При ручном растягивании по высоте панель остаётся по центру, а фон заполняет окно.
        double offset = Math.Max(0, (canvasHeight - layout.Height) / 2.0);

        if (layout.Empty)
        {
            double y = StartY + offset;
            double w = Math.Max(120, width - 2 * Pad);
            p.RoundRect(Painter.Br(Painter.Col(255, 255, 255, 16)), Painter.Br(BorderColor), 1, Pad, y, w, 72, 16);
            p.DrawText("Нет выбранных показателей", Pad + 18, y + 16, 13, Painter.Br(Ink), FontWeights.SemiBold, "Segoe UI");
            p.DrawText("Откройте настройки и отметьте нужные датчики.", Pad + 18, y + 40, 9.8, Painter.Br(Muted), FontWeights.Normal, "Segoe UI");
            return;
        }

        var tiles = offset > 0
            ? layout.Tiles.Select(tile => tile with { Y = tile.Y + offset }).ToList()
            : layout.Tiles;
        foreach (var tile in tiles)
        {
            DrawTileBackground(p, tile, AccentFor(tile.Kind, s));
            switch (tile.Kind)
            {
                case TileKind.GpuLoad:
                    DrawBigGauge(p, tile, "ЗАГРУЗКА GPU", "gpu_load", s.GpuOk ? s.GpuLoad : 0, 100, Teal, s.GpuOk, false, null, s.GpuOk ? null : "нет данных");
                    break;
                case TileKind.GpuTemp:
                {
                    bool ok = s.GpuOk && s.GpuTemp > 0;
                    var accent = ok ? Painter.TempColor(s.GpuTemp) : Teal;
                    DrawBigGauge(p, tile, "ТЕМПЕРАТУРА GPU", "gpu_temp", ok ? s.GpuTemp : 0, 100, accent, ok, true, null, ok ? null : "нет данных");
                    break;
                }
                case TileKind.CpuLoad:
                    DrawBigGauge(p, tile, "ЗАГРУЗКА CPU", "cpu_load", s.CpuLoad, 100, Sky, true, false, null, null);
                    break;
                case TileKind.CpuTemp:
                {
                    bool ok = s.CpuTempC.HasValue;
                    var accent = ok ? Painter.TempColor(s.CpuTempC!.Value) : Amber;
                    string? sub = ok ? null : s.CpuTempStatus;
                    DrawBigGauge(p, tile, "ТЕМП. CPU", "cpu_temp", ok ? s.CpuTempC!.Value : 0, 100, accent, ok, true, null, sub);
                    break;
                }
                case TileKind.RamUsage:
                {
                    string sub = Loc.Format("{0} / {1} ГБ", Fmt.N(s.RamUsedGb, "0.0"), Fmt.N(s.RamTotalGb, "0.0"));
                    DrawBigGauge(p, tile, "ЗАНЯТО ОЗУ", "ram_usage", s.RamLoadPercent, 100, Violet, true, false, sub, null);
                    break;
                }
                case TileKind.GpuMemory:
                {
                    bool ok = s.GpuOk && s.GpuMemTotalMb > 0;
                    double percent = VramPercent(s);
                    string sub = ok ? Loc.Format("{0} / {1} ГБ", Fmt.N(s.GpuMemUsedMb / 1024.0, "0.0"), Fmt.N(s.GpuMemTotalMb / 1024.0, "0.0")) : "нет данных";
                    DrawBigGauge(p, tile, "ВИДЕОПАМЯТЬ", "vram", percent, 100, Pink, ok, false, sub, null);
                    break;
                }
                case TileKind.RamSpeed:
                    DrawRamSpeedTile(p, tile, s);
                    break;
                case TileKind.Fps:
                    DrawFpsTile(p, tile, s);
                    break;
                case TileKind.GpuPower:
                    DrawPowerTile(p, tile, s);
                    break;
                case TileKind.Mobo:
                    DrawBoardTile(p, tile, s);
                    break;
                case TileKind.CpuCores:
                    DrawCoresTile(p, tile, s);
                    break;
                case TileKind.Storage:
                    DrawStorageTile(p, tile, s, cfg);
                    break;
            }
        }
    }

    private void DrawBackground(Painter p, AppSettings cfg, double h, double width)
    {
        byte alpha = (byte)Math.Round(255 * Fmt.Clamp(cfg.BackgroundOpacity, 0.35, 1.0));
        var grad = new LinearGradientBrush(Painter.WithAlpha(BgTop, alpha), Painter.WithAlpha(BgBottom, alpha), 90);
        grad.Freeze();
        p.RoundRect(grad, null, 0, 0, 0, width, h, 24);
        p.SetClipRounded(0, 0, width, h, 24);
        Glow(p, 0, 0, 330, 170, Teal, 58);
        Glow(p, width - 30, -10, 380, 220, Violet, 62);
        Glow(p, width * 0.48, h + 70, 460, 170, Sky, 34);
        p.ClearClip();
        p.RoundRect(null, Painter.Br(BorderColor), 1, 0.5, 0.5, width - 1, h - 1, 24);
        var sheen = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        sheen.GradientStops.Add(new GradientStop(Painter.Col(255, 255, 255, 0), 0));
        sheen.GradientStops.Add(new GradientStop(Sheen, 0.55));
        sheen.GradientStops.Add(new GradientStop(Painter.Col(255, 255, 255, 0), 1));
        sheen.Freeze();
        p.Dc.DrawLine(new Pen(sheen, 1), new Point(46, 1.2), new Point(Math.Max(47, width - 46), 1.2));
    }

    private void Glow(Painter p, double cx, double cy, double rx, double ry, Color c, byte a)
    {
        var rg = new RadialGradientBrush(Color.FromArgb(a, c.R, c.G, c.B), Color.FromArgb(0, c.R, c.G, c.B));
        rg.Freeze();
        p.Dc.DrawEllipse(rg, null, new Point(cx, cy), rx, ry);
    }

    private void DrawHeader(Painter p, SensorSnapshot s, AppSettings cfg, double width)
    {
        double x = Pad, y = TopPad;
        double right = width - Pad;
        var timeBrush = Painter.Br(Painter.WithAlpha(Muted, 235));
        var timeText = p.MakeText(s.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture), 9.4, timeBrush, FontWeights.Normal, "Bahnschrift");
        bool showSubtitle = false;

        // Справа — две компактные кнопки; время стоит слева от них на верхней строке и не перекрывает их.
        double bs = 24, by = y + 1;
        double bx = right - bs;
        double buttonsLeft = right - bs - (cfg.HideTongueEnabled ? bs + 6 : 0);
        double timeX = buttonsLeft - 8 - timeText.Width;
        bool showTime = timeX >= x + 120;
        var subBrush = Painter.Br(Painter.WithAlpha(Muted, 215));
        var fullSub = HeaderSubtitleWithHint(_subtitle, cfg);
        string shownSub = fullSub;
        var subProbe = p.MakeText(shownSub, 7.8, subBrush, FontWeights.SemiBold, "Segoe UI");
        double subRight = buttonsLeft - 6;
        if (x + 37.5 + subProbe.Width > subRight)
        {
            shownSub = ClickThroughHint(cfg);
            subProbe = p.MakeText(shownSub, 7.8, subBrush, FontWeights.SemiBold, "Segoe UI");
        }
        showSubtitle = x + 37.5 + subProbe.Width <= subRight;

        var logo = new LinearGradientBrush(LogoA, LogoB, 45);
        logo.Freeze();
        p.RoundRect(logo, null, 0, x, y + 2, 28, 28, 9);
        var pen = new Pen(Painter.Br(Painter.Col(255, 255, 255)), 2.1) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        pen.Freeze();
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            g.BeginFigure(new Point(x + 6, y + 16), false, false);
            g.PolyLineTo(new[]
            {
                new Point(x + 10.5, y + 16), new Point(x + 13, y + 9.5), new Point(x + 16.5, y + 21.5),
                new Point(x + 19.5, y + 6.5), new Point(x + 22, y + 16), new Point(x + 25.5, y + 16),
            }, true, true);
        }
        geo.Freeze();
        p.Dc.DrawGeometry(null, pen, geo);

        p.DrawText("SysPulse", x + 37, y, 16, Painter.Br(Ink), FontWeights.SemiBold, "Segoe UI");
        if (showSubtitle)
            p.DrawText(shownSub, x + 37.5, y + 21, 7.8, subBrush, FontWeights.SemiBold, "Segoe UI");
        if (showTime)
            p.Dc.DrawText(timeText, new Point(timeX, y + 6.4));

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

    private Rect? _toggleRect;
    private Rect? _hideRect;

    public override Color PreviewBottom => BgBottom;
    public override double PreviewCornerRadius => 24;

    public override Rect? ToggleButtonBounds(SensorSnapshot s, AppSettings cfg, double ppd)
        => cfg.Compact ? CompactRenderer.ToggleRect : _toggleRect;
    public override Rect? HideButtonBounds(SensorSnapshot s, AppSettings cfg, double ppd)
        => cfg.Compact ? (cfg.HideTongueEnabled ? CompactRenderer.HideRect : null) : (cfg.HideTongueEnabled ? _hideRect : null);

    private void DrawTileBackground(Painter p, Tile t, Color accent)
    {
        var fill = new LinearGradientBrush(Painter.Col(255, 255, 255, 19), Painter.Col(255, 255, 255, 8), 90);
        fill.Freeze();
        p.RoundRect(fill, null, 0, t.X, t.Y, t.W, t.H, 16);
        p.SetClipRounded(t.X, t.Y, t.W, t.H, 16);
        var rg = new RadialGradientBrush(Color.FromArgb(38, accent.R, accent.G, accent.B), Color.FromArgb(0, accent.R, accent.G, accent.B));
        rg.Freeze();
        p.Dc.DrawEllipse(rg, null, new Point(t.X + t.W - 14, t.Y - 6), 88, 70);
        p.ClearClip();
        p.RoundRect(null, Painter.Br(TileBorder), 1, t.X + 0.5, t.Y + 0.5, t.W - 1, t.H - 1, 15.5);
    }

    private void TileLabel(Painter p, Tile t, string text, Color accent, double maxWidth = 0)
    {
        double x = t.X + 14, y = t.Y + 13;
        p.RoundRect(Painter.Br(Painter.WithAlpha(accent, 235)), null, 0, x, y + 2.6, 3, 8, 1.5);
        double limit = maxWidth > 0 ? maxWidth : Math.Max(30, t.W - 40);
        p.DrawText(text, x + 9, y, 8.3, Painter.Br(LabelColor), FontWeights.SemiBold, "Segoe UI", limit);
    }

    // ───────────────────────── Аналоговые шкалы ─────────────────────────

    private Point Polar(double cx, double cy, double radius, double angleDeg)
    {
        double a = angleDeg * Math.PI / 180.0;
        return new Point(cx + radius * Math.Cos(a), cy + radius * Math.Sin(a));
    }

    private Geometry ArcGeometry(double cx, double cy, double radius, double startAngle, double sweep)
    {
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            g.BeginFigure(Polar(cx, cy, radius, startAngle), false, false);
            g.ArcTo(Polar(cx, cy, radius, startAngle + sweep), new Size(radius, radius), 0, sweep > 180, SweepDirection.Clockwise, true, false);
        }
        geo.Freeze();
        return geo;
    }

    private void DrawGauge(Painter p, double cx, double cy, double radius, double thickness, double frac, Color accent, bool available, bool mini)
    {
        frac = Fmt.Clamp01(frac);
        var dc = p.Dc;
        var full = ArcGeometry(cx, cy, radius, GaugeStart, GaugeSweep);
        var trackBrush = Painter.Br(Painter.Col(255, 255, 255, available ? (byte)30 : (byte)23));
        dc.DrawGeometry(null, Painter.Stroke(trackBrush, thickness), full);

        if (!mini)
        {
            for (int i = 0; i <= 20; i++)
            {
                bool major = i % 5 == 0;
                double angle = GaugeStart + GaugeSweep * i / 20.0;
                double inner = radius + 5.2;
                double outer = inner + (major ? 4.8 : 2.4);
                Brush tb = major
                    ? Painter.Br(Painter.WithAlpha(accent, available ? (byte)235 : (byte)95))
                    : Painter.Br(Painter.Col(255, 255, 255, available ? (byte)78 : (byte)42));
                var pen = new Pen(tb, major ? 1.7 : 1.1) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                pen.Freeze();
                dc.DrawLine(pen, Polar(cx, cy, inner, angle), Polar(cx, cy, outer, angle));
            }
        }

        if (available && frac > 0.004)
        {
            double sweep = Math.Min(GaugeSweep - 0.4, GaugeSweep * frac);
            var active = ArcGeometry(cx, cy, radius, GaugeStart, sweep);
            var glow = Painter.Stroke(Painter.Br(Painter.WithAlpha(accent, 62)), thickness + 5.4);
            dc.DrawGeometry(null, glow, active);
            var pen = Painter.Stroke(Painter.Br(accent), thickness);
            dc.DrawGeometry(null, pen, active);
        }
    }

    private void DrawNeedle(Painter p, double cx, double cy, double radius, double frac, Color accent, bool available, bool mini)
    {
        double angle = GaugeStart + GaugeSweep * Fmt.Clamp01(frac);
        double tipR = radius + (mini ? 1.2 : 1.9);
        double backR = mini ? 3.0 : 5.3;
        double halfW = mini ? 1.25 : 2.65;
        double dx = Math.Cos(angle * Math.PI / 180.0), dy = Math.Sin(angle * Math.PI / 180.0);
        double px = -dy, py = dx;
        var tip = new Point(cx + dx * tipR, cy + dy * tipR);
        var left = new Point(cx - dx * backR + px * halfW, cy - dy * backR + py * halfW);
        var right = new Point(cx - dx * backR - px * halfW, cy - dy * backR - py * halfW);

        var shape = new StreamGeometry();
        using (var g = shape.Open())
        {
            g.BeginFigure(tip, true, true);
            g.LineTo(left, true, false);
            g.LineTo(right, true, false);
        }
        shape.Freeze();

        // Мягкая тень под стрелкой и сама стрелка.
        p.Dc.PushTransform(new TranslateTransform(0.5, 1.2));
        p.Dc.DrawGeometry(Painter.Br(Painter.Col(0, 0, 0, 62)), null, shape);
        p.Dc.Pop();
        Color needleColor = available ? Painter.Col(248, 250, 252) : Painter.Col(148, 163, 184, 140);
        p.Dc.DrawGeometry(Painter.Br(needleColor), null, shape);

        var center = new Point(cx, cy);
        if (mini)
        {
            p.Dc.DrawEllipse(Painter.Br(Painter.Col(9, 20, 36, 245)), null, center, 3.3, 3.3);
            p.Dc.DrawEllipse(null, Painter.Stroke(Painter.Br(Painter.WithAlpha(accent, available ? (byte)230 : (byte)90)), 1.1), center, 3.3, 3.3);
            p.Dc.DrawEllipse(Painter.Br(Painter.WithAlpha(accent, available ? (byte)255 : (byte)110)), null, center, 1.3, 1.3);
        }
        else
        {
            p.Dc.DrawEllipse(Painter.Br(DeepHub), null, center, 6.8, 6.8);
            Color hub = available ? accent : Painter.Col(148, 163, 184);
            p.Dc.DrawEllipse(null, Painter.Stroke(Painter.Br(hub), 2.0), center, 6.1, 6.1);
            p.Dc.DrawEllipse(Painter.Br(available ? Painter.Col(240, 249, 255) : Painter.Col(148, 163, 184)), null, center, 2.1, 2.1);
        }
    }

    private void DrawBigGauge(Painter p, Tile t, string label, string key, double target, double max, Color accent, bool available, bool temperature, string? sub, string? missingSub)
    {
        TileLabel(p, t, label, accent);
        double cx = t.X + t.W / 2;
        double cy = t.Y + 82;
        const double radius = 40;
        double raw = available ? Current(key, target) : Current(key, 0);
        double frac = available && max > 0 ? raw / max : 0;
        DrawGauge(p, cx, cy, radius, 5.3, frac, accent, available, false);
        DrawNeedle(p, cx, cy, radius, frac, accent, available, false);

        if (available)
        {
            string value = temperature ? $"{Fmt.N(Math.Round(raw), "0")}°C" : $"{Fmt.N(Math.Round(raw), "0")}%";
            Color valueColor = temperature ? Painter.TempColor(raw) : Ink;
            p.DrawTextInkCentered(value, cx, t.Y + 125, 17.5, Painter.Br(valueColor), FontWeights.SemiBold, "Bahnschrift", maxWidth: t.W - 24);
        }
        else
        {
            p.DrawTextInkCentered("—", cx, t.Y + 123, 17.5, Painter.Br(Dim), FontWeights.SemiBold, "Bahnschrift");
        }

        string? footer = available ? sub : (missingSub ?? sub);
        if (!string.IsNullOrWhiteSpace(footer))
        {
            p.DrawTextInkCentered(footer!, cx, t.Y + 143, 8.3, Painter.Br(available ? Painter.WithAlpha(Muted, 220) : Dim), FontWeights.Medium, "Segoe UI", maxWidth: t.W - 22);
        }
    }

    // ───────────────────────── Информационные плитки ─────────────────────────

    private void DrawBigNumber(Painter p, double x, double y, string value, string? unit, Brush valueBrush, Brush unitBrush, double size = 29, double maxWidth = 0)
    {
        double w = p.DrawText(value, x, y, size, valueBrush, FontWeights.SemiBold, "Bahnschrift", maxWidth);
        if (!string.IsNullOrEmpty(unit))
            p.DrawText(unit!, x + w + 5, y + (size - 12.5) * 0.62, 10.8, unitBrush, FontWeights.Medium, "Segoe UI", maxWidth > 0 ? Math.Max(10, maxWidth - w - 5) : 0);
    }

    private void DrawRamSpeedTile(Painter p, Tile t, SensorSnapshot s)
    {
        TileLabel(p, t, "СКОРОСТЬ ОЗУ", Pink);
        var ink = Painter.Br(Ink);
        var muted = Painter.Br(Painter.WithAlpha(Muted, 225));
        var dim = Painter.Br(Dim);

        string raw = (s.RamSpeedText ?? "").Trim();
        string num = raw, unit = "";
        int sp = raw.IndexOf(' ');
        if (sp > 0)
        {
            num = raw[..sp];
            unit = raw[(sp + 1)..];
        }
        bool has = raw.Length > 0 && raw != "—" && raw != "-";
        if (has) DrawBigNumber(p, t.X + 16, t.Y + 51, num, unit, ink, muted, 28, t.W - 30);
        else p.DrawText("—", t.X + 16, t.Y + 51, 28, dim, FontWeights.SemiBold, "Bahnschrift");

        string config = string.IsNullOrWhiteSpace(s.RamConfigText) ? (has ? "оперативная память" : "нет данных") : s.RamConfigText;
        p.DrawText(config, t.X + 16, t.Y + 105, 9.0, has ? muted : dim, FontWeights.Medium, "Segoe UI", t.W - 28);
    }

    private void DrawFpsTile(Painter p, Tile t, SensorSnapshot s)
    {
        TileLabel(p, t, "FPS В ИГРЕ", Teal);
        var ink = Painter.Br(Ink);
        var muted = Painter.Br(Painter.WithAlpha(Muted, 225));
        var dim = Painter.Br(Dim);
        var good = Painter.Br(Teal);

        if (s.FpsOk)
        {
            DrawBigNumber(p, t.X + 16, t.Y + 51, Fmt.N(s.Fps), "FPS", good, muted, 29, t.W - 30);
            p.DrawCaptionBadge(string.IsNullOrWhiteSpace(s.FpsLabel) ? "Активное приложение" : s.FpsLabel,
                t.X + t.W / 2, t.Y + 143, 10.4, Teal, false, FontWeights.Bold, "Segoe UI",
                s.FpsAppIcon, t.W - 14, 20);
        }
        else
        {
            p.DrawText("—", t.X + 16, t.Y + 50, 29, dim, FontWeights.SemiBold, "Bahnschrift");
            p.DrawCaptionBadge(string.IsNullOrWhiteSpace(s.FpsStatus) ? "нет данных" : s.FpsStatus,
                t.X + t.W / 2, t.Y + 143, 10.0, Dim, false, FontWeights.SemiBold, "Segoe UI",
                null, t.W - 14, 20);
        }
    }

    private void DrawPowerTile(Painter p, Tile t, SensorSnapshot s)
    {
        TileLabel(p, t, "ПИТАНИЕ GPU", Amber);
        var ink = Painter.Br(Ink);
        var muted = Painter.Br(Painter.WithAlpha(Muted, 225));
        var dim = Painter.Br(Dim);
        if (s.GpuOk)
        {
            DrawBigNumber(p, t.X + 16, t.Y + 51, Fmt.N(s.GpuPowerW), "Вт", ink, muted, 29, t.W - 30);
            p.DrawText("энергопотребление", t.X + 16, t.Y + 105, 9.0, muted, FontWeights.Medium, "Segoe UI", t.W - 28);
        }
        else
        {
            p.DrawText("—", t.X + 16, t.Y + 50, 29, dim, FontWeights.SemiBold, "Bahnschrift");
            p.DrawText("нет данных", t.X + 16, t.Y + 104, 9.0, muted, FontWeights.Medium, "Segoe UI", t.W - 28);
        }
    }

    private void DrawBoardTile(Painter p, Tile t, SensorSnapshot s)
    {
        bool ok = s.BoardTempC.HasValue;
        Color accent = ok ? Painter.TempColor(s.BoardTempC!.Value) : Amber;
        TileLabel(p, t, "ТЕМП. ПЛАТЫ", accent);
        var muted = Painter.Br(Painter.WithAlpha(Muted, 225));
        var dim = Painter.Br(Dim);
        if (ok)
        {
            string value = $"{Fmt.N(s.BoardTempC!.Value, "0.0")}°C";
            p.DrawText(value, t.X + 16, t.Y + 50, 25.5, Painter.Br(accent), FontWeights.SemiBold, "Bahnschrift", t.W - 28);
            p.DrawText("датчик платы", t.X + 16, t.Y + 105, 9.0, muted, FontWeights.Medium, "Segoe UI", t.W - 28);
        }
        else
        {
            p.DrawText("—", t.X + 16, t.Y + 50, 29, dim, FontWeights.SemiBold, "Bahnschrift");
            p.DrawText(string.IsNullOrWhiteSpace(s.BoardStatus) ? "нет датчика" : s.BoardStatus, t.X + 16, t.Y + 104, 8.8, muted, FontWeights.Medium, "Segoe UI", t.W - 28);
        }
    }

    // ───────────────────────── Мини-шкалы потоков CPU ─────────────────────────

    private Color CoreColor(double v) => Painter.Mix(Sky, Amber, Fmt.Clamp01((v - 72) / 28.0));

    private void DrawCoresTile(Painter p, Tile t, SensorSnapshot s)
    {
        TileLabel(p, t, "ЗАГРУЗКА ПО ЯДРАМ", Sky, t.W - 150);
        int n = CoreCount(s);
        p.DrawTextRight(Loc.Format("{0} ПОТОКОВ · %", n), t.X + t.W - 14, t.Y + 13, 7.9, Painter.Br(Painter.WithAlpha(Muted, 200)), FontWeights.SemiBold, "Segoe UI");

        const int cols = 8;
        double inner = t.W - 24;
        double cellW = inner / cols;
        for (int i = 0; i < n; i++)
        {
            int row = i / cols, col = i % cols;
            double ccx = t.X + 12 + (col + 0.5) * cellW;
            double ccy = t.Y + 54 + row * 56;
            double target = i < s.CpuCores.Length ? Fmt.Clamp(s.CpuCores[i], 0, 100) : 0;
            double v = Fmt.Clamp(Current($"core{i}", target), 0, 100);
            Color accent = CoreColor(v);
            DrawGauge(p, ccx, ccy, 14.5, 3.2, v / 100.0, accent, true, true);
            DrawNeedle(p, ccx, ccy, 14.5, v / 100.0, accent, true, true);
            p.DrawTextInkCentered($"{Fmt.N(Math.Round(v))}%", ccx, ccy + 22, 8.3, Painter.Br(Painter.Col(226, 237, 250)), FontWeights.SemiBold, "Bahnschrift");
        }
    }

    // ───────────────────────── Накопители ─────────────────────────

    private void DrawStorageTile(Painter p, Tile t, SensorSnapshot s, AppSettings cfg)
    {
        bool temp = On(cfg, MetricKind.SsdTemp), load = On(cfg, MetricKind.SsdLoad);
        TileLabel(p, t, "НАКОПИТЕЛИ · SSD", Teal);
        p.DrawTextRight("АКТИВНОСТЬ И ТЕМПЕРАТУРА", t.X + t.W - 14, t.Y + 13, 7.9, Painter.Br(Painter.WithAlpha(Muted, 190)), FontWeights.SemiBold, "Segoe UI");

        var palette = new[] { Teal, Violet, Sky, Pink };
        var ink = Painter.Br(Painter.Col(241, 246, 252, 238));
        var dim = Painter.Br(Dim);
        double right = t.X + t.W - 14;

        var disks = VisibleDisks(s, cfg);
        for (int i = 0; i < disks.Count; i++)
        {
            var d = disks[i];
            var lc = palette[i % palette.Length];
            double centerY = t.Y + 48 + i * 40;

            // Буква диска в цветном бейдже.
            p.RoundRect(Painter.Br(lc), null, 0, t.X + 14, centerY - 11, 22, 22, 7);
            p.DrawTextInkCentered(d.Letter, t.X + 25, centerY, 10.2, Painter.Br(Painter.Col(7, 16, 30)), FontWeights.Bold, "Segoe UI");

            double modelX = t.X + 46;
            double modelRight = right;

            double tempLeft = right;
            if (temp)
            {
                string tt = d.TempC.HasValue ? $"{Fmt.N(d.TempC.Value)}°C" : "н/д";
                Brush tb = d.TempC.HasValue ? Painter.Br(Painter.TempColor(d.TempC.Value)) : dim;
                p.DrawTextRight(tt, right, centerY - 6.8, 10.0, tb, FontWeights.SemiBold, "Bahnschrift");
                tempLeft = right - 45;
                modelRight = tempLeft - 6;
            }

            if (load)
            {
                double pctRight = temp ? tempLeft - 8 : right;
                bool available = d.ActivityPercent.HasValue;
                double target = available ? Fmt.Clamp(d.ActivityPercent!.Value, 0, 100) : 0;
                double v = available ? Fmt.Clamp(Current($"disk{d.Index}", target), 0, 100) : 0;
                double dialCx = pctRight - 50;
                double dialCy = centerY;
                DrawGauge(p, dialCx, dialCy, 14.5, 3.2, v / 100.0, lc, available, true);
                DrawNeedle(p, dialCx, dialCy, 14.5, v / 100.0, lc, available, true);

                string pct = available ? $"{Fmt.N(Math.Round(v))}%" : "—";
                p.DrawTextRight(pct, pctRight, centerY - 6.8, 10.0, available ? ink : dim, FontWeights.SemiBold, "Bahnschrift");
                modelRight = dialCx - 15 - 10;
            }

            p.DrawText(d.ShortModel, modelX, centerY - 7.2, 9.8, ink, FontWeights.Medium, "Segoe UI", Math.Max(36, modelRight - modelX));
        }
    }
}
