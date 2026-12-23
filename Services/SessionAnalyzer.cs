using System.Globalization;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SysPulse.Services;

/// <summary>
/// Окружение игры (температуры/загрузка) и причины троттлинга на момент замера.
/// Передаётся из основного цикла опроса; не зависит от будущих полей SensorSnapshot.
/// </summary>
public sealed record SessionEnvironmentSample
{
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public double? CpuLoadPercent { get; init; }
    public double? CpuTempC { get; init; }
    public double? GpuLoadPercent { get; init; }
    public double? GpuTempC { get; init; }
    public double? GpuPowerW { get; init; }
    public double? GpuFanPercent { get; init; }
    /// <summary>Маска причин троттлинга через '|' ',' ';' '+' или пробел, например "GPU_THERMAL|GPU_POWER". null/пусто — нет троттлинга.</summary>
    public string? ThrottleReasons { get; init; }

    /// <summary>Снимок датчиков -> окружение. Время по умолчанию — DateTime.Now.</summary>
    public static SessionEnvironmentSample FromSnapshot(SensorSnapshot snapshot, DateTime? at = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        bool gpu = snapshot.GpuOk;
        return new SessionEnvironmentSample
        {
            Timestamp = at ?? DateTime.Now,
            CpuLoadPercent = Finite(snapshot.CpuLoad),
            CpuTempC = Positive(snapshot.CpuTempC),
            GpuLoadPercent = gpu ? Finite(snapshot.GpuLoad) : null,
            GpuTempC = gpu ? Positive(snapshot.GpuTemp) : null,
            GpuPowerW = gpu ? Finite(snapshot.GpuPowerW) : null,
            GpuFanPercent = gpu ? Finite(snapshot.GpuFanPercent) : null,
        };
    }

    internal static double? Finite(double? v) => v.HasValue && double.IsFinite(v.Value) ? v : null;
    internal static double? Positive(double? v) => v.HasValue && double.IsFinite(v.Value) && v.Value > 0 ? v : null;
}

/// <summary>Агрегат одной секунды сессии (по UTC-секунде) для графиков отчёта.</summary>
public sealed record SessionSecondSample
{
    public DateTime TimestampUtc { get; init; }
    public long Frames { get; init; }
    /// <summary>Средний FPS за секунду (по кадрам, иначе по FPS-снимкам); null — в этой секунде нет данных FPS.</summary>
    public double? Fps { get; init; }
    public double? MaxFrameMs { get; init; }
    public double? GpuTempC { get; init; }
    public double? CpuTempC { get; init; }
    public double? GpuLoadPercent { get; init; }
    public double? CpuLoadPercent { get; init; }

    [JsonIgnore]
    public DateTime TimestampLocal => DateTime.SpecifyKind(TimestampUtc, DateTimeKind.Utc).ToLocalTime();
}

public sealed record ThrottleReasonStat
{
    public string Reason { get; init; } = "";
    public int Events { get; init; }
    public double Seconds { get; init; }
}

/// <summary>Итоговый отчёт сессии. StartUtc/EndUtc — UTC; StartLocal/EndLocal вычисляются.</summary>
public sealed class SessionReport
{
    public string Id { get; set; } = "";
    public string AppName { get; set; } = "";
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }

    [JsonIgnore]
    public DateTime StartLocal => DateTime.SpecifyKind(StartUtc, DateTimeKind.Utc).ToLocalTime();
    [JsonIgnore]
    public DateTime EndLocal => DateTime.SpecifyKind(EndUtc, DateTimeKind.Utc).ToLocalTime();

    /// <summary>Длительность по отметкам первого и последнего кадра/снимка, секунды.</summary>
    public double DurationSeconds { get; set; }
    public long Frames { get; set; }
    /// <summary>"frames" | "fps-samples" | "none".</summary>
    public string Source { get; set; } = "frames";
    public double AvgFps { get; set; }
    /// <summary>Минимальный средний FPS по секундным корзинам.</summary>
    public double MinFps { get; set; }
    /// <summary>1% low: 1000 / среднее самых медленных 1% кадров (ceil(N*0.01)). Для FPS-снимков — среднее самых низких 1% снимков.</summary>
    public double? Low1Fps { get; set; }
    public double? WorstFrameMs { get; set; }
    public double? MeanFrameMs { get; set; }

    public double? GpuTempMaxC { get; set; }
    public double? GpuTempAvgC { get; set; }
    public double? CpuTempMaxC { get; set; }
    public double? CpuTempAvgC { get; set; }

    public int ThrottleEvents { get; set; }
    public double ThrottleSeconds { get; set; }
    public List<ThrottleReasonStat> ThrottleReasons { get; set; } = new();
    public List<SessionSecondSample> Seconds { get; set; } = new();
}

