using System.Drawing;
using System.Text.RegularExpressions;
using System.Windows.Media;
using SysPulse;
using SysPulse.Controls;
using SysPulse.Services;
using SysPulse.Services.Fans;
using SysPulse.Themes;
using Rect = System.Windows.Rect;

/// <summary>Темы виджета, меню трея и мини-полоска: всё рисуется в память, окна и значок не показываются.</summary>
internal static class ThemeTests
{
    private static readonly Regex Cyrillic = new("[\u0400-\u04FF]");

    // Шаблоны, чьего перевода может ещё не быть в словаре. Как только перевод появился, русский текст на их месте — ошибка.
    private static readonly string[] Templates =
    {
        "±{0} мс · потери {1}%", "{0} ПОТОКОВ · %", "{0} / {1} ГБ", "{0} Мбит/с", "{0} ГБ", "{0} Вт", "{0} мс", "Вт", "мс",
        "ГП · ЗАГРУЗКА", "ГП · ТЕМП.", "ГП · HOTSPOT", "ГП · МОЩНОСТЬ", "ЦП · ЗАГРУЗКА", "ЦП · ТЕМП.", "ЦП · ЯДРА",
        "ОЗУ · ЗАНЯТО", "ОЗУ · MT/S", "ПЛАТА · ТЕМП.", "ПИНГ", "ТЕМП.", "Клик-сквозь", "Баланс", "2 канала",
    };

    private sealed record Drawn(string Text, Rect Box);

