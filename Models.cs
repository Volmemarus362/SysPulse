using System.Globalization;
using System.Windows.Media;
using SysPulse.Services;

namespace SysPulse;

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
        new(MetricKind.CpuCores, "Загрузка по ядрам",        "Мини-диаграммы для каждого из 16 потоков",     "cpu",     "CORE"),
        new(MetricKind.RamUsage, "Загрузка ОЗУ",             "Занято и всего оперативной памяти",            "ram",     "RAM"),
        new(MetricKind.RamSpeed, "Скорость ОЗУ",             "Частота и конфигурация модулей памяти",        "ram",     "RAM"),
        new(MetricKind.Fps,      "FPS в игре",               "Кадры в секунду активной игры",                "fps",     "FPS"),
        new(MetricKind.SsdTemp,  "Температура SSD",          "Температура каждого накопителя",               "storage", "SSD"),
        new(MetricKind.SsdLoad,  "Загрузка SSD",             "Активность каждого накопителя в процентах",    "storage", "SSD"),
        new(MetricKind.MoboTemp, "Температура мат. платы",   "Датчик материнской платы",                     "board",   "MB"),
    };

    private static readonly Dictionary<MetricKind, MetricInfo> Map = All.ToDictionary(m => m.Kind);

    public static MetricInfo Get(MetricKind kind) => Map[kind];

    public static readonly MetricKind[] DefaultEnabledOrder =
    {
        MetricKind.GpuLoad, MetricKind.GpuTemp, MetricKind.GpuHotspot, MetricKind.GpuMemory, MetricKind.GpuPower,
        MetricKind.CpuLoad, MetricKind.CpuTemp, MetricKind.CpuCores,
        MetricKind.RamUsage, MetricKind.RamSpeed, MetricKind.Fps,
        MetricKind.SsdTemp, MetricKind.SsdLoad, MetricKind.MoboTemp,
    };

    public static readonly string[] DefaultDisabled = { nameof(MetricKind.GpuMemory), nameof(MetricKind.GpuPower) };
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
    /// <summary>Компактный режим: только шапка SysPulse и показатели FPS / GPU / CPU.</summary>
    public bool Compact { get; set; } = false;
    /// <summary>Язык интерфейса: ru, en или zh.</summary>
    public string Language { get; set; } = "ru";
    /// <summary>Индексы накопителей, скрытых пользователем (пустой список — показывать все).</summary>
    public List<int> HiddenDisks { get; set; } = new();
    /// <summary>Показывать температуры ГП и ЦП рядом с загрузкой в компактной полоске.</summary>
    public bool CompactShowTemps { get; set; } = false;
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
    public List<string> DisabledMetrics { get; set; } = MetricCatalog.DefaultDisabled.ToList();
    public double BackgroundOpacity { get; set; } = 0.94;
    public bool ClickThrough { get; set; } = false;
    public bool Topmost { get; set; } = true;
    public bool AutoStart { get; set; } = false;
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
    public string LastCsvDirectory { get; set; } = "";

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
        PollIntervalMs = PollIntervalMs <= 0 ? 1000 : (int)Math.Clamp(Math.Round(PollIntervalMs / 250.0) * 250.0, 250, 2000);
        WindowWidth = ClampSize(WindowWidth, 140, 5000);
        WindowHeight = ClampSize(WindowHeight, 110, 5000);
        CompactWidth = ClampSize(CompactWidth, 340, 660);
        CompactHeight = ClampSize(CompactHeight, 40, 60);
        var valid = new HashSet<string>(Enum.GetNames<MetricKind>());
        MetricOrder = (MetricOrder ?? new List<string>()).Where(valid.Contains).Distinct().ToList();
        foreach (var k in Enum.GetValues<MetricKind>())
        {
            if (!MetricOrder.Contains(k.ToString())) MetricOrder.Add(k.ToString());
        }
        // Порядок, выбранный пользователем стрелками, сохраняется как есть.
        // Новые показатели добавляются в конец; начальный порядок уже сгруппирован в MetricCatalog.
        DisabledMetrics = (DisabledMetrics ?? new List<string>()).Where(valid.Contains).Distinct().ToList();
        if (BackgroundOpacity is < 0.35 or > 1.0) BackgroundOpacity = 0.94;
        if (TrayIconMode is not ("default" or "gpu_temp" or "cpu_temp" or "ram")) TrayIconMode = "gpu_temp";
        if (string.IsNullOrWhiteSpace(HotkeySettings)) HotkeySettings = "Ctrl+Alt+S";
        if (string.IsNullOrWhiteSpace(HotkeyClickThrough)) HotkeyClickThrough = "Ctrl+Alt+L";
        HotkeyToggleCompact = string.IsNullOrWhiteSpace(HotkeyToggleCompact) ? "Ctrl+Alt+H" : HotkeyToggleCompact.Trim();
        HotkeySettings = HotkeySettings.Trim(); HotkeyClickThrough = HotkeyClickThrough.Trim();
        HistoryMinutes = Math.Clamp(HistoryMinutes <= 0 ? 30 : HistoryMinutes, 1, 720);
            TopProcessCount = Math.Clamp(TopProcessCount <= 0 ? 8 : TopProcessCount, 1, 20);
        if (FanMode is not ("auto" or "manual" or "quiet" or "game" or "max")) FanMode = "auto";
        FanManualPercent = Math.Clamp(FanManualPercent, 0, 100);
        FanHysteresisC = Math.Clamp(FanHysteresisC, 0, 15);
        FanMaxTempC = Math.Clamp(FanMaxTempC <= 0 ? 80 : FanMaxTempC, 60, 95);
        FanSelectedId ??= "";
        LastCsvDirectory ??= "";
        MetricOrderIndex = MetricOrder.Select((s, i) => (s, i)).ToDictionary(x => x.s, x => x.i);
    }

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
    public string GpuName { get; set; } = "GeForce RTX 3070";
    public string GpuStatus { get; set; } = "";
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
    public int GpuFanCount { get; set; }
    public double[] GpuFanPercents { get; set; } = Array.Empty<double>();
    public bool GpuTempSensorAvailable { get; set; }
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
    public bool ProcessGpuAvailable { get; set; }

    // CPU
    public string CpuName { get; set; } = "Ryzen 7 5700G";
    public double CpuLoad { get; set; }
    public double[] CpuCores { get; set; } = Array.Empty<double>();
    public double? CpuTempC { get; set; }
    public string CpuTempStatus { get; set; } = "помощник не запущен";

    // RAM
    public double RamTotalGb { get; set; }
    public double RamUsedGb { get; set; }
    public double RamLoadPercent { get; set; }
    public string RamSpeedText { get; set; } = "—";
    public string RamConfigText { get; set; } = "";

    // FPS
    public bool FpsOk { get; set; }
    public double Fps { get; set; }
    public string FpsLabel { get; set; } = "";
    public string FpsStatus { get; set; } = "помощник не запущен";
    /// <summary>Иконка процесса, чьи кадры сейчас измеряются (только для отрисовки, не для протокола помощника).</summary>
    public ImageSource? FpsAppIcon { get; set; }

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
        return n;
    }
}

public static class Fmt
{
    public static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
    public static string N(double value, string format = "0") => value.ToString(format, Ru);
    public static double Clamp(double v, double min, double max) => v < min ? min : (v > max ? max : v);
    public static double Clamp01(double v) => Clamp(v, 0, 1);
}