/// <summary>
/// Анализ игровых сессий: принимает длительности кадров (AddFrame) или периодические FPS-снимки
/// (AddFpsSnapshot), окружение (AddEnvironment/AddSnapshot) и причины троттлинга (RecordThrottle).
/// Сессия начинается с первого кадра, завершается при смене приложения, после паузы без кадров
/// (IdleGap, по умолчанию 3 с) или явным EndSession. Завершённые отчёты (последние MaxStoredSessions)
/// пишутся атомарно в <dataDirectory>/session-reports.json, если каталог задан.
/// Все публичные методы потокобезопасны. Время без Kind считается локальным и переводится в UTC.
/// </summary>
public sealed class SessionAnalyzer
{
    public const string ReportsFileName = "session-reports.json";

    private const int MaxRetainedObservations = 200_000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private sealed class Aggregate
    {
        public double Sum;
        public long Count;
        public double Max = double.NegativeInfinity;

        public void Add(double v)
        {
            Sum += v;
            Count++;
            if (v > Max) Max = v;
        }

        public double? Avg => Count > 0 ? Sum / Count : null;
        public double? MaxValue => Count > 0 ? Max : null;
    }

    private sealed class SecondBucket
    {
        public long Frames;
        public double TotalFrameMs;
        public double MaxFrameMs;
        public int ObsCount;
        public double ObsSum;
        public double GpuTempSum, CpuTempSum, GpuLoadSum, CpuLoadSum;
        public int GpuTempCount, CpuTempCount, GpuLoadCount, CpuLoadCount;
    }

    private sealed class ThrottleState
    {
        public int Events;
        public double Seconds;
    }

    private sealed class ActiveSession
    {
        public string Id = Guid.NewGuid().ToString("N");
        public string AppName = "";
        public DateTime StartUtc;
        public DateTime EndUtc;
        public long FrameCount;
        public double TotalFrameMs;
        public double MaxFrameMs;
        public double[] FrameRing = Array.Empty<double>();
        public int FrameHead;
        public int FrameStored;
        public int ObsSamples;
        public double ObsSum;
        public List<double> ObsValues = new();
        public Dictionary<long, SecondBucket> Buckets = new();
        public Aggregate GpuTemp = new();
        public Aggregate CpuTemp = new();
        public Dictionary<string, ThrottleState> Throttles = new(StringComparer.OrdinalIgnoreCase);
        public int ThrottleEvents;
        public double ThrottleSeconds;
    }

    private sealed class StoredReports
    {
        public int Version { get; set; } = 1;
        public List<SessionReport> Reports { get; set; } = new();
    }

    private readonly object _sync = new();
    private readonly List<SessionReport> _reports = new(); // новые первыми
    private readonly string? _dataDirectory;
    private readonly string? _reportsFilePath;
    private readonly double _throttleSampleSeconds;
    private readonly int _maxRetainedFrames;
    private ActiveSession? _active;
    private string? _lastError;

