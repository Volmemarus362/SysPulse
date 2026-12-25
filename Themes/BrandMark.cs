using System.Windows;
using System.Windows.Media;

namespace PulseEye.Themes;

/// <summary>
/// Палитра фирменного знака для конкретного оформления. Базовый знак — «Янтарный пульс»:
/// синяя плитка, белый глаз, синяя радужка и янтарная линия пульса. Остальные дизайны
/// подставляют свои акценты, сохраняя геометрию и читаемость.
/// </summary>
internal readonly record struct BrandPalette(
    Color TileTop, Color TileBottom, Color Eye, Color IrisTop, Color IrisBottom, Color Pulse)
{
    private static readonly Color Amber = Color.FromRgb(0xFF, 0xC5, 0x3D);
    private static readonly Color White = Colors.White;
    private static readonly Color Black = Color.FromRgb(0x00, 0x00, 0x00);

    /// <summary>Исходный знак приложения (как в Resources\app.ico).</summary>
    public static readonly BrandPalette Default = new(
        Color.FromRgb(0x4F, 0xB7, 0xFD), Color.FromRgb(0x34, 0x55, 0xDD), White,
        Color.FromRgb(0x49, 0x9A, 0xFA), Color.FromRgb(0x37, 0x7B, 0xF6), Amber);

    public static BrandPalette For(StudioLook k)
    {
        Color a = k.Accent, b = k.Accent2;
        string id = k.Id.ToLowerInvariant();
        bool neutral = id.EndsWith("obsidian") || Saturation(a) < 0.18;
        if (neutral)
        {
            // Obsidian: холодная сталь без цветного акцента — плитка уходит в графит,
            // глаз остаётся белым, пульс — янтарным.
            return new BrandPalette(
                Painter.Mix(a, Color.FromRgb(0x0F, 0x17, 0x2A), 0.55),
                Painter.Mix(b, Color.FromRgb(0x0F, 0x17, 0x2A), 0.78),
                White,
                Painter.Mix(a, Color.FromRgb(0x0F, 0x17, 0x2A), 0.80),
                Painter.Mix(b, Color.FromRgb(0x0F, 0x17, 0x2A), 0.90),
                Amber);
        }
        if (id is "ember" or "horizon-ember")
        {
            // Ember: тёплая плитка, тёмная обожжённая радужка и светлый кремовый пульс,
            // чтобы знак не сливался с янтарём самой темы.
            return new BrandPalette(
                Painter.Mix(a, White, 0.16),
                Painter.Mix(b, Color.FromRgb(0x7C, 0x2D, 0x12), 0.45),
                White,
                Painter.Mix(a, Color.FromRgb(0x43, 0x18, 0x0A), 0.55),
                Painter.Mix(b, Color.FromRgb(0x43, 0x18, 0x0A), 0.70),
                Color.FromRgb(0xFF, 0xF4, 0xDE));
        }
        // Общий случай: плитка из акцента и второго акцента, радужка темнее плитки,
        // пульс — фирменный янтарь (на тёмной радужке он читается в любой теме).
        Color pulse = id == "paper" ? White : Amber;
        return new BrandPalette(
            Painter.Mix(a, White, 0.18),
            Painter.Mix(b, Black, 0.22),
            White,
            Painter.Mix(a, Black, 0.38),
            Painter.Mix(b, Black, 0.58),
            pulse);
    }

    private static double Saturation(Color c)
    {
        int max = Math.Max(c.R, Math.Max(c.G, c.B));
        int min = Math.Min(c.R, Math.Min(c.G, c.B));
        return max == 0 ? 0 : (max - min) / (double)max;
    }
}

/// <summary>
/// Знак PulseEye «Янтарный пульс»: скруглённая плитка, глаз, радужка и линия пульса.
/// Вектор повторяет Resources\app.png (исходник 256×256) и работает без растровых ресурсов.
/// </summary>
internal static class BrandMark
{
    /// <summary>Рисует исходный знак в квадрате <paramref name="size"/> со скруглением 30 %.</summary>
    public static void Draw(Painter p, double x, double y, double size) => Draw(p, x, y, size, BrandPalette.Default);

    /// <summary>Рисует знак в палитре оформления: вертикаль, горизонталь и компактная полоска используют один вызов.</summary>
    public static void Draw(Painter p, double x, double y, double size, BrandPalette pal)
    {
        if (size <= 0) return;
        double u = size / 256.0;
        Point Pt(double px, double py) => new(x + px * u, y + py * u);

        var bg = new LinearGradientBrush(pal.TileTop, pal.TileBottom, 45);
        bg.Freeze();
        p.RoundRect(bg, null, 0, x, y, size, size, size * 0.30);

        // Глаз: две симметричные дуги от левого уголка к правому (вершины на y=83 и y=173 исходника).
        var eye = new StreamGeometry();
        using (var g = eye.Open())
        {
            g.BeginFigure(Pt(43, 128), true, true);
            g.QuadraticBezierTo(Pt(127.5, 38), Pt(212, 128), true, true);
            g.QuadraticBezierTo(Pt(127.5, 218), Pt(43, 128), true, true);
        }
        eye.Freeze();
        p.Dc.DrawGeometry(Painter.Br(pal.Eye), null, eye);

        // Радужка: круг внутри глаза, темнее плитки, чтобы линия пульса читалась на нём.
        var iris = new LinearGradientBrush(pal.IrisTop, pal.IrisBottom, 90);
        iris.Freeze();
        p.Dc.DrawEllipse(iris, null, Pt(128, 128), 40 * u, 40 * u);

        // Пульс: горизонталь слева, плавный подъём к пику, спад к впадине, возврат и горизонталь справа.
        var pulse = new StreamGeometry();
        using (var g = pulse.Open())
        {
            g.BeginFigure(Pt(102, 133.5), false, false);
            g.LineTo(Pt(117, 133.5), true, true);
            g.BezierTo(Pt(121, 133.5), Pt(122, 107.5), Pt(126, 107.5), true, true);
            g.BezierTo(Pt(130, 107.5), Pt(128, 148), Pt(132.5, 148), true, true);
            g.BezierTo(Pt(136.5, 148), Pt(137.5, 133.5), Pt(142, 133.5), true, true);
            g.LineTo(Pt(154, 133.5), true, true);
        }
        pulse.Freeze();
        // В исходнике линия 8–9 единиц из 256; на маленьких логотипах слегка утолщаем, чтобы не пропадала.
        p.Dc.DrawGeometry(null, Painter.Stroke(Painter.Br(pal.Pulse), Math.Max(1.2, 8.6 * u)), pulse);
    }
}
