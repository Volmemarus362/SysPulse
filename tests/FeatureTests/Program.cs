using System.Net.Http;
using System.Text;
using System.Text.Json;
using PulseEye;
using PulseEye.Services;
using PulseEye.Services.Fans;

static void Check(bool condition, string name) => T.Check(condition, name);

// 1. NetworkSensor ping/jitter/loss math
{
    var stats = NetworkSensor.ComputePingStats(new double?[] { 12, 16, null, 14, 18 });
    Check(stats.LastMs == 18.0, "ping last ms = 18");
    Check(stats.LossPercent == 20.0, "ping loss = 20% (1/5)");
    Check(stats.JitterMs == 3.3, $"ping jitter = 3.3 (got {stats.JitterMs})");
    var allLost = NetworkSensor.ComputePingStats(new double?[] { null, null });
    Check(allLost.LastMs == null && allLost.LossPercent == 100.0, "all lost pings = 100% loss");
}

// 2. Multi-vendor GPU vendor detection
{
    Check(FallbackGpuSensor.DetectVendor("AMD Radeon RX 7900 XTX") == "AMD", "AMD GPU detected");
    Check(FallbackGpuSensor.DetectVendor("Intel(R) Arc(TM) A770 Graphics") == "Intel", "Intel Arc detected");
    Check(FallbackGpuSensor.DetectVendor("NVIDIA GeForce RTX 4070 Ti") == "NVIDIA", "NVIDIA detected");
    Check(FallbackGpuSensor.DetectVendor("Display", "", "PCI\\VEN_1002&DEV_744C") == "AMD", "AMD detected via PCI VEN_1002");
}

// 3. Multi-vendor HID wireless battery parsers
{
    // Logitech HID++ 2.0: 0x1004 Unified Battery (78%, charging)
    Check(WirelessBatteryService.TryParseLogitechHidppBattery(0x1004, new byte[] { 78, 0x04, 1 }, out int lp, out bool lch)
        && lp == 78 && lch, "Logitech HID++ 0x1004 Unified Battery");
    // Logitech HID++ 2.0: 0x1000 Battery Status (42%, discharging)
    Check(WirelessBatteryService.TryParseLogitechHidppBattery(0x1000, new byte[] { 42, 30, 0 }, out lp, out lch)
        && lp == 42 && !lch, "Logitech HID++ 0x1000 Battery Status");
    // Logitech HID++ 2.0: 0x1001 Voltage (3980 mV = 79% по кривой Solaar)
    Check(WirelessBatteryService.TryParseLogitechHidppBattery(0x1001, new byte[] { 0x0F, 0x8C, 0x00 }, out lp, out lch)
        && lp == 79 && !lch, $"Logitech HID++ 0x1001 Voltage (got {lp}%)");

    // SteelSeries: бит зарядки 0x80 | ступень 14 = (14 - 1) * 5 = 65% (rivalcfg, aerox3_wireless_wired.py)
    Check(WirelessBatteryService.TryParseSteelSeriesBattery(new byte[] { 0x00, 0x92, 0x80 | 14 }, 2, out int sp, out bool? sch)
        && sp == 65 && sch == true, "SteelSeries battery + charging flag");

    // Corsair Bragi (750 permille = 75%)
    Check(WirelessBatteryService.TryParseCorsairBragiBattery(new byte[] { 0x00, 0x01, 0x02, 0x00, 0xEE, 0x02 }, out int cp)
        && cp == 75, $"Corsair Bragi permille parser (got {cp}%)");

    // Sony DualSense USB (report[53]: state=1 charging, level=6 -> 65%)
    var dsReport = new byte[64];
    dsReport[0] = 0x01;
    dsReport[53] = (1 << 4) | 6;
    Check(WirelessBatteryService.TryParseSonyBatteryReport(dsReport, isDualSense: true, isBluetooth: false, out int dsp, out bool dsch)
        && dsp == 65 && dsch, "Sony DualSense USB battery parser");

    // Attack Shark X11/X6, 2.4 ГГц-донгл: 03 55 <40|41> <состояние> <процент>.
    Check(AttackSharkProtocol.TryParseBattery(new byte[] { 0x03, 0x55, 0x40, 0x01, 0x64 }, out int asp, out bool? ach)
        && asp == 100 && ach == false, "Attack Shark X11: normal report 100%");
    Check(AttackSharkProtocol.TryParseBattery(new byte[] { 0x03, 0x55, 0x40, 0x03, 64, 0, 0 }, out asp, out ach)
        && asp == 64 && ach == true, "Attack Shark X11: charging report, extra trailing bytes ignored");
    Check(AttackSharkProtocol.TryParseBattery(new byte[] { 0x03, 0x55, 0x41, 0x02, 100 }, out asp, out ach)
        && asp == 100 && ach == true, "Attack Shark X11: alternate battery event fully charged");
    Check(!AttackSharkProtocol.TryParseBattery(new byte[] { 0x03, 0x55, 0x40, 0x01, 101 }, out _, out _)
        && !AttackSharkProtocol.TryParseBattery(new byte[] { 0x03, 0x55, 0x40, 0x01, 0xFF }, out _, out _)
        && !AttackSharkProtocol.TryParseBattery(new byte[] { 0x03, 0x55, 0x40, 0x09, 50 }, out _, out _)
        && !AttackSharkProtocol.TryParseBattery(new byte[] { 0x03, 0x55, 0x42, 0x01, 50 }, out _, out _)
        && !AttackSharkProtocol.TryParseBattery(new byte[] { 0x03, 0x56, 0x40, 0x01, 50 }, out _, out _)
        && !AttackSharkProtocol.TryParseBattery(new byte[] { 0x03, 0x55 }, out _, out _),
        "Attack Shark X11: malformed, out-of-range and unrelated reports rejected");
    Check(AttackSharkProtocol.IsDevice(0x1D57, 0xFA60) && AttackSharkProtocol.IsDevice(0x1D57, 0xFA55)
        && !AttackSharkProtocol.IsDevice(0x1D57, 0xFA61) && !AttackSharkProtocol.IsDevice(0x1532, 0xFA60),
        "Attack Shark X11/X6 receiver and wired IDs are allow-listed");

    // DeviceKind classification
    Check(WirelessBatteryInfo.ClassifyDeviceKind("Xbox Wireless Controller", "Xbox XInput") == "gamepad", "Xbox classified as gamepad");
    Check(WirelessBatteryInfo.ClassifyDeviceKind("Sony DualSense Controller", "Sony HID") == "gamepad", "DualSense classified as gamepad");
    Check(WirelessBatteryInfo.ClassifyDeviceKind("Logitech G915 TKL", "Logitech HID++") == "keyboard", "G915 classified as keyboard");
    Check(WirelessBatteryInfo.ClassifyDeviceKind("SteelSeries Arctis Nova 7", "SteelSeries HID") == "headphones", "Arctis classified as headphones");
}

