using System.Globalization;
using System.Windows.Media;
using PulseEye.Services;

namespace PulseEye;

public enum MetricKind
{
    GpuLoad,
    GpuTemp,
    GpuHotspot,
    GpuMemory,
    GpuPower,
    CpuLoad,
    CpuTemp,
    CpuCores,
    RamUsage,
    RamSpeed,
    Fps,
    SsdTemp,
    SsdLoad,
    MoboTemp,
    Network,
    Ping,
}

public sealed record MetricInfo(MetricKind Kind, string Title, string Description, string Group, string Badge);

public static class MetricCatalog
{
    public static readonly IReadOnlyList<MetricInfo> All = new List<MetricInfo>
    {
        new(MetricKind.GpuLoad,  "Загрузка ГП",              "Насколько занят графический процессор",        "gpu",     "GPU"),
        new(MetricKind.GpuTemp,  "Температура ГП",           "Температура ядра видеокарты",                  "gpu",     "GPU"),
        new(MetricKind.GpuHotspot,"Температура GPU Hotspot",  "Горячая точка видеокарты · только если датчик поддерживается", "gpu",   "HOT"),
        new(MetricKind.GpuMemory,"Видеопамять",              "Занято и всего видеопамяти",                   "gpu",     "VRAM"),
        new(MetricKind.GpuPower, "Питание ГП",               "Текущее энергопотребление видеокарты",         "gpu",     "W"),
        new(MetricKind.CpuLoad,  "Загрузка ЦП",              "Суммарная загрузка процессора",                "cpu",     "CPU"),
        new(MetricKind.CpuTemp,  "Температура ЦП",           "Температура процессора: пакет (Tctl/Tdie)",     "cpu",     "CPU"),
        new(MetricKind.CpuCores, "Загрузка по ядрам",        "Мини-диаграммы для каждого потока процессора", "cpu",     "CORE"),
        new(MetricKind.RamUsage, "Загрузка ОЗУ",             "Занято и всего оперативной памяти",            "ram",     "RAM"),
        new(MetricKind.RamSpeed, "Скорость ОЗУ",             "Частота и конфигурация модулей памяти",        "ram",     "RAM"),
        new(MetricKind.Fps,      "FPS в игре",               "Кадры в секунду активной игры",                "fps",     "FPS"),
        new(MetricKind.SsdTemp,  "Температура SSD",          "Температура каждого накопителя",               "storage", "SSD"),
        new(MetricKind.SsdLoad,  "Загрузка SSD",             "Активность каждого накопителя в процентах",    "storage", "SSD"),
        new(MetricKind.MoboTemp, "Температура мат. платы",   "Датчик материнской платы",                     "board",   "MB"),
        new(MetricKind.Network,  "Сеть · приём / отдача",    "Текущая скорость загрузки и отдачи в Мбит/с",  "network", "NET"),
        new(MetricKind.Ping,     "Пинг и потери пакетов",    "Задержка, джиттер и % потерь до сервера",      "network", "PING"),
    };

    private static readonly Dictionary<MetricKind, MetricInfo> Map = All.ToDictionary(m => m.Kind);

    public static MetricInfo Get(MetricKind kind) => Map[kind];

    public static readonly MetricKind[] DefaultEnabledOrder =
    {
        MetricKind.GpuLoad, MetricKind.GpuTemp, MetricKind.GpuHotspot, MetricKind.GpuMemory, MetricKind.GpuPower,
        MetricKind.CpuLoad, MetricKind.CpuTemp, MetricKind.CpuCores,
        MetricKind.RamUsage, MetricKind.RamSpeed, MetricKind.Fps,
        MetricKind.SsdTemp, MetricKind.SsdLoad, MetricKind.MoboTemp,
        MetricKind.Network, MetricKind.Ping,
    };

    // Пинг выключен вместе с самим измерением: оно отправляет пакеты в сеть и включается только пользователем.
    public static readonly string[] DefaultDisabled = { nameof(MetricKind.GpuMemory), nameof(MetricKind.GpuPower), nameof(MetricKind.Ping) };
}