    public int MaxStoredSessions { get; }
    public TimeSpan IdleGap { get; }
    public double ThrottleSampleSeconds => _throttleSampleSeconds;
    public string? DataDirectory => _dataDirectory;
    public string? ReportsFilePath => _reportsFilePath;
    public string? LastError { get { lock (_sync) return _lastError; } }
    public bool HasActiveSession { get { lock (_sync) return _active != null; } }

    /// <summary>Вызывается после завершения сессии (вне блокировки); исключения подписчиков игнорируются.</summary>
    public event Action<SessionReport>? SessionCompleted;

    /// <param name="maxStoredSessions">Сколько последних отчётов хранить в памяти и на диске (1…500).</param>
    /// <param name="idleGap">Пауза без кадров, после которой сессия завершается (0.5…60 с), по умолчанию 3 с.</param>
    /// <param name="dataDirectory">Каталог для session-reports.json; null — без записи на диск.</param>
    /// <param name="throttleSampleSeconds">Сколько секунд троттлинга засчитывается за один вызов RecordThrottle (по умолчанию 1 с).</param>
    /// <param name="maxRetainedFrames">Кольцо длительностей кадров для 1% low (память ограничена), по умолчанию 1 000 000 кадров.</param>
    public SessionAnalyzer(int maxStoredSessions = 20, TimeSpan? idleGap = null, string? dataDirectory = null,
        double throttleSampleSeconds = 1.0, int maxRetainedFrames = 1_000_000)
    {
        if (maxStoredSessions is < 1 or > 500)
            throw new ArgumentOutOfRangeException(nameof(maxStoredSessions), "maxStoredSessions must be 1..500.");
        MaxStoredSessions = maxStoredSessions;

        var gap = idleGap ?? TimeSpan.FromSeconds(3);
        double gapMs = gap.TotalMilliseconds;
        if (!double.IsFinite(gapMs)) gapMs = 3000;
        IdleGap = TimeSpan.FromMilliseconds(Math.Clamp(gapMs, 500, 60_000));

        _throttleSampleSeconds = double.IsFinite(throttleSampleSeconds)
            ? Math.Clamp(throttleSampleSeconds, 0.1, 60)
            : 1.0;
        _maxRetainedFrames = Math.Clamp(maxRetainedFrames, 1000, 5_000_000);

        if (!string.IsNullOrWhiteSpace(dataDirectory))
        {
            _dataDirectory = Path.GetFullPath(dataDirectory);
            _reportsFilePath = Path.Combine(_dataDirectory, ReportsFileName);
            LoadReportsUnsafe();
        }
    }

    /// <summary>Добавляет кадр игры. Нечисловые/неположительные длительности игнорируются.</summary>
    public void AddFrame(double frameTimeMs, DateTime timestamp, string? appName)
    {
        if (!double.IsFinite(frameTimeMs) || frameTimeMs <= 0) return;
        var ts = ToUtc(timestamp);
        string app = NormalizeApp(appName);
        SessionReport? completed = null;
        lock (_sync)
        {
            completed = FinalizeIfNeededUnsafe(ts, app);
            if (_active == null) StartSessionUnsafe(app, ts);
            var s = _active!;
            s.FrameCount++;
            s.TotalFrameMs += frameTimeMs;
            if (frameTimeMs > s.MaxFrameMs) s.MaxFrameMs = frameTimeMs;
            if (s.FrameRing.Length == 0) s.FrameRing = new double[_maxRetainedFrames];
            if (s.FrameStored < s.FrameRing.Length)
            {
                s.FrameRing[s.FrameStored++] = frameTimeMs;
            }
            else
            {
                s.FrameRing[s.FrameHead] = frameTimeMs;
                s.FrameHead = (s.FrameHead + 1) % s.FrameRing.Length;
            }
            if (ts > s.EndUtc) s.EndUtc = ts;

            var bucket = GetBucketUnsafe(s, ts);
            bucket.Frames++;
            bucket.TotalFrameMs += frameTimeMs;
            if (frameTimeMs > bucket.MaxFrameMs) bucket.MaxFrameMs = frameTimeMs;
        }
        RaiseCompleted(completed);
    }

