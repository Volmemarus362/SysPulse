using SysPulse.Services.Fans;

namespace SysPulse.Services;

/// <summary>Собирает показания всех датчиков раз в секунду и хранит короткую историю для графиков.</summary>
public sealed class MonitorService : IDisposable
{
    public const int HistoryLength = 48;
    public const int DefaultIntervalMs = 1000;

    private readonly NvmlSensor _gpu = new();
    private readonly FallbackGpuSensor _fallbackGpu = new();
    private readonly NetworkSensor _network = new();
    private readonly CpuSensor _cpu = new();
    private readonly MemorySensor _memory = new();
    private readonly HardwareInfo _hardware;
    private readonly DiskActivitySensor _diskActivity;
    private readonly HelperClient _helper = new();
    private readonly ProcessSampler _processes = new();
    private readonly double[] _cpuHistory = new double[HistoryLength];
    private readonly double[] _gpuHistory = new double[HistoryLength];
    private readonly double[] _frametimeHistory = new double[HistoryLength];
    private System.Threading.Timer? _timer;
    private int _intervalMs = DefaultIntervalMs;
    private int _tick;
    private volatile bool _stopped;
    private int _ticking;
    private int _fanStepRunning;
    private readonly GpuFanSupervisor _fan;
    private readonly object _commandSync = new();
    private Task _commands = Task.CompletedTask;
    private SensorPayload? _lastFpsPayload;

    public SensorSnapshot Latest { get; private set; } = new();
    public HardwareInfo Hardware => _hardware;
    public HelperClient Helper => _helper;
    public bool GpuSensorAvailable => _gpu.Available || _fallbackGpu.Available;
    public LocText GpuSensorStatus => _gpu.Status;
    public NvmlSensor Gpu => _gpu;
    public NetworkSensor Network => _network;
    public ProcessSampler Processes => _processes;
    public int TopProcessCount { get; set; } = 8;
    /// <summary>Действующий режим кулера GPU; "auto" — управляет прошивка.</summary>
    public string GpuFanMode => _fan.Mode;
    public LocText GpuFanStatus => _fan.Status;
    public LocText GpuPowerLimitStatus => _fan.PowerLimitStatus;

    public event Action<SensorSnapshot>? Updated;

    public MonitorService()
    {
        _hardware = HardwareInfo.Load();
        _diskActivity = new DiskActivitySensor(_hardware.Disks.Select(d => d.Index));
        _fan = new GpuFanSupervisor(_gpu, () => _helper.IsConnected, SendGpuHelperCommand);
    }

