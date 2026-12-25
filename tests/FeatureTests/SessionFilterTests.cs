using System.IO;
using PulseEye.Services;

/// <summary>Проверки строгого допуска игровых сессий: VPN, панели и браузеры не пишутся как игры.</summary>
internal static class SessionFilterTests
{
    public static void Run()
    {
        T.Run(RecognizedGames);
        T.Run(NonGamesRejected);
        T.Run(PathRules);
        T.Run(SessionIgnoring);
    }

    private static void RecognizedGames()
    {
        foreach (var app in new[] { "Cyberpunk2077.exe", "cs2", "dota2.exe", "deadlock", "EldenRing.exe", "GTA5.exe", "Cyberpunk2077.exe: 4321" })
            T.Check(GameSessionDetector.IsRecognizedGameReport(app), $"session filter: {app} is a game");
    }

    private static void NonGamesRejected()
    {
        foreach (var app in new[]
        {
            "", "   ", "AmneziaVPN", "AmneziaVPN.exe", "amneziavpn.exe: 123", "amneziawg-go", "WireGuard", "OpenVPN",
            "argus", "Argus.exe", "ArgusMonitor", "HWiNFO64.exe", "chrome.exe", "msedge", "Discord.exe", "Telegram.exe",
            "steam", "explorer.exe", "WindowsTerminal.exe", "unknowntool.exe", "RemoteDesktopClient.exe",
        })
            T.Check(!GameSessionDetector.IsRecognizedGameReport(app), $"session filter: '{app}' is not a game");

        T.Check(!GameSessionDetector.IsRecognizedGameReport(null), "session filter: null is not a game");
    }

    private static void PathRules()
    {
        T.Check(GameSessionDetector.IsLikelyGameName("SomeIndieGame", @"D:\Games\SomeIndieGame\SomeIndieGame.exe"),
            "session filter: any exe under a Games folder is a game");
        T.Check(GameSessionDetector.IsLikelyGameName("SomeIndieGame", @"D:\SteamLibrary\steamapps\common\SomeIndieGame\SomeIndieGame.exe"),
            "session filter: Steam library exe is a game");
        T.Check(GameSessionDetector.IsLikelyGameName("SomeGame-Win64-Shipping.exe", null),
            "session filter: Unreal shipping build is a game");
        T.Check(!GameSessionDetector.IsLikelyGameName("SomeTool", @"C:\Program Files\SomeTool\SomeTool.exe"),
            "session filter: arbitrary Program Files exe is not a game");
        T.Check(!GameSessionDetector.IsLikelyGameName("SomeTool", @"C:\Windows\System32\SomeTool.exe"),
            "session filter: system exe is not a game");
        T.Check(!GameSessionDetector.IsLikelyGameName("AmneziaVPN", @"D:\Games\AmneziaVPN\AmneziaVPN.exe"),
            "session filter: a VPN in a Games folder stays a VPN");
        T.Check(!GameSessionDetector.IsLikelyGameName("unknown", null),
            "session filter: unknown exe without path is not a game");
    }

    /// <summary>Отключение отслеживания: отчёты выбранных приложений исчезают и из памяти, и с диска.</summary>
    private static void SessionIgnoring()
    {
        string dir = Path.Combine(Path.GetTempPath(), "pulseeye-ignore-" + Guid.NewGuid().ToString("N"));
        try
        {
            var start = new DateTime(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc);
            var sessions = new SessionAnalyzer(10, TimeSpan.FromSeconds(3), dir);
            for (int game = 0; game < 2; game++)
            {
                var s = start.AddHours(game * 2);
                for (int i = 0; i < 40; i++) sessions.AddFpsSnapshot(s.AddSeconds(i), 120, game == 0 ? "Cyberpunk2077" : "cs2");
                sessions.EndSession();
            }
            T.Check(sessions.GetReports().Count == 2, "session ignore: two games are recorded before ignoring");
            T.Check(!sessions.IsIgnoring("Cyberpunk2077"), "session ignore: nothing is ignored at first");

            T.Check(sessions.SetIgnoredApps(new[] { "  cyberpunk2077  " }), "session ignore: a new ignored app changes the list");
            T.Check(!sessions.SetIgnoredApps(new[] { "CYBERPUNK2077" }), "session ignore: the same normalized list is not reported as a change");
            T.Check(sessions.IsIgnoring("Cyberpunk2077"), "session ignore: the app is ignored");
            T.Check(sessions.GetReports().Count == 1 && sessions.GetReports()[0].AppName == "cs2",
                "session ignore: the ignored game's report is removed from memory");
            sessions.ClearReports();

            var active = new SessionAnalyzer(10, TimeSpan.FromSeconds(3), dir);
            active.SetIgnoredApps(new[] { "cs2" });
            for (int i = 0; i < 40; i++) active.AddFpsSnapshot(start.AddSeconds(i), 120, "cs2");
            T.Check(!active.HasActiveSession, "session ignore: an ignored game does not start a session");
            for (int i = 0; i < 40; i++) active.AddFrame(6.9, start.AddSeconds(100 + i), "cs2");
            T.Check(!active.HasActiveSession, "session ignore: frames of an ignored game do not start a session");

            active.SetIgnoredApps(Array.Empty<string>());
            for (int i = 0; i < 40; i++) active.AddFrame(6.9, start.AddSeconds(200 + i), "cs2");
            T.Check(active.HasActiveSession, "session ignore: tracking resumes after the app is enabled again");
            active.SetIgnoredApps(new[] { "cs2" });
            T.Check(!active.HasActiveSession, "session ignore: switching an app off ends its active session");

            // Отчёт, записанный на диск, не возвращается после перезапуска с тем же списком игнорируемых.
            var persisted = new SessionAnalyzer(10, TimeSpan.FromSeconds(3), dir);
            for (int i = 0; i < 40; i++) persisted.AddFpsSnapshot(start.AddSeconds(400 + i), 120, "Cyberpunk2077");
            var saved = persisted.GetReports();
            T.Check(saved.Count == 1 && saved[0].AppName == "Cyberpunk2077", "session ignore: the report is on disk before ignoring");
            var reloaded = new SessionAnalyzer(10, TimeSpan.FromSeconds(3), dir);
            reloaded.SetIgnoredApps(new[] { "Cyberpunk2077" });
            T.Check(reloaded.GetReports().Count == 0, "session ignore: an ignored report is not loaded from disk");
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
