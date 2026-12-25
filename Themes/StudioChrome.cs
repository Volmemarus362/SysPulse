using System.Globalization;
using System.Windows;
using System.Windows.Media;
using PulseEye.Services;
using Color = System.Windows.Media.Color;
using Brush = System.Windows.Media.Brush;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using FontWeight = System.Windows.FontWeight;
using FontWeights = System.Windows.FontWeights;

namespace PulseEye.Themes;

/// <summary>Единая палитра для нового адаптивного движка тем (вертикаль, горизонталь, компакт).</summary>
internal sealed class StudioLook
{
    public string Id = "", Title = "PulseEye", Subtitle = "", Body = "Segoe UI", Num = "Bahnschrift";
    public bool Light, Horizon;
    public FontWeight NumWeight = FontWeights.SemiBold;
    public Color BgTop, BgBottom, Border, Card, CardBorder, Accent, Accent2, Text, Muted, Dim, Good, Warn, Bad, GlowA, GlowB;
    public double Radius = 18, CardRadius = 15;
    public bool NoGlow, Tinted;

    /// <summary>Семантический акцент окна показателя. Тёмные дизайны меняют не только
    /// рамку приложения, но и палитру самих карточек: серебро Obsidian, неон Neon,
    /// лёд Midnight, янтарь Ember. Slot: 0 GPU, 1 CPU, 2 RAM, 3 FPS, 4 SSD, 5 MB/доп.</summary>
    public Color Tone(int slot)
    {
        switch (Id.ToLowerInvariant())
        {
            case "obsidian":
            case "horizon-obsidian":
            {
                Color[] steel = { Col(226,232,240), Col(148,163,184), Col(203,213,225), Col(186,200,216), Col(125,211,252), Col(148,163,184) };
                return steel[Math.Clamp(slot, 0, steel.Length - 1)];
            }
            case "neon":
            case "horizon-neon":
            {
                Color[] neon = { Col(255,79,216), Col(34,211,238), Col(192,132,252), Col(74,222,128), Col(129,140,248), Col(244,114,182) };
                return neon[Math.Clamp(slot, 0, neon.Length - 1)];
            }
            case "midnight":
            case "horizon-midnight":
            {
                Color[] ice = { Col(34,211,238), Col(96,165,250), Col(129,140,248), Col(56,189,248), Col(125,211,252), Col(103,232,249) };
                return ice[Math.Clamp(slot, 0, ice.Length - 1)];
            }
            case "ember":
            case "horizon-ember":
            {
                Color[] fire = { Col(251,146,60), Col(245,158,11), Col(251,113,133), Col(253,224,71), Col(244,114,182), Col(251,191,36) };
                return fire[Math.Clamp(slot, 0, fire.Length - 1)];
            }
            case "paper":
                return slot == 0 ? Accent : slot == 1 ? Accent2 : Painter.Mix(Accent, Accent2, slot / 10.0);
            case "horizon":
                return slot switch { 0 => Accent, 1 => Accent2, 2 => GlowB, 3 => Good, 4 => Accent2, _ => Warn };
            default:
            {
                Color[] g = { Col(45,212,191), Col(56,189,248), Col(167,139,250), Col(52,211,153), Col(129,140,248), Col(244,114,182) };
                return g[Math.Clamp(slot, 0, g.Length - 1)];
            }
        }
    }

    private static Color Col(byte r, byte g, byte b) => Color.FromRgb(r, g, b);

    public static StudioLook From(ThemeSpec s) => new()
    {
        Id = s.Id, Title = s.HeaderTitle, Subtitle = s.HeaderSubtitle, Body = s.BodyFont, Num = s.NumFont,
        NumWeight = s.NumWeight, Light = s.Light,
        BgTop = s.BgTop, BgBottom = s.BgBottom, Border = s.Border, Card = s.Card, CardBorder = s.CardBorder,
        Accent = s.Accent, Accent2 = s.Accent2, Text = s.Text, Muted = s.Muted, Dim = s.Dim,
        Good = s.Good, Warn = s.Warn, Bad = s.Bad, GlowA = s.Accent, GlowB = s.Accent2,
        Radius = s.Radius, CardRadius = s.CardRadius, NoGlow = !s.Glow && !s.Shadow,
        Tinted = s.Id is "obsidian" or "neon" or "midnight" or "ember" or "graphite",
    };

