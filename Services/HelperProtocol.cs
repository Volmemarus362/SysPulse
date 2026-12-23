namespace SysPulse.Services;

/// <summary>Показания GPU из LibreHardwareMonitor (повышенный помощник) — опора для AMD Radeon и Intel Arc.</summary>
public sealed class HelperGpuReading
{
    public string Name { get; set; } = "";
    public string Vendor { get; set; } = "";
    public double? Load { get; set; }
    public double? TempC { get; set; }
    public double? HotspotC { get; set; }
    public double? MemUsedMb { get; set; }
    public double? MemTotalMb { get; set; }
    public double? PowerW { get; set; }
    public double? FanPercent { get; set; }
    public double? FanRpm { get; set; }
    public double? ClockGraphicsMhz { get; set; }
    public double? ClockMemMhz { get; set; }
}

/// <summary>Одно показание повышенного помощника датчиков (JSON-строка в named pipe).</summary>
public sealed class SensorPayload
{
    public double? CpuTempC { get; set; }
    public string CpuTempSource { get; set; } = "";
    public double? BoardTempC { get; set; }
    public string BoardTempSource { get; set; } = "";
    /// <summary>Горячая точка GPU из LHM (NVML этого датчика не отдаёт); null — датчик не поддерживается.</summary>
    public double? GpuHotspotC { get; set; }
    /// <summary>Полные показания GPU из LHM (для AMD/Intel и как резерв для NVIDIA).</summary>
    public HelperGpuReading? Gpu { get; set; }
    /// <summary>Автоопределённые компоненты: CPU, плата, SuperIO, GPU, накопители.</summary>
    public List<string> HardwareInventory { get; set; } = new();
    public List<HelperDiskTemp> Disks { get; set; } = new();
    public bool FpsAvailable { get; set; }
    public double? Fps { get; set; }
    public double? FrametimeMs { get; set; }
    public double? Low1Fps { get; set; }
    public double? Low01Fps { get; set; }
    public double? GpuBusyMs { get; set; }
    public double? WorstFrameMs { get; set; }
    public int StutterCountDelta { get; set; }
    /// <summary>Последние кадры интервала — только для мини-графика.</summary>
    public double[]? RecentFrameTimesMs { get; set; }
    /// <summary>
    /// Все кадры с прошлого показания (не больше <see cref="FpsTracker.MaxIntervalFrames"/>) — для отчёта сессии.
    /// null — помощник прежней версии их не передаёт; пустой массив — новых кадров не было.
    /// </summary>
    public double[]? FrameTimesMs { get; set; }
    public string FpsApp { get; set; } = "";
    /// <summary>Полный путь к exe активного приложения — нужен основному процессу для значка.</summary>
    public string FpsAppPath { get; set; } = "";
    /// <summary>Техническая причина отсутствия FPS (на английском); пользователю её объясняет MonitorService.</summary>
    public string FpsError { get; set; } = "";
    /// <summary>Что не так с датчиками; пусто — всё читается.</summary>
    public LocText Status { get; set; }

    private const int MaxRecentFrames = MonitorService.HistoryLength;

    /// <summary>
    /// Склеивает два показания подряд: датчики берутся из нового, а то, что относится к интервалу (кадры, фризы, худший кадр), складывается.
    /// null — кадры принадлежат разным программам, и в одно показание их сводить нельзя. Исходные объекты не меняются.
    /// </summary>
    internal static SensorPayload? Merge(SensorPayload older, SensorPayload newer)
    {
        var merged = (SensorPayload)newer.MemberwiseClone();
        if (!older.FpsAvailable) return merged;
        if (!newer.FpsAvailable)
        {
            merged.FpsAvailable = true;
            merged.Fps = older.Fps;
            merged.FrametimeMs = older.FrametimeMs;
            merged.Low1Fps = older.Low1Fps;
            merged.Low01Fps = older.Low01Fps;
            merged.GpuBusyMs = older.GpuBusyMs;
            merged.WorstFrameMs = older.WorstFrameMs;
            merged.StutterCountDelta = older.StutterCountDelta;
            merged.RecentFrameTimesMs = older.RecentFrameTimesMs;
            merged.FrameTimesMs = older.FrameTimesMs;
            merged.FpsApp = older.FpsApp;
            merged.FpsAppPath = older.FpsAppPath;
            merged.FpsError = older.FpsError;
            return merged;
        }
        if (!string.Equals(older.FpsApp, newer.FpsApp, StringComparison.OrdinalIgnoreCase)) return null;
        merged.StutterCountDelta = older.StutterCountDelta + newer.StutterCountDelta;
        merged.WorstFrameMs = older.WorstFrameMs > newer.WorstFrameMs ? older.WorstFrameMs : newer.WorstFrameMs ?? older.WorstFrameMs;
        merged.RecentFrameTimesMs = Join(older.RecentFrameTimesMs, newer.RecentFrameTimesMs, MaxRecentFrames);
        merged.FrameTimesMs = Join(older.FrameTimesMs, newer.FrameTimesMs, FpsTracker.MaxIntervalFrames);
        return merged;
    }

    private static double[]? Join(double[]? older, double[]? newer, int max)
    {
        if (older == null || newer == null) return newer ?? older;
        double[] all = [.. older, .. newer];
        return all.Length > max ? all[^max..] : all;
    }
}

/// <summary>
/// Показания, которые получатель ещё не забрал. Соседние склеиваются, поэтому медленный получатель
/// не теряет кадры, а очередь не растёт: отдельно хранятся только показания с разными играми.
/// </summary>
internal sealed class PayloadQueue
{
    private const int Capacity = 8;
    private readonly List<SensorPayload> _items = new();

    public void Add(SensorPayload payload)
    {
        lock (_items)
        {
            if (_items.Count > 0 && SensorPayload.Merge(_items[^1], payload) is { } merged) _items[^1] = merged;
            else _items.Add(payload);
            if (_items.Count > Capacity) _items.RemoveAt(0);
        }
    }

    public SensorPayload? Take()
    {
        lock (_items)
        {
            if (_items.Count == 0) return null;
            var first = _items[0];
            _items.RemoveAt(0);
            return first;
        }
    }

    public void Clear()
    {
        lock (_items) _items.Clear();
    }
}

public sealed class HelperDiskTemp
{
    public string Name { get; set; } = "";
    public double? TempC { get; set; }
}

public static class HelperProtocol
{
    public const string PipeName = "SysPulse.Sensors.Helper.v1";
    public const string HelperArgument = "--helper";
}
