using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using PulseEye;
using PulseEye.Controls;
using PulseEye.Services;
using PulseEye.Services.Fans;

/// <summary>Исправления, ошибка в которых дорого стоит: кулер, права администратора, доступ по сети, чужие настройки.</summary>
internal static class SafetyTests
{
    public static void Run()
    {
        T.Run(Defaults);
        T.Run(Settings);
        T.Run(Legacy);
        T.Run(FanSupervisor);
        T.Run(ElevatedTask);
        T.Run(Updates);
        T.Run(Profiles);
        T.Run(Texts);
        T.Run(() => WebPanel().GetAwaiter().GetResult());
    }

    private static void Defaults()
    {
        var s = new AppSettings();
        s.Normalize();
        T.Check(!s.PingEnabled && !s.AlertsEnabled && !s.WebPanelEnabled && !s.WebPanelLanAccess && !s.GameProfilesEnabled, "defaults: network, alerts and profiles are opt-in");
        T.Check(WebPanelServer.IsValidToken(s.WebPanelToken) && s.WebPanelToken.Length == 6, "defaults: a six-digit PIN is generated");
        string pin = s.WebPanelToken;
        s.Normalize();
        T.Check(s.WebPanelToken == pin, "defaults: an existing PIN is kept");
        T.Check(AutoStartService.IsDisabledMark(new byte[] { 3, 0 }) && !AutoStartService.IsDisabledMark(new byte[] { 2, 0 })
            && !AutoStartService.IsDisabledMark(new byte[] { 6 }) && !AutoStartService.IsDisabledMark(null), "autostart: Task Manager mark is read correctly");
    }