    /// <summary>
    /// Периодический FPS-снимок (например, раз в секунду) — резервный источник, если сырых
    /// длительностей кадров нет. Используется для avg/min/1% low, только пока в сессии нет кадров.
    /// </summary>
    public void AddFpsSnapshot(DateTime timestamp, double fps, string? appName)
    {
        if (!double.IsFinite(fps) || fps <= 0) return;
        var ts = ToUtc(timestamp);
        string app = NormalizeApp(appName);
        SessionReport? completed = null;
        lock (_sync)
        {
            completed = FinalizeIfNeededUnsafe(ts, app);
            if (_active == null) StartSessionUnsafe(app, ts);
            var s = _active!;
            s.ObsSamples++;
            s.ObsSum += fps;
            if (s.ObsValues.Count < MaxRetainedObservations) s.ObsValues.Add(fps);
            if (ts > s.EndUtc) s.EndUtc = ts;

            var bucket = GetBucketUnsafe(s, ts);
            if (bucket.Frames == 0)
            {
                bucket.ObsCount++;
                bucket.ObsSum += fps;
            }
        }
        RaiseCompleted(completed);
    }

    /// <summary>Добавляет окружение к активной сессии; если сессия уже завершилась по паузе — игнорируется.</summary>
    public void AddEnvironment(SessionEnvironmentSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        var ts = ToUtc(sample.Timestamp);
        SessionReport? completed = null;
        lock (_sync)
        {
            completed = FinalizeIfNeededUnsafe(ts, null);
            if (_active != null && ts >= _active.StartUtc) ApplyEnvironmentUnsafe(_active, ts, sample);
        }
        RaiseCompleted(completed);
    }

    /// <summary>Удобная обёртка: снимок датчиков в окружение активной сессии (время берётся из snapshot.Time).</summary>
    public void AddSnapshot(SensorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        AddEnvironment(SessionEnvironmentSample.FromSnapshot(snapshot, snapshot.Time));
    }

    /// <summary>
    /// Отметка троттлинга в момент at. Причины в маске (через '|' ',' ';' '+' или пробел)
    /// учитываются раздельно; один вызов добавляет throttleSampleSeconds к времени троттлинга.
    /// </summary>
    public void RecordThrottle(DateTime at, string? reasonMask)
    {
        var ts = ToUtc(at);
        SessionReport? completed = null;
        lock (_sync)
        {
            completed = FinalizeIfNeededUnsafe(ts, null);
            if (_active != null && ts >= _active.StartUtc) ApplyThrottleUnsafe(_active, reasonMask);
        }
        RaiseCompleted(completed);
    }

    /// <summary>Завершает активную сессию, если с последнего кадра прошло больше IdleGap. Возвращает true, если завершил.</summary>
    public bool FlushIdle(DateTime? now = null)
    {
        SessionReport? completed = null;
        lock (_sync)
        {
            var ts = ToUtc(now ?? DateTime.UtcNow);
            if (_active != null && ts - _active.EndUtc > IdleGap) completed = CompleteActiveUnsafe();
        }
        RaiseCompleted(completed);
        return completed != null;
    }

    /// <summary>Явно завершает активную сессию и возвращает её отчёт (или null, если сессии нет).</summary>
    public SessionReport? EndSession()
    {
        SessionReport? report;
        lock (_sync)
        {
            report = _active != null ? CompleteActiveUnsafe() : null;
        }
        RaiseCompleted(report);
        return report;
    }

