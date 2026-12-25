using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace PulseEye.Services;

/// <summary>
/// Строгий допуск к записи игровых сессий. В отличие от старого «чёрного списка»,
/// VPN, панели управления и неизвестные фоновые приложения по умолчанию не считаются игрой.
/// Игра подтверждается именем известного исполняемого файла, каталогом игрового магазина
/// или полноэкранным окном активного процесса.
/// </summary>
public static class GameSessionDetector
{
    private static readonly ConcurrentDictionary<string, bool> Cache = new(StringComparer.OrdinalIgnoreCase);

    // Только исполняемые файлы самих игр, не лаунчеры и не античиты.
    private static readonly HashSet<string> KnownGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "deadlock", "cyberpunk2077", "cs2", "dota2", "gta5", "gta5_enhanced", "gtav", "rdr2", "witcher3", "bf1", "bfv", "bf2042", "battlefield1", "battlefield4", "battlefieldv", "battlefrontii", "starwarsbattlefrontii", "titanfall2",
        "valorant", "valorant-win64-shipping", "fortniteclient-win64-shipping", "farlight84", "destiny2", "overwatch", "overwatch2", "modernwarfare", "modernwarfare2", "modernwarfare3", "mw2", "mw3", "cod", "cod22-cod", "cod23-cod", "sp-cod", "blackops6", "blackops7", "warzone", "warzone2", "caldera", "blackops3", "blackops4", "bo3", "bo4",
        "escapefromtarkov", "tarkov", "eft", "r5apex", "r5apex_dx12", "apex_dx12", "apexlegends", "rustclient", "rustclient_dx12", "rust", "tslgame", "tslgame_win64_shipping", "pubg", "pubg-win64-shipping", "pubg_dx11", "hlsteam", "borderlands3", "borderlands4", "titanfall", "thefinals", "thefinals-win64-shipping", "marvel-win64-shipping", "marvels", "smite", "smite2", "win64", "warframe.x64", "warframe", "helldivers2", "helldivers2-win64-shipping", "hd2", "spacemarine2", "deeprockgalactic", "deeprockgalactic-win64-shipping",
        "hearthstone", "wow", "wow-64", "wowclassic", "diablo iv", "diablo iii", "diablo immortal", "d3", "d4", "starcraft ii", "starcraft", "hots", "heroesofthestorm", "battlenet game", "hs-battle", "wowb", "wowclassicb",
        "league of legends", "dota 2", "dota2", "valorant-win64-shipping", "leagueclient", "wildrift", "2xko", "tft", "teamfight tactics",
        "eldenring", "armoredcore6", "sekiro", "darksoulsiii", "dark souls iii", "darksoulsii", "darksoulsremastered", "monsterhunterwilds", "monsterhunterrise", "monsterhunterworld", "mhwilds", "mhrise", "mhw", "rise", "nioh2", "liesofp", "stellarblade", "blackmythwukong", "b1-win64-shipping", "hogwartslegacy", "hogwartslegacy-win64-shipping", "baldurs gate 3", "bg3", "bg3_dx11", "bg3_dx12", "divinity original sin 2", "dos2", "pathofexile", "pathofexile_x64", "pathofexile2", "pathofexile_x64steam", "pathofexile2_x64",
        "minecraft", "minecraft.windows", "minecraftlauncher", "javaw", "robloxplayerbeta", "robloxplayer", "robloxstudio", "terraria", "terraria.bgo", "tmodloader", "stardew valley", "hollow_knight", "hollow knight", "hollowknight", "hades", "hades2", "hadesii", "deadcells", "vampire survivors", "brotato", "slaythespire", "slaythespire2", "balatro", "cuphead", "celeste", "factorio", "satisfactory", "satisfactory-win64-shipping", "rimworld", "oxygennotincluded", "dst", "dontstarve_steam", "dontstarve_steam32to64", "riskofrain2", "enter the gungeon", "binding of isaac rebirth", "isaac-ng", "noita", "undermine", "40k", "sons of the forest", "sonsoftheforest", "greenhell", "thelongdark", "subnautica", "subnautica2", "valheim", "valheim-win64-shipping", "7daystodie", "projectzomboid", "dayz", "dayz_x64", "scum", "theisle", "ark", "arkshooter", "shootergameserver", "conanexiles", "rustclient", "icarus", "palworld-win64-shipping", "palworld", "palworld-win64-shippingsteam", "enshrouded", "once human", "oncehuman", "oncehuman-win64-shipping", "nw-win64-shipping", "lethalcompany", "phasmophobia", "phasmophobia_steam", "among us", "amongus", "devour", "dont starve together", "backrooms", "lostark", "archeage", "throneandliberty", "throne and liberty", "aion", "bdo", "blackdesert64", "lineage2", "albiononline", "runescape", "old school runescape", "osclient", "osrs", "rune", "new world", "newworld", "amazongames", "lostark", "trove", "warframe",
        "warthunder", "aces", "warthunder.x64", "crossout", "crossout.exe", "worldoftanks", "tanki", "tanki.exe", "mir tankov", "lesta", "tankionline", "enlisted", "enlisted.exe", "vigor", "wot", "wows", "worldofwarships", "world of tanks", "world of warships", "warplanes", "warface", "warfaceclient", "warface_x64", "pointblank", "pointblank.exe", "crossfire", "crossfirex", "cf", "cf.exe", "paperman", "standoff2", "standoff2.exe",
        "genshinimpact", "genshinimpact.exe", "yuanshen", "yuanshen.exe", "starrail", "starrail.exe", "zenlesszonezero", "zenlesszonezero.exe", "hk4e", "bh3", "bh3.exe", "nap", "nap.exe", "wuthering waves", "client-win64-shipping", "client-win64-shipping.exe", "wutheringwaves", "toweroffantasy", "tof", "tof.exe", "nikke", "nikke.exe", "bluearchive", "bluearchive.exe", "arknights", "umamusume", "umamusume.exe", "priconne", "fgo", "fate", "granblue_fantasy_relink", "granblue_fantasy_relink.exe", "infinitynikki", "infinitynikki.exe", "snowbreak", "snowbreak.exe", "girlsfrontline2", "exilium", "exilium.exe", "azurlane", "azurlane.exe", "azurpromilia", "duetnightabyss", "duetnightabyss.exe", "endfield", "endfield.exe", "arknightsendfield", "honkai", "honkaiimpact3", "honkaiimpact3.exe", "astraria", "astraria.exe",
        "cyberpunk2077.exe", "eldenring.exe", "gta5.exe", "gtav.exe", "r5apex.exe", "cs2.exe", "dota2.exe", "fortniteclient-win64-shipping.exe", "fortnitelauncher", "fallguys_client", "fallguys-client-win64-shipping", "fallguysclient-win64-shipping", "fallguys", "rocketleague", "rocketleague.exe", "rocketleague-win64-shipping", "rl", "stalcraft", "stalcraft.exe", "stalker2", "stalker2-win64-shipping", "s.t.a.l.k.e.r. 2", "metroexodus", "metroexodus.exe", "metrotw", "grand theft auto v", "gtav.exe",
        "eurotruck2", "eurotrucks2", "eurotrucks2.exe", "americantrucksimulator", "ats", "ats.x64", "eurotruck2.x64", "farming simulator 22", "farmingsimulator2022game", "farmingsimulator2022game.exe", "fs22", "fs25", "farmingsimulator2025", "beamng.drive.x64", "beamng", "beamng.drive", "beamng.drive.x64.exe", "assettocorsa", "assettocorsa.exe", "acs.exe", "ac2-win64-shipping", "forzahorizon5", "forzahorizon5.exe", "forzahorizon4", "forzahorizon4.exe", "fh5", "fh4", "forzamotorsport", "forzamotorsport.exe", "forzahorizon6", "fh6", "dirt4", "dirt5", "dirt rally 2.0", "dirt-rally2", "f12022", "f12023", "f12024", "f12025", "f1_25", "f1_24", "f1_23", "f1_22", "f1_2025", "f1_2024", "f1_24.exe", "fifa23", "fifa23.exe", "fc24", "fc24.exe", "fc25", "fc25.exe", "eafc24", "eafc25", "fc26", "fc26.exe", "efootball", "efootball.exe", "pes2021", "pes2021.exe", "footballmanager", "fm.exe", "fm24", "fm25", "fm26", "nba2k24", "nba2k25", "nba2k26", "nba2k24.exe", "nba2k25.exe", "nba2k26.exe", "railwayempire2", "transportfever2", "citiesskylines", "cities.exe", "citiesskylines.exe", "citiesskylines2", "cities2.exe", "anno1800", "anno1800.exe", "totalwar", "three_kingdoms", "attila", "rome2", "shogun2", "warhammer2", "warhammer3", "wh3", "wh2", "tw3k", "twr2", "totalwarwarhammer3", "empire", "napoleon", "ageofempires4", "aoe4", "aoe4.exe", "ageofempires2de", "aoe2de", "aoe2de_s.exe", "ageofempires3de", "aoe3de.exe", "ageofmythologyretold", "aomretold", "aomretold.exe", "starcraft.exe", "starcraft2", "starcraft2_x64", "heroesesofstorm", "heroes3", "heroes3.exe", "heroes3hd", "civilizationvi", "civilizationvi.exe", "civ6", "civ6.exe", "civ7.exe", "civilizationvii", "civilizationvii.exe", "xcom2", "xcom2.exe", "xcom2_wotc", "europav", "europa1400", "stellaris", "stellaris.exe", "crusaderkings3", "ck3", "ck3.exe", "ck3_beta", "eu4", "eu4.exe", "hoi4", "hoi4.exe", "victoria3", "victoria3.exe", "imperator", "rome", "emperor",
        "residentevil4", "residentevil4.exe", "re4", "re4.exe", "residentevil2", "re2", "re3", "re8", "residentevilvillage", "residentevilvillage.exe", "dmc5", "dmc5.exe", "devilmaycry5", "devilmaycry5.exe", "gow", "gow.exe", "godeowar", "gow4", "gow5", "gears5", "gow5.exe", "gears5.exe", "gearsofwar4", "gears4.exe", "haloinfinite", "haloinfinite.exe", "haloinfiniteforwin", "mcc", "halomcc", "halomcc-win64-shipping", "mcclauncher", "h1", "h2", "h3", "h4", "odst", "reach", "starfield", "starfield.exe", "fallout4", "fallout4.exe", "fallout76", "fallout76.exe", "skyrimse", "skyrimse.exe", "skyrimse_original", "skyrimserg", "tesv", "oblivion", "morrowind", "newvegas", "fnv4gb", "fnv", "doometernal", "doometernal.exe", "doomthefark", "doom", "wolfenstein", "rage2", "dishonored2", "dishonored", "deathloop", "deathloop.exe", "redfall", "redfall.exe", "ghostwiretokyo", "prey", "death stranding", "deathstranding", "deathstranding.exe", "ds", "mgsv", "metalgearsolidv", "metalgearsolidv.exe", "deathstrandingdc", "deathstrandingdc.exe",
        "dota underlords", "underlords", "artifact", "artifact2", "csgo", "csgo.exe", "counter-strike 2", "counter-strike2", "left4dead2", "left4dead2.exe", "l4d2", "l4d2.exe", "portal2", "portal2.exe", "half life 2", "hl2", "hl2.exe", "team fortress 2", "hl2_osx", "tf_osx", "tf", "tf2", "garrysmod", "gmod.exe", "garrysmod.exe", "sg", "garrysmod", "terraria", "dst", "dst.exe", "rift", "rift_x64", "leagueoflegends.exe", "league of legends.exe", "tft.exe", "teambuildertactics", "runeterra", "legends", "lor", "2xko", "2xko.exe", "brawlhalla", "brawlhalla.exe", "smash", "multiversus", "multiversus.exe", "brawlhalla steam", "stickfight", "stick fight", "stick fight the game", "duckgame", "duck game", "tricky towers", "tricky towers.exe", "pummelparty", "pummel party", "pummel party.exe", "jackbox", "the jackbox party pack", "skribbl", "gartic", "we were here", "labyrinthine", "content warning", "content warning.exe", "lockdown protocol", "chained together", "chained together.exe", "only up", "peak", "peak.exe", "babushka", "schedule i", "schedule 1", "schedule1", "schedule i.exe", "schedule1.exe", "car mechanic simulator 2021", "car mechanic simulator 2021.exe", "cms2021", "house flipper", "house flipper.exe", "powerwash", "powerwash.exe", "powerwash simulator", "simulator", "simulator.exe",
        "cyberpunk2077", "stalker2", "hogwarts legacy", "atomic heart", "atomicheart", "atomicheart.exe", "control", "control.exe", "control_dx12", "quantum break", "lordsofthefallen", "lords of the fallen", "wuchang", "wuchang-win64-shipping", "wo long", "wo-long", "wolong", "lies of p", "liesofp-win64-shipping", "steelrising", "steelrising.exe", "banishers", "banishers-win64-shipping", "a plague tale requiem", "aplaguetale requiem", "a plague tale innocence", "greedfall", "greedfall-win64-shipping", "greedfall2", "greedfall2-win64-shipping", "vampyr", "vampyr-win64-shipping", "elex2", "elex2.exe", "risen", "risen2", "gothic", "gothic.exe", "gothic1", "gothic2", "gothic3", "elex", "fable", "theouterworlds", "theouterworlds.exe", "theouterworlds2", "outerworlds2", "avowed", "avowed-win64-shipping", "grounded", "grounded-win64-shipping", "pentiment", "southofmidnight", "hi-fi rush", "hifirush-win64-shipping", "oriandtheblindforest", "oriwotw.exe", "oriandthewillofthewisps", "oriwotw", "oriandtheblindforestdefinitiveedition", "ori and the will of the wisps", "cuphead", "cuphead.exe", "ps.psychonauts2", "psychonauts2", "psychonauts2.exe", "it takes two", "it takes two.exe", "ittakestwo", "ittakestwo.exe", "a way out", "a way out.exe", "split fiction", "split fiction.exe", "splitfiction", "brothers", "unraveltwo", "unraveltwo.exe", "unravel", "unravel.exe", "fe", "fe.exe", "thetitle", "thetitle.exe", "a hat in time", "hatintime", "ahatintime.exe", "yakuzalikeadragon", "yakuzalikeadragon.exe", "yakuza0", "yakuza0.exe", "yakuzakiwami", "yakuzakiwami.exe", "yakuzakiwami2", "yakuzakiwami2.exe", "yakuza5", "yakuza5.exe", "yakuza6", "yakuza6.exe", "yakuzalikeadragoninfinitewealth", "likeadragongaidens", "judgment", "lostjudgment", "persona5", "p5r", "p5r.exe", "persona4golden", "p4g.exe", "persona3reload", "persona3reload.exe", "p3r.exe", "persona5royal.exe", "p5rpc", "persona4golden.exe", "shinmegamitensei", "smt5v", "smt5v.exe", "metaphors", "metaphorrefantazio", "metaphorrefantazio.exe", "finalfantasyvii", "ff7remake", "ff7rebirth", "ff7rebirth.exe", "ffxvi", "ffxvi.exe", "ffxv", "ffxv.exe", "ffxiv_dx11", "ffxiv_dx11.exe", "ffxiv", "ffxivboot", "ffxivleauncher", "ff14", "ff14.exe", "ffxiv_dx11", "finalfantasyxiv", "ffx", "ffxii", "ffxii.exe", "ff13", "ff13.exe", "ffx2", "dragonquestxi", "dragonquestxi.exe", "dqxi", "dqxi.exe", "dragonquestxioffline", "dqx", "monsterhunter", "elden ring", "eldenring.exe",
    };

    private static readonly string[] PathMarkers =
    {
        "\\steamapps\\common\\", "\\steamapps\\downloading\\", "\\steamlibrary\\", "\\epic games\\", "\\gog games\\", "\\gog galaxy\\games\\",
        "\\ubisoft game launcher\\games\\", "\\riot games\\", "\\xboxgames\\", "\\xbox games\\", "\\ea games\\", "\\electronic arts\\", "\\origin games\\",
        "\\rockstar games\\", "\\rockstargames\\", "\\wargaming.net\\", "\\battlegrounds\\", "\\world_of_tanks\\", "\\games\\", "\\game\\",
        "\\tencent\\rail_apps\\", "\\wegameapps\\", "\\steamapps\\", "\\gog games\\", "\\gamer\\", "\\my games\\",
    };

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hWnd);
    private struct RECT { public int L, T, R, B; }

    private static string ExeName(string? app)
    {
        if (string.IsNullOrWhiteSpace(app)) return "";
        string name = app.Trim();
        int colon = name.LastIndexOf(':'); // PresentMon иногда отдаёт «Game.exe: 1234»
        if (colon > 0) name = name[..colon];
        try { name = Path.GetFileName(name); } catch { }
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return name.Trim();
    }

    internal static bool IsLikelyGameName(string? app, string? executablePath = null)
    {
        string name = ExeName(app);
        if (name.Length == 0) return false;
        if (FpsTracker.IsKnownNonGame(app) || ExtraNonGames.Contains(name)) return false;
        if (KnownGames.Contains(name)) return true;
        // Неигровые оболочки и VPN не становятся игрой даже из-за эвристики каталога.
        if (LooksLikeUtility(name)) return false;
        if (name.EndsWith("-Win64-Shipping", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("-WinGDK-Shipping", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("-Win32-Shipping", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("-Win64-Shipping-Win64-Shipping", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.IsNullOrWhiteSpace(executablePath)) return false;
        string path = executablePath.ToLowerInvariant();
        // Современные игры могут называть исполняемый файл как угодно, но лежат в библиотеке магазина/игровом каталоге.
        if (path.StartsWith(@"c:\windows\", StringComparison.Ordinal) || path.StartsWith(@"c:\program files\common files\", StringComparison.Ordinal)) return false;
        var parts = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        foreach (var marker in PathMarkers) if (path.Contains(marker)) return true;
        // Каталог «Games»/«Game» на любом диске, но не системные служебные папки.
        if (parts.Any(p => p is "games" or "game" or "gry" || p.Contains("игры", StringComparison.OrdinalIgnoreCase))) return true;
        return false;
    }

    private static readonly HashSet<string> ExtraNonGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "AmneziaVPN", "AmneziaWG", "amneziawg-go", "amneziawg", "wireguard", "wireguard-go", "wintun", "OpenVPN", "openvpn-gui", "Mullvad VPN", "mullvad", "ProtonVPN", "ProtonVPN.Launcher", "ProtonVPN.Client", "OutlineVPN", "Outline", "NordVPN", "NordVPN.Launcher", "ExpressVPN", "Hide.me", "HMA", "HMAVPN", "Windscribe", "XPing", "V2RayN", "v2rayN", "clash", "clash-meta", "mihomo", "surfboard", "nekoray", "nekobox", "sing-box", "hiwui", "Helsing", "argus", "Argus", "ArgusMonitor", "argus.exe", "hwmonitor", "GPU-Z", "cpu-z", "CoreTemp", "Core Temp", "cpuid", "cpuz", "gpuz", "HWMonitor", "AIDA64", "aida64", "sensorsapp", "SIV64X", "SysTools", "Sysinternals", "RazerAppEngine", "RazerCentralService", "HAPP", "HWiNFO64", "HWiNFO", "ProcessLasso", "Process Hacker", "OpenHardwareMonitor", "OCCT", "FurMark", "3DMark", "Cinebench", "Unigine", "MSIAfterburner", "MSIAfterburner.exe", "RTSS", "RTSSHooksLoader64", "RTSSSharedMemory", "ghelper", "GHelper", "MyASUS", "ArmouryCrate", "ArmouryCrate.Service", "ArmouryCrate.UserSessionHelper", "ArmouryCrate.GameLibrary", "LenovoLegionToolkit", "nitrosense", "DragonCenter", "CreatorCenter", "OmenCommandCenter", "TeamViewer", "AnyDesk", "rustdesk", "mstsc", "explorer", "dwm", "svchost", "System", "SystemSettings", "cmd", "powershell", "pwsh", "WindowsTerminal", "conhost", "OpenConsole", "cmd", "WindowsForms", "Taskmgr", "Registry", "LockApp", "LogonUI", "SearchHost", "SearchApp", "ShellExperienceHost", "StartMenuExperienceHost", "TextInputHost", "ApplicationFrameHost", "Widgets", "msedge", "msedgewebview2", "chrome", "firefox", "opera", "opera_gx", "browser", "yandex", "brave", "vivaldi", "telegram", "Discord", "steam", "steamwebhelper", "Battle.net", "EpicGamesLauncher", "EpicWebHelper", "UbisoftConnect", "upc", "RiotClientServices", "Riot Client", "EADesktop", "EALauncher", "GalaxyClient", "modmanager", "ModEngine", "ModEngine2", "dls", "fling", "trainer",
    };

    private static bool LooksLikeUtility(string name)
    {
        // Служебные словари/оверлеи: gamebar, presentmon, VPN и т. п.
        return name.StartsWith("amnezia", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("argus", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("wireguard", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("openvpn", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("protonvpn", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("outline", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("nordvpn", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("expressvpn", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("clash", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("xray", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("v2ray", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("nekobox", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("nekoray", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("sing-box", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("mihomo", StringComparison.OrdinalIgnoreCase)
            || name.Equals("msedgewebview2", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Проверка для новой записи. Путь и полноэкранное окно запрашиваются у живого процесса.</summary>
    public static bool IsGameSessionApp(string? app)
    {
        string name = ExeName(app);
        if (name.Length == 0) return false;
        return Cache.GetOrAdd(name, static key =>
        {
            string? path = null;
            try
            {
                var procs = Process.GetProcessesByName(key);
                bool full = false;
                foreach (var proc in procs)
                {
                    try
                    {
                        if (path == null)
                        {
                            try { path = proc.MainModule?.FileName; } catch { }
                        }
                        if (IsForegroundFullscreen(proc)) full = true;
                    }
                    catch { }
                    finally { proc.Dispose(); }
                    if (full) break;
                }
                if (IsLikelyGameName(key, path)) return true;
                return full && !FpsTracker.IsKnownNonGame(key) && !ExtraNonGames.Contains(key) && !LooksLikeUtility(key);
            }
            catch { return IsLikelyGameName(key, null); }
        });
    }

    /// <summary>Для истории без процесса: строгий допуск по однозначно игровому имени/известному шаблону.</summary>
    public static bool IsRecognizedGameReport(string? app) => IsLikelyGameName(app, null);

    public static void ClearCache() => Cache.Clear();

    private static bool IsForegroundFullscreen(Process proc)
    {
        try
        {
            if (proc.MainWindowHandle == IntPtr.Zero) return false;
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            GetWindowThreadProcessId(fg, out uint pid);
            if (pid != (uint)proc.Id) return false;
            var r = System.Windows.Forms.Screen.FromHandle(fg).Bounds;
            if (!GetWindowRect(fg, out var w)) return false;
            int width = w.R - w.L, height = w.B - w.T;
            return width >= r.Width - 8 && height >= r.Height - 8;
        }
        catch { return false; }
    }
}
