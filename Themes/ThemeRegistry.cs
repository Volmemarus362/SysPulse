using System.Windows;
using System.Windows.Media;

namespace SysPulse.Themes;

public static class ThemeRegistry
{
    /// <summary>Дизайны вертикального формата: карточки, кольца, мини-полоски.</summary>
    public static readonly IReadOnlyList<WidgetTheme> Vertical = new WidgetTheme[]
    {
        new StudioCardTheme(new ThemeSpec
        {
            Id = "graphite",
            Name = "Graphite",
            Description = "Тёмный минимализм · неоновый циан",
            Light = false, Glow = true,
            BgTop = Painter.Col(20, 25, 35), BgBottom = Painter.Col(9, 12, 19), Border = Painter.Col(255, 255, 255, 40),
            Card = Painter.Col(255, 255, 255, 18), CardBorder = Painter.Col(255, 255, 255, 24),
            Chip = Painter.Col(255, 255, 255, 22),
            Accent = Painter.Col(56, 189, 248), Accent2 = Painter.Col(129, 140, 248),
            Text = Painter.Col(248, 250, 252), Muted = Painter.Col(148, 163, 184), Dim = Painter.Col(100, 116, 139),
            Good = Painter.Col(52, 211, 153), Warn = Painter.Col(251, 191, 36), Bad = Painter.Col(248, 113, 113),
            Radius = 19, CardRadius = 14, NumFont = "Bahnschrift",
            HeaderTitle = "SysPulse", HeaderSubtitle = "СИСТЕМНЫЙ ПУЛЬС",
        }),
        new StudioCardTheme(new ThemeSpec
        {
            Id = "obsidian",
            Name = "Obsidian",
            Description = "Угольно-чёрный · холодное серебро",
            Light = false, Glow = false,
            BgTop = Painter.Col(6, 8, 12), BgBottom = Painter.Col(0, 1, 3), Border = Painter.Col(203, 213, 225, 56),
            Card = Painter.Col(16, 19, 26, 250), CardBorder = Painter.Col(203, 213, 225, 34),
            Chip = Painter.Col(255, 255, 255, 18),
            Accent = Painter.Col(226, 232, 240), Accent2 = Painter.Col(148, 163, 184),
            Text = Painter.Col(248, 250, 252), Muted = Painter.Col(148, 163, 184), Dim = Painter.Col(100, 116, 139),
            Good = Painter.Col(52, 211, 153), Warn = Painter.Col(251, 191, 36), Bad = Painter.Col(248, 113, 113),
            Radius = 17, CardRadius = 12, NumFont = "Bahnschrift",
            HeaderTitle = "SysPulse", HeaderSubtitle = "OBSIDIAN · SYSTEM PULSE",
        }),
        new StudioCardTheme(new ThemeSpec
        {
            Id = "neon",
            Name = "Neon",
            Description = "Киберпанк · фиолет и розовый неон",
            Light = false, Glow = true, UppercaseLabels = true, AccentStripe = true, Mono = true,
            BgTop = Painter.Col(24, 11, 46), BgBottom = Painter.Col(6, 4, 15), Border = Painter.Col(192, 132, 252, 92),
            Card = Painter.Col(255, 255, 255, 15), CardBorder = Painter.Col(244, 114, 182, 46),
            Chip = Painter.Col(255, 255, 255, 22),
            Accent = Painter.Col(255, 79, 216), Accent2 = Painter.Col(34, 211, 238),
            Text = Painter.Col(253, 244, 255), Muted = Painter.Col(196, 181, 253), Dim = Painter.Col(124, 107, 168),
            Good = Painter.Col(52, 211, 153), Warn = Painter.Col(250, 204, 21), Bad = Painter.Col(251, 113, 133),
            Radius = 16, CardRadius = 9, BodyFont = "Consolas", NumFont = "Consolas", NumWeight = FontWeights.Bold, LabelWeight = FontWeights.Bold,
            HeaderTitle = "SysPulse", HeaderSubtitle = "REALTIME TELEMETRY",
        }),
        new StudioCardTheme(new ThemeSpec
        {
            Id = "paper",
            Name = "Paper",
            Description = "Светлая · тёплый фон и индиго",
            Light = true, Shadow = true, ShadowMargin = 10,
            BgTop = Painter.Col(251, 249, 244), BgBottom = Painter.Col(242, 237, 228), Border = Painter.Col(120, 100, 70, 45),
            Card = Painter.Col(255, 255, 255, 250), CardBorder = Painter.Col(35, 28, 18, 22),
            Chip = Painter.Col(31, 41, 55, 12),
            Accent = Painter.Col(79, 70, 229), Accent2 = Painter.Col(234, 88, 12),
            Text = Painter.Col(28, 25, 23), Muted = Painter.Col(100, 116, 139), Dim = Painter.Col(148, 163, 184),
            Good = Painter.Col(22, 163, 74), Warn = Painter.Col(217, 119, 6), Bad = Painter.Col(220, 38, 38),
            Radius = 20, CardRadius = 15, NumFont = "Bahnschrift",
            HeaderTitle = "SysPulse", HeaderSubtitle = "СИСТЕМНЫЙ МОНИТОР",
        }),
        new StudioCardTheme(new ThemeSpec
        {
            Id = "midnight",
            Name = "Midnight Pro",
            Description = "Глубокий синий · платина и лёд",
            Light = false, Glow = true,
            BgTop = Painter.Col(10, 22, 40), BgBottom = Painter.Col(3, 8, 18), Border = Painter.Col(125, 211, 252, 70),
            Card = Painter.Col(148, 197, 255, 16), CardBorder = Painter.Col(125, 211, 252, 42),
            Chip = Painter.Col(148, 197, 255, 24),
            Accent = Painter.Col(34, 211, 238), Accent2 = Painter.Col(96, 165, 250),
            Text = Painter.Col(240, 249, 255), Muted = Painter.Col(148, 180, 205), Dim = Painter.Col(91, 122, 148),
            Good = Painter.Col(52, 211, 153), Warn = Painter.Col(251, 191, 36), Bad = Painter.Col(248, 113, 113),
            Radius = 20, CardRadius = 15, NumFont = "Bahnschrift",
            HeaderTitle = "SysPulse", HeaderSubtitle = "MIDNIGHT · TELEMETRY SUITE",
        }),
        new StudioCardTheme(new ThemeSpec
        {
            Id = "ember",
            Name = "Ember",
            Description = "Тёмный янтарь · тёплый закат",
            Light = false, Glow = true,
            BgTop = Painter.Col(35, 17, 19), BgBottom = Painter.Col(13, 6, 9), Border = Painter.Col(251, 146, 60, 78),
            Card = Painter.Col(43, 23, 25, 244), CardBorder = Painter.Col(251, 146, 60, 52),
            Chip = Painter.Col(255, 200, 150, 22),
            Accent = Painter.Col(251, 146, 60), Accent2 = Painter.Col(251, 191, 36),
            Text = Painter.Col(255, 244, 235), Muted = Painter.Col(222, 178, 154), Dim = Painter.Col(158, 114, 98),
            Good = Painter.Col(110, 231, 183), Warn = Painter.Col(253, 224, 71), Bad = Painter.Col(251, 113, 133),
            Radius = 19, CardRadius = 14, NumFont = "Bahnschrift",
            HeaderTitle = "SysPulse", HeaderSubtitle = "EMBER \u00B7 TELEMETRY SUITE",
        }),
    };