// 4. AlertService: low battery, overheat, 0 RPM fan guard, cooldown anti-spam
{
    DateTime now = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
    var alerts = new AlertService(TimeSpan.FromMinutes(5), () => now);
    var cfg = new AppSettings { AlertsEnabled = true, AlertBatteryPercent = 15, AlertGpuTempC = 85, AlertFanZeroRpm = true, AlertSound = false };

    var snap1 = new SensorSnapshot
    {
        GpuOk = true, GpuTempSensorAvailable = true, GpuTemp = 88, GpuLoad = 95,
        GpuFanCount = 2, GpuFanPercent = 60, GpuFanRpm = 0, GpuFanRpmKnown = true,
        WirelessBatteries = new[]
        {
            new WirelessBatteryInfo { DeviceId = "m1", Name = "G Pro X Superlight", Percent = 10, IsCharging = false },
            new WirelessBatteryInfo { DeviceId = "m2", Name = "Charging Mouse", Percent = 8, IsCharging = true },
        },
    };
    var fired1 = alerts.Evaluate(snap1, cfg);
    Check(fired1.Any(a => a.Key == "hid_low:m1"), "low battery alert fired for discharging mouse");
    Check(!fired1.Any(a => a.Key == "hid_low:m2"), "charging mouse does NOT fire low battery alert");
    Check(fired1.Any(a => a.Key == "gpu_temp"), "GPU overheat alert fired");
    Check(!fired1.Any(a => a.Key == "gpu_fan_zero_rpm"), "0 RPM fan alert does not fire at once");

    // Интервал опроса бывает 250 мс…2 с, поэтому сигнал считается по времени, а не по числу замеров.
    IReadOnlyList<AlertEvent> Tick(double seconds, SensorSnapshot s) { now = now.AddSeconds(seconds); return alerts.Evaluate(s, cfg); }
    Check(!Enumerable.Range(0, 38).SelectMany(_ => Tick(0.25, snap1)).Any(), "0 RPM alert waits 10 s even at 250 ms polling; others are under cooldown");
    var fired5 = Tick(0.5, snap1);
    Check(fired5.Count == 1 && fired5[0].Key == "gpu_fan_zero_rpm", "0 RPM GPU fan failure alert fired after 10 s");

    var noRpm = new SensorSnapshot { GpuOk = true, GpuTempSensorAvailable = true, GpuTemp = 80, GpuLoad = 95, GpuFanCount = 1, GpuFanPercent = 60 };
    now = now.AddHours(1);
    Check(!Enumerable.Range(0, 30).SelectMany(_ => Tick(1, noRpm)).Any(), "no 0 RPM alarm when the card has no RPM sensor");

    SensorSnapshot Mouse(int? percent, bool charging = false) => new() { WirelessBatteries = new[] { new WirelessBatteryInfo { DeviceId = "m1", Name = "Mouse", Percent = percent, IsCharging = charging } } };
    Check(!Tick(3600, Mouse(9)).Any() && !Tick(3600, Mouse(null)).Any() && !Tick(3600, Mouse(16)).Any() && !Tick(3600, Mouse(14)).Any(), "low battery is reported once, not every cooldown");
    Tick(60, Mouse(60, charging: true));
    Check(Tick(3600, Mouse(14)).Any(a => a.Key == "hid_low:m1"), "low battery is reported again after a recharge");
}

