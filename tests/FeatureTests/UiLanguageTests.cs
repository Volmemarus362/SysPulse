using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using PulseEye;
using PulseEye.Services;

/// <summary>
/// Собирает настоящий Центр управления (без показа на экране), переключает язык на лету и читает весь текст
/// всех девяти вкладок. Ловит то, чего не видно в исходниках: склейки, данные служб и вкладку, забытую при смене языка.
/// </summary>
internal static class UiLanguageTests
{
    private const int Tabs = 9;

    public static void Run()
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { Check(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromMinutes(2))) { T.Check(false, "ui: control center did not finish in 2 minutes"); return; }
        if (error != null) T.Check(false, "ui: " + error);
    }

    private static void Check()
    {
        string data = Directory.CreateTempSubdirectory("pulseeye-ui-").FullName;
        try
        {
            var cfg = new AppSettings { AlertsEnabled = true, WebPanelEnabled = true, WebPanelLanAccess = true, GameProfilesEnabled = true, PingEnabled = true };
            cfg.GameProfiles = new() { new() { MatchProcess = "cs2", FanMode = "game", WindowsPowerPlan = "high_performance", GpuPowerLimitPercent = 100, SwitchToCompact = true, ClickThrough = true } };
            cfg.Normalize();
            Loc.SetLanguage("ru");
            using var monitor = new MonitorService();
            var snapshot = Snapshot();
            typeof(MonitorService).GetProperty(nameof(MonitorService.Latest))!.SetValue(monitor, snapshot);
            var sessions = Sessions(data, snapshot);
            var alerts = new AlertService();
            alerts.Evaluate(snapshot, cfg);
            using var web = new WebPanelServer();
            var window = new ControlCenterWindow(monitor, new HistoryJournal(), sessions, cfg, () => Loc.SetLanguage(cfg.Language), () => { },
                null, null, alerts, web, new GameProfileService()) { Width = 1120, Height = 1400 };
            var select = typeof(ControlCenterWindow).GetMethod("SelectPage", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var root = (FrameworkElement)window.Content;

            string Read(int tab)
            {
                select.Invoke(window, new object[] { tab });
                Pump();
                root.Measure(new Size(1120, 1400));
                root.Arrange(new Rect(0, 0, 1120, 1400));
                root.UpdateLayout();
                Pump();
                return string.Join("\n", Texts(root).Append(window.Title).Distinct());
            }

            var russian = Enumerable.Range(0, Tabs).Select(Read).ToArray();
            T.Check(russian.All(t => t.Length > 200), "ui: all 9 tabs are built and have text");

            foreach (var lang in Loc.Languages.Where(l => l.Id != "ru"))
            {
                cfg.Language = lang.Id;
                Loc.SetLanguage(lang.Id);
                Pump();
                var left = new List<string>();
                for (int tab = 0; tab < Tabs; tab++)
                    // «Русский» в списке языков остаётся русским на любом языке.
                    left.AddRange(Read(tab).Split('\n').Where(l => LocalizationCoverage.HasCyrillic(l.Replace("Русский", ""))).Select(l => $"{tab + 1}: {l}"));
                T.Check(left.Count == 0, $"ui {lang.Id}: no Russian text on any of the 9 tabs" + (left.Count == 0 ? "" : $" — {left.Count}\n     " + string.Join("\n     ", left.Take(25))));

                string report = ControlCenterWindow.BuildReportsMarkdown(sessions.GetReports(), DateTime.Now);
                T.Check(!LocalizationCoverage.HasCyrillic(report), $"ui {lang.Id}: exported report has no Russian text");
            }

            // Возврат на исходный язык проходит тем же путём, что и любое переключение.
            cfg.Language = "ru";
            Loc.SetLanguage("ru");
            Pump();
            T.Check(Read(0).Contains(Loc.T("Обзор системы")), "ui: switching back to Russian redraws the window");
            window.Close();
        }
        finally
        {
            Loc.SetLanguage("ru");
            try { Directory.Delete(data, true); } catch { }
            Dispatcher.CurrentDispatcher.InvokeShutdown();
        }
    }

    private static SensorSnapshot Snapshot() => new()
    {
        Time = DateTime.Now, CpuLoad = 37.4, CpuTempC = 61, RamLoadPercent = 54, RamUsedGb = 17.3, RamTotalGb = 32,
        GpuOk = true, GpuName = "GeForce RTX 4070", GpuVendor = "NVIDIA", GpuLoad = 96, GpuTemp = 88, GpuTempSensorAvailable = true, GpuHotspotC = 97,
        GpuMemUsedMb = 9321, GpuMemTotalMb = 12282, GpuPowerW = 214, GpuPowerLimitW = 220, GpuPowerMaxW = 242, GpuFanCount = 2, GpuFanPercent = 58, GpuFanRpm = 1740,
        GpuDriverVersion = "572.83", GpuClockGraphicsMhz = 2610, GpuClockMaxGraphicsMhz = 3105, GpuClockMemMhz = 10501, GpuClockMaxMemMhz = 10501,
        FpsOk = true, Fps = 143, FpsLabel = "cs2", FrametimeMs = 7, Low1Fps = 98, GpuBusyMs = 6.4, BottleneckLabel = "GPU",
        NetOk = true, NetDownMbps = 84.2, NetUpMbps = 6.1, PingOk = true, PingMs = 14, JitterMs = 1.4, ProcessGpuAvailable = true,
        TopProcesses = new[] { new ProcessUsage { Pid = 1, Name = "cs2", DisplayName = "Counter-Strike 2", CpuPercent = 31.2, RamWorkingSetMb = 5120 } },
        TopProcessesGpu = new[] { new ProcessUsage { Pid = 1, Name = "cs2", DisplayName = "Counter-Strike 2", GpuPercent = 95, VramMb = 6120 } },
        WirelessBatteries = new[]
        {
            new WirelessBatteryInfo { DeviceId = "1", Name = "G Pro X Superlight 2", Percent = 72, Transport = "Logitech HID++" },
            new WirelessBatteryInfo { DeviceId = "2", Name = "BlackShark V2 Pro Headset", Percent = 11, Transport = "Razer HID" },
        },
    };

    private static SessionAnalyzer Sessions(string data, SensorSnapshot snapshot)
    {
        var sessions = new SessionAnalyzer(10, TimeSpan.FromSeconds(3), data);
        for (int game = 0; game < 2; game++)
        {
            var start = DateTime.UtcNow.AddHours(-3 + game);
            for (int i = 0; i < 40; i++)
            {
                var at = start.AddSeconds(i);
                sessions.AddFpsSnapshot(at, i % 9 == 5 ? 45 : 120 + 15 * game, game == 0 ? "Cyberpunk2077" : "cs2");
                snapshot.Time = at.ToLocalTime();
                sessions.AddSnapshot(snapshot);
            }
            sessions.EndSession();
        }
        snapshot.Time = DateTime.Now;
        return sessions;
    }

    /// <summary>Весь видимый текст: надписи, кнопки, поля, списки и всплывающие подсказки.</summary>
    private static IEnumerable<string> Texts(DependencyObject node)
    {
        if (node is UIElement { Visibility: not Visibility.Visible }) yield break;
        if (node is FrameworkElement { ToolTip: string tip }) yield return tip;
        switch (node)
        {
            case TextBlock block: yield return new TextRange(block.ContentStart, block.ContentEnd).Text; break;
            case TextBox box: yield return box.Text; break;
            case ContentControl { Content: string content }: yield return content; break;
        }
        if (node is ItemsControl items)
            foreach (object item in items.Items)
                if (item is ContentControl { Content: string s }) yield return s;
                else if (item is string s2) yield return s2;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            foreach (string s in Texts(VisualTreeHelper.GetChild(node, i))) yield return s;
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }
}