public sealed class AppSettings
{
    /// <summary>Позиция левого верхнего угла окна в физических пикселях экрана.</summary>
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }

    public string Theme { get; set; } = "graphite";
    /// <summary>Формат отображения: "vertical" (карточки/кольца) или "horizontal" (приборная панель со стрелками).</summary>
    public string Format { get; set; } = "";
    /// <summary>Дизайн вертикального формата — выбирается независимо от горизонтального.</summary>
    public string VerticalTheme { get; set; } = "";
    /// <summary>Дизайн горизонтального формата.</summary>
    public string HorizontalTheme { get; set; } = "";
    /// <summary>Масштаб окна: 0.6…2.0 (100% — штатный размер).</summary>
    public double Scale { get; set; } = 1.0;
    /// <summary>Компактный режим: только шапка PulseEye и показатели FPS / GPU / CPU.</summary>
    public bool Compact { get; set; } = false;
    /// <summary>Язык интерфейса — один из <see cref="Loc.Languages"/>.</summary>
    public string Language { get; set; } = "ru";
    /// <summary>Индексы накопителей, скрытых пользователем (пустой список — показывать все).</summary>
    public List<int> HiddenDisks { get; set; } = new();
    /// <summary>Температуры ГП и ЦП в компактной полоске показываются всегда; поле оставлено для совместимости файла настроек.</summary>
    public bool CompactShowTemps { get; set; } = true;
    /// <summary>Игры и программы, отслеживание сессий которых отключено пользователем (имена процессов без .exe).</summary>
    public List<string> IgnoredSessionApps { get; set; } = new();
    /// <summary>Разрешить полностью прятать виджет в язычок у верхнего края монитора.</summary>
    public bool HideTongueEnabled { get; set; } = true;

    // Последняя позиция язычка-закладки в экранных пикселях. null — место по умолчанию.
    public int? TongueLeft { get; set; }
    public int? TongueTop { get; set; }
    /// <summary>Виджет сейчас скрыт в язычок.</summary>
    public bool HiddenToTongue { get; set; } = false;
    /// <summary>Частота опроса ЦП, ГП и FPS в миллисекундах (250…2000).</summary>
    public int PollIntervalMs { get; set; } = 1000;
    /// <summary>Ручные размеры окна в DIP после перетаскивания за край. null — автоматический размер по содержимому.</summary>
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public double? CompactWidth { get; set; }
    public double? CompactHeight { get; set; }
    public List<string> MetricOrder { get; set; } = MetricCatalog.DefaultEnabledOrder.Select(k => k.ToString()).ToList();
    /// <summary>Версия схемы порядка метрик. Старые настройки группируются по типу один раз; дальше порядок свободный.</summary>
    public int MetricOrderVersion { get; set; } = 1;
    public List<string> DisabledMetrics { get; set; } = MetricCatalog.DefaultDisabled.ToList();
    public double BackgroundOpacity { get; set; } = 0.94;
    public bool ClickThrough { get; set; } = false;
    public bool Topmost { get; set; } = true;
    public bool AutoStart { get; set; } = false;
    /// <summary>Режим картошки: виджет показывает только FPS; обычный набор метрик сохраняется до выключения.</summary>
    public bool PotatoMode { get; set; } = false;
    public List<string>? PotatoSavedDisabledMetrics { get; set; }
    public List<string>? PotatoSavedMetricOrder { get; set; }
    /// <summary>Показывать часы в шапке виджета.</summary>
    public bool ShowClock { get; set; } = true;
    /// <summary>Показывать заряд беспроводной мыши/клавиатуры в заголовке и компактной полосе.</summary>
    public bool ShowHidBattery { get; set; } = true;
    /// <summary>Оформление окна центра: studio — тёмные панели центра, classic — оформление страницы настроек.</summary>
    public string UiStyle { get; set; } = "studio";
    /// <summary>Режим значка трея: default (логотип), gpu_temp, cpu_temp, ram.</summary>
    public string TrayIconMode { get; set; } = "gpu_temp";
    public bool HotkeysEnabled { get; set; } = true;
    public string HotkeySettings { get; set; } = "Ctrl+Alt+S";
    public string HotkeyClickThrough { get; set; } = "Ctrl+Alt+L";
    public string HotkeyToggleCompact { get; set; } = "Ctrl+Alt+H";
    public int HistoryMinutes { get; set; } = 30;
    public int TopProcessCount { get; set; } = 8;
    /// <summary>auto — системное управление, manual/quiet/game/max — программная кривая.</summary>
    public string FanMode { get; set; } = "auto";
    public int FanManualPercent { get; set; } = 50;
    public string FanSelectedId { get; set; } = "";
    public int FanHysteresisC { get; set; } = 3;
    public int FanMaxTempC { get; set; } = 80;
    public bool FanApplyOnStart { get; set; } = false;
    /// <summary>Источник температуры для кривой вентиляторов: gpu | gpu_hotspot | cpu | max_cpu_gpu.</summary>
    public string FanTempSource { get; set; } = "gpu";
    /// <summary>Пользовательские точки кривой вентиляторов (°C -> %).</summary>
    public List<FanCurvePointDto> CustomFanCurve { get; set; } = DefaultCustomFanCurve();

    // Сеть и пинг (по умолчанию выключено — opt-in, чтобы не слать ICMP без согласия)
    public string PingTargetHost { get; set; } = "1.1.1.1";
    public bool PingEnabled { get; set; } = false;

    // Умные алерты безопасности и батареи (opt-in)
    public bool AlertsEnabled { get; set; } = false;
    public int AlertBatteryPercent { get; set; } = 15;
    public int AlertGpuTempC { get; set; } = 85;
    public int AlertGpuHotspotC { get; set; } = 98;
    public int AlertCpuTempC { get; set; } = 90;
    public int AlertSsdTempC { get; set; } = 70;
    public bool AlertFanZeroRpm { get; set; } = true;
    public bool AlertSound { get; set; } = false;

    // Web SensorPanel (телефон / мини-экран / OBS): по умолчанию только localhost + PIN-токен для LAN
    public bool WebPanelEnabled { get; set; } = false;
    public int WebPanelPort { get; set; } = 9845;
    public bool WebPanelLanAccess { get; set; } = false;
    public string WebPanelToken { get; set; } = "";
    public string WebPanelTheme { get; set; } = "horizon";

    // Мини-полоска на панели задач Windows
    public bool TaskbarStripEnabled { get; set; } = false;
    /// <summary>Компактный набор: только загрузка GPU/CPU/RAM и скорости сети или FPS.</summary>
    public bool TaskbarStripCompact { get; set; } = false;
    /// <summary>Оформление мини-полоски: aurora | classic | mono | curve.</summary>
    public string TaskbarStripStyle { get; set; } = "aurora";
    /// <summary>Показатели мини-полоски на панели задач: cpu, gpu, ram, net, ping, fps.</summary>
    public List<string> TaskbarStripMetrics { get; set; } = TaskbarStripCatalog.DefaultEnabled();

    // Авто-профили под игры (opt-in)
    public bool GameProfilesEnabled { get; set; } = false;
    public bool AutoGameCompact { get; set; } = false;
    public bool AutoGameClickThrough { get; set; } = false;
    public string AutoGameFanMode { get; set; } = "";
    public string AutoGamePowerPlan { get; set; } = "";
    public List<GameProfileConfig> GameProfiles { get; set; } = new();


    /// <summary>Момент последнего сохранения профиля (UTC). По нему выбирается самый свежий файл:
    /// время изменения файла меняется при копировании, синхронизации и переустановке.</summary>
    public DateTime? SavedAtUtc { get; set; }

    public string LastCsvDirectory { get; set; } = "";

    public static List<FanCurvePointDto> DefaultCustomFanCurve() => new()
    {
        new() { TempC = 35, Percent = 25 },
        new() { TempC = 50, Percent = 42 },
        new() { TempC = 65, Percent = 64 },
        new() { TempC = 75, Percent = 84 },
        new() { TempC = 83, Percent = 100 },
    };

    public bool IsEnabled(MetricKind kind) => !DisabledMetrics.Contains(kind.ToString());

    public bool IsDiskVisible(int index) => !HiddenDisks.Contains(index);

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasManualSize => Compact ? CompactWidth.HasValue && CompactHeight.HasValue : WindowWidth.HasValue && WindowHeight.HasValue;

    public void SetEnabled(MetricKind kind, bool enabled)
    {
        var name = kind.ToString();
        DisabledMetrics.Remove(name);
        if (!enabled) DisabledMetrics.Add(name);
    }

    /// <summary>Дополняет порядок метрик новыми и убирает неизвестные.</summary>
    public void Normalize()
    {
        if (string.IsNullOrWhiteSpace(Format))
        {
            // Миграция старых настроек, где был один общий Theme и не было форматов.
            string legacy = Theme ?? "graphite";
            VerticalTheme = string.Equals(legacy, "horizon", StringComparison.OrdinalIgnoreCase) ? "graphite" : legacy;
            HorizontalTheme = "horizon";
            Format = "vertical";
        }
        Format = string.Equals(Format, "horizontal", StringComparison.OrdinalIgnoreCase) ? "horizontal" : "vertical";
        VerticalTheme = (VerticalTheme ?? "").Trim().ToLowerInvariant();
        HorizontalTheme = (HorizontalTheme ?? "").Trim().ToLowerInvariant();
        if (VerticalTheme is not ("graphite" or "obsidian" or "neon" or "paper" or "midnight" or "ember")) VerticalTheme = "graphite";
        if (HorizontalTheme is not ("horizon" or "horizon-obsidian" or "horizon-ember" or "horizon-graphite" or "horizon-neon" or "horizon-midnight")) HorizontalTheme = "horizon";
        Theme = Format == "horizontal" ? HorizontalTheme : VerticalTheme;
        Scale = double.IsFinite(Scale) ? Math.Clamp(Scale, 0.6, 2.0) : 1.0;
        Language = Loc.Normalize(Language);
        HiddenDisks = (HiddenDisks ?? new List<int>()).Where(i => i >= 0).Distinct().OrderBy(i => i).ToList();
        CompactShowTemps = true;
        IgnoredSessionApps = (IgnoredSessionApps ?? new List<string>())
            .Select(n => (n ?? "").Trim())
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(200)
            .ToList();
        TaskbarStripStyle = (TaskbarStripStyle ?? "").Trim().ToLowerInvariant();
        if (TaskbarStripStyle is not ("aurora" or "classic" or "mono" or "curve")) TaskbarStripStyle = "aurora";
        TaskbarStripMetrics = TaskbarStripCatalog.Normalize(TaskbarStripMetrics);
        PollIntervalMs = PollIntervalMs <= 0 ? 1000 : (int)Math.Clamp(Math.Round(PollIntervalMs / 250.0) * 250.0, 250, 2000);
        WindowWidth = ClampSize(WindowWidth, 140, 5000);
        WindowHeight = ClampSize(WindowHeight, 110, 5000);
        // Без заряда HID полоске нужно меньше места: её можно сжимать до 320 DIP,
        // а с включённой батареей минимум остаётся 400 DIP, чтобы заряд не пропадал.
        CompactWidth = ClampSize(CompactWidth, ShowHidBattery ? 400 : 320, 660);
        CompactHeight = ClampSize(CompactHeight, 40, 60);
        var valid = new HashSet<string>(Enum.GetNames<MetricKind>());
        MetricOrder = (MetricOrder ?? new List<string>()).Where(valid.Contains).Distinct().ToList();
        DisabledMetrics = (DisabledMetrics ?? new List<string>()).Where(valid.Contains).Distinct().ToList();
        // Настройки прежней версии ещё не знают о пинге: пока измерение выключено, его плитка была бы всегда пустой.
        if (!PingEnabled && !MetricOrder.Contains(nameof(MetricKind.Ping))) SetEnabled(MetricKind.Ping, false);
        foreach (var k in Enum.GetValues<MetricKind>())
        {
            if (!MetricOrder.Contains(k.ToString())) MetricOrder.Add(k.ToString());
        }
        if (MetricOrderVersion < 1)
        {
            // До v3.1 стрелки двигали аппаратные блоки целиком и оставляли новые метрики в хвосте.
            // Один раз собираем типы рядом, сохраняя порядок типов и порядок строк внутри каждого типа.
            var grouped = new List<string>(MetricOrder.Count);
            foreach (var group in MetricOrder.Select(n => Enum.TryParse<MetricKind>(n, out var k) ? MetricCatalog.Get(k).Group : "").Where(g => g.Length > 0).Distinct())
                grouped.AddRange(MetricOrder.Where(n => Enum.TryParse<MetricKind>(n, out var k) && MetricCatalog.Get(k).Group == group));
            MetricOrder.Clear();
            MetricOrder.AddRange(grouped);
            MetricOrderVersion = 1;
        }
        // Порядок, выбранный пользователем стрелками, сохраняется как есть.
        // Новые показатели добавляются в конец; начальный порядок уже сгруппирован в MetricCatalog.
        if (!double.IsFinite(BackgroundOpacity) || BackgroundOpacity is < 0.35 or > 1.0) BackgroundOpacity = 0.94;
        if (TrayIconMode is not ("default" or "gpu_temp" or "cpu_temp" or "ram")) TrayIconMode = "gpu_temp";
        if (UiStyle is not ("studio" or "classic")) UiStyle = "studio";
        HotkeySettings = ValidHotkey(HotkeySettings, "Ctrl+Alt+S");
        HotkeyClickThrough = ValidHotkey(HotkeyClickThrough, "Ctrl+Alt+L");
        HotkeyToggleCompact = ValidHotkey(HotkeyToggleCompact, "Ctrl+Alt+H");
        HistoryMinutes = Math.Clamp(HistoryMinutes <= 0 ? 30 : HistoryMinutes, 1, 720);
        TopProcessCount = Math.Clamp(TopProcessCount <= 0 ? 8 : TopProcessCount, 1, 20);
        if (FanMode is not ("auto" or "manual" or "quiet" or "game" or "max" or "custom")) FanMode = "auto";
        FanManualPercent = Math.Clamp(FanManualPercent, 0, 100);
        FanHysteresisC = Math.Clamp(FanHysteresisC, 0, 15);
        FanMaxTempC = Math.Clamp(FanMaxTempC <= 0 ? 80 : FanMaxTempC, 60, 95);
        FanSelectedId ??= "";
        if (FanTempSource is not ("gpu" or "gpu_hotspot" or "cpu" or "max_cpu_gpu")) FanTempSource = "gpu";
        if (CustomFanCurve == null || CustomFanCurve.Count < 2) CustomFanCurve = DefaultCustomFanCurve();
        else
        {
            CustomFanCurve = CustomFanCurve
                .Where(p => p != null && double.IsFinite(p.TempC) && double.IsFinite(p.Percent))
                .Select(p => new FanCurvePointDto { TempC = Math.Clamp(Math.Round(p.TempC), 20, 95), Percent = Math.Clamp(Math.Round(p.Percent), 0, 100) })
                .GroupBy(p => (int)p.TempC).Select(g => g.First())
                .OrderBy(p => p.TempC)
                .ToList();
            if (CustomFanCurve.Count < 2) CustomFanCurve = DefaultCustomFanCurve();
        }

        PingTargetHost = string.IsNullOrWhiteSpace(PingTargetHost) ? "1.1.1.1" : PingTargetHost.Trim();
        AlertBatteryPercent = Math.Clamp(AlertBatteryPercent <= 0 ? 15 : AlertBatteryPercent, 5, 50);
        AlertGpuTempC = Math.Clamp(AlertGpuTempC <= 0 ? 85 : AlertGpuTempC, 60, 105);
        AlertGpuHotspotC = Math.Clamp(AlertGpuHotspotC <= 0 ? 98 : AlertGpuHotspotC, 75, 115);
        AlertCpuTempC = Math.Clamp(AlertCpuTempC <= 0 ? 90 : AlertCpuTempC, 65, 110);
        AlertSsdTempC = Math.Clamp(AlertSsdTempC <= 0 ? 70 : AlertSsdTempC, 50, 95);
        WebPanelPort = Math.Clamp(WebPanelPort <= 0 ? 9845 : WebPanelPort, 1024, 65535);
        WebPanelToken = (WebPanelToken ?? "").Trim();
        if (!WebPanelServer.IsValidToken(WebPanelToken)) WebPanelToken = WebPanelServer.NewToken();
        WebPanelTheme = WebPanelServer.SanitizeTheme(WebPanelTheme);
        AutoGameFanMode = GameProfileConfig.ValidFanMode(AutoGameFanMode);
        AutoGamePowerPlan = GameProfileConfig.ValidPowerPlan(AutoGamePowerPlan);
        // Список подменяется целиком: поток замеров в это время может читать прежний.
        var profiles = (GameProfiles ?? new()).Where(p => p != null).Take(GameProfileConfig.MaxProfiles).ToList();
        foreach (var profile in profiles) profile.Normalize();
        profiles.RemoveAll(p => p.MatchProcess.Length == 0);
        GameProfiles = profiles;
        LastCsvDirectory ??= "";
        MetricOrderIndex = MetricOrder.Select((s, i) => (s, i)).ToDictionary(x => x.s, x => x.i);
    }

    private static string ValidHotkey(string? text, string fallback) =>
        HotkeyBinding.TryParse(text, out var parsed) ? parsed.Text : fallback;

    private static double? ClampSize(double? value, double min, double max) =>
        value.HasValue && double.IsFinite(value.Value) ? Math.Clamp(value.Value, min, max) : null;

    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<string, int> MetricOrderIndex { get; private set; } = new();
}