// 5. PresentMon v2 CSV parser & Bottleneck classifier
{
    var map = new FpsTracker.CsvHeaderMap();
    Check(map.TryParseHeader("Application,ProcessID,SwapChainAddress,PresentRuntime,SyncInterval,PresentFlags,AllowsTearing,PresentMode,CPUStartTime,FrameTime,CPUBusy,CPUWait,GPULatency,GPUTime,GPUBusy,GPUWait"), "PresentMon v2 header parsed");
    Check(map.TryParseRow("cs2.exe,4242,0x0,DXGI,0,0,1,Hardware: Independent Flip,1.0,8.0,6.5,1.5,1.0,4.2,4.0,0.2", out uint pid, out string app, out double ft, out double? gb)
        && pid == 4242 && app == "cs2.exe" && Math.Abs(ft - 8.0) < 0.001 && gb.HasValue && Math.Abs(gb.Value - 4.0) < 0.001, "PresentMon v2 row parsed with GPUBusy");
    Check(MonitorService.ClassifyBottleneck(10.0, 9.2) == "GPU", "Bottleneck GPU-bound detected");
    Check(MonitorService.ClassifyBottleneck(10.0, 5.1) == "CPU", "Bottleneck CPU-bound detected");
    Check(MonitorService.ClassifyBottleneck(10.0, 7.5) == "Баланс", "Bottleneck Balanced detected");
}

// 6. SessionAnalyzer Stutter Autopsy & SessionComparer A vs B
{
    var sa = new SessionAnalyzer(maxStoredSessions: 10, idleGap: TimeSpan.FromSeconds(3));
    var t0 = new DateTime(2026, 12, 23, 18, 0, 0, DateTimeKind.Utc);
    // Session A: CPU-bound with 3 stutters (VRAM 97% + Chrome 35% CPU)
    for (int i = 0; i < 15; i++)
    {
        var ts = t0.AddSeconds(i);
        sa.AddFpsSnapshot(ts, i == 5 ? 45 : 120, "Cyberpunk2077");
        sa.AddEnvironment(new SessionEnvironmentSample
        {
            Timestamp = ts,
            GpuTempC = 78,
            GpuHotspotC = 96,
            CpuTempC = 72,
            VramUsagePercent = i == 5 ? 97 : 80,
            FrametimeMs = 10.0,
            GpuBusyMs = 5.5, // CPU-bound
            WorstFrameMs = i == 5 ? 52.4 : 11.2,
            StutterCountDelta = i == 5 ? 3 : 0,
            TopBgProcessName = i == 5 ? "chrome" : null,
            TopBgProcessCpu = i == 5 ? 35.0 : null,
        });
    }
    var repA = sa.EndSession();
    Check(repA != null, "Session A completed");
    Check(repA!.BottleneckVerdict == "Упор в CPU", $"Session A bottleneck = Упор в CPU (got '{repA.BottleneckVerdict}')");
    Check(repA.StutterCount == 3 && repA.StutterVramCount == 3 && repA.StutterBgProcessCount == 3, "Session A attributed stutters to VRAM and Chrome");
    Check(repA.TopStutterCulprits.Any(c => c.Contains("chrome")), "Session A lists chrome as stutter culprit");
    Check(repA.AutopsySummary.Count >= 2, $"Session A generated human-readable autopsy ({repA.AutopsySummary.Count} lines)");

    // Session B: after tweak (+25 FPS, 0 stutters, -8°C GPU)
    var t1 = t0.AddMinutes(5);
    for (int i = 0; i < 15; i++)
    {
        var ts = t1.AddSeconds(i);
        sa.AddFpsSnapshot(ts, 145, "Cyberpunk2077");
        sa.AddEnvironment(new SessionEnvironmentSample
        {
            Timestamp = ts, GpuTempC = 70, CpuTempC = 68, VramUsagePercent = 72,
            FrametimeMs = 6.9, GpuBusyMs = 6.4, StutterCountDelta = 0,
        });
    }
    var repB = sa.EndSession();
    var diff = SessionComparer.Compare(repA, repB!);
    Check(diff.AvgFpsDelta > 20 && diff.StutterDelta == -3 && diff.GpuTempMaxDelta == -8, "SessionComparer A vs B calculates exact deltas");
}

