using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using PulseEye;
using PulseEye.Services;

internal static class MonitorTests
{
    private static readonly DateTime T0 = new(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);

    public static void Run()
    {
        T.Run(CpuLoad);
        T.Run(Network);
        T.Run(FpsWindows);
        T.Run(FpsFreeze);
        T.Run(FpsRows);
        T.Run(PayloadCompatibility);
        T.Run(PayloadMerging);
        T.Run(PayloadWriting);
        T.Run(FpsSnapshot);
        T.Run(GpuFallback);
        T.Run(GpuAdapters);
        T.Run(Journal);
        T.Run(SessionSegments);
        T.Run(SessionContent);
        T.Run(SessionThrottle);
        T.Run(SessionFile);
        T.Run(Recorder);
        T.Run(Processes);
    }

    private static AdapterCounters Adapter(ulong id, string name, long rx, long tx, bool hardware = false, bool filter = false, bool up = true, bool pseudo = false) =>
        new(id, name, up, hardware, filter, pseudo, rx, tx);

    /// <summary>Занятые потоки обязаны быть видны: счётчики времени Windows на части систем теряют их почти целиком.</summary>
    private static void CpuLoad()
    {
        var cpu = new CpuSensor();
        int busy = Math.Max(1, Environment.ProcessorCount / 2);
        bool stop = false;
        for (int i = 0; i < busy; i++)
            new Thread(() => { while (!Volatile.Read(ref stop)) Thread.SpinWait(1000); }) { IsBackground = true }.Start();
        Thread.Sleep(100);
        T.Check(cpu.Sample(), "cpu: counters are readable");
        Thread.Sleep(1200);
        cpu.Sample();
        Volatile.Write(ref stop, true);
        double expected = 100.0 * busy / Environment.ProcessorCount;
        T.Check(cpu.Total >= expected * 0.7 && cpu.Total <= 100, $"cpu: {busy} busy threads give about {expected:0}% or more (got {cpu.Total:0}%)");
        T.Check(cpu.Cores.All(c => c is >= 0 and <= 100), "cpu: every core is within 0..100");
    }

    private static void Network()
    {
        const long mb = 1_000_000;
        var before = new[]
        {
            Adapter(1, "Ethernet", 10 * mb, mb, hardware: true),
            Adapter(2, "Ethernet-WFP", 10 * mb, mb, filter: true),
            Adapter(3, "vEthernet", 10 * mb, mb),
            Adapter(4, "VPN", 10 * mb, mb),
            Adapter(5, "Wi-Fi", 0, 0, hardware: true, up: false),
        };
        var after = before.Select(a => a.Up ? a with { Rx = a.Rx + 10 * mb, Tx = a.Tx + mb } : a).ToArray();

        var picked = NetworkSensor.SelectAdapters(after);
        T.Check(picked.Count == 1 && picked[0].Name == "Ethernet", "network: filters and virtual adapters over a real one are not counted");
        var speed = NetworkSensor.ComputeThroughput(before.ToDictionary(a => a.Id), picked, 2);
        T.Check(Math.Abs(speed.DownMbps - 40) < 0.01 && Math.Abs(speed.UpMbps - 4) < 0.01, $"network: 10 MB in 2 s = 40 Mbps once (got {speed.DownMbps})");

        var vpnOnly = NetworkSensor.SelectAdapters(after.Where(a => a.Id is 2 or 3 or 4));
        var vpn = NetworkSensor.ComputeThroughput(before.ToDictionary(a => a.Id), vpnOnly, 2);
        T.Check(vpnOnly.Count == 2 && Math.Abs(vpn.DownMbps - 40) < 0.01, "network: without a hardware adapter the busiest virtual one is shown, not the sum");

        var reset = NetworkSensor.ComputeThroughput(after.ToDictionary(a => a.Id), new[] { before[0] }, 2);
        T.Check(reset.DownMbps == 0 && reset.UpMbps == 0, "network: counters reset by the driver give 0, not a negative speed");
        var appeared = NetworkSensor.ComputeThroughput(new Dictionary<ulong, AdapterCounters>(), picked, 2);
        T.Check(appeared.DownMbps == 0, "network: a new adapter's total since boot is not a speed");
    }