    public static StudioLook From(HorizonPalette p) => new()
    {
        Id = p.Id, Title = "PulseEye", Subtitle = p.Subtitle, Body = "Segoe UI", Num = "Bahnschrift",
        NumWeight = FontWeights.SemiBold, Light = false, Horizon = true,
        BgTop = p.BgTop, BgBottom = p.BgBottom, Border = p.Border,
        Card = Painter.Mix(p.BgTop, p.Ink, 0.035), CardBorder = p.TileBorder,
        Accent = p.Teal, Accent2 = p.Sky, Text = p.Ink, Muted = p.Muted, Dim = p.Dim,
        Good = p.Teal, Warn = p.Amber, Bad = p.Pink, GlowA = p.Teal, GlowB = p.Violet,
        Radius = 18, CardRadius = 16,
        NoGlow = p.Id == "horizon-obsidian",
        Tinted = p.Id is "horizon-obsidian" or "horizon-neon" or "horizon-midnight" or "horizon-ember" or "horizon-graphite",
    };
}

internal readonly record struct StudioHeader(Rect Toggle, Rect? Hide, Rect? Center, double Top, double Size, double Pad, double Bottom, double ContentTop, double BrandRight, Rect? Battery = null);

/// <summary>Общая графика нового поколения: фон, шапка, стеклянные поверхности, кнопки.</summary>
internal static class StudioDraw
{
    // В развёрнутом виде часы и заряд HID живут на второй строке шапки.
    // Высота окна должна учитывать эту строку, иначе карточкам не хватает места
    // и они раньше времени уходят в плотную сводку.
    internal static bool HasHeaderTail(SensorSnapshot s, AppSettings cfg) =>
        cfg.ShowClock || (cfg.ShowHidBattery && s.WirelessBatteries.Any(b => b.ReportsLevel));

    internal static double ExpandedMeasure(double contentSum, SensorSnapshot s, AppSettings cfg)
    {
        bool tail = HasHeaderTail(s, cfg);
        double total = 50 + contentSum + 11 + (tail ? 25 : 0);
        if (total < 170) total = 36 + contentSum + 8 + (tail ? 24 : 0);
        return total;
    }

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
        if (!k.NoGlow)
        {
            Glow(p, w * 0.86, h * 0.02, Math.Max(120, Math.Min(w * 0.58, 360)), Math.Max(90, Math.Min(h * 0.45, 240)), k.GlowA, k.Light ? (byte)18 : (byte)43);
            Glow(p, w * 0.08, h * 0.82, Math.Max(130, Math.Min(w * 0.62, 390)), Math.Max(100, Math.Min(h * 0.55, 270)), k.GlowB, k.Light ? (byte)13 : (byte)30);
        }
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