// 7. GameProfileService matching, power plan switch, and clean restore
{
    var fakePower = new FakePowerPlan();
    DateTime now = new(2026, 12, 23, 19, 0, 0, DateTimeKind.Utc);
    var gp = new GameProfileService(fakePower, TimeSpan.FromSeconds(5), () => now);
    var cfg = new AppSettings
    {
        Compact = false, ClickThrough = false, FanMode = "auto",
        GameProfilesEnabled = true, AutoGameCompact = true, AutoGameClickThrough = true,
        AutoGameFanMode = "game", AutoGamePowerPlan = "high_performance",
    };

    var enter = gp.Evaluate(new SensorSnapshot { FpsOk = true, Fps = 180, FpsLabel = "cs2" }, cfg);
    Check(enter is { IsEnteringGame: true, SetCompact: true, SetClickThrough: true, SetFanMode: "game" }, "GameProfile enters game mode cleanly");
    Check(fakePower.Current == WindowsPowerPlanSwitcher.HighPerformance, "GameProfile switched Windows power plan to High Performance");

    // 2s Alt-Tab should NOT restore yet
    now = now.AddSeconds(2);
    Check(gp.Evaluate(new SensorSnapshot { FpsOk = false }, cfg) == null, "GameProfile ignores brief Alt-Tab within grace period");

    // 6s without game restores everything
    now = now.AddSeconds(6);
    var exit = gp.Evaluate(new SensorSnapshot { FpsOk = false }, cfg);
    Check(exit is { IsEnteringGame: false, SetCompact: false, SetClickThrough: false, SetFanMode: "auto" }, "GameProfile cleanly restores pre-game settings");
    Check(fakePower.Current == WindowsPowerPlanSwitcher.Balanced, "GameProfile restored original Windows power plan");
}

// 8. Custom FanCurve evaluation
{
    var curve = new FanCurve(new[] { new FanCurvePoint(30, 20), new FanCurvePoint(60, 50), new FanCurvePoint(80, 100) });
    Check(Math.Abs(curve.Evaluate(45) - 35.0) < 0.01, "Custom FanCurve linear interpolation at 45°C = 35%");
    Check(Math.Abs(curve.Evaluate(10) - 20.0) < 0.01 && Math.Abs(curve.Evaluate(95) - 100.0) < 0.01, "Custom FanCurve clamps endpoints");
    Check(Math.Abs(FanCurves.ForMode("quiet").Evaluate(60) - 40) < 0.01, "Fan mode preview: quiet uses the same curve as the regulator");
    Check(Math.Abs(FanCurves.ForMode("game").Evaluate(60) - 62.5) < 0.01, "Fan mode preview: game uses the same curve as the regulator");
    Check(Math.Abs(FanCurves.ForMode("manual", manualPercent: 37).Evaluate(25) - 37) < 0.01
        && Math.Abs(FanCurves.ForMode("manual", manualPercent: 37).Evaluate(85) - 37) < 0.01, "Fan mode preview: manual is a flat line at the chosen percent");
    Check(FanCurves.ForMode("max").Evaluate(20) == 100 && FanCurves.ForMode("max").Evaluate(90) == 100, "Fan mode preview: max is 100% across the scale");
    var edited = new[] { new FanCurvePoint(30, 10), new FanCurvePoint(70, 90) };
    Check(Math.Abs(FanCurves.ForMode("custom", edited).Evaluate(50) - 50) < 0.01, "Fan mode preview: custom shows the edited points");
    Check(FanCurves.ForMode("custom", Array.Empty<FanCurvePoint>()).Points.SequenceEqual(FanCurves.Game.Points), "Fan mode preview: invalid custom curve shows the same safe fallback as the regulator");
    var reset = AppSettings.DefaultCustomFanCurve();
    Check(Math.Abs(FanCurves.InitialTemplate.Evaluate(35) - reset[0].Percent) < 0.01
        && Math.Abs(FanCurves.InitialTemplate.Evaluate(83) - reset[^1].Percent) < 0.01, "Fan mode preview: Auto template matches the original editor curve");
}