    private static void FpsWindows()
    {
        using var fps = new FpsTracker();
        var now = T0;
        // Игра 100 к/с и её же вторая цепочка 10 к/с, рядом фоновая программа 200 к/с.
        void Second(bool background = true)
        {
            for (int i = 0; i < 100; i++) fps.PushFrame(10, "game.exe", "0xA", 10, 5, now.AddMilliseconds(i * 10));
            for (int i = 0; i < 10; i++) fps.PushFrame(10, "game.exe", "0xB", 100, null, now.AddMilliseconds(i * 100));
            if (background) for (int i = 0; i < 200; i++) fps.PushFrame(20, "tool.exe", "0xC", 5, null, now.AddMilliseconds(i * 5));
            now = now.AddSeconds(1);
        }
        Second();
        var r = fps.ReadDetailed(now, 10);
        T.Check(r.Ok && r.App == "game" && Math.Abs(r.Fps - 100) < 1, $"fps: swap chains are not mixed (got {r.Fps})");
        T.Check(r.FrameTimesMs.Length == 100 && r.RecentFrameTimesMs.Length == 16, $"fps: all frames of the interval are passed on ({r.FrameTimesMs.Length})");
        T.Check(r.Low01Fps == null, "fps: 0.1% low is not invented from a hundred frames");
        Second();
        r = fps.ReadDetailed(now, 999);
        T.Check(r.App == "game" && r.FrameTimesMs.Length == 100, "fps: the measured game stays when another window comes to front");
        Second();
        r = fps.ReadDetailed(now, 20);
        T.Check(r.App == "tool" && r.FrameTimesMs.Length <= 200, $"fps: a switch does not bring frames of earlier intervals ({r.FrameTimesMs.Length})");

        using var lows = new FpsTracker();
        now = T0;
        for (int i = 0; i < 1000; i++) { now = now.AddMilliseconds(i % 50 == 0 ? 50 : 10); lows.PushFrame(1, "g.exe", "", i % 50 == 0 ? 50 : 10, null, now); }
        r = lows.ReadDetailed(now, 1);
        T.Check(r.Low1Fps is > 19 and < 21, $"fps: 1% low from frame times = 20 (got {r.Low1Fps})");
    }

    private static void FpsFreeze()
    {
        using var fps = new FpsTracker();
        var now = T0;
        for (int i = 0; i < 100; i++) { now = now.AddMilliseconds(10); fps.PushFrame(1, "game.exe", "0xA", 10, null, now); }
        fps.ReadDetailed(now, 1);
        now = now.AddSeconds(4);
        fps.PushFrame(1, "game.exe", "0xA", 4000, null, now);
        for (int i = 0; i < 20; i++) { now = now.AddMilliseconds(10); fps.PushFrame(1, "game.exe", "0xA", 10, null, now); }
        var r = fps.ReadDetailed(now, 1);
        T.Check(r.Ok && r.WorstFrameMs == 4000 && r.StutterCountDelta == 1, $"fps: a 4 s freeze is counted (worst {r.WorstFrameMs}, stutters {r.StutterCountDelta})");
        T.Check(r.FrameTimesMs.Contains(4000), "fps: the freeze reaches the session report");
        r = fps.ReadDetailed(now.AddMilliseconds(300), 1);
        T.Check(r.StutterCountDelta == 0 && r.FrameTimesMs.Length == 0, "fps: a repeated read counts nothing twice");
        T.Check(!fps.ReadDetailed(now.AddSeconds(30), 1).Ok, "fps: a closed game is no data, not the last value");
    }

    private static void FpsRows()
    {
        var map = new FpsTracker.CsvHeaderMap();
        T.Check(map.TryParseHeader("Application,ProcessID,SwapChainAddress,FrameTime,GPUBusy"), "fps csv: v2 header with a swap chain is recognized");
        T.Check(map.TryParseRow("game.exe,5,0x00AB,8.5,NA", out uint pid, out _, out double ms, out double? busy, out string chain) &&
                pid == 5 && ms == 8.5 && busy == null && chain == "0x00AB", "fps csv: swap chain is read and NA is no data");
        T.Check(map.TryParseRow("game.exe,5,0x00AB,7500,1", out _, out _, out ms, out _) && ms == 7500, "fps csv: a long freeze is not dropped");
        T.Check(!FpsTracker.IsGameActivity("obs64") && !FpsTracker.IsGameActivity("vlc") && !FpsTracker.IsGameActivity("chrome") && FpsTracker.IsGameActivity("deadlock"),
            "fps: recorders, players and browsers are not games");
    }