public sealed class DiskReading
{
    public int Index { get; set; }
    public string Letters { get; set; } = "";
    public string Letter { get; set; } = "";
    public string Model { get; set; } = "";
    public string ShortModel { get; set; } = "";
    public double? TempC { get; set; }
    public double? ActivityPercent { get; set; }
    public bool TempFromHelper { get; set; }
}

public sealed class SensorSnapshot
{
    public DateTime Time { get; set; } = DateTime.Now;

    // GPU
    public bool GpuOk { get; set; }
    public string GpuName { get; set; } = "Видеокарта";
    public string GpuVendor { get; set; } = "";
    public LocText GpuStatus { get; set; }
    public double GpuLoad { get; set; }
    public double GpuTemp { get; set; }
    /// <summary>Температура горячей точки (hotspot) с датчика LHM, если поддерживается.</summary>
    public double? GpuHotspotC { get; set; }
    /// <summary>Автоопределённые компоненты для диагностики.</summary>
    public List<string> HardwareInventory { get; set; } = new();
    public double GpuMemUsedMb { get; set; }
    public double GpuMemTotalMb { get; set; }
    public double GpuPowerW { get; set; }
    public double GpuFanPercent { get; set; }
    public double GpuFanRpm { get; set; }
    /// <summary>Обороты действительно прочитаны с датчика: без него 0 не означает, что вентилятор стоит.</summary>
    public bool GpuFanRpmKnown { get; set; }
    public int GpuFanCount { get; set; }
    public double[] GpuFanPercents { get; set; } = Array.Empty<double>();
    public bool GpuTempSensorAvailable { get; set; }
    /// <summary>Температура действительно измерена: у части видеокарт датчика нет, и там 0 — не показание.</summary>
    public bool GpuTempOk => GpuOk && GpuTempSensorAvailable;
    public string GpuDriverVersion { get; set; } = "";
    public GpuHealth GpuHealth { get; set; } = GpuHealth.Unavailable;
    public bool GpuRecovering { get; set; }
    public int GpuRecoveryAttempts { get; set; }
    public DateTime? GpuLastSuccess { get; set; }
    public double GpuClockGraphicsMhz { get; set; }
    public double GpuClockMemMhz { get; set; }
    public double GpuClockMaxGraphicsMhz { get; set; }
    public double GpuClockMaxMemMhz { get; set; }
    public double GpuPowerLimitW { get; set; }
    public double GpuPowerMinW { get; set; }
    public double GpuPowerMaxW { get; set; }
    public double GpuPowerDefaultW { get; set; }
    public double GpuEnforcedPowerLimitW { get; set; }
    public double GpuThermalSlowdownC { get; set; }
    public double GpuShutdownTempC { get; set; }
    public ulong GpuThrottleReasons { get; set; }
    public bool GpuThrottleThermal { get; set; }
    public bool GpuThrottlePower { get; set; }
    public bool GpuThrottleReliability { get; set; }
    public bool GpuThrottleApplications { get; set; }
    public bool GpuThrottleHardware { get; set; }
    public bool GpuThrottleIdle { get; set; }
    public string GpuThrottleText { get; set; } = "";
    public double GpuClockMhz { get; set; }

