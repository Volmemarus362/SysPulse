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
    private readonly double[] _cpuHistory = new double[HistoryLength];
    private readonly double[] _gpuHistory = new double[HistoryLength];
    private System.Threading.Timer? _timer;
    private int _intervalMs = DefaultIntervalMs;
    private int _tick;
    private bool _stopped;

    public SensorSnapshot Latest { get; private set; } = new();
    public HardwareInfo Hardware => _hardware;
    public HelperClient Helper => _helper;
    public bool GpuSensorAvailable => _gpu.Available;
    public string GpuSensorStatus => _gpu.Status;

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

    private void PrimeOnce()
    {
        _cpu.Sample();
        _memory.Sample();
        if (_gpu.Available) _gpu.TryRead(out _);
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

        if (_gpu.Available && _gpu.TryRead(out var g))
        {
            s.GpuOk = true;
            s.GpuName = string.IsNullOrWhiteSpace(g.Name) ? s.GpuName : g.Name;
            s.GpuLoad = g.Load;
            s.GpuTemp = g.TempC;
            s.GpuMemUsedMb = g.MemUsedMb;
            s.GpuMemTotalMb = g.MemTotalMb;
            s.GpuPowerW = g.PowerW;
            s.GpuFanPercent = g.FanPercent;
            s.GpuClockMhz = g.ClockMhz;
        }
        else
        {
            s.GpuStatus = _gpu.Status;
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

        // Показания повышенного помощника: температуры ЦП/платы/накопителей и FPS.
        var hp = _helper.Payload;
        if (hp != null)
        {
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
        _gpu.Dispose();
        _helper.Dispose();
    }
}