    private static void Settings()
    {
        var parsed = SettingsService.Parse("""{"Language":"de","Scale":"broken","PollIntervalMs":500}""", out var dropped);
        T.Check(parsed.Language == "de" && parsed.PollIntervalMs == 500 && dropped.SequenceEqual(new[] { "Scale" }), "settings: one broken value does not lose the others");
        bool thrown = false;
        try { SettingsService.Parse("{ not json", out _); } catch (JsonException) { thrown = true; }
        T.Check(thrown, "settings: an unreadable file is reported, not silently replaced");

        var s = new AppSettings { Scale = double.NaN, Language = "de-AT", WebPanelPort = 1, WebPanelTheme = "\"><script>", FanMode = "hack", FanMaxTempC = 500, WebPanelToken = "1" };
        s.GameProfiles = new() { null!, new() { MatchProcess = "" }, new() { MatchProcess = "cs2", FanMode = "bogus" } };
        s.Normalize();
        T.Check(s.Scale == 1 && s.Language == "de" && s.WebPanelPort == 1024 && s.FanMode == "auto" && s.FanMaxTempC == 95, "settings: out-of-range values are corrected");
        T.Check(!s.WebPanelTheme.Contains('<') && s.WebPanelToken != "1", "settings: unsafe theme and weak PIN are replaced");
        T.Check(s.GameProfiles.Count == 1 && s.GameProfiles[0].FanMode == "", "settings: broken game profiles are dropped");

        // Автозапуск: без файла настроек «выключено» — лишь значение по умолчанию, а не выбор
        // пользователя. Иначе первый запуск (или запуск из Windows после удаления файла) сам
        // удалял запись автозапуска.
        T.Check(App.StartupAutoStart(saved: false, firstRun: true, loadProblem: false, osEnabled: true, install: false),
            "autostart: first run adopts the Windows entry instead of removing it");
        T.Check(!App.StartupAutoStart(false, firstRun: true, loadProblem: false, osEnabled: false, install: false)
            && !App.StartupAutoStart(false, firstRun: false, loadProblem: false, osEnabled: true, install: false)
            && App.StartupAutoStart(true, firstRun: false, loadProblem: false, osEnabled: false, install: false)
            && App.StartupAutoStart(false, firstRun: false, loadProblem: true, osEnabled: true, install: false)
            && App.StartupAutoStart(false, firstRun: false, loadProblem: false, osEnabled: true, install: false, launchedByWindows: true)
            && App.StartupAutoStart(true, firstRun: false, loadProblem: false, osEnabled: false, install: true),
            "autostart: an explicit choice, installer request, Windows launch and unreadable file keep their meaning");

        // Два каталога настроек (Roaming и портативный data рядом с exe): читаем самый свежий,
        // а сохраняем туда же, откуда прочитали, чтобы профили не расходились.
        string root = Path.Combine(Path.GetTempPath(), "pulseeye-settings-" + Guid.NewGuid().ToString("N"));
        try
        {
            string older = Path.Combine(root, "roaming"), newer = Path.Combine(root, "portable");
            Directory.CreateDirectory(older);
            Directory.CreateDirectory(newer);
            File.WriteAllText(Path.Combine(older, "settings.json"), """{"Language":"de","PollIntervalMs":250}""");
            File.WriteAllText(Path.Combine(newer, "settings.json"), """{"Language":"ja","PollIntervalMs":2000}""");
            File.SetLastWriteTimeUtc(Path.Combine(older, "settings.json"), new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(Path.Combine(newer, "settings.json"), new DateTime(2026, 1, 1, 11, 0, 0, DateTimeKind.Utc));
            var store = new SettingsService(new[] { older, newer });
            var loaded = store.Load();
            T.Check(loaded.Language == "ja" && loaded.PollIntervalMs == 2000 && store.LoadedFromPath == Path.Combine(newer, "settings.json"),
                "settings: the newest readable file wins");
            loaded.Language = "en";
            bool saved = store.Save(loaded);
            string newerText = File.ReadAllText(Path.Combine(newer, "settings.json"));
            string olderText = File.ReadAllText(Path.Combine(older, "settings.json"));
            T.Check(saved && store.LastSavePath == Path.Combine(newer, "settings.json") && newerText.Contains("\"en\"") && olderText.Contains("\"de\""),
                "settings: saving goes back to the profile that was loaded, not to the first candidate");
            var reloaded = new SettingsService(new[] { older, newer }).Load();
            T.Check(reloaded.Language == "en", "settings: the saved change is read back");
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }

        // Штамп сохранения важнее времени изменения файла: копирование, синхронизация и
        // переустановка меняют mtime, и старый профиль в Roaming мог «перебить» свежий
        // после перезагрузки Windows.
        string stampRoot = Path.Combine(Path.GetTempPath(), "pulseeye-settings-stamp-" + Guid.NewGuid().ToString("N"));
        try
        {
            string primary = Path.Combine(stampRoot, "roaming"), fallback = Path.Combine(stampRoot, "local");
            Directory.CreateDirectory(primary);
            Directory.CreateDirectory(fallback);
            File.WriteAllText(Path.Combine(primary, "settings.json"), """{"Language":"de","SavedAtUtc":"2026-01-01T10:00:00Z"}""");
            File.WriteAllText(Path.Combine(fallback, "settings.json"), """{"Language":"ja","SavedAtUtc":"2026-01-01T12:00:00Z"}""");
            File.SetLastWriteTimeUtc(Path.Combine(primary, "settings.json"), new DateTime(2026, 1, 1, 13, 0, 0, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(Path.Combine(fallback, "settings.json"), new DateTime(2026, 1, 1, 11, 0, 0, DateTimeKind.Utc));
            var store = new SettingsService(new[] { primary, fallback });
            var loaded = store.Load();
            T.Check(loaded.Language == "ja" && store.LoadedFromPath == Path.Combine(fallback, "settings.json"),
                "settings: the newer save stamp wins over a newer file time");

            // Профиль из запасного каталога закрепляется в основном, чтобы после перезагрузки
            // снова не выбрался старый файл, а сохранения шли в тот же каталог.
            bool adopted = store.TryUsePrimary(loaded);
            string primaryText = File.ReadAllText(Path.Combine(primary, "settings.json"));
            string fallbackText = File.ReadAllText(Path.Combine(fallback, "settings.json"));
            T.Check(adopted && primaryText.Contains("\"ja\"") && fallbackText.Contains("\"ja\""),
                "settings: the loaded fallback profile is copied to the primary folder");
            loaded.Language = "en";
            T.Check(store.Save(loaded) && store.LastSavePath == Path.Combine(primary, "settings.json")
                && File.ReadAllText(Path.Combine(primary, "settings.json")).Contains("\"en\"")
                && !File.ReadAllText(Path.Combine(fallback, "settings.json")).Contains("\"en\""),
                "settings: after consolidating, saves stay in the primary folder");
            var round = new SettingsService(new[] { primary, fallback }).Load();
            T.Check(round.Language == "en" && round.SavedAtUtc is { Kind: DateTimeKind.Utc },
                "settings: the save stamp is stored and read back");
        }
        finally { try { Directory.Delete(stampRoot, recursive: true); } catch { } }
    }

    private static void Legacy()
    {
        // Профиль прежнего имени приложения (SysPulse) читается только как запасной, если
        // профиля PulseEye ещё нет, и первым запуском переезжает в основной каталог.
        string root = Path.Combine(Path.GetTempPath(), "pulseeye-legacy-" + Guid.NewGuid().ToString("N"));
        try
        {
            string primary = Path.Combine(root, "PulseEye"), legacy = Path.Combine(root, "SysPulse");
            Directory.CreateDirectory(legacy);
            string legacySettings = Path.Combine(legacy, "settings.json");
            File.WriteAllText(legacySettings, """{"Language":"de","PollIntervalMs":250,"SavedAtUtc":"2026-06-01T10:00:00Z"}""");
            string legacySettingsBefore = File.ReadAllText(legacySettings);
            File.WriteAllText(Path.Combine(legacy, "session-reports.json"), """{"reports":[]}""");
            File.WriteAllText(Path.Combine(legacy, "power-plan.restore"), "balanced");

            var store = new SettingsService(new[] { primary }, new[] { legacy });
            var loaded = store.Load();
            T.Check(loaded.Language == "de" && loaded.PollIntervalMs == 250 && store.LoadedFromPath == legacySettings,
                "settings: legacy profile is read when no PulseEye profile exists");
            T.Check(store.TryUsePrimary(loaded) && File.Exists(Path.Combine(primary, "settings.json")),
                "settings: legacy profile is copied into the primary PulseEye folder");
            store.MigrateLegacyFiles();
            T.Check(File.Exists(Path.Combine(primary, "session-reports.json")) && File.Exists(Path.Combine(primary, "power-plan.restore")),
                "settings: legacy session reports and restore files are copied");
            T.Check(File.ReadAllText(legacySettings) == legacySettingsBefore,
                "settings: legacy profile stays untouched as a backup");
            loaded.Language = "en";
            T.Check(store.Save(loaded) && store.LastSavePath == Path.Combine(primary, "settings.json")
                && File.ReadAllText(legacySettings) == legacySettingsBefore,
                "settings: saves after migration go only to PulseEye, not back into the legacy folder");

            // Действующий профиль важнее старого, даже если файл старого выглядит новее.
            File.WriteAllText(Path.Combine(primary, "settings.json"), """{"Language":"ja","SavedAtUtc":"2026-01-01T00:00:00Z"}""");
            File.SetLastWriteTimeUtc(legacySettings, new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            var reloadedStore = new SettingsService(new[] { primary }, new[] { legacy });
            var reloaded = reloadedStore.Load();
            T.Check(reloaded.Language == "ja" && reloadedStore.LoadedFromPath == Path.Combine(primary, "settings.json"),
                "settings: an existing PulseEye profile always wins over a legacy one");
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }

        // Автозапуск прежнего имени убирается, а чужие значения в Run не трогаются.
        string id = Guid.NewGuid().ToString("N");
        string legacyName = "PulseEyeLegacyTest." + id, foreignName = "PulseEyeKeepTest." + id;
        string shortcut = Path.Combine(Path.GetTempPath(), foreignName + ".lnk");
        try
        {
            try
            {
                using var probe = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
            {
                // В ограниченной среде (например, песочница DSH) запись в Run запрещена; на CI и у
                // обычного пользователя проверка отрабатывает по-настоящему.
                T.Skip("autostart: legacy SysPulse Run entry is removed (registry is read-only in this environment)");
                return;
            }
            using (var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true))
            {
                run.SetValue(legacyName, "\"D:\\SysPulse\\SysPulse.exe\" --autostart", RegistryValueKind.String);
                run.SetValue(foreignName, "\"C:\\Other\\Other.exe\"", RegistryValueKind.String);
            }
            File.WriteAllText(shortcut, "stub");
            AutoStartService.RemoveLegacyEntry(legacyName, shortcut);
            bool legacyGone, foreignKept;
            using (var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: false))
            {
                legacyGone = run?.GetValue(legacyName) == null;
                foreignKept = run?.GetValue(foreignName) != null;
            }
            T.Check(legacyGone && foreignKept && !File.Exists(shortcut),
                "autostart: legacy SysPulse Run entry and startup shortcut are removed, a foreign value is kept");
        }
        finally
        {
            try
            {
                using var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
                run?.DeleteValue(legacyName, false);
                run?.DeleteValue(foreignName, false);
            }
            catch { }
            try { if (File.Exists(shortcut)) File.Delete(shortcut); } catch { }
        }
    }

    private sealed class FakeFan : IGpuFanDevice
    {
        public readonly List<string> Calls = new();
        public bool Admin = true, AutoFails;
        public bool? FirmwareOwns;
        public bool? IsFanAuto() => FirmwareOwns;
        private FanCommandResult Reply(string call, bool fail = false)
        {
            Calls.Add(call);
            return !Admin ? new FanCommandResult(false, "нет данных", null) { ErrorCode = NvmlSensor.NoPermission }
                : new FanCommandResult(!fail, fail ? "нет данных" : LocText.Empty, null);
        }
        public FanCommandResult SetFanManual(int percent) => Reply("fan " + percent);
        public FanCommandResult SetFanAuto() => Reply("auto", AutoFails);
        public FanCommandResult SetPowerLimitWatts(double watts) => Reply("watts " + watts);
        public FanCommandResult ResetPowerLimitDefault() => Reply("watts default");
        public void Dispose() { }
    }

    private static void FanSupervisor()
    {
        var now = new DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);
        var cool = new GpuFanInputs(true, 50, 60, 55);

        // Напрямую через NVML
        var fan = new FakeFan();
        var sv = new GpuFanSupervisor(fan, () => false, _ => default, () => now);
        T.Check(sv.SetPolicy(new GpuFanPolicy("manual", 40), cool).Ok && fan.Calls[^1] == "fan 40" && sv.Mode == "manual", "fan: manual mode is applied");
        sv.Step(cool with { GpuTempC = 81 });
        T.Check(fan.Calls[^1] == "auto" && sv.Mode == "auto", "fan: overheating returns control to the firmware");
        sv.SetPolicy(new GpuFanPolicy("max"), cool);
        sv.Step(cool with { NvmlOk = false });
        T.Check(sv.Mode == "auto" && fan.Calls[^1] == "auto", "fan: a lost GPU sensor returns control to the firmware");

        // Возврат, который не удался, повторяется
        sv.SetPolicy(new GpuFanPolicy("manual", 60), cool);
        fan.AutoFails = true;
        sv.Step(cool with { GpuTempC = 90 });
        int before = fan.Calls.Count(c => c == "auto");
        now = now.AddSeconds(5); sv.Step(cool);
        now = now.AddSeconds(5); fan.AutoFails = false; sv.Step(cool);
        int after = fan.Calls.Count(c => c == "auto");
        now = now.AddSeconds(5); sv.Step(cool);
        T.Check(after == before + 2 && fan.Calls.Count(c => c == "auto") == after, "fan: a failed return to the firmware is retried until it succeeds");
        sv.SetPolicy(new GpuFanPolicy("manual", 45), cool);
        sv.Close();
        T.Check(fan.Calls[^1] == "auto" && !sv.SetPolicy(new GpuFanPolicy("max"), cool).Ok, "fan: closing the app returns the fan and refuses new commands");

        // Через помощника: признак жизни, отключение и возврат режима
        bool connected = true;
        var sent = new List<string>();
        bool owned = true, overheat = false;
        fan = new FakeFan { Admin = false };
        sv = new GpuFanSupervisor(fan, () => connected, r =>
        {
            sent.Add(r.Cmd + (r.Percent is double p ? " " + p : ""));
            return new GpuHelperReply(true, new FanCommandResponse { Ok = true, Cmd = r.Cmd, GpuFanOwned = owned, Overheat = overheat }, LocText.Empty);
        }, () => now);
        T.Check(sv.SetPolicy(new GpuFanPolicy("manual", 55), cool).Ok && sent[^1] == "gpu_fan 55", "fan: without admin rights the helper applies the mode");
        now = now.AddSeconds(1); sv.Step(cool);
        int quiet = sent.Count;
        now = now.AddSeconds(4); sv.Step(cool);
        T.Check(quiet == 1 && sent[^1] == "heartbeat", "fan: heartbeat is sent every few seconds, not on every sample");
        connected = false; now = now.AddSeconds(4); sv.Step(cool);
        connected = true; now = now.AddSeconds(4); sv.Step(cool);
        T.Check(sent[^1] == "gpu_fan 55" && sv.Mode == "manual", "fan: the chosen mode comes back after the helper reconnects");
        owned = false; overheat = true; now = now.AddSeconds(4); sv.Step(cool);
        T.Check(sv.Mode == "auto", "fan: overheating found by the helper keeps the firmware in control");

        // Помощника завершили принудительно: кулер остался на ручных оборотах, и «Авто» не должно выглядеть выполненным
        owned = true; overheat = false; connected = true;
        sv.SetPolicy(new GpuFanPolicy("quiet"), cool);
        connected = false; now = now.AddSeconds(4); sv.Step(cool);
        fan.FirmwareOwns = false;
        T.Check(!sv.SetPolicy(GpuFanPolicy.Auto, cool).Ok, "fan: Auto is not reported as done while a killed helper has left the fan manual");
        connected = true; now = now.AddSeconds(4); sv.Step(cool);
        T.Check(sent[^1] == "gpu_fan" && sv.Status.Key == "Авто: управление возвращено прошивке", "fan: the return is finished as soon as the helper is back");
        sv.SetPolicy(new GpuFanPolicy("quiet"), cool);
        connected = false; now = now.AddSeconds(4); sv.Step(cool);
        fan.FirmwareOwns = true;
        T.Check(sv.SetPolicy(GpuFanPolicy.Auto, cool).Ok, "fan: Auto is confirmed without the helper when the card says the firmware is in control");

        // Лимит мощности из профиля игры ждёт помощника, а выбранный вручную — нет
        var card = new GpuReading { PowerDefaultW = 200, PowerLimitW = 200, PowerMinW = 100, PowerMaxW = 220 };
        int limits() => sent.Count(c => c == "gpu_power_limit");
        sv.SetPowerLimitPercent(80, card, waitForHelper: true);
        connected = true; now = now.AddSeconds(4); sv.Step(cool);
        T.Check(limits() == 1, "power: a game profile limit is applied once the helper connects");
        now = now.AddSeconds(4); sv.Step(cool);
        connected = false; sv.SetPowerLimitPercent(70, card);
        connected = true; now = now.AddSeconds(4); sv.Step(cool);
        T.Check(limits() == 1, "power: it is not repeated, and a manual limit without the helper is not applied later");

        // Кривая по выбранному датчику
        fan = new FakeFan();
        sv = new GpuFanSupervisor(fan, () => false, _ => default, () => now);
        var curve = new[] { new FanCurvePointDto { TempC = 40, Percent = 30 }, new FanCurvePointDto { TempC = 80, Percent = 70 } };
        sv.SetPolicy(new GpuFanPolicy("custom", Curve: curve, TempSource: "cpu", MaxTempC: 90), new GpuFanInputs(true, 40, null, 60));
        T.Check(fan.Calls[^1] == "fan 50", $"fan: the curve follows the chosen CPU sensor ({fan.Calls[^1]})");
        sv.Step(new GpuFanInputs(true, 40, null, 61));
        int calls = fan.Calls.Count;
        sv.Step(new GpuFanInputs(true, 40, null, 70));
        T.Check(calls == 1 && fan.Calls[^1] == "fan 60", "fan: hysteresis ignores small changes and follows large ones");
    }

    private static void ElevatedTask()
    {
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string good = Path.Combine(pf, "PulseEye", "PulseEye.exe");
        T.Check(ScheduledTaskHelper.IsPathProtectedForElevatedTask(good), "task: Program Files is allowed");
        T.Check(new[] { @"C:\Users\me\PulseEye.exe", pf + @" Fake\PulseEye.exe", Path.Combine(pf, "..", "Temp", "PulseEye.exe"), "", null }
            .All(p => !ScheduledTaskHelper.IsPathProtectedForElevatedTask(p)), "task: user folders, look-alike names and '..' are refused");
        string xml = ScheduledTaskHelper.BuildTaskXml(good, "S-1-5-21-1");
        T.Check(ScheduledTaskHelper.ParseAndVerifyTaskXml(xml, good), "task: our own task passes the check");
        T.Check(xml.Contains("PT0S") && xml.Contains("<StopIfGoingOnBatteries>false"), "task: the helper is not stopped by time or battery");
        T.Check(!ScheduledTaskHelper.ParseAndVerifyTaskXml(xml.Replace("--helper", "--other"), good)
            && !ScheduledTaskHelper.ParseAndVerifyTaskXml(xml.Replace(good, @"C:\Temp\evil.exe"), good)
            && !ScheduledTaskHelper.ParseAndVerifyTaskXml(xml.Replace("</Exec>", "</Exec><Exec><Command>cmd.exe</Command></Exec>"), good)
            && !ScheduledTaskHelper.ParseAndVerifyTaskXml("<broken", good), "task: changed target, arguments or extra action are refused");
    }

    private static void Updates()
    {
        T.Check(UpdateService.IsTrustedDownloadUrl("https://github.com/Volmemarus362/PulseEye/releases/download/v3.0.0/PulseEye-Setup-3.0.0.exe")
            && UpdateService.IsTrustedDownloadUrl("https://objects.githubusercontent.com/x"), "update: our releases are trusted");
        T.Check(new[] { "http://github.com/Volmemarus362/PulseEye/x", "https://github.com/other/PulseEye/x", "https://github.com.evil.test/Volmemarus362/PulseEye/x",
            "https://evil.test/github.com", "https://objects.githubusercontent.com.evil.test/x", "file:///c:/x.exe", "", null }.All(u => !UpdateService.IsTrustedDownloadUrl(u)), "update: other addresses are refused");
    }

    private sealed class NoPowerPlans : IPowerPlanSwitcher
    {
        public Guid? GetActiveScheme() => null;
        public bool SetActiveScheme(Guid scheme) => false;
    }

    private static void Profiles()
    {
        var none = Array.Empty<GameProfileConfig>();
        GameProfileConfig P(string process, string fan = "game") { var p = new GameProfileConfig { MatchProcess = process, FanMode = fan }; p.Normalize(); return p; }
        T.Check(GameProfilesEditor.Validate(P("cs2"), none).IsEmpty, "profiles: a complete profile is accepted");
        T.Check(!GameProfilesEditor.Validate(P(""), none).IsEmpty && !GameProfilesEditor.Validate(P("cs2", ""), none).IsEmpty
            && !GameProfilesEditor.Validate(P("a|b"), none).IsEmpty, "profiles: no process, no action or a bad name is refused");
        T.Check(!GameProfilesEditor.Validate(P("CS2"), new[] { P("cs2") }).IsEmpty, "profiles: a duplicate process is refused");
        var cfg = new AppSettings { GameProfilesEnabled = true, GameProfiles = new() { P("cs2"), P("witcher3") } };
        cfg.GameProfiles[1].Enabled = false;
        T.Check(GameProfileService.MatchProfile("cs2", cfg) == cfg.GameProfiles[0] && GameProfileService.MatchProfile("witcher3", cfg) != cfg.GameProfiles[1], "profiles: matched by process, switched-off ones are ignored");

        // Лимит мощности GPU после игры, после сбоя и после перезагрузки
        string dir = Path.Combine(Path.GetTempPath(), "PulseEye-limit-" + Guid.NewGuid().ToString("N"));
        try
        {
            var now = new DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);
            var limited = new GameProfileConfig { MatchProcess = "cs2", GpuPowerLimitPercent = 70 };
            cfg = new AppSettings { GameProfilesEnabled = true, GameProfiles = new() { limited } };
            GameProfileService New() => new(new NoPowerPlans(), TimeSpan.FromSeconds(5), () => now, journal: new PowerPlanJournal(dir));
            SensorSnapshot Card(double watts, string game = "") => new() { FpsOk = game.Length > 0, Fps = 100, FpsLabel = game, GpuPowerDefaultW = 200, GpuPowerLimitW = watts };
            var gp = New();
            T.Check(gp.Evaluate(Card(180, "cs2"), cfg)?.SetGpuPowerLimitPercent == 70, "power: the profile limit is applied in the game");
            now = now.AddSeconds(10);
            T.Check(gp.Evaluate(Card(140), cfg)?.SetGpuPowerLimitPercent == 90, "power: the previous limit is returned after the game");
            gp.Evaluate(Card(140, "cs2"), cfg);
            now = now.AddSeconds(10);
            T.Check(gp.Evaluate(Card(140), cfg)?.SetGpuPowerLimitPercent == 90, "power: a return that has not reached the card is not mistaken for the user's limit");
            gp = New();
            T.Check(gp.Evaluate(Card(140), cfg)?.SetGpuPowerLimitPercent == 90 && gp.Evaluate(Card(180), cfg) == null, "power: the limit is returned after a crash");
            T.Check(new PowerPlanJournal(dir).GpuPowerLimit == null, "power: once the card confirms the limit, it is forgotten");
            gp.Evaluate(Card(180, "cs2"), cfg);
            T.Check(New().Evaluate(Card(200), cfg) == null && new PowerPlanJournal(dir).GpuPowerLimit == null, "power: after a reboot the card's own limit is left alone");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
    }

    private static void Texts()
    {
        var text = new LocText("Лимит мощности: {0} Вт ({1}%)", 200, 90);
        var back = JsonSerializer.Deserialize<LocText>(JsonSerializer.Serialize(text));
        T.Check(back.Key == text.Key && back.ToString() == text.ToString(), "text: a message survives the helper pipe and is translated by the reader");
        try
        {
            Loc.SetLanguage("en"); string en = back.ToString();
            Loc.SetLanguage("de"); string de = back.ToString();
            T.Check(en != de && en.Contains("200") && de.Contains("200") && !LocalizationCoverage.HasCyrillic(en), $"text: one message, two languages ({en} / {de})");
        }
        finally { Loc.SetLanguage("ru"); }
    }

    private static async Task WebPanel()
    {
        var now = new DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);
        const int port = 19846;
        string url = $"http://127.0.0.1:{port}";
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        async Task<HttpStatusCode> Get(string path, string? host = null, string? token = null)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url + path);
            if (host != null) req.Headers.Host = host;
            if (token != null) req.Headers.Add("X-PulseEye-Token", token);
            using var res = await http.SendAsync(req);
            return res.StatusCode;
        }