    // Top processes (CPU/RAM/GPU) sampled by ProcessSampler.
    public IReadOnlyList<ProcessUsage> TopProcesses { get; set; } = Array.Empty<ProcessUsage>();
    public IReadOnlyList<ProcessUsage> TopProcessesGpu { get; set; } = Array.Empty<ProcessUsage>();
    public IReadOnlyList<ProcessUsage> TopProcessesRam { get; set; } = Array.Empty<ProcessUsage>();
    public bool ProcessGpuAvailable { get; set; }

    // CPU
    /// <summary>Модель процессора; пусто, если Windows её не сообщила.</summary>
    public string CpuName { get; set; } = "";
    public double CpuLoad { get; set; }
    public double[] CpuCores { get; set; } = Array.Empty<double>();
    public double? CpuTempC { get; set; }
    public string CpuTempStatus { get; set; } = "помощник не запущен";

    // RAM
    public double RamTotalGb { get; set; }
    public double RamUsedGb { get; set; }
    public double RamLoadPercent { get; set; }
    public string RamSpeedText { get; set; } = "—";
    public LocText RamConfigText { get; set; }

    // FPS & PresentMon v2
    public bool FpsOk { get; set; }
    public double Fps { get; set; }
    public double? FrametimeMs { get; set; }
    public double? Low1Fps { get; set; }
    public double? Low01Fps { get; set; }
    public double? GpuBusyMs { get; set; }
    public double? WorstFrameMs { get; set; }
    public int StutterCountDelta { get; set; }
    /// <summary>Живой вердикт ботлнека по GPU Busy vs FrameTime: "GPU", "CPU", "Баланс" или "".</summary>
    public string BottleneckLabel { get; set; } = "";
    public double[] FrametimeHistory { get; set; } = Array.Empty<double>();
    /// <summary>Новые фреймтаймы (мс) из последнего пакета помощника (без повторов при частых тиках UI).</summary>
    public double[] NewFrameTimesMs { get; set; } = Array.Empty<double>();
    public string FpsLabel { get; set; } = "";
    public string FpsStatus { get; set; } = "помощник не запущен";
    /// <summary>Иконка процесса, чьи кадры сейчас измеряются (только для отрисовки, не для протокола помощника).</summary>
    public ImageSource? FpsAppIcon { get; set; }