    /// <summary>
    /// Завершённые отчёты, новые первыми. Если передан now (по умолчанию UtcNow), попутно
    /// завершает активную сессию, у которой пауза без кадров превысила IdleGap.
    /// </summary>
    public IReadOnlyList<SessionReport> GetReports(DateTime? now = null)
    {
        SessionReport? completed = null;
        List<SessionReport> copy;
        lock (_sync)
        {
            var ts = ToUtc(now ?? DateTime.UtcNow);
            if (_active != null && ts - _active.EndUtc > IdleGap) completed = CompleteActiveUnsafe();
            copy = new List<SessionReport>(_reports);
        }
        RaiseCompleted(completed);
        return copy;
    }

    /// <summary>Удаляет сохранённые отчёты из памяти и с диска. Активная сессия не затрагивается.</summary>
    public void ClearReports()
    {
        lock (_sync)
        {
            _reports.Clear();
            SaveReportsUnsafe();
        }
    }

    // ---------- internals (вызываются под _sync) ----------

    private void StartSessionUnsafe(string app, DateTime ts)
    {
        _active = new ActiveSession { AppName = app, StartUtc = ts, EndUtc = ts };
    }

    private SessionReport? FinalizeIfNeededUnsafe(DateTime ts, string? appForNew)
    {
        var s = _active;
        if (s == null) return null;
        bool idle = ts - s.EndUtc > IdleGap;
        bool appChanged = appForNew != null && !string.Equals(s.AppName, appForNew, StringComparison.OrdinalIgnoreCase);
        if (!idle && !appChanged) return null;
        return CompleteActiveUnsafe();
    }

    private SessionReport CompleteActiveUnsafe()
    {
        var s = _active!;
        _active = null;
        var report = BuildReportUnsafe(s);
        _reports.Insert(0, report);
        if (_reports.Count > MaxStoredSessions)
            _reports.RemoveRange(MaxStoredSessions, _reports.Count - MaxStoredSessions);
        SaveReportsUnsafe();
        return report;
    }