        T.Check(new[] { "'><script>alert(1)</script>", "x\" onload=\"y", null }.All(t => WebPanelServer.SanitizeTheme(t) == "horizon"), "web: unknown themes fall back to a safe one");

        // Только этот компьютер: PIN не нужен, чужой Host (DNS rebinding) отклоняется
        using (var local = new WebPanelServer(() => now))
        {
            T.Check(local.Start(port, lanAccess: false, "horizon", "123456"), "web: local server starts");
            T.Check(await Get("/api/snapshot") == HttpStatusCode.OK, "web: this computer needs no PIN");
            T.Check(await Get("/api/snapshot", host: "evil.test") == HttpStatusCode.Forbidden, "web: a foreign Host header is refused");
            string page = await http.GetStringAsync(url + "/?theme=%22%3E%3Cscript%3Ealert(1)%3C/script%3E");
            T.Check(!page.Contains("alert(1)"), "web: theme parameter cannot inject a script");

            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws"), CancellationToken.None);
            var buffer = new byte[65536];
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var first = await ws.ReceiveAsync(buffer, limit.Token);
            T.Check(first.MessageType == WebSocketMessageType.Text, "web: the first snapshot arrives right after connecting");
            local.PublishSnapshot(new SensorSnapshot { GpuOk = true, GpuName = "<img src=x>", GpuLoad = 71 });
            var live = await ws.ReceiveAsync(buffer, limit.Token);
            using (var json = JsonDocument.Parse(Encoding.UTF8.GetString(buffer, 0, live.Count)))
                T.Check(json.RootElement.GetProperty("gpu").GetProperty("load").GetDouble() == 71, "web: live data is pushed over WebSocket");
            using var foreign = new ClientWebSocket();
            foreign.Options.SetRequestHeader("Origin", "http://evil.test");
            bool refused = false;
            try { await foreign.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws"), limit.Token); } catch (WebSocketException) { refused = true; }
            T.Check(refused, "web: a page from another site cannot open the WebSocket");
        }

        // Доступ по сети: без PIN ничего не отдаётся, подбор блокируется
        using (var lan = new WebPanelServer(() => now))
        {
            T.Check(lan.Start(port, lanAccess: true, "horizon", "123456"), "web: LAN server starts");
            T.Check(await Get("/api/snapshot") == HttpStatusCode.Unauthorized && await Get("/") == HttpStatusCode.Unauthorized
                && await Get("/obs") == HttpStatusCode.Unauthorized, "web: LAN access requires the PIN on every page");
            T.Check(await Get("/api/snapshot?token=123456") == HttpStatusCode.OK && await Get("/api/snapshot", token: "123456") == HttpStatusCode.OK, "web: PIN works in the address and in the header");
            T.Check(lan.PhoneAccessUrl.Contains("token=123456") && lan.ObsUrl.Contains("token=123456"), "web: phone and OBS links already contain the PIN");
            for (int i = 0; i < 10; i++) await Get("/api/snapshot?token=" + (200000 + i));
            T.Check(await Get("/api/snapshot?token=123456") == HttpStatusCode.TooManyRequests, "web: ten wrong PINs lock the address out");
            now = now.AddMinutes(6);
            T.Check(await Get("/api/snapshot?token=123456") == HttpStatusCode.OK, "web: the lockout ends after 5 minutes");
            for (int i = 0; i < 15; i++) await Get("/api/snapshot?token=654321");
            T.Check(await Get("/api/snapshot?token=123456") == HttpStatusCode.OK, "web: an old tab repeating the previous PIN does not lock the address out");
        }
    }
}