    // Network & Ping
    public bool NetOk { get; set; }
    public double NetDownMbps { get; set; }
    public double NetUpMbps { get; set; }
    public string NetAdapterName { get; set; } = "";
    public bool PingOk { get; set; }
    public double? PingMs { get; set; }
    public double? JitterMs { get; set; }
    public double PacketLossPercent { get; set; }
    public string PingHost { get; set; } = "1.1.1.1";

    // Storage
    public List<DiskReading> Disks { get; set; } = new();

    // Motherboard
    public double? BoardTempC { get; set; }
    public string BoardStatus { get; set; } = "помощник не запущен";
    public bool BoardFromHelper { get; set; }

    // History for sparklines (oldest -> newest)
    public double[] CpuHistory { get; set; } = Array.Empty<double>();
    public double[] GpuHistory { get; set; } = Array.Empty<double>();
    /// <summary>Беспроводные мыши/клавиатуры, реально сообщившие уровень заряда (HID / Bluetooth).</summary>
    public IReadOnlyList<Services.WirelessBatteryInfo> WirelessBatteries { get; set; } = Array.Empty<Services.WirelessBatteryInfo>();

    public string GpuTitle => GpuOk && !string.IsNullOrWhiteSpace(GpuName) ? CleanGpuName(GpuName) : "Видеокарта";