    public static void DrawButton(Painter p, double x, double y, double s, Color accent, Color accent2, bool light, StudioGlyph glyph, bool on = true)
    {
        byte bgA = (byte)(light ? 26 : 40), bgB = (byte)(light ? 18 : 28), lineA = (byte)(light ? 120 : 125);
        if (!on) { bgA = (byte)(light ? 14 : 22); bgB = (byte)(light ? 10 : 16); lineA = (byte)(light ? 80 : 92); }
        p.RoundRect(Gradient(A(accent2, bgA), A(accent, bgB), 45),
            Painter.Br(A(accent2, lineA)), 1, x, y, s, s, s * 0.32);
        var stroke = Painter.Stroke(Painter.Br(light ? Painter.Mix(accent2, Colors.Black, 0.2) : Painter.Mix(accent2, Colors.White, 0.28)), Math.Max(1.45, s * 0.055));
        double cx = x + s / 2, cy = y + s / 2, r = s * 0.155;
        if (glyph == StudioGlyph.Center)
        {
            // Значок центра управления: четыре компактные плитки 2×2.
            double q = s * 0.105, gap = s * 0.045;
            for (int ix = 0; ix < 2; ix++)
                for (int iy = 0; iy < 2; iy++)
                    p.RoundRect(Painter.Br(light ? Painter.Mix(accent2, Colors.Black, 0.2) : Painter.Mix(accent2, Colors.White, 0.28)), null, 0.8,
                        cx - q - gap / 2 + ix * (q + gap), cy - q - gap / 2 + iy * (q + gap), q, q, Math.Max(1.4, s * 0.045));
        }
        else if (glyph == StudioGlyph.Battery)
        {
            // Батарея как переключатель: выключенное состояние — контур без сегментов.
            double bw = s * 0.40, bh = s * 0.22, nub = s * 0.055;
            var body = Painter.Stroke(Painter.Br(Painter.Mix(accent2, light ? Colors.Black : Colors.White, light ? 0.2 : 0.28)), Math.Max(1.2, s * 0.048));
            p.Dc.DrawRoundedRectangle(null, body, new Rect(cx - bw / 2, cy - bh / 2, bw - nub, bh), bh * 0.28, bh * 0.28);
            p.Dc.DrawRoundedRectangle(Painter.Br(Painter.Mix(accent2, light ? Colors.Black : Colors.White, light ? 0.2 : 0.28)), null,
                new Rect(cx - bw / 2 + bw - nub + 0.8, cy - bh * 0.2, nub, bh * 0.4), nub * 0.4, nub * 0.4);
            if (on)
            {
                double fillW = (bw - nub) * 0.56;
                p.RoundRect(Painter.Br(Painter.Mix(accent2, light ? Colors.Black : Colors.White, light ? 0.2 : 0.28)), null, bh * 0.16,
                    cx - bw / 2 + bh * 0.22, cy - bh * 0.24, fillW, bh * 0.48, bh * 0.16);
            }
        }
        else if (glyph == StudioGlyph.Hide)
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
        double pad = compact ? Math.Clamp(w * 0.03, 8, 16) : Math.Clamp(w * 0.038, 8, 22);
        // В компактной полоске кнопки чуть меньше: место нужно обязательным часам и заряду.
        // На узкой полоске кнопки дополнительно сжимаются, чтобы не отнимать ширину у показателей.
        double bs = compact ? Math.Clamp(Math.Min(h * 0.50, w * 0.058), 21, 28) : (small ? 24 : 30);
        double top = compact ? (h - bs) / 2 : (small ? 5 : 10);
        double bottom = compact ? 0 : (small ? 8 : 11);
        double right = w - pad;
        Rect? hide = null;
        Rect toggle;
        double bx = right - bs;
        // Кнопка центра управления — крайняя справа (ближе всего к краю окна).
        Rect? center = new Rect(bx, top, bs, bs);
        DrawButton(p, bx, top, bs, k.Accent, k.Accent2, k.Light, StudioGlyph.Center);
        // В компактной полоске рядом — переключатель отображения батареи HID.
        Rect? battery = null;
        if (compact)
        {
            bx -= bs + 3;
            battery = new Rect(bx, top, bs, bs);
            DrawButton(p, bx, top, bs, k.Accent2, k.Accent, k.Light, StudioGlyph.Battery, cfg.ShowHidBattery);
        }
        bx -= bs + (compact ? 3 : 6);
        toggle = new Rect(bx, top, bs, bs);
        // Стрелка показывает действие: из обычного окна сворачиваем в полоску (вверх),
        // из полоски разворачиваем обратно в окно (вниз).
        DrawButton(p, bx, top, bs, k.Accent2, k.Accent, k.Light, compact ? StudioGlyph.Down : StudioGlyph.Up);
        bx -= bs + (compact ? 4 : 6);
        if (cfg.HideTongueEnabled)
        {
            hide = new Rect(bx, top, bs, bs);
            DrawButton(p, bx, top, bs, k.Accent, k.Accent2, k.Light, StudioGlyph.Hide);
        }

        // В развёрнутом виде иконка заметно крупнее кнопок: появившаяся строка часов и заряда
        // освободила место в шапке, и логотип больше не обязан равняться высоте кнопки.
        // В развёрнутом виде знак чуть меньше и с запасом от верхнего края, а не вплотную к нему.
        double logo = compact ? Math.Clamp(h * 0.57, 25, 34) : (small ? 32 : 42);
        double x = pad;
        // В обычном режиме название тоже уступает место датчикам на очень узком окне,
        // а в компактной полоске исчезает первым при сужении ниже естественной ширины.
        var batteries = !cfg.ShowHidBattery ? new List<WirelessBatteryInfo>() : s.WirelessBatteries.Where(b => b.ReportsLevel)
            .OrderByDescending(b => string.Equals(b.DeviceKind, "mouse", StringComparison.OrdinalIgnoreCase)).Take(3).ToList();
        // Бренд уступает место только тогда, когда реально не помещается: в компактной
        // полоске — при нескольких HID-устройствах или на узкой ширине, в развёрнутом окне —
        // когда для логотипа и названия уже нет места между краем и кнопками.
        bool showBrand = compact ? (w >= 560 && batteries.Count <= 1) : w >= 210;
        double brandRight = 0;
        double brandBottom = 0;
        const double clockW = 60;
        if (showBrand)
        {
            string hint = WidgetTheme.ClickThroughHint(cfg);
            // Бренд держим в верхней строке, как и кнопки: строка часов и заряда живёт ниже,
            // и подпись под названием не должна с ней пересекаться даже на узком окне.
            double logoY = compact ? top + (bs - logo) / 2 : top + (small ? 3 : 6);
            double ly0 = logoY;
            brandBottom = ly0 + logo + (small ? 5 : 7);
            // Знак PulseEye в палитре текущего оформления — вертикаль, горизонталь и полоска рисуют один знак.
            BrandMark.Draw(p, x, ly0, logo, BrandPalette.For(k));

            double tx = x + logo + (small ? 7 : 9);
            double titleSize = compact ? 15.4 : (small ? 13.4 : 16.6);
            // Над подписью название приподнято: иначе хвосты «y» и «p» касаются её, особенно у иероглифов.
            bool lift = compact ? hint.Length > 0 : true;
            double titleY = top + (bs - titleSize * 1.34) / 2 - (!lift ? 0.5 : compact ? 5 : small ? 2 : 3.2);
            double titleW = p.DrawText(k.Title, tx, titleY, titleSize, Painter.Br(k.Text), FontWeights.Bold, "Segoe UI", Math.Max(12, bx - 6 - tx));
            if (compact)
            {
                // В компактной полоске под названием остаётся только практичная подсказка горячих клавиш.
                double subW = hint.Length == 0 ? 0 : p.DrawText(hint, tx + 0.5, titleY + 19.8, 6.75, Painter.Br(A(k.Muted, 225)), FontWeights.SemiBold, "Segoe UI", Math.Max(20, bx - 46 - tx));
                brandRight = tx + Math.Max(titleW, subW);
            }
            else
            {
                // Подпись под названием (дизайн + горячая клавиша) больше не конкурирует с
                // строкой часов и заряда: та живёт ниже, поэтому подпись показывается всегда,
                // пока хватает ширины до кнопок, и лишь плавно уменьшается.
                string full = WidgetTheme.HeaderSubtitleWithHint(k.Subtitle, cfg);
                string shortSub = Loc.T(k.Subtitle);
                // Запасной вариант на узком окне: оставляем название дизайна и горячую клавишу,
                // жертвуя только пояснением «Клик-сквозь». Подсказка не должна исчезать вместе с ним.
                string withKey = cfg.HotkeysEnabled && cfg.HotkeyClickThrough.Length > 0
                    ? shortSub + "  ·  " + cfg.HotkeyClickThrough : shortSub;
                // Часы и заряд живут ниже, на собственной строке, поэтому подпись под названием
                // не должна упираться в них: ей достаточно не заходить под верхние кнопки.
                double subMax = bx - 6 - tx;
                string? drawn = null;
                double fitFloor = 6.0;
                if (subMax >= 40)
                {
                    foreach (var cand in new[] { full, withKey, shortSub })
                    {
                        if (cand.Length > 0 && p.MakeText(cand, 6.0, Painter.Br(Colors.White), FontWeights.SemiBold, "Segoe UI").Width <= subMax)
                        {
                            drawn = cand;
                            break;
                        }
                    }
                    if (drawn == null)
                    {
                        // Последний шанс: чуть более мелкий шрифт, но название и горячая клавиша на месте.
                        fitFloor = 5.4;
                        foreach (var cand in new[] { withKey, shortSub })
                        {
                            if (cand.Length > 0 && p.MakeText(cand, fitFloor, Painter.Br(Colors.White), FontWeights.SemiBold, "Segoe UI").Width <= subMax)
                            {
                                drawn = cand;
                                break;
                            }
                        }
                    }
                }
                double sw = 0;
                if (drawn != null)
                {
                    double subSize = FitSize(p, drawn, subMax, small ? 6.9 : 7.7, fitFloor, FontWeights.SemiBold, "Segoe UI");
                    sw = p.DrawText(drawn, tx + 0.5, top + (small ? 19.8 : 22.2), subSize,
                        Painter.Br(A(k.Muted, 225)), FontWeights.SemiBold, "Segoe UI", subMax);
                }
                brandRight = tx + Math.Max(titleW, sw);
            }
        }
        double rightLimit = bx - (compact ? 6 : 9);
        // В компактной полоске батарея и часы резервируются отдельными обязательными слотами
        // в StudioCompact; здесь остаётся только бренд и кнопки.
        if (compact)
            return new StudioHeader(toggle, hide, center, top, bs, pad, bottom, top + bs, brandRight, battery);

        // Развёрнутый вид: заряд и часы живут на собственной строке под названием и кнопками.
        // Они больше не конкурируют за место в первой строке и не пропадают при сужении окна.
        bool anyTail = cfg.ShowClock || (cfg.ShowHidBattery && batteries.Count > 0);
        if (!anyTail)
            return new StudioHeader(toggle, hide, center, top, bs, pad, bottom,
                Math.Max(top + bs + (small ? 7 : 10), brandBottom), brandRight);
        double rowTop = top + bs + (small ? 9 : 6);
        double chipH = 21;
        double cy = rowTop + chipH / 2;
        double tailRight = right;
        if (cfg.ShowClock)
        {
            double clockX = tailRight - clockW;
            string clock = s.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            p.RoundRect(Gradient(A(k.Accent2, (byte)(k.Light ? 24 : 30)), A(k.Accent, (byte)(k.Light ? 18 : 24)), 25),
                Painter.Br(A(k.Accent, (byte)(k.Light ? 135 : 125))), 1, clockX, cy - chipH / 2, clockW, chipH, 6.5);
            p.DrawTextCentered(clock, clockX + clockW / 2, cy - 7.2, 10.2, Painter.Br(k.Text), FontWeights.Bold, "Bahnschrift");
            tailRight = clockX - 8;
        }
        if (cfg.ShowHidBattery && batteries.Count > 0)
        {
            if (batteries.Count > 1)
            {
                // Группа заряда прижата к правому краю; часы (если включены) лежат ещё правее.
                // Мышь имеет приоритет и рисуется первой у правой границы группы.
                double groupRight = tailRight;
                var ordered = batteries.OrderByDescending(b => string.Equals(b.DeviceKind, "mouse", StringComparison.OrdinalIgnoreCase)).ToList();
                double groupW = ordered.Count * 40 + (ordered.Count - 1) * 4;
                double gx = Math.Max(pad, groupRight - groupW);
                foreach (var device in ordered)
                {
                    var pct = device.Percent ?? 0;
                    Color tone = pct <= 15 ? Color.FromRgb(248, 113, 113) : pct <= 30 ? Color.FromRgb(251, 191, 36) : k.Tone(4);
                    if (k.Light) tone = Painter.Mix(tone, Colors.Black, 0.28);
                    DrawDeviceIcon(p, device.DeviceKind, tone, gx + 6.5, cy);
                    p.DrawText(pct + "%", gx + 16, cy - 5.6, 9.4, Painter.Br(k.Text), FontWeights.Bold, k.Num);
                    gx += 44;
                }
            }
            else
            {
                double hw = 56, hh = 21;
                foreach (var device in batteries)
                {
                    double cx = Math.Max(pad, tailRight - hw);
                    var pct = device.Percent ?? 0;
                    Color bc = pct <= 15 ? Color.FromRgb(248, 113, 113) : pct <= 30 ? Color.FromRgb(251, 191, 36) : k.Tone(4);
                    if (k.Light) bc = Painter.Mix(bc, Colors.Black, 0.28);
                    p.RoundRect(Gradient(A(bc, (byte)(k.Light ? 34 : 42)), A(k.BgTop, (byte)(k.Light ? 18 : 58)), 25),
                        Painter.Br(A(bc, (byte)(k.Light ? 150 : 165))), 1, cx, cy - hh / 2, hw, hh, 6.5);
                    DrawDeviceIcon(p, device.DeviceKind, bc, cx + 14.5, cy);
                    p.DrawText(pct + "%", cx + 24, cy - 5.4, 9.6, Painter.Br(k.Text), FontWeights.Bold, k.Num);
                }
            }
        }
        double contentTop = Math.Max(rowTop + chipH + (small ? 6 : 8), brandBottom);
        return new StudioHeader(toggle, hide, center, top, bs, pad, bottom, contentTop, brandRight);
    }

