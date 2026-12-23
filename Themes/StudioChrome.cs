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

/// <summary>Единая палитра для нового адаптивного движка тем (вертикаль, горизонталь, компакт).</summary>
internal sealed class StudioLook
{
    public string Id = "", Title = "SysPulse", Subtitle = "", Body = "Segoe UI", Num = "Bahnschrift";
    public bool Light, Horizon;
    public FontWeight NumWeight = FontWeights.SemiBold;
    public Color BgTop, BgBottom, Border, Card, CardBorder, Accent, Accent2, Text, Muted, Dim, Good, Warn, Bad, GlowA, GlowB;
    public double Radius = 18, CardRadius = 15;

    public static StudioLook From(ThemeSpec s) => new()
    {
        Id = s.Id, Title = s.HeaderTitle, Subtitle = s.HeaderSubtitle, Body = s.BodyFont, Num = s.NumFont,
        NumWeight = s.NumWeight, Light = s.Light,
        BgTop = s.BgTop, BgBottom = s.BgBottom, Border = s.Border, Card = s.Card, CardBorder = s.CardBorder,
        Accent = s.Accent, Accent2 = s.Accent2, Text = s.Text, Muted = s.Muted, Dim = s.Dim,
        Good = s.Good, Warn = s.Warn, Bad = s.Bad, GlowA = s.Accent, GlowB = s.Accent2,
        Radius = s.Radius, CardRadius = s.CardRadius,
    };

    public static StudioLook From(HorizonPalette p) => new()
    {
        Id = p.Id, Title = "SysPulse", Subtitle = p.Subtitle, Body = "Segoe UI", Num = "Bahnschrift",
        NumWeight = FontWeights.SemiBold, Light = false, Horizon = true,
        BgTop = p.BgTop, BgBottom = p.BgBottom, Border = p.Border,
        Card = Painter.Mix(p.BgTop, p.Ink, 0.035), CardBorder = p.TileBorder,
        Accent = p.Teal, Accent2 = p.Sky, Text = p.Ink, Muted = p.Muted, Dim = p.Dim,
        Good = p.Teal, Warn = p.Amber, Bad = p.Pink, GlowA = p.Teal, GlowB = p.Violet,
        Radius = 18, CardRadius = 16,
    };
}

internal readonly record struct StudioHeader(Rect Toggle, Rect? Hide, double Top, double Size, double Pad, double Bottom, double ContentTop, double BrandRight);

/// <summary>Общая графика нового поколения: фон, шапка, стеклянные поверхности, кнопки.</summary>
internal static class StudioDraw
{
    public static LinearGradientBrush Gradient(Color a, Color b, double angle = 0)
    {
        var g = new LinearGradientBrush(a, b, angle);
        g.Freeze();
        return g;
    }

    public static Color Opaque(Color c) => Color.FromArgb(255, c.R, c.G, c.B);
    public static Color A(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);