    public static void Run()
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                ThemesInEveryLanguage();
                HeaderHint();
                SensorsAndDisks();
                Descriptions();
                TrayMenu();
            }
            catch (Exception ex) { error = ex; }
            finally
            {
                Painter.TextDrawn = null;
                Loc.SetLanguage("ru");
            }
        });
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromMinutes(2))) error = new TimeoutException("theme tests did not finish in 2 minutes");
        T.Check(error == null, $"theme tests finished without an exception {error}");

        StripPlacement();
        CurveErrors();
    }

    private static void ThemesInEveryLanguage()
    {
        var full = Sample();
        var bare = WithoutHelper();
        foreach (string lang in new[] { "ru", "en", "de", "ja" })
        {
            var untranslated = new SortedSet<string>();
            var outside = new SortedSet<string>();
            var overlaps = new SortedSet<string>();
            int texts = 0;
            foreach (var theme in ThemeRegistry.All)
            {
                bool wide = theme.Id.StartsWith("horizon");
                foreach (var (name, w, h, snapshot, compact) in new[]
                {
                    ("full", 0.0, 0.0, full, false),
                    ("no helper", 0.0, 0.0, bare, false),
                    ("dense", wide ? 520.0 : 344.0, wide ? 200.0 : 380.0, full, false),
                    ("compact", 660.0, 60.0, full, true),
                })
                {
                    var cfg = Settings(theme.Id, lang);
                    cfg.Compact = compact;
                    var (drawn, width, height) = Render(theme, snapshot, cfg, w, h);
                    string where = $"{theme.Id}/{name}: ";
                    texts += drawn.Count;
                    foreach (var d in drawn)
                    {
                        if (lang != "ru" && Cyrillic.IsMatch(WithoutPending(d.Text, lang))) untranslated.Add(where + d.Text);
                        if (!d.Box.IsEmpty && (d.Box.Left < -1 || d.Box.Top < -1 || d.Box.Right > width + 1 || d.Box.Bottom > height + 1)) outside.Add(where + d.Text);
                    }
                    for (int i = 0; i < drawn.Count; i++)
                        for (int j = i + 1; j < drawn.Count; j++)
                        {
                            var common = Rect.Intersect(drawn[i].Box, drawn[j].Box);
                            if (!common.IsEmpty && common.Width > 1 && common.Height > 1) overlaps.Add($"{where}{drawn[i].Text} × {drawn[j].Text}");
                        }
                }
            }
            T.Check(texts > 1000, $"themes [{lang}]: text was recorded ({texts})");
            if (lang != "ru") T.Check(untranslated.Count == 0, $"themes [{lang}]: no Russian text left {List(untranslated)}");
            T.Check(outside.Count == 0, $"themes [{lang}]: no text outside the widget {List(outside)}");
            T.Check(overlaps.Count == 0, $"themes [{lang}]: no overlapping texts {List(overlaps)}");
        }
    }

    private static void HeaderHint()
    {
        Loc.SetLanguage("ru");
        foreach (string id in new[] { "graphite", "horizon" })
            foreach (bool compact in new[] { false, true })
            {
                string name = $"{id}{(compact ? " compact" : "")}";
                var cfg = Settings(id, "ru");
                cfg.Compact = compact;
                cfg.ShowHidBattery = false; // на узкой карточке заряд занимает место подсказки
                cfg.HotkeyClickThrough = "Ctrl+Shift+F9";
                var custom = Texts(id, cfg, compact);
                T.Check(custom.Any(t => t.Contains("Ctrl+Shift+F9")) && !custom.Any(t => t.Contains("Ctrl+Alt+L")), $"header hint shows the configured hotkey: {name}");
                cfg.HotkeysEnabled = false;
                T.Check(!Texts(id, cfg, compact).Any(t => t.Contains("Ctrl+")), $"header hint is hidden when hotkeys are off: {name}");
            }

        static List<string> Texts(string id, AppSettings cfg, bool compact) =>
            Render(ThemeRegistry.Get(id), Sample(), cfg, compact ? 660 : 0, compact ? 60 : 0).Texts.Select(d => d.Text).ToList();
    }

    private static void SensorsAndDisks()
    {
        Loc.SetLanguage("en");
        foreach (var theme in ThemeRegistry.All)
        {
            var noTemp = Sample();
            noTemp.GpuTemp = 0;
            noTemp.GpuTempSensorAvailable = false;
            noTemp.GpuHotspotC = null;
            var cfg = Settings(theme.Id, "en");
            cfg.Compact = false;
            var texts = Render(theme, noTemp, cfg).Texts.Select(d => d.Text).ToList();
            cfg.Compact = true;
            texts.AddRange(Render(theme, noTemp, cfg, 660, 60).Texts.Select(d => d.Text));
            cfg.Compact = false;
            bool wide = theme.Id.StartsWith("horizon");
            texts.AddRange(Render(theme, noTemp, cfg, wide ? 520 : 344, wide ? 200 : 380).Texts.Select(d => d.Text));
            T.Check(!texts.Any(t => Regex.IsMatch(t, @"^0\s*°")), $"GPU without a temperature sensor is not shown as 0 °C: {theme.Id}");

            var disks = Settings(theme.Id, "en");
            foreach (var kind in Enum.GetValues<MetricKind>()) disks.SetEnabled(kind, kind == MetricKind.SsdTemp);
            disks.HiddenDisks = new() { 1 };
            texts = Render(theme, Sample(), disks).Texts.Select(d => d.Text).ToList();
            T.Check(texts.Any(t => t.StartsWith("47")) && !texts.Any(t => t is "37%" or "38%"), $"disk load is not shown when only the temperature is enabled: {theme.Id}");
            T.Check(!texts.Any(t => t == "D" || t.StartsWith("D ·") || t.Contains("WD20EZBX")), $"a hidden disk is not drawn: {theme.Id}");
        }
    }

    private static void Descriptions()
    {
        foreach (var theme in ThemeRegistry.All)
            T.Check(Cyrillic.IsMatch(theme.Description) && !Cyrillic.IsMatch(theme.Name), $"theme description is a Russian key, the name is not translated: {theme.Id}");
    }

    private static void TrayMenu()
    {
        using var tray = new TrayService();
        var cfg = new AppSettings { HotkeySettings = "Ctrl+Shift+F8", HotkeyClickThrough = "Ctrl+Shift+F9" };
        Loc.SetLanguage("ru");
        tray.UpdateState(cfg);
        T.Check(tray.MenuTexts.Contains("Настройки…\tCtrl+Shift+F8") && tray.MenuTexts.Contains("Клик-сквозь\tCtrl+Shift+F9"), "tray menu shows the configured hotkeys");
        T.Check(!tray.MenuTexts.Any(t => t.Contains("Ctrl+Alt")), "tray menu has no built-in hotkey text");
        var russian = tray.MenuTexts;

        cfg.HotkeyClickThrough = "Ctrl+Shift+F10";
        tray.UpdateState(cfg);
        T.Check(tray.MenuTexts.Contains("Клик-сквозь\tCtrl+Shift+F10"), "tray menu follows a changed hotkey");

        cfg.HotkeysEnabled = false;
        tray.UpdateState(cfg);
        T.Check(!tray.MenuTexts.Any(t => t.Contains('\t')), "tray menu shows no hotkeys when they are off");
        cfg.HotkeysEnabled = true;

        foreach (var (lang, _, _) in Loc.Languages)
        {
            if (lang == "ru") continue;
            Loc.SetLanguage(lang);
            tray.UpdateState(cfg);
            // Пункты без перевода в словаре остаются по-русски, остальные обязаны смениться.
            var wrong = russian.Zip(tray.MenuTexts)
                .Where(p => Loc.TryTranslate(lang, p.First.Split('\t')[0], out string expected) && p.Second.Split('\t')[0] != expected)
                .Select(p => p.Second).ToList();
            T.Check(wrong.Count == 0 && !tray.MenuTexts.SequenceEqual(russian), $"tray menu is translated [{lang}] {List(wrong)}");
            T.Check(tray.Tooltip.Length is > 0 and <= 127 && tray.Tooltip == Loc.T("SysPulse — системный монитор"), $"tray tooltip is translated and fits [{lang}]");
        }
    }

    private static void StripPlacement()
    {
        var screen = new Rectangle(0, 0, 1920, 1080);
        var one = new[] { screen };
        var strip = new Size(300, 30);
        var tray = new Rectangle(1700, 1040, 220, 40);

        Rectangle? At(Rectangle bar, Rectangle notify, Rectangle[] monitors, double scale = 1) => TaskbarStripWindow.Place(bar, notify, monitors, scale, strip);
        void Same(Rectangle? got, Rectangle? want, string name) => T.Check(got == want, $"strip: {name} (got {got?.ToString() ?? "hidden"})");

        Same(At(new(0, 1040, 1920, 40), tray, one), new Rectangle(1390, 1045, 300, 30), "bottom bar, left of the tray");
        Same(At(new(0, 1020, 1920, 60), new(1700, 1020, 220, 60), one, 1.5), new Rectangle(1385, 1035, 300, 30), "150 % scale");
        Same(At(new(0, 0, 1920, 40), new(1700, 0, 220, 40), one), new Rectangle(1390, 5, 300, 30), "top bar");
        Same(At(new(0, 1040, 1920, 40), Rectangle.Empty, one), new Rectangle(1610, 1045, 300, 30), "tray not found: end of the bar");
        Same(At(new(0, 1040, 1920, 40), new(200, 1040, 1720, 40), one), new Rectangle(10, 1045, 300, 30), "a wide tray does not push the strip off the bar");
        Same(At(new(0, 0, 62, 1080), new(0, 900, 62, 180), one), new Rectangle(72, 1040, 300, 30), "left bar: beside it");
        Same(At(new(1858, 0, 62, 1080), new(1858, 900, 62, 180), one), new Rectangle(1548, 1040, 300, 30), "right bar: beside it");

        Same(At(new(0, 1078, 1920, 40), tray, one), null, "auto-hidden bottom bar");
        Same(At(new(0, -38, 1920, 40), tray, one), null, "auto-hidden top bar");
        Same(At(new(-60, 0, 62, 1080), tray, one), null, "auto-hidden left bar");
        Same(At(new(1918, 0, 62, 1080), tray, one), null, "auto-hidden right bar");
        Same(At(new(0, 1060, 1920, 40), tray, one), null, "a sliding bar is not followed");
        Same(At(new(0, 1078, 1920, 40), tray, new[] { screen, new Rectangle(0, 1080, 1920, 1080) }), null, "a hidden bar does not appear on the monitor below");
        Same(At(new(0, 1078, 1920, 40), tray, new[] { new Rectangle(0, 1080, 1920, 1080), screen }), null, "the order of the monitors does not matter");
        Same(At(new(5000, 5000, 1920, 40), tray, one), null, "bar outside every monitor");

        var second = new Rectangle(-2560, -200, 2560, 1440);
        Same(At(new(-2560, 1200, 2560, 40), new(-300, 1200, 300, 40), new[] { screen, second }), new Rectangle(-610, 1205, 300, 30), "monitor with negative coordinates");

        foreach (var bar in new[] { new Rectangle(0, 1040, 1920, 40), new Rectangle(0, 0, 1920, 40), new Rectangle(0, 0, 62, 1080), new Rectangle(1858, 0, 62, 1080) })
        {
            var placed = At(bar, Rectangle.Empty, one);
            T.Check(placed is { } r && screen.Contains(r) && bar.Contains(TaskbarStripWindow.BarProbe(bar, r)), $"strip stays on the monitor and the probe point is on the bar: {bar}");
        }
    }

    private static void CurveErrors()
    {
        foreach (var points in new[] { Array.Empty<FanCurvePoint>(), new FanCurvePoint[] { new(40, 30), new(40, 50) } })
        {
            string? message = null;
            try { _ = new FanCurve(points); }
            catch (ArgumentException ex) { message = ex.Message; }
            T.Check(message != null && !Cyrillic.IsMatch(message), $"fan curve error text is English: {message}");
        }
    }

    private static (List<Drawn> Texts, double Width, double Height) Render(WidgetTheme theme, SensorSnapshot s, AppSettings cfg, double w = 0, double h = 0)
    {
        Loc.SetLanguage(cfg.Language);
        if (w <= 0) w = theme.LayoutWidth(cfg);
        if (h <= 0) h = theme.Measure(s, cfg);
        var texts = new List<Drawn>();
        Painter.TextDrawn = (text, box) => texts.Add(new(text.Text, box));
        try
        {
            using var dc = new DrawingVisual().RenderOpen();
            theme.Render(dc, w, h, s, cfg, 1);
        }
        finally { Painter.TextDrawn = null; }
        return (texts, w, h);
    }

    private static string WithoutPending(string text, string lang)
    {
        foreach (string key in Templates)
            if (!Loc.TryTranslate(lang, key, out _) && !Loc.TryTranslate("en", key, out _))
                text = Regex.Replace(text, Regex.Replace(Regex.Escape(key), @"\\\{\d}", @"\S+"), "", RegexOptions.IgnoreCase);
        return text;
    }

    private static string List(IReadOnlyCollection<string> items) =>
        items.Count == 0 ? "" : $"— {items.Count}: " + string.Join("; ", items.Take(6));

    private static AppSettings Settings(string theme, string lang)
    {
        var cfg = new AppSettings { Language = lang, Format = theme.StartsWith("horizon") ? "horizontal" : "vertical", ShowHidBattery = true };
        cfg.HorizontalTheme = cfg.VerticalTheme = theme;
        foreach (var kind in Enum.GetValues<MetricKind>()) cfg.SetEnabled(kind, true);
        return cfg;
    }

    private static SensorSnapshot Sample()
    {
        var s = new SensorSnapshot
        {
            Time = new DateTime(2026, 12, 23, 23, 59, 58),
            GpuOk = true, GpuName = "NVIDIA GeForce RTX 4070 Ti SUPER", GpuVendor = "NVIDIA", GpuStatus = "NVML · 566.03",
            GpuLoad = 97, GpuTemp = 71, GpuTempSensorAvailable = true, GpuHotspotC = 84, GpuMemUsedMb = 11264, GpuMemTotalMb = 16376, GpuPowerW = 285,
            CpuName = "AMD Ryzen 7 5800X3D 8-Core Processor", CpuLoad = 63, CpuTempC = 76, CpuTempStatus = "Tctl/Tdie",
            CpuCores = Enumerable.Range(0, 16).Select(i => i * 6.5).ToArray(),
            RamTotalGb = 31.9, RamUsedGb = 18.4, RamLoadPercent = 58, RamSpeedText = "3600 MT/s",
            RamConfigText = LocText.Join(" · ", new[] { new LocText("{0} ГБ", "2×16"), (LocText)"2 канала" }),
            FpsOk = true, Fps = 143.6, FrametimeMs = 6.97, Low1Fps = 98.2, Low01Fps = 71, GpuBusyMs = 5.2, BottleneckLabel = "Баланс", FpsLabel = "Cyberpunk2077",
            NetOk = true, NetDownMbps = 187.4, NetUpMbps = 23.8, NetAdapterName = "MediaTek Wi-Fi 6E MT7922 (RZ616) 160MHz Wireless LAN Card",
            PingOk = true, PingMs = 24, JitterMs = 1.8, PacketLossPercent = 0.8, PingHost = "1.1.1.1",
            BoardTempC = 41, BoardStatus = "Датчик материнской платы", BoardFromHelper = true,
            WirelessBatteries = new[] { new WirelessBatteryInfo { Name = "mouse", Percent = 64 } },
        };
        s.Disks.Add(new DiskReading { Index = 0, Letter = "C", Model = "Samsung SSD 980 PRO 1TB", ShortModel = "Samsung SSD 980 PRO 1TB", TempC = 47, ActivityPercent = 37 });
        s.Disks.Add(new DiskReading { Index = 1, Letter = "D", Model = "WDC WD20EZBX-00AYRA0", ShortModel = "WDC WD20EZBX-00AYRA0", ActivityPercent = 38 });
        return s;
    }

    private static SensorSnapshot WithoutHelper()
    {
        var s = Sample();
        s.CpuTempC = null; s.CpuTempStatus = "помощник не запущен";
        s.FpsOk = false; s.FpsStatus = "помощник не запущен";
        s.BoardTempC = null; s.BoardStatus = "помощник не запущен";
        s.GpuName = "AMD Radeon RX 7800 XT"; s.GpuTemp = 0; s.GpuTempSensorAvailable = false; s.GpuPowerW = 0;
        s.GpuHotspotC = null; s.PingOk = false; s.PingMs = null; s.NetAdapterName = "";
        foreach (var d in s.Disks) d.TempC = null;
        return s;
    }
}
