using System.Drawing;
using System.Text.RegularExpressions;
using System.Windows.Media;
using PulseEye;
using PulseEye.Controls;
using PulseEye.Services;
using PulseEye.Services.Fans;
using PulseEye.Themes;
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
                CompactStripCore();
                CompactBatteryAndBrand();
                TaskbarStrip();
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

    /// <summary>
    /// Компактная полоска: батарея включается/выключается кнопкой и не пропадает
    /// в самом узком окне; вертикальная шапка держит бренд и горячие клавиши при 260 DIP.
    /// </summary>
    private static void CompactBatteryAndBrand()
    {
        Loc.SetLanguage("ru");
        var s = Sample();
        s.WirelessBatteries = new[]
        {
            new WirelessBatteryInfo { Name = "mouse", Percent = 67 },
            new WirelessBatteryInfo { Name = "keyboard", Percent = 42 },
        };
        foreach (var theme in ThemeRegistry.All)
        {
            var cfg = Settings(theme.Id, "ru");
            cfg.Compact = true;
            var (drawn, width, height) = Render(theme, s, cfg, 400, 60);
            string where = theme.Id + " 400x60: ";
            var texts = drawn.Select(d => d.Text).ToList();
            T.Check(texts.Any(t => t == "67%"), $"{where}battery stays in the narrowest strip [{string.Join(" | ", texts)}]");
            bool outside = drawn.Any(d => !d.Box.IsEmpty && (d.Box.Left < -1 || d.Box.Top < -1 || d.Box.Right > width + 1 || d.Box.Bottom > height + 1));
            bool overlaps = false;
            for (int i = 0; i < drawn.Count; i++)
                for (int j = i + 1; j < drawn.Count; j++)
                {
                    var common = Rect.Intersect(drawn[i].Box, drawn[j].Box);
                    if (!common.IsEmpty && common.Width > 1 && common.Height > 1) overlaps = true;
                }
            T.Check(!outside, $"{where}no text leaves the strip");
            T.Check(!overlaps, $"{where}no texts overlap");
            var batteryRect = theme.BatteryButtonBounds(s, cfg, 1);
            var toggleRect = theme.ToggleButtonBounds(s, cfg, 1);
            var centerRect = theme.CenterButtonBounds(s, cfg, 1);
            T.Check(batteryRect is { } bb && bb.Width > 8 && bb.Height > 8,
                $"{where}battery toggle button is drawn");
            T.Check(toggleRect is not null, $"{where}compact toggle button is drawn");
            T.Check(batteryRect is { } br && toggleRect is { } tr && centerRect is { } cr
                    && !br.IntersectsWith(tr) && !br.IntersectsWith(cr)
                    && br.Left >= 0 && br.Right <= width && br.Top >= 0 && br.Bottom <= height,
                $"{where}battery toggle is clickable and does not overlap other buttons");

            cfg.ShowHidBattery = false;
            var (off, _, _) = Render(theme, s, cfg, 400, 60);
            T.Check(!off.Any(d => d.Text == "67%" || d.Text == "42%"), $"{where}switched-off battery is not drawn");

            // Без заряда HID полоску можно сжать до 320 DIP; с включённой батареей минимум 400 DIP.
            var narrow = Settings(theme.Id, "ru");
            narrow.Compact = true;
            narrow.ShowHidBattery = false;
            narrow.CompactWidth = 200;
            narrow.Normalize();
            T.Check(Math.Abs((narrow.CompactWidth ?? 0) - 320) < 0.01, $"{where}battery off allows the 320 DIP minimum");
            narrow.ShowHidBattery = true;
            narrow.Normalize();
            T.Check(Math.Abs((narrow.CompactWidth ?? 0) - 400) < 0.01, $"{where}battery on restores the 400 DIP minimum");

            var tall = Settings(theme.Id, "ru");
            tall.Compact = false;
            tall.ShowHidBattery = true;
            var (tallDrawn, _, _) = Render(theme, s, tall, 260, 834);
            T.Check(tallDrawn.Any(d => d.Text == "PulseEye"), $"{theme.Id} 260: PulseEye title is visible");
            T.Check(tallDrawn.Any(d => d.Text.Contains("Ctrl+Alt+L")), $"{theme.Id} 260: hotkey hint is visible");
        }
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
            T.Check(texts.Any(t => t.StartsWith("47")) && !texts.Any(t => t is "37%" or "38%"),
                $"disk load is not shown when only the temperature is enabled: {theme.Id} [{string.Join(" | ", texts)}]");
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
            T.Check(tray.Tooltip.Length is > 0 and <= 127 && tray.Tooltip == Loc.T("PulseEye — системный монитор"), $"tray tooltip is translated and fits [{lang}]");
        }
    }

    private static void StripPlacement()
    {
        var screen = new Rectangle(0, 0, 1920, 1080);
        var one = new[] { screen };
        var strip = new Size(300, 30);
        var tray = new Rectangle(1700, 1040, 220, 40);

        Rectangle? At(Rectangle bar, Rectangle notify, Rectangle[] monitors, double scale = 1, Size? size = null, int appRight = 0) =>
            TaskbarStripWindow.Place(bar, notify, monitors, scale, size ?? strip, appRight);
        void Same(Rectangle? got, Rectangle? want, string name) => T.Check(got == want, $"strip: {name} (got {got?.ToString() ?? "hidden"})");

        Same(At(new(0, 1040, 1920, 40), tray, one), new Rectangle(1390, 1045, 300, 30), "bottom bar, left of the tray");
        Same(At(new(0, 1020, 1920, 60), new(1700, 1020, 220, 60), one, 1.5), new Rectangle(1385, 1035, 300, 30), "150 % scale");
        Same(At(new(0, 0, 1920, 40), new(1700, 0, 220, 40), one), new Rectangle(1390, 5, 300, 30), "top bar");
        Same(At(new(0, 1040, 1920, 40), Rectangle.Empty, one), new Rectangle(1610, 1045, 300, 30), "tray not found: end of the bar");
        Same(At(new(0, 1040, 1920, 40), new(200, 1040, 1720, 40), one), new Rectangle(10, 1045, 300, 30), "a wide tray does not push the strip off the bar");
        Same(At(new(0, 1040, 1920, 40), tray, one, size: new Size(560, 30), appRight: 1130), new Rectangle(1140, 1045, 560, 30),
            "a wide strip starts to the right of the centred app icons, not on top of them");
        Same(At(new(0, 1040, 1920, 40), tray, one, size: new Size(300, 30), appRight: 1130), new Rectangle(1390, 1045, 300, 30),
            "app band does not move a strip that already fits");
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

    /// <summary>
    /// Компактная полоска виджета: ядро (загрузка ЦП и ГП с температурами, FPS, батарея и часы)
    /// остаётся при сужении окна; старая настройка температур его больше не отключает.
    /// </summary>
    private static void CompactStripCore()
    {
        var missingLoad = new SortedSet<string>();
        var missingTemp = new SortedSet<string>();
        var outside = new SortedSet<string>();
        var overlaps = new SortedSet<string>();
        int rendered = 0;
        foreach (string lang in new[] { "ru", "en", "de", "ja" })
            foreach (var theme in ThemeRegistry.All)
                foreach (int w in new[] { 480, 520, 580, 660 })
                {
                    var cfg = Settings(theme.Id, lang);
                    cfg.Compact = true;
                    cfg.CompactShowTemps = false; // старое значение из settings.json не должно убирать температуры
                    foreach (var kind in new[] { MetricKind.Fps, MetricKind.CpuLoad, MetricKind.CpuTemp, MetricKind.GpuLoad, MetricKind.GpuTemp }) cfg.SetEnabled(kind, false);
                    int h = w >= 560 ? 60 : 40;
                    var (drawn, width, height) = Render(theme, Sample(), cfg, w, h);
                    rendered++;
                    string where = $"{theme.Id}/{lang} {w}x{h}: ";
                    var shown = drawn.Select(d => d.Text).ToList();
                    if (!(shown.Any(t => t == "97%") && shown.Any(t => t == "63%"))) missingLoad.Add(where + string.Join(" | ", shown));
                    if (!(shown.Any(t => t == "71°") && shown.Any(t => t == "76°"))) missingTemp.Add(where + string.Join(" | ", shown));
                    foreach (var d in drawn)
                        if (!d.Box.IsEmpty && (d.Box.Left < -1 || d.Box.Top < -1 || d.Box.Right > width + 1 || d.Box.Bottom > height + 1))
                            outside.Add(where + d.Text);
                    for (int i = 0; i < drawn.Count; i++)
                        for (int j = i + 1; j < drawn.Count; j++)
                        {
                            var common = Rect.Intersect(drawn[i].Box, drawn[j].Box);
                            if (!common.IsEmpty && common.Width > 1 && common.Height > 1)
                                overlaps.Add($"{where}{drawn[i].Text} × {drawn[j].Text}");
                        }
                }
        T.Check(rendered >= 190 && missingLoad.Count == 0, $"compact strip: CPU and GPU load are always shown ({rendered} runs) {List(missingLoad)}");
        T.Check(missingTemp.Count == 0, $"compact strip: CPU and GPU temperatures are always shown {List(missingTemp)}");
        T.Check(outside.Count == 0, $"compact strip: no text leaves the strip {List(outside)}");
        T.Check(overlaps.Count == 0, $"compact strip: no overlapping texts {List(overlaps)}");

        // Без датчиков температуры остаётся прочерк, но не «0°» и не исчезновение слота.
        var cfg2 = Settings("horizon", "en");
        cfg2.Compact = true;
        var noTemp = Sample();
        noTemp.GpuTemp = 0;
        noTemp.GpuTempSensorAvailable = false;
        noTemp.CpuTempC = null;
        var (drawn2, _, _) = Render(ThemeRegistry.Get("horizon"), noTemp, cfg2, 500, 40);
        var texts2 = drawn2.Select(d => d.Text).ToList();
        T.Check(texts2.Any(t => t == "97%") && texts2.Any(t => t == "63%") && texts2.Count(t => t == "—") >= 2 && !texts2.Any(t => Regex.IsMatch(t, @"^0\s*°")),
            $"compact strip: missing temperature sensors show dashes, not 0° [{string.Join(" | ", texts2)}]");
    }

    /// <summary>Мини-полоска на панели задач: стили и отключаемые показатели.</summary>
    private static void TaskbarStrip()
    {
        var full = TaskbarStripCatalog.Normalize(new[] { "fps", "cpu", "ping", "gpu", "bogus", "net", "ram", "fps" });
        T.Check(full.SequenceEqual(new[] { "cpu", "gpu", "ram", "net", "ping", "fps" }), $"taskbar strip: metrics keep the canonical order {List(full)}");
        var only = TaskbarStripCatalog.Normalize(new[] { "ping" });
        T.Check(only.SequenceEqual(new[] { "ping" }), "taskbar strip: any metric set is accepted, CPU and GPU are not forced");
        var none = TaskbarStripCatalog.Normalize(Array.Empty<string>());
        T.Check(none.Count == 0, "taskbar strip: all metrics can be switched off");
        T.Check(TaskbarStripCatalog.DefaultEnabled().SequenceEqual(new[] { "cpu", "gpu", "ram", "net", "fps" }), "taskbar strip: ping is off by default, the rest is on");
        foreach (string raw in TaskbarStripCatalog.Styles)
        {
            var cfg = new AppSettings { TaskbarStripStyle = raw };
            cfg.Normalize();
            T.Check(cfg.TaskbarStripStyle == raw, $"taskbar strip: style '{raw}' is kept");
        }
        var bad = new AppSettings { TaskbarStripStyle = "bogus" };
        bad.Normalize();
        T.Check(TaskbarStripCatalog.Styles.Contains(bad.TaskbarStripStyle), $"taskbar strip: unknown style falls back to a known one ('{bad.TaskbarStripStyle}')");

        var sample = Sample();
        var sets = new List<string[]>
        {
            new[] { "cpu", "gpu", "ram", "net", "ping", "fps" },
            new[] { "cpu", "gpu" },
            new[] { "fps", "ram" },
            new[] { "net" },
            new[] { "ping" },
        };
        var missing = new SortedSet<string>();
        var outside = new SortedSet<string>();
        var overlaps = new SortedSet<string>();
        var leaked = new SortedSet<string>();
        int runs = 0;
        foreach (string lang in new[] { "ru", "en", "de", "ja" })
            foreach (string style in TaskbarStripCatalog.Styles)
                foreach (var metrics in sets)
                    foreach (int h in new[] { 24, 30, 36 })
                    {
                        var (texts, width) = RenderTaskbarStrip(style, metrics, h, sample, lang);
                        runs++;
                        string where = $"{style}/{lang}/{h}/{string.Join("+", metrics)}: ";
                        string allTexts = string.Join(" | ", texts.Select(t => t.Text));
                        string want(string kind, IEnumerable<string> candidates, bool condition)
                        {
                            if (condition && !texts.Any(t => candidates.Any(c => t.Text.Contains(c)))) missing.Add(where + kind + " — " + allTexts);
                            return allTexts;
                        }
                        _ = want("cpu load", new[] { "63%" }, metrics.Contains("cpu"));
                        _ = want("cpu temp", new[] { "76°" }, metrics.Contains("cpu"));
                        _ = want("gpu load", new[] { "97%" }, metrics.Contains("gpu"));
                        _ = want("gpu temp", new[] { "71°" }, metrics.Contains("gpu"));
                        _ = want("ram", new[] { "58%" }, metrics.Contains("ram"));
                        _ = want("fps", new[] { "144" }, metrics.Contains("fps"));
                        _ = want("ping", new[] { "24 ms" }, metrics.Contains("ping"));
                        if (metrics.Contains("net") && !texts.Any(t => t.Text.Contains("↓") || t.Text.Contains("↑"))) missing.Add(where + "net — " + allTexts);
                        if (lang != "ru" && texts.Any(t => Cyrillic.IsMatch(t.Text))) leaked.Add(where + allTexts);
                        foreach (var d in texts)
                            if (!d.Box.IsEmpty && (d.Box.Left < -1 || d.Box.Top < -1 || d.Box.Right > width + 1 || d.Box.Bottom > h + 1))
                                outside.Add(where + d.Text);
                        for (int i = 0; i < texts.Count; i++)
                            for (int j = i + 1; j < texts.Count; j++)
                            {
                                var common = Rect.Intersect(texts[i].Box, texts[j].Box);
                                if (!common.IsEmpty && common.Width > 1 && common.Height > 1)
                                    overlaps.Add($"{where}{texts[i].Text} × {texts[j].Text}");
                            }
                    }
        T.Check(runs == 240 && missing.Count == 0, $"taskbar strip: every enabled metric is drawn in every style ({runs} runs) {List(missing)}");
        T.Check(outside.Count == 0, $"taskbar strip: no text leaves the strip {List(outside)}");
        T.Check(overlaps.Count == 0, $"taskbar strip: no overlapping texts {List(overlaps)}");
        T.Check(leaked.Count == 0, $"taskbar strip: no Russian text left in other languages {List(leaked)}");

        var (emptyTexts, emptyWidth) = RenderTaskbarStrip("aurora", Array.Empty<string>(), 30, sample, "ru");
        T.Check(emptyTexts.Count == 0 && emptyWidth > 0, $"taskbar strip: an empty metric set draws nothing but still has a width ({emptyWidth:0})");

        // Без датчиков температуры вместо «0°» и пропажи слота — прочерк.
        var noTemp = Sample();
        noTemp.GpuTemp = 0;
        noTemp.GpuTempSensorAvailable = false;
        noTemp.CpuTempC = null;
        var (dashTexts, _) = RenderTaskbarStrip("curve", new[] { "cpu", "gpu" }, 30, noTemp, "ru");
        string dashList = string.Join(" | ", dashTexts.Select(t => t.Text));
        T.Check(dashTexts.Any(t => t.Text == "63%") && dashTexts.Any(t => t.Text == "97%")
            && dashTexts.All(t => !t.Text.EndsWith("°")), $"taskbar strip: missing temperature sensors leave no 0° [{dashList}]");
    }

    private static (List<Drawn> Texts, double Width) RenderTaskbarStrip(string style, string[] metrics, double h, SensorSnapshot s, string lang, double width = 0)
    {
        var cfg = new AppSettings { TaskbarStripStyle = style, TaskbarStripMetrics = new List<string>(metrics), Language = lang };
        cfg.Normalize();
        Loc.SetLanguage(lang);
        var texts = new List<Drawn>();
        Painter.TextDrawn = (text, box) => texts.Add(new(text.Text, box));
        try
        {
            using var dc = new DrawingVisual().RenderOpen();
            var p = new Painter(dc, 1.0);
            double w = TaskbarStripView.Render(p, h, s, cfg);
            return (texts, w);
        }
        finally { Painter.TextDrawn = null; }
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