    /// <summary>Дизайны горизонтального формата: аналоговые шкалы со стрелками.</summary>
    public static readonly IReadOnlyList<WidgetTheme> Horizontal = new WidgetTheme[]
    {
        new StudioHorizonTheme(HorizonTheme.AzurePalette),
        new StudioHorizonTheme(HorizonTheme.ObsidianPalette),
        new StudioHorizonTheme(HorizonTheme.EmberPalette),
        new StudioHorizonTheme(new HorizonPalette(
            "horizon-graphite", "Graphite", "Тёмный графит · неоновый циан", "GRAPHITE · DARK TELEMETRY",
            Painter.Col(20,25,35), Painter.Col(7,10,16), Painter.Col(248,250,252), Painter.Col(148,163,184), Painter.Col(100,116,139),
            Painter.Col(45,212,191), Painter.Col(56,189,248), Painter.Col(129,140,248), Painter.Col(244,114,182), Painter.Col(251,191,36),
            Painter.Col(12,18,28,248), Painter.Col(56,189,248), Painter.Col(129,140,248),
            Painter.Col(120,200,240,48), Painter.Col(120,200,240,34), Painter.Col(210,233,255,90), Painter.Col(166,198,226))),
        new StudioHorizonTheme(new HorizonPalette(
            "horizon-neon", "Neon", "Киберпанк · фиолет и розовый неон", "NEON · AFTERGLOW TELEMETRY",
            Painter.Col(24,11,46), Painter.Col(6,4,15), Painter.Col(253,244,255), Painter.Col(196,181,253), Painter.Col(124,107,168),
            Painter.Col(255,79,216), Painter.Col(34,211,238), Painter.Col(192,132,252), Painter.Col(244,114,182), Painter.Col(250,204,21),
            Painter.Col(18,8,34,248), Painter.Col(255,79,216), Painter.Col(34,211,238),
            Painter.Col(192,132,252,96), Painter.Col(244,114,182,48), Painter.Col(255,220,252,92), Painter.Col(220,200,255))),
        new StudioHorizonTheme(new HorizonPalette(
            "horizon-midnight", "Midnight Pro", "Глубокий синий · платина и лёд", "MIDNIGHT · TELEMETRY SUITE",
            Painter.Col(10,22,40), Painter.Col(3,8,18), Painter.Col(240,249,255), Painter.Col(148,180,205), Painter.Col(91,122,148),
            Painter.Col(34,211,238), Painter.Col(96,165,250), Painter.Col(129,140,248), Painter.Col(103,232,249), Painter.Col(251,191,36),
            Painter.Col(5,14,28,248), Painter.Col(34,211,238), Painter.Col(96,165,250),
            Painter.Col(125,211,252,70), Painter.Col(125,211,252,40), Painter.Col(190,230,255,92), Painter.Col(168,207,235))),
    };

    public static readonly IReadOnlyList<WidgetTheme> All = Vertical.Concat(Horizontal).ToArray();

    public static WidgetTheme Get(string? id) => All.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase)) ?? All[0];

    public static WidgetTheme For(AppSettings cfg) => cfg.Format == "horizontal"
        ? Horizontal.FirstOrDefault(t => string.Equals(t.Id, cfg.HorizontalTheme, StringComparison.OrdinalIgnoreCase)) ?? Horizontal[0]
        : Vertical.FirstOrDefault(t => string.Equals(t.Id, cfg.VerticalTheme, StringComparison.OrdinalIgnoreCase)) ?? Vertical[0];
}