    private static void PayloadCompatibility()
    {
        var full = new SensorPayload { CpuTempC = 61.5, FpsAvailable = true, Fps = 120, FpsApp = "game", FrameTimesMs = new[] { 8.0, 9.0 }, StutterCountDelta = 2 };
        var back = JsonSerializer.Deserialize<SensorPayload>(JsonSerializer.Serialize(full))!;
        T.Check(back.CpuTempC == 61.5 && back.FrameTimesMs!.SequenceEqual(new[] { 8.0, 9.0 }) && back.StutterCountDelta == 2, "payload: JSON round trip");
        var old = JsonSerializer.Deserialize<SensorPayload>("{\"FpsAvailable\":true,\"Fps\":60,\"FpsApp\":\"game\",\"RecentFrameTimesMs\":[16.6]}")!;
        T.Check(old.FrameTimesMs == null && old.Fps == 60, "payload: an old helper without the new field is accepted");
        var future = JsonSerializer.Deserialize<SensorPayload>("{\"Fps\":60,\"SomethingNew\":{\"a\":[1,2]},\"FrameTimesMs\":[]}")!;
        T.Check(future.Fps == 60 && future.FrameTimesMs!.Length == 0, "payload: unknown fields of a newer helper are ignored");
        var most = new SensorPayload { FrameTimesMs = Enumerable.Repeat(1.234, FpsTracker.MaxIntervalFrames).ToArray() };
        T.Check(JsonSerializer.Serialize(most).Length < 64 * 1024, "payload: size is bounded");
    }

    private static SensorPayload Frames(string app, int stutters, double? worst, params double[] frames) =>
        new() { FpsAvailable = true, Fps = 100, FpsApp = app, StutterCountDelta = stutters, WorstFrameMs = worst, FrameTimesMs = frames, RecentFrameTimesMs = frames };

    private static void PayloadMerging()
    {
        var a = Frames("game", 1, 80, 10, 80);
        a.CpuTempC = 50;
        var b = Frames("game", 2, 60, 60, 11);
        b.CpuTempC = 55;
        var queue = new PayloadQueue();
        queue.Add(a);
        queue.Add(b);
        var m = queue.Take()!;
        T.Check(m.StutterCountDelta == 3 && m.WorstFrameMs == 80 && m.FrameTimesMs!.SequenceEqual(new double[] { 10, 80, 60, 11 }) && m.CpuTempC == 55,
            "queue: payloads between two ticks are merged");
        T.Check(queue.Take() == null, "queue: nothing is delivered twice");
        T.Check(a.FrameTimesMs!.Length == 2 && b.FrameTimesMs!.Length == 2 && b.StutterCountDelta == 2, "queue: source payloads stay intact");

        queue.Add(a);
        queue.Add(new SensorPayload { CpuTempC = 57 });
        m = queue.Take()!;
        T.Check(m.FpsAvailable && m.StutterCountDelta == 1 && m.FrameTimesMs!.Length == 2 && m.CpuTempC == 57, "queue: frames survive a payload without FPS");

        queue.Add(a);
        queue.Add(Frames("other", 5, 300, 300));
        T.Check(queue.Take()!.StutterCountDelta == 1 && queue.Take()!.FpsApp == "other", "queue: frames of two games are not mixed");

        for (int i = 0; i < 100; i++) queue.Add(Frames("game", 1, 5, new double[100]));
        m = queue.Take()!;
        T.Check(m.FrameTimesMs!.Length == FpsTracker.MaxIntervalFrames && m.StutterCountDelta == 100 && queue.Take() == null, "queue: a long pause keeps the size bounded");
        for (int i = 0; i < 50; i++) queue.Add(Frames("game" + i, 0, null, 1));
        int count = 0;
        while (queue.Take() != null) count++;
        T.Check(count == 8, $"queue: different games are bounded too ({count})");
    }

    private static void PayloadWriting()
    {
        using var server = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None, 256);
        using var client = new AnonymousPipeClientStream(PipeDirection.In, server.ClientSafePipeHandle);
        var writer = new PayloadWriter(server);
        // Читатель молчит, а канал вмещает меньше одного показания.
        var sending = Task.Run(() => { for (int i = 0; i < 20; i++) writer.Send(Frames("game", 1, 20, Enumerable.Repeat(10.0, 200).ToArray())); });
        T.Check(sending.Wait(3000) && !writer.WaitClosed(0), "helper: a slow reader does not block the sensor loop");