    private static string CleanGpuName(string name)
    {
        var n = name.Trim();
        if (n.StartsWith("NVIDIA ", StringComparison.OrdinalIgnoreCase)) n = n[7..];
        else if (n.StartsWith("AMD ", StringComparison.OrdinalIgnoreCase)) n = n[4..];
        else if (n.StartsWith("Intel(R) ", StringComparison.OrdinalIgnoreCase)) n = n[9..];
        return n;
    }
}

public sealed class FanCurvePointDto
{
    public double TempC { get; set; }
    public double Percent { get; set; }
}

public sealed class GameProfileConfig
{
    public string Name { get; set; } = "";
    public const int MaxProfiles = 100;

    /// <summary>Имя процесса без .exe (например "cs2", "Cyberpunk2077"), несколько имён через запятую или "*" для любой игры.</summary>
    public string MatchProcess { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool? SwitchToCompact { get; set; }
    public bool? ClickThrough { get; set; }
    /// <summary>"" — не менять; иначе auto/quiet/game/max/custom.</summary>
    public string FanMode { get; set; } = "";
    /// <summary>Процент Power Limit GPU (null — не менять).</summary>
    public int? GpuPowerLimitPercent { get; set; }
    /// <summary>"" — не менять; balanced | high_performance | ultimate.</summary>
    public string WindowsPowerPlan { get; set; } = "";

    /// <summary>Неизвестное значение (правка файла руками, другая версия) означает «не менять».</summary>
    public static string ValidFanMode(string? value) =>
        (value ?? "").Trim().ToLowerInvariant() is "auto" or "quiet" or "game" or "max" or "custom" ? value!.Trim().ToLowerInvariant() : "";

    public static string ValidPowerPlan(string? value) =>
        (value ?? "").Trim().ToLowerInvariant() is "balanced" or "high_performance" or "ultimate" ? value!.Trim().ToLowerInvariant() : "";

    public void Normalize()
    {
        Name = Short(Name, 60);
        MatchProcess = string.Join(", ", Short(MatchProcess, 260).Split(',', ';')
            .Select(GameProfileService.CleanName).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase));
        FanMode = ValidFanMode(FanMode);
        WindowsPowerPlan = ValidPowerPlan(WindowsPowerPlan);
        if (GpuPowerLimitPercent is int limit) GpuPowerLimitPercent = Math.Clamp(limit, 40, 130);
    }