    internal static void DrawDeviceIcon(Painter p, string kind, Color c, double cx, double cy)
    {
        var pen = Painter.Stroke(Painter.Br(c), 1.25);
        if (kind == "keyboard")
        {
            p.Dc.DrawRoundedRectangle(null, pen, new Rect(cx - 8, cy - 5, 16, 10), 2, 2);
            for (int row = 0; row < 2; row++)
                for (int i = 0; i < 4; i++)
                    p.RoundRect(Painter.Br(c), null, 0.7, cx - 5.5 + i * 3.1, cy - 3 + row * 3.1, 1.8, 1.6, 0.5);
            return;
        }
        if (kind == "gamepad")
        {
            p.Dc.DrawRoundedRectangle(null, pen, new Rect(cx - 8, cy - 4.5, 16, 9), 4, 4);
            p.Dc.DrawLine(pen, new Point(cx - 5, cy), new Point(cx - 2, cy));
            p.Dc.DrawLine(pen, new Point(cx - 3.5, cy - 1.5), new Point(cx - 3.5, cy + 1.5));
            p.Dc.DrawEllipse(Painter.Br(c), null, new Point(cx + 3.2, cy - 1.1), 1.0, 1.0);
            p.Dc.DrawEllipse(Painter.Br(c), null, new Point(cx + 5.0, cy + 0.9), 1.0, 1.0);
            return;
        }
        if (kind == "headphones")
        {
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(new Point(cx - 6.5, cy + 5), false, false);
                ctx.BezierTo(new Point(cx - 6.5, cy - 9), new Point(cx + 6.5, cy - 9), new Point(cx + 6.5, cy + 5), true, true);
            }
            g.Freeze(); p.Dc.DrawGeometry(null, pen, g);
            p.RoundRect(Painter.Br(c), null, 1.5, cx - 8.5, cy + 0.5, 3.5, 6, 1.5);
            p.RoundRect(Painter.Br(c), null, 1.5, cx + 5, cy + 0.5, 3.5, 6, 1.5);
            return;
        }
        p.Dc.DrawRoundedRectangle(null, pen, new Rect(cx - 4, cy - 6.5, 8, 13), 4, 4);
        p.Dc.DrawLine(Painter.Stroke(Painter.Br(c), 1), new Point(cx, cy - 4.5), new Point(cx, cy - 1.8));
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

internal enum StudioGlyph { Up, Down, Hide, Center, Battery }