    public static void Backdrop(Painter p, StudioLook k, double w, double h, AppSettings cfg)
    {
        byte alpha = (byte)Math.Round(255 * Fmt.Clamp(cfg.BackgroundOpacity, 0.35, 1.0));
        p.RoundRect(Gradient(A(k.BgTop, alpha), A(k.BgBottom, alpha), 90), null, 0, 0, 0, w, h, k.Radius);
        p.SetClipRounded(0, 0, w, h, k.Radius);

        // Мягкие цветные источники света: дают глубину, но не отвлекают от цифр.
        Glow(p, w * 0.86, h * 0.02, Math.Max(120, Math.Min(w * 0.58, 360)), Math.Max(90, Math.Min(h * 0.45, 240)), k.GlowA, k.Light ? (byte)18 : (byte)43);
        Glow(p, w * 0.08, h * 0.82, Math.Max(130, Math.Min(w * 0.62, 390)), Math.Max(100, Math.Min(h * 0.55, 270)), k.GlowB, k.Light ? (byte)13 : (byte)30);
        if (!k.Light)
        {
            Glow(p, w * 0.48, h * 1.04, Math.Max(100, w * 0.45), Math.Max(60, h * 0.30), k.Accent, (byte)13);
            // Тонкий световой блик по верхней кромке.
            var sheen = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new GradientStop(A(k.Accent, 0), 0),
                    new GradientStop(A(Painter.Mix(k.Accent, Colors.White, 0.35), 115), 0.5),
                    new GradientStop(A(k.Accent2, 0), 1),
                }, new Point(0, 0), new Point(1, 0));
            sheen.Freeze();
            p.Dc.DrawLine(new Pen(sheen, 1), new Point(k.Radius, 0.7), new Point(w - k.Radius, 0.7));
        }
        p.ClearClip();
        p.RoundRect(null, Painter.Br(k.Border), 1, 0.5, 0.5, w - 1, h - 1, k.Radius);
    }

    public static void Glow(Painter p, double cx, double cy, double rx, double ry, Color c, byte a)
    {
        var rg = new RadialGradientBrush(A(c, a), A(c, 0));
        rg.Freeze();
        p.Dc.DrawEllipse(rg, null, new Point(cx, cy), rx, ry);
    }

    public static void Card(Painter p, StudioLook k, double x, double y, double w, double h, Color accent, double radius = 14, bool strong = false)
    {
        var top = k.Light ? Painter.Mix(k.Card, accent, strong ? 0.075 : 0.035) : Painter.Mix(k.Card, accent, strong ? 0.105 : 0.05);
        var bottom = k.Light ? Painter.Mix(k.Card, k.BgBottom, 0.25) : Painter.Mix(k.Card, k.BgBottom, k.Horizon ? 0.35 : 0.42);
        p.RoundRect(Gradient(top, bottom, 90), Painter.Br(Painter.Mix(k.CardBorder, accent, strong ? 0.30 : 0.14)), 1, x, y, w, h, radius);
        // Тонкая цветная линия сверху внутри карточки — акцентная подпись группы датчиков.
        var line = Gradient(A(accent, (byte)(k.Light ? 120 : 175)), A(k.Accent2, 0), 0);
        p.Dc.DrawLine(new Pen(line, 1.2), new Point(x + radius + 2, y + 1.1), new Point(Math.Min(x + w - 10, x + radius + 2 + Math.Max(28, w * 0.34)), y + 1.1));
    }

    public static void Pill(Painter p, double x, double y, string text, Color accent, bool light, double size = 8.2, double h = 17, double padX = 6)
    {
        var tf = p.MakeText(text, size, Painter.Br(accent), FontWeights.Bold, "Segoe UI");
        double w = Math.Min(90, tf.Width + padX * 2);
        p.RoundRect(Painter.Br(A(accent, (byte)(light ? 26 : 34))), Painter.Br(A(accent, (byte)(light ? 95 : 105))), 1, x, y, w, h, Math.Min(6, h / 2));
        p.DrawText(text, x + padX, y + (h - size * 1.32) / 2, size, Painter.Br(light ? Painter.Mix(accent, Colors.Black, 0.18) : Painter.Mix(accent, Colors.White, 0.38)), FontWeights.Bold, "Segoe UI", w - padX * 2);
    }

    public static double FitSize(Painter p, string text, double maxWidth, double maxSize, double minSize, FontWeight weight, string family)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 0) return maxSize;
        double size = maxSize;
        while (size > minSize)
        {
            var ft = p.MakeText(text, size, Painter.Br(Colors.White), weight, family);
            if (ft.Width <= maxWidth) break;
            size -= Math.Max(0.35, size * 0.045);
        }
        return Math.Max(minSize, size);
    }

    public static void Bar(Painter p, double x, double y, double w, double h, double fraction, Color from, Color to, Color track)
    {
        p.RoundRect(Painter.Br(track), null, 0, x, y, w, h, h / 2);
        double fw = Math.Max(h, w * Math.Clamp(fraction, 0, 1));
        if (fraction <= 0) fw = 0;
        if (fw > 0.1) p.RoundRect(Gradient(from, to, 0), null, 0, x, y, Math.Min(w, fw), h, h / 2);
    }

    public static void DrawButton(Painter p, double x, double y, double s, Color accent, Color accent2, bool light, StudioGlyph glyph)
    {
        p.RoundRect(Gradient(A(accent2, (byte)(light ? 26 : 40)), A(accent, (byte)(light ? 18 : 28)), 45),
            Painter.Br(A(accent2, (byte)(light ? 120 : 125))), 1, x, y, s, s, s * 0.32);
        var stroke = Painter.Stroke(Painter.Br(light ? Painter.Mix(accent2, Colors.Black, 0.2) : Painter.Mix(accent2, Colors.White, 0.28)), Math.Max(1.45, s * 0.055));
        double cx = x + s / 2, cy = y + s / 2, r = s * 0.155;
        if (glyph == StudioGlyph.Hide)
            p.Dc.DrawLine(stroke, new Point(cx - r, cy), new Point(cx + r, cy));
        else
        {
            bool up = glyph == StudioGlyph.Up;
            double edgeY = cy + (up ? r * 0.52 : -r * 0.52);
            double middleY = cy + (up ? -r * 0.58 : r * 0.58);
            p.Dc.DrawLine(stroke, new Point(cx - r, edgeY), new Point(cx, middleY));
            p.Dc.DrawLine(stroke, new Point(cx, middleY), new Point(cx + r, edgeY));
        }
    }

    public static StudioHeader Header(Painter p, StudioLook k, double w, double h, SensorSnapshot s, AppSettings cfg, bool compact = false)
    {
        bool small = compact || h < 170 || w < 340;
        double pad = compact ? Math.Clamp(w * 0.04, 9, 18) : Math.Clamp(w * 0.038, 8, 22);
        double bs = compact ? Math.Clamp(h * 0.54, 23, 31) : (small ? 24 : 30);
        double top = compact ? (h - bs) / 2 : (small ? 5 : 10);
        double bottom = compact ? 0 : (small ? 8 : 11);
        double right = w - pad;
        Rect? hide = null;
        Rect toggle;
        double bx = right - bs;
        if (cfg.HideTongueEnabled)
        {
            hide = new Rect(bx, top, bs, bs);
            DrawButton(p, bx, top, bs, k.Accent, k.Accent2, k.Light, StudioGlyph.Hide);
            bx -= bs + 6;
        }
        toggle = new Rect(bx, top, bs, bs);
        DrawButton(p, bx, top, bs, k.Accent2, k.Accent, k.Light, StudioGlyph.Up);

        double logo = compact ? Math.Clamp(h * 0.57, 25, 34) : bs;
        double x = pad;
        // В обычном режиме название тоже уступает место датчикам на очень узком окне,
        // а в компактной полоске исчезает первым при сужении ниже естественной ширины.
        bool showBrand = compact ? w >= 620 : w >= 280;
        double brandRight = 0;
        if (showBrand)
        {
            var lg = new LinearGradientBrush(k.Accent, k.Accent2, 45);
            lg.Freeze();
            p.RoundRect(lg, null, 0, x, top + (bs - logo) / 2, logo, logo, logo * 0.30);
            // Белая линия пульса, вписанная в квадрат логотипа.
            double lx = x, ly = top + (bs - logo) / 2, q = logo / 28.0;
            var pts = new[]
            {
                new Point(lx + 6 * q, ly + 18 * q), new Point(lx + 10.5 * q, ly + 18 * q), new Point(lx + 13 * q, ly + 11.5 * q),
                new Point(lx + 16.5 * q, ly + 23.5 * q), new Point(lx + 19.5 * q, ly + 8.5 * q), new Point(lx + 22 * q, ly + 18 * q), new Point(lx + 25.5 * q, ly + 18 * q),
            };
            var geo = new StreamGeometry();
            using (var g = geo.Open()) { g.BeginFigure(pts[0], false, false); g.PolyLineTo(pts, true, true); }
            geo.Freeze();
            var pen = Painter.Stroke(Painter.Br(Colors.White), Math.Max(1.45, 2.15 * q));
            p.Dc.DrawGeometry(null, pen, geo);

            double tx = x + logo + (small ? 7 : 9);
            double titleSize = compact ? 15.4 : (small ? 13.4 : 16.6);
            double titleY = compact ? top + (bs - 15.4 * 1.34) / 2 - 1.6 : top + (bs - titleSize * 1.34) / 2 - 0.5;
            double titleW = p.DrawText(k.Title, tx, titleY, titleSize, Painter.Br(k.Text), FontWeights.Bold, "Segoe UI", bx - 48 - tx);
            if (compact)
            {
                // В компактной полоске под названием остаётся только практичная подсказка горячих клавиш.
                double subW = p.DrawText(Loc.T("Клик-сквозь · Ctrl+Alt+L"), tx + 0.5, titleY + 15.6, 6.75, Painter.Br(A(k.Muted, 225)), FontWeights.SemiBold, "Segoe UI", Math.Max(20, bx - 46 - tx));
                brandRight = tx + Math.Max(titleW, subW);
            }
            else if (!small)
            {
                // На узкой вертикальной карточке оставляем самую полезную подсказку — горячую клавишу.
                string sub = w >= 500 ? k.Subtitle + "  ·  " + Loc.T("Клик-сквозь · Ctrl+Alt+L") : Loc.T("Клик-сквозь · Ctrl+Alt+L");
                p.DrawText(sub, tx + 0.5, titleY + titleSize * 0.93 + 3.2, 7.7,
                    Painter.Br(A(k.Muted, 225)), FontWeights.SemiBold, "Segoe UI", bx - 46 - tx);
                brandRight = tx + Math.Max(titleW, p.MakeText(sub, 7.7, Painter.Br(k.Muted), FontWeights.SemiBold, "Segoe UI").Width);
            }
            else
            {
                string sub = w >= 500 ? k.Subtitle + "  ·  " + Loc.T("Клик-сквозь · Ctrl+Alt+L") : Loc.T("Клик-сквозь · Ctrl+Alt+L");
                double sw = p.DrawText(sub, tx + 0.5, titleY + titleSize * 1.32 + 0.6, 6.9, Painter.Br(A(k.Muted, 225)), FontWeights.SemiBold, "Segoe UI", bx - 46 - tx);
                brandRight = tx + Math.Max(titleW, sw);
            }
        }
        // Время — контрастный чип с акцентом. Его можно отключить в настройках;
        // при нехватке места он уступает показателям первым.
        double clockW = 60, clockX = bx - 9 - clockW;
        if (cfg.ShowClock && !compact && clockX > brandRight + 8)
        {
            string clock = s.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            double cy = top + bs / 2;
            p.RoundRect(Gradient(A(k.Accent2, (byte)(k.Light ? 24 : 30)), A(k.Accent, (byte)(k.Light ? 18 : 24)), 25),
                Painter.Br(A(k.Accent, (byte)(k.Light ? 135 : 125))), 1, clockX, cy - 10.5, clockW, 21, 6.5);
            p.DrawTextCentered(clock, clockX + clockW / 2, cy - 7.2, 10.2, Painter.Br(k.Text), FontWeights.Bold, "Bahnschrift");
        }
        return new StudioHeader(toggle, hide, top, bs, pad, bottom, top + bs + (compact ? 0 : (small ? 7 : 10)), brandRight);
    }

    public static void Dots(Painter p, double cx, double cy, double w, Color accent, Color accent2)
    {
        for (int i = 0; i < 3; i++)
        {
            var c = Painter.Mix(accent, accent2, i / 2.0);
            p.Dc.DrawEllipse(Painter.Br(A(c, (byte)(220 - i * 55))), null, new Point(cx - 6 + i * 6, cy), 1.6, 1.6);
        }
    }
}

internal enum StudioGlyph { Up, Down, Hide }