    private SessionReport BuildReportUnsafe(ActiveSession s)
    {
        var report = new SessionReport
        {
            Id = s.Id,
            AppName = s.AppName,
            StartUtc = DateTime.SpecifyKind(s.StartUtc, DateTimeKind.Utc),
            EndUtc = DateTime.SpecifyKind(s.EndUtc, DateTimeKind.Utc),
            DurationSeconds = Math.Max(0, (s.EndUtc - s.StartUtc).TotalSeconds),
            Frames = s.FrameCount,
            GpuTempMaxC = s.GpuTemp.MaxValue,
            GpuTempAvgC = s.GpuTemp.Avg,
            CpuTempMaxC = s.CpuTemp.MaxValue,
            CpuTempAvgC = s.CpuTemp.Avg,
            ThrottleEvents = s.ThrottleEvents,
            ThrottleSeconds = s.ThrottleSeconds,
            Seconds = BuildSecondsUnsafe(s),
        };

        if (s.FrameCount > 0)
        {
            double mean = s.TotalFrameMs / s.FrameCount;
            report.Source = "frames";
            report.MeanFrameMs = mean;
            report.AvgFps = mean > 0 ? 1000.0 / mean : 0;
            report.WorstFrameMs = s.MaxFrameMs;
            report.Low1Fps = Low1FromFramesUnsafe(s);
            var fpsBuckets = report.Seconds.Where(x => x.Frames > 0 && x.Fps.HasValue).Select(x => x.Fps!.Value).ToList();
            report.MinFps = fpsBuckets.Count > 0 ? fpsBuckets.Min() : report.AvgFps;
        }
        else if (s.ObsSamples > 0)
        {
            report.Source = "fps-samples";
            report.MeanFrameMs = null;
            report.AvgFps = s.ObsSum / s.ObsSamples;
            report.WorstFrameMs = null;
            report.Low1Fps = Low1FromObservations(s.ObsValues);
            var fpsBuckets = report.Seconds.Where(x => x.Fps.HasValue && x.Frames == 0).Select(x => x.Fps!.Value).ToList();
            report.MinFps = fpsBuckets.Count > 0 ? fpsBuckets.Min() : report.AvgFps;
        }
        else
        {
            report.Source = "none";
            report.AvgFps = 0;
            report.MinFps = 0;
        }

        report.ThrottleReasons = s.Throttles
            .Select(kv => new ThrottleReasonStat { Reason = kv.Key, Events = kv.Value.Events, Seconds = kv.Value.Seconds })
            .OrderByDescending(x => x.Seconds)
            .ThenBy(x => x.Reason, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return report;
    }

    private static double? Low1FromFramesUnsafe(ActiveSession s)
    {
        int n = s.FrameStored;
        if (n <= 0) return null;
        var arr = new double[n];
        Array.Copy(s.FrameRing, arr, n);
        Array.Sort(arr);
        int k = Math.Max(1, (int)Math.Ceiling(n * 0.01));
        if (k > n) k = n;
        double sum = 0;
        for (int i = n - k; i < n; i++) sum += arr[i];
        double avgSlow = sum / k;
        return avgSlow > 0 ? 1000.0 / avgSlow : null;
    }

    private static double? Low1FromObservations(List<double> values)
    {
        int n = values.Count;
        if (n <= 0) return null;
        var arr = values.ToArray();
        Array.Sort(arr); // по возрастанию FPS: самые низкие — в начале
        int k = Math.Max(1, (int)Math.Ceiling(n * 0.01));
        if (k > n) k = n;
        double sum = 0;
        for (int i = 0; i < k; i++) sum += arr[i];
        return sum / k;
    }

    private static List<SessionSecondSample> BuildSecondsUnsafe(ActiveSession s)
    {
        var list = new List<SessionSecondSample>(s.Buckets.Count);
        foreach (var kv in s.Buckets.OrderBy(k => k.Key))
        {
            var b = kv.Value;
            double? fps = b.Frames > 0
                ? (b.TotalFrameMs > 0 ? b.Frames * 1000.0 / b.TotalFrameMs : null)
                : (b.ObsCount > 0 ? b.ObsSum / b.ObsCount : null);
            list.Add(new SessionSecondSample
            {
                TimestampUtc = DateTimeOffset.FromUnixTimeSeconds(kv.Key).UtcDateTime,
                Frames = b.Frames,
                Fps = fps,
                MaxFrameMs = b.Frames > 0 ? b.MaxFrameMs : null,
                GpuTempC = b.GpuTempCount > 0 ? b.GpuTempSum / b.GpuTempCount : null,
                CpuTempC = b.CpuTempCount > 0 ? b.CpuTempSum / b.CpuTempCount : null,
                GpuLoadPercent = b.GpuLoadCount > 0 ? b.GpuLoadSum / b.GpuLoadCount : null,
                CpuLoadPercent = b.CpuLoadCount > 0 ? b.CpuLoadSum / b.CpuLoadCount : null,
            });
        }
        return list;
    }

    private void ApplyEnvironmentUnsafe(ActiveSession s, DateTime ts, SessionEnvironmentSample sample)
    {
        double? gpuTemp = SessionEnvironmentSample.Positive(sample.GpuTempC);
        double? cpuTemp = SessionEnvironmentSample.Positive(sample.CpuTempC);
        double? gpuLoad = SessionEnvironmentSample.Finite(sample.GpuLoadPercent);
        double? cpuLoad = SessionEnvironmentSample.Finite(sample.CpuLoadPercent);
        if (gpuTemp.HasValue) s.GpuTemp.Add(gpuTemp.Value);
        if (cpuTemp.HasValue) s.CpuTemp.Add(cpuTemp.Value);

        if (gpuTemp.HasValue || cpuTemp.HasValue || gpuLoad.HasValue || cpuLoad.HasValue)
        {
            var b = GetBucketUnsafe(s, ts);
            if (gpuTemp.HasValue) { b.GpuTempSum += gpuTemp.Value; b.GpuTempCount++; }
            if (cpuTemp.HasValue) { b.CpuTempSum += cpuTemp.Value; b.CpuTempCount++; }
            if (gpuLoad.HasValue) { b.GpuLoadSum += gpuLoad.Value; b.GpuLoadCount++; }
            if (cpuLoad.HasValue) { b.CpuLoadSum += cpuLoad.Value; b.CpuLoadCount++; }
        }

        if (!string.IsNullOrWhiteSpace(sample.ThrottleReasons))
            ApplyThrottleUnsafe(s, sample.ThrottleReasons);
    }

    private void ApplyThrottleUnsafe(ActiveSession s, string? reasonMask)
    {
        if (string.IsNullOrWhiteSpace(reasonMask)) return;
        var reasons = new List<string>();
        foreach (var token in reasonMask.Split(new[] { '|', ',', ';', '+', ' ', '\t', '\r', '\n' },
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string r = token.ToUpperInvariant();
            if (r is "NONE" or "NO" or "FALSE" or "NULL" or "0" or "-") continue;
            if (!reasons.Contains(r, StringComparer.Ordinal)) reasons.Add(r);
        }
        if (reasons.Count == 0) return;

        s.ThrottleEvents++;
        s.ThrottleSeconds += _throttleSampleSeconds;
        foreach (var reason in reasons)
        {
            if (!s.Throttles.TryGetValue(reason, out var state))
            {
                state = new ThrottleState();
                s.Throttles[reason] = state;
            }
            state.Events++;
            state.Seconds += _throttleSampleSeconds;
        }
    }

    private static SecondBucket GetBucketUnsafe(ActiveSession s, DateTime tsUtc)
    {
        long key = new DateTimeOffset(tsUtc).ToUnixTimeSeconds();
        if (!s.Buckets.TryGetValue(key, out var b))
        {
            b = new SecondBucket();
            s.Buckets[key] = b;
        }
        return b;
    }

    private void LoadReportsUnsafe()
    {
        if (_reportsFilePath == null || !File.Exists(_reportsFilePath)) return;
        try
        {
            string json = File.ReadAllText(_reportsFilePath);
            var stored = JsonSerializer.Deserialize<StoredReports>(json, JsonOptions);
            if (stored?.Reports == null) return;
            foreach (var r in stored.Reports.Where(r => r != null).Take(MaxStoredSessions))
            {
                r.AppName ??= "";
                r.ThrottleReasons ??= new List<ThrottleReasonStat>();
                r.Seconds ??= new List<SessionSecondSample>();
                if (r.StartUtc.Kind != DateTimeKind.Utc) r.StartUtc = DateTime.SpecifyKind(r.StartUtc, DateTimeKind.Utc);
                if (r.EndUtc.Kind != DateTimeKind.Utc) r.EndUtc = DateTime.SpecifyKind(r.EndUtc, DateTimeKind.Utc);
                _reports.Add(r);
            }
        }
        catch (Exception ex)
        {
            _lastError = "session reports load: " + ex.Message;
        }
    }

    private void SaveReportsUnsafe()
    {
        if (_reportsFilePath == null) return;
        try
        {
            string json = JsonSerializer.Serialize(new StoredReports { Reports = _reports }, JsonOptions);
            HistoryJournal.AtomicWriteAllText(_reportsFilePath, json);
            _lastError = null;
        }
        catch (Exception ex)
        {
            _lastError = "session reports save: " + ex.Message;
        }
    }

    private void RaiseCompleted(SessionReport? report)
    {
        if (report == null) return;
        try { SessionCompleted?.Invoke(report); } catch { }
    }

    private static string NormalizeApp(string? appName)
    {
        string name = (appName ?? "").Trim();
        return name.Length == 0 ? "Unknown" : name;
    }

    private static DateTime ToUtc(DateTime t) => t.Kind switch
    {
        DateTimeKind.Utc => t,
        DateTimeKind.Local => t.ToUniversalTime(),
        _ => DateTime.SpecifyKind(t, DateTimeKind.Local).ToUniversalTime(),
    };
}