        var reader = new StreamReader(client, Encoding.UTF8);
        int stutters = 0, frames = 0;
        Task.Run(() =>
        {
            while (stutters < 20 && reader.ReadLine() is { } line)
            {
                var p = JsonSerializer.Deserialize<SensorPayload>(line)!;
                frames += p.FrameTimesMs!.Length;
                stutters += p.StutterCountDelta;
            }
        }).Wait(3000);
        T.Check(stutters == 20 && frames == 4000, $"helper: a slow reader loses no frames ({stutters} stutters, {frames} frames)");
        if (stutters < 20) return;
        reader.Dispose();
        for (int i = 0; i < 20 && !writer.WaitClosed(50); i++) writer.Send(new SensorPayload());
        T.Check(writer.WaitClosed(0), "helper: a closed pipe ends the loop");
    }

    private static void FpsSnapshot()
    {
        var history = new double[MonitorService.HistoryLength];
        var p = Frames("game", 3, 90, 10, 90);
        p.RecentFrameTimesMs = new double[] { 90 };
        var s = new SensorSnapshot();
        MonitorService.ApplyFps(s, p, true, history);
        T.Check(s.FpsOk && s.NewFrameTimesMs.Length == 2 && s.StutterCountDelta == 3 && s.WorstFrameMs == 90 && history[^1] == 90, "snapshot: a fresh payload brings all its frames");
        s = new SensorSnapshot();
        MonitorService.ApplyFps(s, p, false, history);
        T.Check(s.FpsOk && s.Fps == 100 && s.NewFrameTimesMs.Length == 0 && s.StutterCountDelta == 0 && history[^2] == 0, "snapshot: an already used payload adds no frames or stutters");
        p.FrameTimesMs = null;
        s = new SensorSnapshot();
        MonitorService.ApplyFps(s, p, true, history);
        T.Check(s.NewFrameTimesMs.Length == 0 && s.StutterCountDelta == 3, "snapshot: 16 frames of an old helper do not pass for the whole second");
        s = new SensorSnapshot();
        MonitorService.ApplyFps(s, new SensorPayload { FpsError = FpsTracker.PresentMonMissing }, true, history);
        T.Check(!s.FpsOk && s.NewFrameTimesMs.Length == 0, "snapshot: no FPS stays no FPS");
    }

    private static void GpuFallback()
    {
        var win = new FallbackGpuReading { Name = "Radeon", Vendor = "AMD", HasLoad = true, LoadPercent = 37, HasMemory = true, MemUsedMb = 5000, MemTotalMb = 16384 };
        var s = new SensorSnapshot();
        MonitorService.ApplyGpuFallback(s, null, win);
        T.Check(s.GpuOk && s.GpuLoad == 37 && s.GpuMemTotalMb == 16384 && s.GpuMemUsedMb == 5000 && !s.GpuTempSensorAvailable, "gpu fallback: Windows counters");
        s = new SensorSnapshot();
        MonitorService.ApplyGpuFallback(s, null, new FallbackGpuReading { Name = "Radeon", Vendor = "AMD", MemTotalMb = 16384 });
        T.Check(!s.GpuOk, "gpu fallback: no load counter is no data, not 0%");
        s = new SensorSnapshot { GpuRecovering = true, GpuHealth = GpuHealth.Recovering };
        MonitorService.ApplyGpuFallback(s, null, win);
        T.Check(s.GpuRecovering && s.GpuHealth == GpuHealth.Recovering, "gpu fallback: does not hide the NVML recovery");
        s = new SensorSnapshot();
        MonitorService.ApplyGpuFallback(s, new HelperGpuReading { Name = "Radeon", Vendor = "AMD", TempC = 60, MemTotalMb = 16384 }, null);
        T.Check(s.GpuOk && s.GpuTemp == 60 && s.GpuMemTotalMb == 0 && s.GpuFanCount == 0, "gpu fallback: total memory without a used value is not 0%");
        s = new SensorSnapshot();
        MonitorService.ApplyGpuFallback(s, null, new FallbackGpuReading { Name = "iGPU", Vendor = "Intel", HasLoad = true, HasMemory = true, MemUsedMb = 900, MemTotalMb = 128 });
        T.Check(s.GpuMemUsedMb == 900 && s.GpuMemTotalMb == 0, "gpu fallback: used memory above the total means the total is unknown");
    }

    private static void GpuAdapters()
    {
        T.Check(FallbackGpuSensor.DetectVendor("Intel(R) UHD Graphics 770", "Intel Corporation") == "Intel", "gpu: 'Corporation' is not ATI");
        T.Check(FallbackGpuSensor.DetectVendor("Microsoft Basic Display", "Microsoft Corporation") == "GPU", "gpu: unknown vendor stays unknown");
        T.Check(FallbackGpuSensor.DetectVendor("ATI Mobility", "") == "AMD", "gpu: ATI as a word is AMD");
        T.Check(FallbackGpuSensor.DetectVendor("Radeon on NVIDIA board", "", "PCI\\VEN_8086&DEV_1") == "Intel", "gpu: PCI vendor id wins over the name");
        T.Check(FallbackGpuSensor.WmiVramMb(4293918720) == 0 && FallbackGpuSensor.WmiVramMb(2147483648) == 2048, "gpu: the 32-bit WMI limit is not a VRAM size");

        var igpu = new FallbackGpuSensor.Adapter("AMD Radeon(TM) Graphics", "AMD", "", 512, "luid_0x00000000_0x00000001");
        var dgpu = new FallbackGpuSensor.Adapter("AMD Radeon RX 7800 XT", "AMD", "", 16368, "luid_0x00000000_0x00000002");
        T.Check(FallbackGpuSensor.PickPrimary(new[] { igpu, dgpu })?.Name == dgpu.Name && FallbackGpuSensor.PickPrimary(Array.Empty<FallbackGpuSensor.Adapter>()) == null, "gpu: the discrete adapter is primary");

        static string Engine(int pid, int luid, int eng, string type) => $"pid_{pid}_luid_0x00000000_0x{luid:X8}_phys_0_eng_{eng}_engtype_{type}";
        var engines = new Dictionary<string, double>
        {
            [Engine(1, 2, 0, "3D")] = 30, [Engine(2, 2, 0, "3D")] = 25,
            [Engine(1, 2, 3, "VideoEncode")] = 70,
            [Engine(3, 1, 0, "3D")] = 95,
        };
        T.Check(FallbackGpuSensor.BusiestEngineLoad(engines, dgpu.Luid) == 70, "gpu: load is the busiest engine of the chosen adapter");
        engines[Engine(4, 2, 0, "3D")] = 60;
        T.Check(FallbackGpuSensor.BusiestEngineLoad(engines, dgpu.Luid!.ToLowerInvariant()) == 100, "gpu: one engine is summed over processes and capped");
        T.Check(FallbackGpuSensor.BusiestEngineLoad(engines, "luid_0x00000000_0x00000009") == null, "gpu: an adapter without counters is no data");
        var memory = new Dictionary<string, double> { ["luid_0x00000000_0x00000001_phys_0"] = 1048576, ["luid_0x00000000_0x00000002_phys_0"] = 5.0 * 1024 * 1048576 };
        T.Check(FallbackGpuSensor.AdapterMemoryMb(memory, dgpu.Luid) == 5120 && FallbackGpuSensor.AdapterMemoryMb(memory, igpu.Luid) == 1, "gpu: memory belongs to the chosen adapter");
    }

    private static void Journal()
    {
        var now = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Local);
        var journal = new HistoryJournal(TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
        for (int i = 0; i < 300; i++)
            journal.Add(new HistorySample { Timestamp = now.AddSeconds(i - 299), CpuLoadPercent = i == 298 ? 100 : 10, GpuTempC = i % 2 == 0 ? 50 : null });
        var cpu = journal.GetStats(TimeSpan.FromMinutes(1), HistoryMetric.CpuLoad, now);
        T.Check(cpu is { Min: 10, Max: 100 } && Math.Abs(cpu.Value.Average - (10 + 90.0 / cpu.Value.Count)) < 0.001, $"journal: average is over all raw samples (got {cpu?.Average:0.00})");
        T.Check(journal.GetStats(TimeSpan.FromMinutes(1), HistoryMetric.GpuTemp, now) is { Average: 50 } gpu && gpu.Count < cpu!.Value.Count, "journal: missing values are skipped");
        T.Check(journal.GetStats(TimeSpan.FromMinutes(1), HistoryMetric.CpuTemp, now) == null, "journal: no data gives no statistics");

        int before = journal.Count;
        T.Check(!journal.Add(new HistorySample { Timestamp = now.AddSeconds(-1), CpuLoadPercent = 1 }) && journal.Count == before, "journal: a late sample is rejected");
        T.Check(journal.Add(new HistorySample { Timestamp = now.AddHours(-1), CpuLoadPercent = 20 }), "journal: recording goes on after the clock is set back");
        var last = journal.GetLast(TimeSpan.FromMinutes(1), now.AddHours(-1));
        T.Check(last.Count > 50 && last.Zip(last.Skip(1)).All(p => p.First.Timestamp <= p.Second.Timestamp), $"journal: history stays continuous and ordered ({last.Count})");

        var sample = HistorySample.FromSnapshot(new SensorSnapshot { GpuOk = true, GpuLoad = 0, GpuPowerW = 0, GpuClockMhz = 0, GpuMemTotalMb = 0, GpuFanCount = 0 });
        T.Check(sample.GpuLoadPercent == 0 && sample.GpuPowerW == null && sample.GpuClockMhz == null && sample.GpuMemTotalMb == null && sample.GpuFanPercent == null, "journal: missing GPU sensors are no data, not 0");
        sample = HistorySample.FromSnapshot(new SensorSnapshot { GpuOk = true, GpuFanCount = 2, GpuFanPercent = 0 });
        T.Check(sample.GpuFanPercent == 0, "journal: a stopped fan is a real 0");
    }

    /// <summary>Ровные кадры по 20 мс; возвращает время последнего.</summary>
    private static DateTime Play(SessionAnalyzer sa, string app, DateTime from, double seconds, double ms = 20)
    {
        var t = from;
        for (int i = 0; i < seconds * 1000 / ms; i++) { t = t.AddMilliseconds(ms); sa.AddFrame(ms, t, app); }
        return t;
    }

    private static void SessionSegments()
    {
        var sa = new SessionAnalyzer(idleGap: TimeSpan.FromSeconds(3));
        var t = Play(sa, "Cyberpunk2077", T0, 40);
        t = Play(sa, "launcher", t, 2);
        t = Play(sa, "Cyberpunk2077", t, 40);
        var report = sa.EndSession()!;
        T.Check(report.AppName == "Cyberpunk2077" && report.DurationSeconds > 80 && sa.GetReports(t).Count == 1, $"session: a flash of another program does not split the game ({report.DurationSeconds:0} s)");

        sa = new SessionAnalyzer(idleGap: TimeSpan.FromSeconds(3));
        t = Play(sa, "Cyberpunk2077", T0, 40);
        t = Play(sa, "cs2", t, 40);
        sa.EndSession();
        var reports = sa.GetReports(t);
        T.Check(reports.Count == 2 && reports[0].AppName == "cs2" && reports[1].AppName == "Cyberpunk2077" && Math.Abs(reports[1].DurationSeconds - 40) < 1 && Math.Abs(reports[0].DurationSeconds - 40) < 1,
            "session: a real switch closes one game and keeps the whole other");

        sa = new SessionAnalyzer(idleGap: TimeSpan.FromSeconds(3));
        t = Play(sa, "Cyberpunk2077", T0, 10);
        report = sa.EndSession()!;
        T.Check(report != null && sa.GetReports(t).Count == 0, "session: a short one is returned but not stored");

        sa = new SessionAnalyzer(idleGap: TimeSpan.FromSeconds(3));
        t = Play(sa, "Cyberpunk2077", T0, 20);
        t = t.AddSeconds(5);
        sa.AddFrame(5000, t, "Cyberpunk2077");
        t = Play(sa, "Cyberpunk2077", t, 20);
        report = sa.EndSession()!;
        T.Check(report.DurationSeconds > 44 && report.WorstFrameMs == 5000, $"session: a 5 s freeze stays inside the session ({report.DurationSeconds:0} s, worst {report.WorstFrameMs})");

        sa = new SessionAnalyzer(idleGap: TimeSpan.FromSeconds(3));
        t = Play(sa, "Cyberpunk2077", T0, 40);
        Play(sa, "Cyberpunk2077", T0.AddHours(-1), 35);
        sa.EndSession();
        T.Check(sa.GetReports(T0.AddHours(-1)).Count == 2 && sa.GetReports(T0.AddHours(-1)).All(r => r.DurationSeconds is > 30 and < 45), "session: a clock set back closes the session instead of breaking its length");
    }

    private static void SessionContent()
    {
        var sa = new SessionAnalyzer();
        var t = Play(sa, "Cyberpunk2077", T0, 40);
        sa.AddEnvironment(new SessionEnvironmentSample { Timestamp = t, AppName = "Cyberpunk2077", StutterCountDelta = 2, WorstFrameMs = 700, CpuTempC = 60 });
        sa.AddEnvironment(new SessionEnvironmentSample { Timestamp = t, AppName = "browser", StutterCountDelta = 50, WorstFrameMs = 9000, CpuTempC = 80 });
        var r = sa.EndSession()!;
        T.Check(r.WorstFrameMs == 700, $"session: the worst frame reported by the helper is used, a foreign one is not (got {r.WorstFrameMs})");
        T.Check(r.CpuTempMaxC == 80, "session: temperatures are common to all programs");
        T.Check(Math.Abs(r.AvgFps - 50) < 0.5 && r.MinFps is > 49 and < 51, $"session: steady 50 FPS has no false minimum (avg {r.AvgFps}, min {r.MinFps})");

        var seconds = Enumerable.Range(0, 7200).Select(i => new SessionSecondSample { TimestampUtc = T0.AddSeconds(i), Frames = i % 2 == 0 ? 100 : 50, Fps = i % 2 == 0 ? 100 : 50, MaxFrameMs = i == 3601 ? 900 : 12 }).ToList();
        var compact = SessionAnalyzer.CompactSeconds(seconds, 600);
        T.Check(compact.Count == 600 && compact.Sum(x => x.Frames) == seconds.Sum(x => x.Frames) && compact.Max(x => x.MaxFrameMs) == 900 && compact.All(x => x.Fps == 75),
            "session: a long chart is compacted without losing frames and freezes");
        T.Check(SessionAnalyzer.CompactSeconds(seconds.Take(10).ToList(), 600).Count == 10 && SessionAnalyzer.CompactSeconds(new(), 600).Count == 0, "session: a short chart keeps every second");
    }

    private static void SessionThrottle()
    {
        var sa = new SessionAnalyzer();
        var t = T0;
        for (int i = 0; i < 40; i++)
        {
            t = Play(sa, "Cyberpunk2077", t, 1);
            bool hot = i is >= 10 and < 20 or >= 30 and < 35;
            sa.AddEnvironment(new SessionEnvironmentSample { Timestamp = t, AppName = "Cyberpunk2077", ThrottleReasons = hot ? "GPU_THERMAL · HW_SLOWDOWN" : null });
            // Тот же замер приходит и отдельной отметкой.
            if (hot) sa.RecordThrottle(t, "GPU_THERMAL");
        }
        var r = sa.EndSession()!;
        T.Check(Math.Abs(r.ThrottleSeconds - 15) < 0.1, $"throttle: 10 s and 5 s are 15 s (got {r.ThrottleSeconds})");
        T.Check(r.ThrottleEvents == 2, $"throttle: two episodes, not fifteen (got {r.ThrottleEvents})");
        T.Check(r.ThrottleReasons.Select(x => x.Reason).Order().SequenceEqual(new[] { "GPU_THERMAL", "HW_SLOWDOWN" }), "throttle: the separator is not a reason");

        sa = new SessionAnalyzer();
        t = T0;
        for (int i = 0; i < 80; i++)
        {
            t = Play(sa, "Cyberpunk2077", t, 0.5);
            sa.AddEnvironment(new SessionEnvironmentSample { Timestamp = t, AppName = "Cyberpunk2077", ThrottleReasons = i >= 40 ? "GPU_POWER" : null });
        }
        r = sa.EndSession()!;
        T.Check(Math.Abs(r.ThrottleSeconds - 20) < 0.6, $"throttle: time does not depend on the polling step (got {r.ThrottleSeconds})");
    }

    private static void SessionFile()
    {
        string dir = Path.Combine(Path.GetTempPath(), "pulseeye-monitor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "session-reports.json");
        try
        {
            var sa = new SessionAnalyzer(dataDirectory: dir);
            Play(sa, "Cyberpunk2077", T0, 40);
            sa.EndSession();
            string good = File.ReadAllText(file);
            var loaded = new SessionAnalyzer(dataDirectory: dir).GetReports(T0);
            T.Check(loaded.Count == 1 && loaded[0].AppName == "Cyberpunk2077" && Math.Abs(loaded[0].AvgFps - 50) < 0.5, "session file: a report is read back");

            // Файл прежней версии: с отступами, короткой сессией и числом среди причин.
            var node = System.Text.Json.Nodes.JsonNode.Parse(good)!;
            string key = node.AsObject().First(p => p.Value is System.Text.Json.Nodes.JsonArray).Key;
            var report = node[key]![0]!;
            string duration = report.AsObject().First(p => p.Key.Equals("DurationSeconds", StringComparison.OrdinalIgnoreCase)).Key;
            report[duration] = 5;
            File.WriteAllText(file, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            T.Check(new SessionAnalyzer(dataDirectory: dir).GetReports(T0).Count == 1, "session file: existing reports still load, short ones too");

            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
                sa = new SessionAnalyzer(dataDirectory: dir);
            T.Check(sa.GetReports(T0).Count == 0 && sa.LastError != null, "session file: a busy file is an error, not an empty history");
            Play(sa, "cs2", T0.AddHours(1), 40);
            sa.EndSession();
            T.Check(new SessionAnalyzer(dataDirectory: dir).GetReports(T0).Count == 2, "session file: reports of a file that was busy at start are not erased");

            // Файл не читается и к моменту записи: прежние отчёты должны уцелеть.
            File.WriteAllText(file, good);
            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Delete))
            {
                sa = new SessionAnalyzer(dataDirectory: dir);
                Play(sa, "cs2", T0.AddHours(1), 40);
                sa.EndSession();
            }
            T.Check(File.ReadAllText(file) == good, "session file: unread reports are not overwritten");

            File.WriteAllText(file, good[..(good.Length / 2)]);
            sa = new SessionAnalyzer(dataDirectory: dir);
            string[] copies = Directory.GetFiles(dir, "session-reports.json.bad-*");
            T.Check(copies.Length == 1 && File.ReadAllText(copies[0]) == good[..(good.Length / 2)], "session file: a damaged file is kept aside");
            Play(sa, "Cyberpunk2077", T0, 40);
            sa.EndSession();
            T.Check(new SessionAnalyzer(dataDirectory: dir).GetReports(T0).Count == 1, "session file: recording goes on after damage");
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void Recorder()
    {
        var sessions = new SessionAnalyzer();
        var recorder = new SnapshotRecorder(new HistoryJournal(), sessions);
        var start = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Local);
        // Замер раз в 2 секунды: все кадры приходят одной порцией.
        for (int i = 1; i <= 20; i++)
            recorder.Record(new SensorSnapshot { Time = start.AddSeconds(i * 2), FpsOk = true, Fps = 100, FpsLabel = "Cyberpunk2077", NewFrameTimesMs = Enumerable.Repeat(10.0, 200).ToArray() });
        var r = sessions.EndSession()!;
        T.Check(r.Seconds.Count >= 39 && r.Seconds.Skip(1).SkipLast(1).All(x => x.Frames is >= 99 and <= 101), $"recorder: frames return to their own seconds ({r.Seconds.Count})");
        T.Check(Math.Abs(r.AvgFps - 100) < 0.5 && Math.Abs(r.DurationSeconds - 40) < 0.5, $"recorder: average FPS and length are true (avg {r.AvgFps}, {r.DurationSeconds:0.0} s)");
    }

    private static void Processes()
    {
        using var sampler = new ProcessSampler();
        sampler.TakeSnapshot(5);
        bool stop = false;
        new Thread(() => { while (!Volatile.Read(ref stop)) { } }) { IsBackground = true }.Start();
        Thread.Sleep(700);
        var s = sampler.TakeSnapshot(5);
        Volatile.Write(ref stop, true);
        var me = s.All.FirstOrDefault(p => p.Pid == Environment.ProcessId);
        using var self = Process.GetCurrentProcess();
        T.Check(me != null && me.Name == self.ProcessName && me.RamWorkingSetMb > 1, "processes: own process is found under its real name");
        // Поток занимает одно ядро, на загруженной машине — меньше. Сверху запас на турбочастоту и фоновую работу .NET
        // в этом же процессе: проверяется, что доля считается от всего процессора, а не от одного ядра.
        double core = 100.0 / Environment.ProcessorCount;
        T.Check(me != null && me.CpuPercent > core * 0.4 && me.CpuPercent < core * 3, $"processes: a busy thread is seen as about one core ({me?.CpuPercent:0.00}% of {core:0.00}%)");
        T.Check(s.All.All(p => p.Pid != 0) && s.All.Any(p => p.Pid == 4 && p.Name == "System"), "processes: the idle process is not a load, System is present");
        T.Check(s.All.Sum(p => p.CpuPercent) <= 100.5, "processes: the sum does not exceed 100%");
        T.Check(s.TopRam.Count > 0 && s.TopRam[0].RamWorkingSetMb == s.All.Max(p => p.RamWorkingSetMb), "processes: the RAM list starts with the largest process");
    }
}