    private static string Short(string? value, int max)
    {
        string clean = (value ?? "").Trim();
        return clean.Length > max ? clean[..max] : clean;
    }
}

public static class Fmt
{
    /// <summary>Число по правилам языка интерфейса: 12,3 по-русски и 12.3 по-английски.</summary>
    public static string N(double value, string format = "0") => value.ToString(format, Loc.Culture);
    /// <summary>День, месяц и время в порядке, принятом в языке интерфейса.</summary>
    public static string DayTime(DateTime time) => time.ToString(Loc.Language switch
    {
        "en" => "MM/dd HH:mm",
        "zh" or "ja" => "MM'/'dd HH:mm",
        "ko" => "MM'.'dd HH:mm",
        "es" or "pt" or "fr" => "dd'/'MM HH:mm",
        _ => "dd'.'MM HH:mm",
    }, CultureInfo.InvariantCulture);
    /// <summary>Длительность: «45 с», «12 мин 5 с», «1,5 ч».</summary>
    public static string Duration(double seconds) =>
        seconds >= 3600 ? Loc.Format("{0:0.#} ч", seconds / 3600)
        : seconds >= 60 ? Loc.Format("{0} мин {1} с", (int)(seconds / 60), (int)(seconds % 60))
        : Loc.Format("{0} с", (int)Math.Round(seconds));
    public static double Clamp(double v, double min, double max) => v < min ? min : (v > max ? max : v);
    public static double Clamp01(double v) => Clamp(v, 0, 1);
}

/// <summary>Допустимые показатели и стили мини-полоски на панели задач Windows.</summary>
public static class TaskbarStripCatalog
{
    public static readonly string[] All = { "cpu", "gpu", "ram", "net", "ping", "fps" };
    public static readonly string[] Styles = { "aurora", "classic", "mono", "curve" };

    public static List<string> DefaultEnabled() => new() { "cpu", "gpu", "ram", "net", "fps" };

    /// <summary>Оставляет только известные показатели в каноническом порядке; null — набор по умолчанию.</summary>
    public static List<string> Normalize(IEnumerable<string>? values)
    {
        var wanted = (values ?? DefaultEnabled()).Select(v => (v ?? "").Trim().ToLowerInvariant()).ToHashSet();
        return All.Where(wanted.Contains).ToList();
    }
}
