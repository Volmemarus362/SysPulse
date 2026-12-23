namespace SysPulse.Services;

/// <summary>Собирает показания всех датчиков раз в секунду и хранит короткую историю для графиков.</summary>
public sealed class MonitorService : IDisposable
{
    public const int HistoryLength = 48;
    public const int DefaultIntervalMs = 1000;

    private readonly NvmlSensor _gpu = new();
    private readonly CpuSensor _cpu = new();
    private readonly MemorySensor _memory = new();
    private readonly HardwareInfo _hardware;
    private readonly DiskActivitySensor _diskActivity;
    private readonly HelperClient _helper = new();
    private readonly ProcessSampler _processes = new();
    private readonly double[] _cpuHistory = new double[HistoryLength];
    private readonly double[] _gpuHistory = new double[HistoryLength];
    private System.Threading.Timer? _timer;
    private int _intervalMs = DefaultIntervalMs;
    private int _tick;
    private bool _stopped;
    private string _fanMode = "auto";
    private int _fanManualPercent = 50;
    private double _fanMaxTempC = 80;
    private double _fanHysteresisC = 3;
    private int _fanLastApplied = -1;
    private double _fanCurveTemp;
    private string _fanStatus = "Автоуправление прошивки";

    public SensorSnapshot Latest { get; private set; } = new();
    public HardwareInfo Hardware => _hardware;
    public HelperClient Helper => _helper;
    public bool GpuSensorAvailable => _gpu.Available;
    public string GpuSensorStatus => _gpu.Status;
    public NvmlSensor Gpu => _gpu;
    public ProcessSampler Processes => _processes;
    public int TopProcessCount { get; set; } = 8;
    public string GpuFanMode => _fanMode;
    public string GpuFanStatus => _fanStatus;

    public event Action<SensorSnapshot>? Updated;

    public MonitorService()
    {
        _hardware = HardwareInfo.Load();
        _diskActivity = new DiskActivitySensor(_hardware.Disks.Select(d => d.Index));
    }

    public void Start()
    {
        // Два коротких замера подряд, чтобы уже на первом кадре была реальная загрузка ЦП.
        _cpu.Sample();
        Thread.Sleep(120);
        PrimeOnce();
        Latest = BuildSnapshot();
        Updated?.Invoke(Latest);
        _timer = new System.Threading.Timer(_ => Tick(), null, _intervalMs, _intervalMs);
    }