// 9. QrCodeGenerator matrix validity & finder pattern check
{
    var m = QrCodeGenerator.Encode("http://192.168.1.42:9845/?theme=horizon");
    int size = m.GetLength(0);
    Check(size is 25 or 29 or 33 && size == m.GetLength(1), $"QR matrix square valid size ({size}x{size})");
    // Top-left 7x7 finder corners must be dark
    Check(m[0, 0] && m[0, 6] && m[6, 0] && m[6, 6] && m[3, 3] && !m[1, 1], "QR top-left finder pattern valid");
}

// 10. WebPanelServer live HTTP (/ /obs /api/snapshot) + WebSocket RFC 6455 encoding
{
    Check(WebPanelServer.ComputeWebSocketAcceptKey("dGhlIHNhbXBsZSBub25jZQ==") == "s3pPLMBiTxaQ9kYGzzhZRbK+xOo=", "RFC 6455 Sec-WebSocket-Accept vector exact match");
    var wsFrame = WebPanelServer.EncodeWebSocketTextFrame("{\"ok\":true}");
    Check(wsFrame[0] == 0x81 && wsFrame[1] == 11 && Encoding.UTF8.GetString(wsFrame, 2, 11) == "{\"ok\":true}", "RFC 6455 text frame encoding valid");

    using var server = new WebPanelServer();
    bool started = server.Start(19845, lanAccess: false, "horizon");
    Check(started && server.IsRunning, "WebPanelServer started on localhost:19845");
    server.PublishSnapshot(new SensorSnapshot { GpuOk = true, GpuName = "RTX 4070 Ti", GpuLoad = 64, GpuTemp = 62, CpuLoad = 28, NetOk = true, NetDownMbps = 42.5, PingOk = true, PingMs = 14 });

    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
    string html = await http.GetStringAsync("http://127.0.0.1:19845/");
    Check(html.Contains("PulseEye SensorPanel") && html.Contains("/ws"), "WebPanelServer / returns SensorPanel HTML");
    string obs = await http.GetStringAsync("http://127.0.0.1:19845/obs");
    Check(obs.Contains("PulseEye · OBS Overlay") && obs.Contains("background:transparent"), "WebPanelServer /obs returns transparent OBS overlay");
    string api = await http.GetStringAsync("http://127.0.0.1:19845/api/snapshot");
    using var doc = JsonDocument.Parse(api);
    Check(doc.RootElement.GetProperty("gpu").GetProperty("load").GetDouble() == 64.0, "WebPanelServer /api/snapshot serves live JSON");
    server.Stop();
}

// 11. 10-language Localization coverage
{
    Check(Loc.Languages.Length == 10, $"10 languages configured (got {Loc.Languages.Length})");
    foreach (var lang in Loc.Languages)
    {
        Check(Loc.Normalize(lang.Id) == lang.Id, $"Loc.Normalize('{lang.Id}') == '{lang.Id}'");
        Loc.SetLanguage(lang.Id);
        string t1 = Loc.T("Настройки PulseEye");
        string t2 = Loc.T("Загрузка ГП");
        string t3 = Loc.T("Сеть · приём / отдача");
        Check(!string.IsNullOrWhiteSpace(t1) && !string.IsNullOrWhiteSpace(t2) && !string.IsNullOrWhiteSpace(t3),
            $"Loc '{lang.Id}' translates core strings ({t1} / {t2})");
        if (lang.Id != "ru")
            Check(t1 != "Настройки PulseEye" && t2 != "Загрузка ГП", $"Loc '{lang.Id}' does not fall back to raw Russian");
    }
    Loc.SetLanguage("ru");
}

T.Run(LocalizationCoverage.Run);
T.Run(UiLanguageTests.Run);
T.Run(SafetyTests.Run);
T.Run(HidTests.Run);
T.Run(MonitorTests.Run);
T.Run(ThemeTests.Run);
T.Run(SessionFilterTests.Run);

return T.Summary();

sealed class FakePowerPlan : IPowerPlanSwitcher
{
    public Guid Current { get; private set; } = WindowsPowerPlanSwitcher.Balanced;
    public Guid? GetActiveScheme() => Current;
    public bool SetActiveScheme(Guid scheme) { Current = scheme; return true; }
}