    public void Start()
    {
        // Два коротких замера подряд, чтобы уже на первом кадре была реальная загрузка ЦП.
        _cpu.Sample();
        // Счётчику загрузки GPU тоже нужны два замера; без NVIDIA он — основной источник.
        if (!_gpu.TryRead(out _)) _fallbackGpu.TryRead(out _);
        Thread.Sleep(FallbackGpuSensor.MinSampleMs + 20);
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
    /// Включает режим кулера NVIDIA. Команды выполняются по очереди в фоне: ответ помощника занимает до пары секунд.
    /// <paramref name="waitForHelper"/> — режим из автозапуска: если помощник ещё не подключён, дождаться его.
    /// </summary>
    public Task<FanCommandResult> SetGpuFanPolicyAsync(GpuFanPolicy policy, bool waitForHelper = false) =>
        EnqueueCommand(() => _fan.SetPolicy(policy, ReadFanInputs(), waitForHelper));

    /// <summary>Лимит мощности GPU в процентах от штатного; null — вернуть штатный. <paramref name="waitForHelper"/> — дождаться помощника, если его нет.</summary>
    public Task<FanCommandResult> SetGpuPowerLimitPercentAsync(int? percent, bool waitForHelper = false) =>
        EnqueueCommand(() => _fan.SetPowerLimitPercent(percent, _gpu.TryRead(out var reading) ? reading : null, waitForHelper));

    /// <summary>Аварийное завершение: вернуть кулер прошивке, пока процесс ещё жив.</summary>
    public void ReleaseFanOnCrash() => _fan.Close();

    /// <summary>Действующий лимит мощности в процентах от штатного; null — видеокарта его не сообщает.</summary>
    public static int? CurrentPowerLimitPercent(SensorSnapshot s) =>
        s.GpuPowerDefaultW > 0 && s.GpuPowerLimitW > 0 ? (int)Math.Round(s.GpuPowerLimitW * 100.0 / s.GpuPowerDefaultW) : null;

    private Task<FanCommandResult> EnqueueCommand(Func<FanCommandResult> command)
    {
        lock (_commandSync)
        {
            var next = _commands.ContinueWith(_ =>
            {
                try { return command(); }
                catch (Exception ex) { return new FanCommandResult(false, LocText.From(ex), null); }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            _commands = next;
            return next;
        }
    }

    private GpuFanInputs ReadFanInputs()
    {
        bool ok = _gpu.TryRead(out var reading);
        return new GpuFanInputs(ok, ok ? reading.TempC : 0, Latest.GpuHotspotC, Latest.CpuTempC);
    }

    private static GpuHelperReply SendGpuHelperCommand(FanCommandRequest request)
    {
        bool reached = false;
        try
        {
            using var client = new FanControlClient(FanProtocol.GpuControlPipeName);
            client.ConnectAsync(TimeSpan.FromMilliseconds(800)).GetAwaiter().GetResult();
            reached = true;
            var response = client.SendAsync(request, TimeSpan.FromMilliseconds(1500)).GetAwaiter().GetResult();
            return new GpuHelperReply(true, response, response.Error);
        }
        catch (TimeoutException)
        {
            return new GpuHelperReply(reached, null, "Помощник ещё не готов принимать команды кулера");
        }
        catch (Exception ex)
        {
            return new GpuHelperReply(reached, null, LocText.From(ex));
        }
    }

    /// <summary>Сверка режима кулера после замера. В фоне и не более одной за раз, чтобы помощник не тормозил датчики.</summary>
    private void StepFan(GpuFanInputs inputs)
    {
        if (Interlocked.CompareExchange(ref _fanStepRunning, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            try { if (!_stopped) _fan.Step(inputs); }
            catch { /* сбой одной сверки не должен ронять мониторинг: следующий замер повторит её */ }
            finally { Interlocked.Exchange(ref _fanStepRunning, 0); }
        });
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
        if (_stopped || Interlocked.CompareExchange(ref _ticking, 1, 0) != 0) return;
        try
        {
            if (PotatoMode)
            {
                var light = BuildPotatoSnapshot();
                Latest = light;
                Updated?.Invoke(light);
                return;
            }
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
        finally { Interlocked.Exchange(ref _ticking, 0); }
    }

    public bool PotatoMode { get; set; }

    /// <summary>
    /// Режим картошки: только FPS, загрузка/температура ЦП и ГП. Без перечисления процессов, сети, дисков и RAM.
    /// Помощник уже измеряет температуры и кадры для всех режимов, поэтому готовые данные просто переносим в снимок.
    /// </summary>
    private SensorSnapshot BuildPotatoSnapshot()
    {
        _tick++;
        _cpu.Sample();
        var s = new SensorSnapshot
        {
            Time = DateTime.Now,
            CpuName = _hardware.CpuName,
            CpuLoad = _cpu.Total,
            CpuCores = Array.Empty<double>(),
            CpuTempC = null,
            CpuTempStatus = "нет датчика ЦП",
            FpsOk = false,
            FpsStatus = "помощник не запущен",
        };

        s.GpuHealth = _gpu.Health;
        s.GpuRecovering = _gpu.IsRecovering;
        s.GpuRecoveryAttempts = _gpu.RecoveryAttempts;
        s.GpuLastSuccess = _gpu.LastSuccess;
        s.GpuDriverVersion = _gpu.DriverVersion;
        if (_gpu.TryRead(out var g))
        {
            s.GpuOk = true;
            s.GpuVendor = "NVIDIA";
            s.GpuName = string.IsNullOrWhiteSpace(g.Name) ? "NVIDIA GPU" : g.Name;
            s.GpuStatus = new LocText("NVML · {0}", _gpu.DriverVersion);
            s.GpuLoad = g.Load;
            s.GpuTemp = g.TempC;
            s.GpuTempSensorAvailable = g.TempC > 0;
        }
        else s.GpuStatus = _gpu.Status;

        Array.Copy(_cpuHistory, 1, _cpuHistory, 0, HistoryLength - 1);
        Array.Copy(_gpuHistory, 1, _gpuHistory, 0, HistoryLength - 1);
        _cpuHistory[^1] = s.CpuLoad;
        _gpuHistory[^1] = s.GpuOk ? s.GpuLoad : 0;
        s.CpuHistory = (double[])_cpuHistory.Clone();
        s.GpuHistory = (double[])_gpuHistory.Clone();

        var hp = _helper.Payload;
        if (hp != null)
        {
            if (hp.CpuTempC is > 0 and < 130) s.CpuTempC = hp.CpuTempC;
            s.CpuTempStatus = s.CpuTempC.HasValue ? "Tctl/Tdie" : "нет датчика ЦП";
            var fresh = _helper.TakePending();
            _lastFpsPayload = fresh ?? _lastFpsPayload ?? hp;
            ApplyFps(s, _lastFpsPayload, fresh != null, _frametimeHistory);
            if (s.FpsOk) s.FpsAppIcon = AppIconResolver.Resolve(_lastFpsPayload.FpsApp, _lastFpsPayload.FpsAppPath);
        }
        else _lastFpsPayload = null;
        return s;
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
        bool nvmlOk = _gpu.TryRead(out var g);
        double nvmlTempC = nvmlOk ? g.TempC : 0;
        if (nvmlOk)
        {
            s.GpuOk = true;
            s.GpuVendor = "NVIDIA";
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
            s.GpuFanRpmKnown = g.FanRpmKnown;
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
            if (g.HwSlowdown) tr.Add("HW_SLOWDOWN");
            if (g.HwThermalSlowdown) tr.Add("HW_THERMAL");
            if (g.ApplicationsClocksSetting) tr.Add("APP_CLOCKS");
            if (g.SyncBoost) tr.Add("SYNC_BOOST");
            if (g.Reliability) tr.Add("RELIABILITY");
            s.GpuThrottleText = tr.Count == 0 ? "нет ограничений" : string.Join(" · ", tr);
        }
        else
        {
            s.GpuStatus = _gpu.Status;
        }

        // Сеть и пинг (работает без прав администратора).
        var net = _network.Sample();
        s.NetOk = net.NetworkAvailable;
        s.NetDownMbps = net.DownloadMbps;
        s.NetUpMbps = net.UploadMbps;
        s.NetAdapterName = net.AdapterName;
        s.PingOk = net.PingOk;
        s.PingMs = net.PingMs;
        s.JitterMs = net.JitterMs;
        s.PacketLossPercent = net.PacketLossPercent;
        s.PingHost = net.PingHost;

        try
        {
            var ps = _processes.TakeSnapshot(Math.Max(1, TopProcessCount));
            s.TopProcesses = ps.TopCpu;
            s.TopProcessesGpu = ps.TopGpu;
            s.TopProcessesRam = ps.TopRam;
            s.ProcessGpuAvailable = ps.GpuAvailable;
        }
        catch { }

        // Показания повышенного помощника: температуры ЦП/платы/накопителей, AMD/Intel GPU и FPS.
        var hp = _helper.Payload;
        if (!s.GpuOk)
        {
            ApplyNonNvidiaGpuFallback(s, hp?.Gpu);
        }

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

            // Датчики — из самого свежего показания, а FPS — из всех, что пришли с прошлого замера: их кадры и фризы сложены.
            var fresh = _helper.TakePending();
            _lastFpsPayload = fresh ?? _lastFpsPayload ?? hp;
            ApplyFps(s, _lastFpsPayload, fresh != null, _frametimeHistory);
            if (s.FpsOk) s.FpsAppIcon = AppIconResolver.Resolve(_lastFpsPayload.FpsApp, _lastFpsPayload.FpsAppPath);

            // Сопоставляем накопители LHM с дисками из WMI по нормализованной модели.
            var pool = (hp.Disks ?? new()).Where(d => d.TempC is > 0 and < 130).ToList();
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
        else _lastFpsPayload = null;
        // После данных помощника, чтобы кривые по CPU, Hotspot и Max(CPU, GPU) видели реальные температуры.
        // При потере NVML — тоже: защита обязана вернуть кулер прошивке, а запасной источник (LHM/WMI) её не заменяет.
        StepFan(new GpuFanInputs(nvmlOk, nvmlTempC, s.GpuHotspotC, s.CpuTempC));
        return s;

        string metaLetters(int index) => _hardware.Disks.FirstOrDefault(d => d.Index == index)?.Letter ?? "";
    }

    /// <summary>
    /// Переносит FPS из показания помощника в снимок. <paramref name="fresh"/> — показание новое: только тогда его кадры
    /// и фризы попадают в снимок, иначе при частом опросе они посчитались бы несколько раз.
    /// </summary>
    internal static void ApplyFps(SensorSnapshot s, SensorPayload p, bool fresh, double[] frametimeHistory)
    {
        if (p.FpsAvailable && p.Fps is > 0.5)
        {
            s.FpsOk = true;
            s.Fps = p.Fps.Value;
            s.FrametimeMs = p.FrametimeMs;
            s.Low1Fps = p.Low1Fps;
            s.Low01Fps = p.Low01Fps;
            s.GpuBusyMs = p.GpuBusyMs;
            s.WorstFrameMs = p.WorstFrameMs;
            s.BottleneckLabel = ClassifyBottleneck(p.FrametimeMs, p.GpuBusyMs);
            s.FpsLabel = p.FpsApp ?? "";
            s.FpsStatus = "";
            if (fresh)
            {
                s.StutterCountDelta = p.StutterCountDelta;
                // Помощник прежней версии присылает лишь последние 16 кадров секунды: отчёт по ним был бы неверным,
                // поэтому тогда сессия считается по секундным FPS.
                s.NewFrameTimesMs = p.FrameTimesMs ?? Array.Empty<double>();
                foreach (double ft in p.RecentFrameTimesMs ?? Array.Empty<double>())
                {
                    Array.Copy(frametimeHistory, 1, frametimeHistory, 0, frametimeHistory.Length - 1);
                    frametimeHistory[^1] = ft;
                }
            }
        }
        else
        {
            string err = p.FpsError ?? "";
            if (err.Length == 0) s.FpsStatus = "нет активной игры";
            else if (err.Contains("access denied", StringComparison.OrdinalIgnoreCase) ||
                     err.Contains("administrative privileges", StringComparison.OrdinalIgnoreCase) ||
                     err.Contains("Performance Log", StringComparison.OrdinalIgnoreCase))
                s.FpsStatus = "нужен помощник";
            else if (err.StartsWith(FpsTracker.PresentMonMissing, StringComparison.OrdinalIgnoreCase))
                s.FpsStatus = "PresentMon не найден";
            else s.FpsStatus = "ошибка захвата FPS";
        }
        s.FrametimeHistory = (double[])frametimeHistory.Clone();
    }

    private void ApplyNonNvidiaGpuFallback(SensorSnapshot s, HelperGpuReading? lhmGpu)
    {
        ApplyGpuFallback(s, lhmGpu, _fallbackGpu.TryRead(out var wmi) ? wmi : null);
    }

    /// <summary>Показания GPU без NVML: из помощника (LHM), а чего он не дал — из счётчиков Windows.</summary>
    internal static void ApplyGpuFallback(SensorSnapshot s, HelperGpuReading? lhmGpu, FallbackGpuReading? win)
    {
        bool lhm = lhmGpu != null && !string.IsNullOrWhiteSpace(lhmGpu.Name);
        // Без LHM и без загрузки показывать нечего: 0% выглядел бы как простаивающая видеокарта.
        if (!lhm && win is not { HasLoad: true }) return;

        s.GpuOk = true;
        // Пока NVML переподключается, состояние остаётся «восстановление»: запасные данные его не отменяют.
        if (!s.GpuRecovering) s.GpuHealth = GpuHealth.Ok;
        s.GpuDriverVersion = win?.DriverVersion ?? "";
        double? used = win is { HasMemory: true } ? win.MemUsedMb : null;
        double total = win?.MemTotalMb ?? 0;
        if (lhm)
        {
            s.GpuVendor = string.IsNullOrWhiteSpace(lhmGpu!.Vendor) ? (win?.Vendor ?? "GPU") : lhmGpu.Vendor;
            s.GpuName = lhmGpu.Name;
            s.GpuStatus = $"LHM ({s.GpuVendor})" + (string.IsNullOrEmpty(s.GpuDriverVersion) ? "" : " · " + s.GpuDriverVersion);
            s.GpuLoad = lhmGpu.Load ?? (win is { HasLoad: true } ? win.LoadPercent : 0);
            s.GpuTemp = lhmGpu.TempC ?? 0;
            s.GpuTempSensorAvailable = lhmGpu.TempC is > 0;
            s.GpuHotspotC = lhmGpu.HotspotC ?? s.GpuHotspotC;
            used = lhmGpu.MemUsedMb ?? used;
            total = lhmGpu.MemTotalMb ?? total;
            s.GpuPowerW = lhmGpu.PowerW ?? 0;
            s.GpuFanPercent = lhmGpu.FanPercent ?? 0;
            s.GpuFanRpm = lhmGpu.FanRpm ?? 0;
            s.GpuFanRpmKnown = lhmGpu.FanRpm.HasValue;
            s.GpuFanCount = (lhmGpu.FanPercent.HasValue || lhmGpu.FanRpm.HasValue) ? 1 : 0;
            s.GpuClockGraphicsMhz = lhmGpu.ClockGraphicsMhz ?? 0;
            s.GpuClockMhz = lhmGpu.ClockGraphicsMhz ?? 0;
            s.GpuClockMemMhz = lhmGpu.ClockMemMhz ?? 0;
        }
        else
        {
            s.GpuVendor = win!.Vendor;
            s.GpuName = win.Name;
            s.GpuStatus = new LocText("Windows ({0}) · температуры требуют помощник", win.Vendor);
            s.GpuLoad = win.LoadPercent;
            s.GpuTemp = 0;
            s.GpuTempSensorAvailable = false;
        }
        s.GpuMemUsedMb = used ?? 0;
        // Объём 0 означает «неизвестен», и процент по нему не считается: лучше прочерк, чем ложные 100%.
        s.GpuMemTotalMb = used.HasValue && used.Value <= total ? total : 0;
    }

    public static string ClassifyBottleneck(double? frametimeMs, double? gpuBusyMs)
    {
        if (!frametimeMs.HasValue || !gpuBusyMs.HasValue || frametimeMs.Value <= 0.1 || gpuBusyMs.Value <= 0.05)
            return "";
        double ratio = gpuBusyMs.Value / frametimeMs.Value;
        if (ratio >= 0.85) return "GPU";
        if (ratio <= 0.65) return "CPU";
        return "Баланс";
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

    /// <summary>
    /// Останавливает замеры и дожидается текущего: после этого новых снимков, а с ними и включения профилей игр, не будет.
    /// Команды кулеру и лимиту мощности ещё принимаются.
    /// </summary>
    public void StopPolling()
    {
        if (_stopped) return;
        _stopped = true;
        var timer = Interlocked.Exchange(ref _timer, null);
        if (timer == null) return;
        using var done = new ManualResetEvent(false);
        try { if (timer.Dispose(done)) done.WaitOne(TimeSpan.FromSeconds(3)); } catch { }
    }

    public void Dispose()
    {
        StopPolling();
        // Сначала дожидаемся уже отданных команд (откат профиля игры при выходе), затем возвращаем кулер прошивке.
        Task pending;
        lock (_commandSync) pending = _commands;
        try { pending.Wait(TimeSpan.FromSeconds(5)); } catch { }
        try { _fan.Close(); } catch { }
        _diskActivity.Dispose();
        _gpu.Dispose();
        _fallbackGpu.Dispose();
        _network.Dispose();
        _processes.Dispose();
        _helper.Dispose();
    }
}