    /// <summary>Меняет частоту обновления датчиков на лету: 250, 500, 1000 или 2000 мс.</summary>
    public void SetInterval(int milliseconds)
    {
        int ms = (int)Math.Clamp(Math.Round(milliseconds / 250.0) * 250.0, 250, 2000);
        if (ms == _intervalMs) return;
        _intervalMs = ms;
        try { _timer?.Change(ms, ms); } catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Управление кулером NVIDIA через NVML. Auto — полный возврат прошивке. Quiet/Game/Max —
    /// температурная кривая с гистерезисом; Manual — фиксированный процент. При перегреве,
    /// потере датчика или выходе приложение всегда пытается вернуть Auto.
    /// </summary>
    public FanCommandResult SetGpuFanPolicy(string mode, int manualPercent, double maxTempC, double hysteresisC)
    {
        _fanManualPercent = Math.Clamp(manualPercent, 0, 100);
        _fanMaxTempC = Math.Clamp(maxTempC, 60, 95);
        _fanHysteresisC = Math.Clamp(hysteresisC, 0, 15);
        var cap = _gpu.GetFanControlCapability();
        if (mode == "auto")
        {
            _fanMode = "auto"; _fanLastApplied = -1; _fanStatus = "Автоуправление прошивки";
            var r = _gpu.SetFanAuto();
            _fanStatus = r.Ok ? "Авто: управление возвращено прошивке" : "Авто: " + r.Message;
            return r;
        }
        if (!cap.Supported) return new FanCommandResult(false, "Управление кулером недоступно: " + cap.Message, null);
        int target = TargetFanPercent(mode, _gpu.TryRead(out var gr) ? gr.TempC : 0, cap);
        var res = _gpu.SetFanManual(target);
        if (res.Ok)
        {
            _fanMode = mode; _fanLastApplied = res.AppliedPercent ?? target;
            _fanCurveTemp = gr.TempC;
            _fanStatus = mode == "manual" ? $"Вручную: {_fanLastApplied}%" : $"{FanModeLabel(mode)}: {_fanLastApplied}% (кривая по температуре)";
        }
        else
        {
            _fanMode = "auto"; _fanStatus = "Не удалось применить: " + res.Message;
        }
        return res;
    }

    private static string FanModeLabel(string mode) => mode switch { "quiet" => "Тихий", "game" => "Игровой", "max" => "Максимум", "manual" => "Вручную", _ => "Авто" };
    private static int TargetFanPercent(string mode, double tempC, FanControlCapability cap)
    {
        double p = mode switch
        {
            "max" => 100,
            "quiet" => tempC < 45 ? 30 : tempC < 55 ? 38 : tempC < 65 ? 50 : tempC < 75 ? 70 : tempC < 85 ? 88 : 100,
            "game" => tempC < 40 ? 35 : tempC < 50 ? 48 : tempC < 60 ? 62 : tempC < 70 ? 78 : tempC < 80 ? 92 : 100,
            _ => tempC,
        };
        return (int)Math.Round(Math.Clamp(p, cap.MinPercent, cap.MaxPercent));
    }

    private void GuardFan(SensorSnapshot s)
    {
        if (_fanMode == "auto") return;
        if (!s.GpuOk || !_gpu.Available)
        {
            // Канал потерян: пробуем вернуть auto, но не падаем, если драйвер сейчас недоступен.
            try { _gpu.SetFanAuto(); } catch { }
            _fanMode = "auto"; _fanLastApplied = -1;
            _fanStatus = "Авто: датчик GPU переподключается — ручной режим снят для безопасности";
            return;
        }
        if (s.GpuTemp >= _fanMaxTempC)
        {
            try { _gpu.SetFanAuto(); } catch { }
            _fanMode = "auto"; _fanLastApplied = -1;
            _fanStatus = $"Авто: перегрев {Fmt.N(Math.Round(s.GpuTemp))}°C ≥ {Fmt.N(_fanMaxTempC)}°C — управление возвращено прошивке";
            return;
        }
        if (_fanMode == "manual" || _fanMode == "max") return;
        if (Math.Abs(s.GpuTemp - _fanCurveTemp) < _fanHysteresisC) return;
        var cap = _gpu.GetFanControlCapability();
        if (!cap.Supported) { _fanMode = "auto"; return; }
        int target = TargetFanPercent(_fanMode, s.GpuTemp, cap);
        if (target == _fanLastApplied) { _fanCurveTemp = s.GpuTemp; return; }
        var r = _gpu.SetFanManual(target);
        if (r.Ok) { _fanLastApplied = r.AppliedPercent ?? target; _fanCurveTemp = s.GpuTemp; _fanStatus = $"{FanModeLabel(_fanMode)}: {_fanLastApplied}% при {Fmt.N(Math.Round(s.GpuTemp))}°C"; }
        else { _fanMode = "auto"; _fanStatus = "Кривая сброшена в авто: " + r.Message; try { _gpu.SetFanAuto(); } catch { } }
    }

    private void PrimeOnce()
    {
        _cpu.Sample();
        _memory.Sample();
        _gpu.TryRead(out _);
        try { _processes.TakeSnapshot(Math.Max(1, TopProcessCount)); } catch { }
    }

    private void Tick()
    {
        if (_stopped) return;
        try
        {
            _cpu.Sample();
            _memory.Sample();
            var snapshot = BuildSnapshot();
            Latest = snapshot;
            Updated?.Invoke(snapshot);
        }
        catch
        {
            // Один сбой датчика не должен ронять виджет.
        }
    }

    private SensorSnapshot BuildSnapshot()
    {
        _tick++;
        var s = new SensorSnapshot
        {
            Time = DateTime.Now,
            CpuName = _hardware.CpuName,
            CpuLoad = _cpu.Total,
            CpuCores = (double[])_cpu.Cores.Clone(),
            RamTotalGb = _memory.TotalGb,
            RamUsedGb = _memory.UsedGb,
            RamLoadPercent = _memory.LoadPercent,
            RamSpeedText = _hardware.RamSpeedText,
            RamConfigText = _hardware.RamConfigText,
            CpuTempC = null,
            FpsOk = false,
            FpsStatus = "помощник не запущен",
            BoardTempC = null,
            BoardStatus = "помощник не запущен",
        };

        var health = _gpu.Health;
        s.GpuHealth = health;
        s.GpuRecovering = _gpu.IsRecovering;
        s.GpuRecoveryAttempts = _gpu.RecoveryAttempts;
        s.GpuLastSuccess = _gpu.LastSuccess;
        s.GpuDriverVersion = _gpu.DriverVersion;
        if (_gpu.TryRead(out var g))
        {
            s.GpuOk = true;
            s.GpuName = string.IsNullOrWhiteSpace(g.Name) ? "NVIDIA GPU" : g.Name;
            s.GpuStatus = "NVML · " + _gpu.DriverVersion;
            s.GpuDriverVersion = _gpu.DriverVersion;
            s.GpuLoad = g.Load;
            s.GpuTemp = g.TempC;
            s.GpuTempSensorAvailable = g.TempC > 0;
            s.GpuMemUsedMb = g.MemUsedMb;
            s.GpuMemTotalMb = g.MemTotalMb;
            s.GpuPowerW = g.PowerW;
            s.GpuFanPercent = g.FanPercent;
            s.GpuFanRpm = g.FanRpm;
            s.GpuFanCount = g.FanCount;
            s.GpuFanPercents = g.FanPercents ?? Array.Empty<double>();
            s.GpuClockMhz = g.ClockMhz;
            s.GpuClockGraphicsMhz = g.ClockGraphicsMhz;
            s.GpuClockMemMhz = g.ClockMemMhz;
            s.GpuClockMaxGraphicsMhz = g.ClockMaxGraphicsMhz;
            s.GpuClockMaxMemMhz = g.ClockMaxMemMhz;
            s.GpuPowerLimitW = g.PowerLimitW;
            s.GpuPowerMinW = g.PowerMinW;
            s.GpuPowerMaxW = g.PowerMaxW;
            s.GpuPowerDefaultW = g.PowerDefaultW;
            s.GpuEnforcedPowerLimitW = g.EnforcedPowerLimitW;
            s.GpuThermalSlowdownC = g.ThermalSlowdownTempC;
            s.GpuShutdownTempC = g.ShutdownTempC;
            s.GpuThrottleReasons = g.ThrottleReasons;
            s.GpuThrottleThermal = g.Thermal || g.SwThermal;
            s.GpuThrottlePower = g.Power;
            s.GpuThrottleReliability = g.Reliability;
            s.GpuThrottleApplications = g.ApplicationsClocksSetting;
            s.GpuThrottleHardware = g.HwSlowdown || g.HwThermalSlowdown || g.HwPowerBrakeSlowdown;
            s.GpuThrottleIdle = g.GpuIdle;
            var tr = new List<string>();
            if (s.GpuThrottleThermal) tr.Add("GPU_THERMAL");
            if (g.Power) tr.Add("GPU_POWER");
            if (g.SwPowerCap) tr.Add("SW_POWER_CAP");
            if (g.HwSlowdown) tr.Add("HW_SLOWDOWN");
            if (g.HwThermalSlowdown) tr.Add("HW_THERMAL");
            if (g.ApplicationsClocksSetting) tr.Add("APP_CLOCKS");
            if (g.SyncBoost) tr.Add("SYNC_BOOST");
            if (g.Reliability) tr.Add("RELIABILITY");
            s.GpuThrottleText = tr.Count == 0 ? "нет ограничений" : string.Join(" · ", tr);
            GuardFan(s);
        }
        else
        {
            s.GpuStatus = _gpu.Status;
        }

        try
        {
            var ps = _processes.TakeSnapshot(Math.Max(1, TopProcessCount));
            s.TopProcesses = ps.TopCpu;
            s.TopProcessesGpu = ps.TopGpu;
            s.ProcessGpuAvailable = ps.GpuAvailable;
        }
        catch { }

        // История для спарклайнов: сдвигаем влево и добавляем свежее значение.
        Array.Copy(_cpuHistory, 1, _cpuHistory, 0, HistoryLength - 1);
        Array.Copy(_gpuHistory, 1, _gpuHistory, 0, HistoryLength - 1);
        _cpuHistory[^1] = s.CpuLoad;
        _gpuHistory[^1] = s.GpuOk ? s.GpuLoad : 0;
        s.CpuHistory = (double[])_cpuHistory.Clone();
        s.GpuHistory = (double[])_gpuHistory.Clone();

        // Накопители: модели/буквы из WMI + активность из счётчиков.
        var disks = new List<DiskReading>();
        foreach (var meta in _hardware.Disks)
        {
            disks.Add(new DiskReading
            {
                Index = meta.Index,
                Letters = meta.Letters,
                Letter = string.IsNullOrEmpty(meta.Letter) ? "?" : meta.Letter,
                Model = meta.Model,
                ShortModel = ShortenModel(meta.Model),
                TempC = null,
                ActivityPercent = _diskActivity.Read(meta.Index),
            });
        }
        s.Disks = disks;

        // Показания повышенного помощника: температуры ЦП/платы/накопителей и FPS.
        var hp = _helper.Payload;
        if (hp != null)
        {
            s.HardwareInventory = hp.HardwareInventory?.ToList() ?? new List<string>();
            if (hp.GpuHotspotC is > 0 and < 150) s.GpuHotspotC = hp.GpuHotspotC;
            if (hp.CpuTempC is > 0 and < 130) s.CpuTempC = hp.CpuTempC;
            s.CpuTempStatus = s.CpuTempC.HasValue ? "Tctl/Tdie" : "нет датчика ЦП";
            if (hp.BoardTempC is > 0 and < 130)
            {
                s.BoardTempC = hp.BoardTempC;
                s.BoardFromHelper = true;
                s.BoardStatus = "Датчик материнской платы";
            }
            else
            {
                s.BoardStatus = "нет датчика";
            }

            if (hp.FpsAvailable && hp.Fps is > 0.5)
            {
                s.FpsOk = true;
                s.Fps = hp.Fps.Value;
                s.FpsLabel = hp.FpsApp;
                s.FpsAppIcon = AppIconResolver.Resolve(hp.FpsApp, hp.FpsAppPath);
                s.FpsStatus = "";
            }
            else
            {
                string err = hp.FpsError ?? "";
                if (err.Length == 0) s.FpsStatus = "нет активной игры";
                else if (err.Contains("access denied", StringComparison.OrdinalIgnoreCase) ||
                         err.Contains("administrative privileges", StringComparison.OrdinalIgnoreCase) ||
                         err.Contains("Performance Log", StringComparison.OrdinalIgnoreCase))
                    s.FpsStatus = "нужен помощник";
                else if (err.Contains("не найден", StringComparison.OrdinalIgnoreCase))
                    s.FpsStatus = "PresentMon не найден";
                else s.FpsStatus = "ошибка захвата FPS";
            }

            // Сопоставляем накопители LHM с дисками из WMI по нормализованной модели.
            var pool = hp.Disks.Where(d => d.TempC is > 0 and < 130).ToList();
            foreach (var disk in disks)
            {
                string key = NormalizeModel(disk.Model);
                string? letters = NormalizeModel(metaLetters(disk.Index));
                var match = pool.FirstOrDefault(d =>
                {
                    string n = NormalizeModel(d.Name);
                    return n.Length > 0 && key.Length > 0 && (n == key || n.Contains(key) || key.Contains(n) || (letters.Length > 0 && n == letters));
                });
                if (match != null)
                {
                    disk.TempC = match.TempC;
                    disk.TempFromHelper = true;
                    pool.Remove(match);
                }
            }
            // Если имена не совпали, но число дисков одинаковое — берём по порядку.
            if (pool.Count == disks.Count && disks.All(d => !d.TempC.HasValue))
            {
                for (int i = 0; i < disks.Count; i++)
                {
                    disks[i].TempC = pool[i].TempC;
                    disks[i].TempFromHelper = true;
                }
            }
        }
        return s;

        string metaLetters(int index) => _hardware.Disks.FirstOrDefault(d => d.Index == index)?.Letter ?? "";
    }

    private static string NormalizeModel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var chars = value.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray();
        return new string(chars);
    }

    private static string ShortenModel(string model)
    {
        var m = (model ?? "").Trim();
        if (m.Length == 0) return "Накопитель";
        return m;
    }

    public void Dispose()
    {
        _stopped = true;
        try { _timer?.Dispose(); } catch { }
        _diskActivity.Dispose();
        if (_fanMode != "auto") { try { _gpu.SetFanAuto(); } catch { } _fanMode = "auto"; }
        _gpu.Dispose();
        _processes.Dispose();
        _helper.Dispose();
    }
}
