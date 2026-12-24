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
    /// <summary>Чьи кадры и фризы в замере. Фризы чужой программы в отчёт сессии не попадают; null — принадлежат текущей сессии.</summary>
    public string? AppName { get; init; }
    public double? CpuLoadPercent { get; init; }
    public double? CpuTempC { get; init; }
    public double? GpuLoadPercent { get; init; }
    public double? GpuTempC { get; init; }
    public double? GpuPowerW { get; init; }
    public double? GpuFanPercent { get; init; }
    public double? GpuHotspotC { get; init; }
    public double? VramUsagePercent { get; init; }
    public double? GpuBusyMs { get; init; }
    public double? FrametimeMs { get; init; }
    public double? WorstFrameMs { get; init; }
    public int StutterCountDelta { get; init; }
    public string? TopBgProcessName { get; init; }
    public double? TopBgProcessCpu { get; init; }
    /// <summary>Маска причин троттлинга через '|' ',' ';' '+' или пробел, например "GPU_THERMAL|GPU_POWER". null/пусто — нет троттлинга.</summary>
    public string? ThrottleReasons { get; init; }

    /// <summary>Снимок датчиков -> окружение. Время по умолчанию — DateTime.Now.</summary>
    public static SessionEnvironmentSample FromSnapshot(SensorSnapshot snapshot, DateTime? at = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        bool gpu = snapshot.GpuOk;
        double? vramPct = gpu && snapshot.GpuMemTotalMb > 0 ? Math.Clamp(snapshot.GpuMemUsedMb * 100.0 / snapshot.GpuMemTotalMb, 0, 100) : null;
        string? bgName = null;
        double? bgCpu = null;
        if (snapshot.TopProcesses is { Count: > 0 })
        {
            string activeGame = (snapshot.FpsLabel ?? "").Trim();
            var culprit = snapshot.TopProcesses.FirstOrDefault(p =>
                p.CpuPercent >= 12.0 &&
                !string.Equals(p.Name, activeGame, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(p.Name, "Idle", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(p.Name, "System", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(p.Name, "SysPulse", StringComparison.OrdinalIgnoreCase));
            if (culprit != null)
            {
                bgName = string.IsNullOrWhiteSpace(culprit.DisplayName) ? culprit.Name : culprit.DisplayName;
                bgCpu = Math.Round(culprit.CpuPercent, 1);
            }
        }
        return new SessionEnvironmentSample
        {
            Timestamp = at ?? DateTime.Now,
            AppName = snapshot.FpsOk && !string.IsNullOrWhiteSpace(snapshot.FpsLabel) ? snapshot.FpsLabel : null,
            CpuLoadPercent = Finite(snapshot.CpuLoad),
            CpuTempC = Positive(snapshot.CpuTempC),
            GpuLoadPercent = gpu ? Finite(snapshot.GpuLoad) : null,
            GpuTempC = gpu ? Positive(snapshot.GpuTemp) : null,
            GpuHotspotC = Positive(snapshot.GpuHotspotC),
            GpuPowerW = gpu ? Finite(snapshot.GpuPowerW) : null,
            GpuFanPercent = gpu ? Finite(snapshot.GpuFanPercent) : null,
            VramUsagePercent = vramPct,
            GpuBusyMs = Positive(snapshot.GpuBusyMs),
            FrametimeMs = Positive(snapshot.FrametimeMs),
            WorstFrameMs = Positive(snapshot.WorstFrameMs),
            StutterCountDelta = Math.Max(0, snapshot.StutterCountDelta),
            TopBgProcessName = bgName,
            TopBgProcessCpu = bgCpu,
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
    public double? Low01Fps { get; set; }
    public double? WorstFrameMs { get; set; }
    public double? MeanFrameMs { get; set; }

    public double? GpuTempMaxC { get; set; }
    public double? GpuTempAvgC { get; set; }
    public double? GpuHotspotMaxC { get; set; }
    public double? CpuTempMaxC { get; set; }
    public double? CpuTempAvgC { get; set; }
    public double? VramUsageMaxPercent { get; set; }

    // Авторазбор фризов и ботлнека (Stutter & Bottleneck Autopsy)
    public int StutterCount { get; set; }
    public int StutterVramCount { get; set; }
    public int StutterThermalCount { get; set; }
    public int StutterPowerCount { get; set; }
    public int StutterBgProcessCount { get; set; }
    public double? GpuBusyAvgMs { get; set; }
    public double? GpuBoundPercent { get; set; }
    public double? CpuBoundPercent { get; set; }
    /// <summary>Один из ключей <see cref="GpuBound"/>, <see cref="CpuBound"/>, <see cref="Balanced"/> или пусто; на экран — через <see cref="Loc.T"/>.</summary>
    public string BottleneckVerdict { get; set; } = "";
    /// <summary>Хранятся ключами с аргументами, поэтому старый отчёт читается на любом языке интерфейса.</summary>
    public List<LocText> TopStutterCulprits { get; set; } = new();
    public List<LocText> AutopsySummary { get; set; } = new();

    public const string GpuBound = "Упор в GPU";
    public const string CpuBound = "Упор в CPU";
    public const string Balanced = "Сбалансировано";

    public int ThrottleEvents { get; set; }
    public double ThrottleSeconds { get; set; }
    public List<ThrottleReasonStat> ThrottleReasons { get; set; } = new();
    public List<SessionSecondSample> Seconds { get; set; } = new();
}

/// <summary>
/// Анализ игровых сессий: принимает длительности кадров (AddFrame) или периодические FPS-снимки
/// (AddFpsSnapshot), окружение (AddEnvironment/AddSnapshot) и причины троттлинга (RecordThrottle).
/// Сессия начинается с первого кадра, завершается после паузы без кадров (IdleGap, по умолчанию 3 с), явным
/// EndSession или когда другое приложение рисует кадры вместо прежнего дольше SwitchDelay.
/// Сохраняются отчёты не короче MinStoredSeconds: последние MaxStoredSessions штук
/// пишутся атомарно в <dataDirectory>/session-reports.json, если каталог задан.
/// Все публичные методы потокобезопасны. Время без Kind считается локальным и переводится в UTC.
/// </summary>
public sealed class SessionAnalyzer
{
    public const string ReportsFileName = "session-reports.json";

    /// <summary>Сессия короче — это мелькнувшее окно, а не игра: в историю она не попадает и настоящие отчёты не вытесняет.</summary>
    public const double MinStoredSeconds = 30;
    /// <summary>Точек посекундного графика в одном отчёте: с этим пределом файл из 20 отчётов занимает до пары мегабайт.</summary>
    internal const int MaxStoredPoints = 600;
    private static readonly TimeSpan SwitchDelay = TimeSpan.FromSeconds(5);
    /// <summary>Пауза между замерами, которая ещё считается непрерывным троттлингом (самый редкий опрос — раз в 2 с).</summary>
    private const double MaxThrottleStepSeconds = 2.5;

    private const int MaxRetainedObservations = 200_000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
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
        public DateTime LastUtc = DateTime.MinValue;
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
        public Aggregate GpuHotspot = new();
        public Aggregate CpuTemp = new();
        public Aggregate VramPct = new();
        public Aggregate GpuBusy = new();
        public Aggregate FrameMsEnv = new();
        public int BottleneckSamples;
        public int GpuBoundSamples;
        public int CpuBoundSamples;
        public int StutterCount;
        public int StutterVramCount;
        public int StutterThermalCount;
        public int StutterPowerCount;
        public int StutterBgProcessCount;
        public double MaxWorstFrameEnvMs;
        public Dictionary<string, (int Hits, double PeakCpu)> BgCulprits = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, ThrottleState> Throttles = new(StringComparer.OrdinalIgnoreCase);
        public int ThrottleEvents;
        public double ThrottleSeconds;
        public bool LastThrottleThermal;
        public bool LastThrottlePower;
        public DateTime LastThrottleUtc = DateTime.MinValue;
        public DateTime LastSampleUtc = DateTime.MinValue;
        public DateTime PreviousSampleUtc = DateTime.MinValue;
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
    /// <summary>Другое приложение, начавшее рисовать кадры, пока прежняя сессия ещё не закрыта. Кадр прежнего его отменяет.</summary>
    private ActiveSession? _next;
    /// <summary>Файл есть, но не прочитан: перед записью его нужно дочитать или отложить копию.</summary>
    private bool _unreadFile;
    private string? _lastError;
    /// <summary>Приложения, которые пользователь снял с отслеживания: их сессии не пишутся и отчёты удаляются.</summary>
    private volatile HashSet<string> _ignored = new(StringComparer.OrdinalIgnoreCase);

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
    /// <param name="throttleSampleSeconds">Сколько секунд засчитывается отметке троттлинга, у которой нет предыдущего замера (по умолчанию 1 с).</param>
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
        if (IsIgnoring(appName)) return;
        if (!GameSessionDetector.IsGameSessionApp(appName)) return;
        var ts = ToUtc(timestamp);
        string app = NormalizeApp(appName);
        SessionReport? completed;
        lock (_sync)
        {
            // Пауза считается до начала кадра: пятисекундный кадр — это зависание внутри сессии, а не её конец.
            var s = SessionForFrameUnsafe(app, ts, ts - TimeSpan.FromMilliseconds(frameTimeMs), out completed);
            s.FrameCount++;
            s.TotalFrameMs += frameTimeMs;
            if (frameTimeMs > s.MaxFrameMs) s.MaxFrameMs = frameTimeMs;
            if (s.FrameStored == s.FrameRing.Length && s.FrameStored < _maxRetainedFrames)
                Array.Resize(ref s.FrameRing, Math.Min(_maxRetainedFrames, Math.Max(4096, s.FrameStored * 2)));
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
        if (IsIgnoring(appName)) return;
        if (!GameSessionDetector.IsGameSessionApp(appName)) return;
        var ts = ToUtc(timestamp);
        string app = NormalizeApp(appName);
        SessionReport? completed;
        lock (_sync)
        {
            var s = SessionForFrameUnsafe(app, ts, ts, out completed);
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
        SessionReport? completed;
        lock (_sync)
        {
            completed = CloseIdleUnsafe(ts);
            var current = _next ?? _active;
            // Пустое имя — общий замер датчиков без привязки к программе: он полностью относится к активной игре.
            // Имя чужой программы (не игры или другой игры) даёт только температуры/нагрузку, без её кадров и толчков.
            bool common = string.IsNullOrWhiteSpace(sample.AppName);
            string? app = common ? null : NormalizeApp(sample.AppName);
            var target = common ? current : IsApp(_next, app!) ? _next : IsApp(_active, app!) ? _active : null;
            if (target != null && ts >= target.StartUtc && (common || GameSessionDetector.IsGameSessionApp(sample.AppName)))
                ApplyEnvironmentUnsafe(target, ts, sample);
            else if (current != null && ts >= current.StartUtc)
                ApplyEnvironmentUnsafe(current, ts, sample with { StutterCountDelta = 0, WorstFrameMs = null, FrametimeMs = null, GpuBusyMs = null });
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
    /// учитываются раздельно; к времени троттлинга добавляется промежуток с предыдущего замера.
    /// </summary>
    public void RecordThrottle(DateTime at, string? reasonMask)
    {
        var ts = ToUtc(at);
        SessionReport? completed;
        lock (_sync)
        {
            completed = CloseIdleUnsafe(ts);
            if ((_next ?? _active) is { } current && ts >= current.StartUtc) ApplyThrottleUnsafe(current, reasonMask, ts);
        }
        RaiseCompleted(completed);
    }

    /// <summary>Завершает активную сессию, если с последнего кадра прошло больше IdleGap. Возвращает true, если завершил.</summary>
    public bool FlushIdle(DateTime? now = null)
    {
        SessionReport? completed;
        lock (_sync) completed = CloseIdleUnsafe(ToUtc(now ?? DateTime.UtcNow));
        RaiseCompleted(completed);
        return completed != null;
    }

    /// <summary>
    /// Явно завершает активную сессию и возвращает её отчёт (или null, если сессии нет).
    /// Отчёт короче <see cref="MinStoredSeconds"/> возвращается, но в истории не сохраняется.
    /// </summary>
    public SessionReport? EndSession()
    {
        SessionReport? report;
        lock (_sync)
        {
            var ended = _active;
            _active = _next = null;
            report = ended != null ? CompleteUnsafe(ended) : null;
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
        SessionReport? completed;
        List<SessionReport> copy;
        lock (_sync)
        {
            completed = CloseIdleUnsafe(ToUtc(now ?? DateTime.UtcNow));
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
            _unreadFile = false;
            SaveReportsUnsafe();
        }
    }

    /// <summary>Идёт ли наблюдение за приложением: снятые с отслеживания не дают новых сессий.</summary>
    public bool IsIgnoring(string? appName) => _ignored.Contains(NormalizeApp(appName));

    /// <summary>
    /// Заменяет список приложений, снятых с отслеживания. Их отчёты удаляются из истории,
    /// а активные сессии прекращаются; файл истории перезаписывается сразу.
    /// </summary>
    /// <returns>true, если список изменился.</returns>
    public bool SetIgnoredApps(IEnumerable<string>? names)
    {
        var next = new HashSet<string>(
            (names ?? Array.Empty<string>()).Select(NormalizeApp).Where(n => n.Length > 0 && n != "Unknown"),
            StringComparer.OrdinalIgnoreCase);
        lock (_sync)
        {
            if (next.SetEquals(_ignored)) return false;
            _ignored = next;
            bool removed = false;
            if (_active != null && next.Contains(_active.AppName)) { _active = null; removed = true; }
            if (_next != null && next.Contains(_next.AppName)) { _next = null; removed = true; }
            removed |= _reports.RemoveAll(r => next.Contains(NormalizeApp(r.AppName))) > 0;
            if (removed)
            {
                // Если файл ещё не дочитан, SaveReportsUnsafe сначала загрузит его (уже с фильтром)
                // и только затем запишет очищенную историю.
                SaveReportsUnsafe();
            }
        }
        return true;
    }

    // ---------- internals (вызываются под _sync) ----------

    private static bool IsApp(ActiveSession? s, string app) => s != null && string.Equals(s.AppName, app, StringComparison.OrdinalIgnoreCase);

    /// <summary>Пауза без кадров закончила сессию. Две минуты «в прошлое» — часы Windows перевели назад, прежние отметки уже не продолжить.</summary>
    private bool IsOver(ActiveSession s, DateTime ts) => ts - s.EndUtc > IdleGap || s.EndUtc - ts > TimeSpan.FromMinutes(2);

    private SessionReport? CloseIdleUnsafe(DateTime ts)
    {
        if (_next != null && IsOver(_next, ts)) _next = null;
        if (_active == null || !IsOver(_active, ts)) return null;
        var ended = _active;
        _active = _next;
        _next = null;
        return CompleteUnsafe(ended);
    }

    /// <summary>
    /// Сессия, которой принадлежит кадр. Другое приложение сначала копит кадры отдельно и становится текущим, только если
    /// прежнее молчит всё это время: мелькание двух программ не дробит игру на отчёты по паре секунд.
    /// </summary>
    private ActiveSession SessionForFrameUnsafe(string app, DateTime ts, DateTime frameStart, out SessionReport? completed)
    {
        completed = CloseIdleUnsafe(frameStart);
        if (_active == null) return _active = new ActiveSession { AppName = app, StartUtc = ts, EndUtc = ts };
        if (IsApp(_active, app))
        {
            _next = null;
            return _active;
        }
        if (!IsApp(_next, app)) return _next = new ActiveSession { AppName = app, StartUtc = ts, EndUtc = ts };
        if (ts - _next!.StartUtc < SwitchDelay) return _next;
        completed = CompleteUnsafe(_active);
        _active = _next;
        _next = null;
        return _active;
    }

    private SessionReport CompleteUnsafe(ActiveSession s)
    {
        var report = BuildReportUnsafe(s);
        if (report.DurationSeconds < MinStoredSeconds) return report;
        _reports.Insert(0, report);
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
            GpuHotspotMaxC = s.GpuHotspot.MaxValue,
            CpuTempMaxC = s.CpuTemp.MaxValue,
            CpuTempAvgC = s.CpuTemp.Avg,
            VramUsageMaxPercent = s.VramPct.MaxValue.HasValue ? Math.Round(s.VramPct.MaxValue.Value, 1) : null,
            StutterCount = s.StutterCount,
            StutterVramCount = s.StutterVramCount,
            StutterThermalCount = s.StutterThermalCount,
            StutterPowerCount = s.StutterPowerCount,
            StutterBgProcessCount = s.StutterBgProcessCount,
            GpuBusyAvgMs = s.GpuBusy.Avg.HasValue ? Math.Round(s.GpuBusy.Avg.Value, 2) : null,
            ThrottleEvents = s.ThrottleEvents,
            ThrottleSeconds = s.ThrottleSeconds,
            Seconds = BuildSecondsUnsafe(s),
        };

        if (s.BottleneckSamples >= 3)
        {
            double gpuPct = Math.Round(s.GpuBoundSamples * 100.0 / s.BottleneckSamples, 0);
            double cpuPct = Math.Round(s.CpuBoundSamples * 100.0 / s.BottleneckSamples, 0);
            report.GpuBoundPercent = gpuPct;
            report.CpuBoundPercent = cpuPct;
            report.BottleneckVerdict = gpuPct >= 60 ? SessionReport.GpuBound : cpuPct >= 50 ? SessionReport.CpuBound : SessionReport.Balanced;
        }

        report.TopStutterCulprits = s.BgCulprits
            .OrderByDescending(kv => kv.Value.Hits)
            .ThenByDescending(kv => kv.Value.PeakCpu)
            .Take(3)
            .Select(kv => new LocText("{0} (до {1:0}% ЦП · {2}×)", kv.Key, kv.Value.PeakCpu, kv.Value.Hits))
            .ToList();

        if (s.FrameCount > 0)
        {
            double mean = s.TotalFrameMs / s.FrameCount;
            report.Source = "frames";
            report.MeanFrameMs = mean;
            report.AvgFps = mean > 0 ? 1000.0 / mean : 0;
            // Худший кадр помощник сообщает отдельно, поэтому он верен, даже если часть кадров не дошла.
            report.WorstFrameMs = Math.Max(s.MaxFrameMs, s.MaxWorstFrameEnvMs);
            report.Low1Fps = LowFromFramesUnsafe(s, 0.01);
            // 0,1% low осмысленно, когда таких кадров набирается хотя бы несколько.
            report.Low01Fps = s.FrameStored >= 3000 ? LowFromFramesUnsafe(s, 0.001) : null;
            // На краях сессии в секунду попадает лишь несколько кадров: по обрывку секунды минимум не считаем.
            var fpsBuckets = s.Buckets.Values.Where(b => b.TotalFrameMs >= 500).Select(b => b.Frames * 1000.0 / b.TotalFrameMs).ToList();
            report.MinFps = fpsBuckets.Count > 0 ? fpsBuckets.Min() : report.AvgFps;
        }
        else if (s.ObsSamples > 0)
        {
            report.Source = "fps-samples";
            report.MeanFrameMs = null;
            report.AvgFps = s.ObsSum / s.ObsSamples;
            report.WorstFrameMs = s.MaxWorstFrameEnvMs > 0 ? Math.Round(s.MaxWorstFrameEnvMs, 1) : null;
            report.Low1Fps = Low1FromObservations(s.ObsValues);
            var fpsBuckets = s.Buckets.Values.Where(b => b.ObsCount > 0).Select(b => b.ObsSum / b.ObsCount).ToList();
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
        report.AutopsySummary = BuildAutopsySummary(report);
        return report;
    }

    private static List<LocText> BuildAutopsySummary(SessionReport r)
    {
        var lines = new List<LocText>();
        if (r.GpuBoundPercent.HasValue && r.CpuBoundPercent.HasValue)
        {
            double meanFt = r.MeanFrameMs ?? (r.AvgFps > 0 ? 1000.0 / r.AvgFps : 0);
            lines.Add(r.BottleneckVerdict switch
            {
                SessionReport.CpuBound => new LocText("Упор в процессор {0:0}% времени (GPU Busy {1:0.0} мс при кадре {2:0.0} мс) — видеокарта недогружена.", r.CpuBoundPercent, r.GpuBusyAvgMs, meanFt),
                SessionReport.GpuBound => new LocText("Упор в видеокарту {0:0}% времени (GPU Busy {1:0.0} мс при кадре {2:0.0} мс) — GPU работает на максимум.", r.GpuBoundPercent, r.GpuBusyAvgMs, meanFt),
                _ => new LocText("Баланс ЦП и ГП (упор в GPU {0:0}%, упор в CPU {1:0}% времени).", r.GpuBoundPercent, r.CpuBoundPercent),
            });
        }

        if (r.StutterCount > 0)
        {
            var count = r.WorstFrameMs.HasValue
                ? new LocText("Зафиксировано статтеров: {0} (худший кадр {1:0.0} мс)", r.StutterCount, r.WorstFrameMs)
                : new LocText("Зафиксировано статтеров: {0}", r.StutterCount);
            var causes = new List<LocText>();
            if (r.StutterVramCount > 0) causes.Add(new LocText("из-за нехватки VRAM (≥95%) — {0}", r.StutterVramCount));
            if (r.StutterThermalCount > 0) causes.Add(new LocText("из-за перегрева или термотроттлинга — {0}", r.StutterThermalCount));
            if (r.StutterPowerCount > 0) causes.Add(new LocText("на лимите мощности GPU — {0}", r.StutterPowerCount));
            if (r.StutterBgProcessCount > 0) causes.Add(new LocText("вместе со скачком фоновых процессов — {0}", r.StutterBgProcessCount));
            if (causes.Count == 0) causes.Add("вероятно, компиляция шейдеров или сам движок игры");
            lines.Add(new LocText("{0}: {1}.", count, LocText.Join(", ", causes)));
            if (r.TopStutterCulprits.Count > 0)
                lines.Add(new LocText("Фоновые процессы во время просадок: {0}.", LocText.Join(" · ", r.TopStutterCulprits)));
        }
        else if (r.DurationSeconds >= 10)
        {
            lines.Add("Плавный фреймтайм: заметных фризов за сессию не зафиксировано.");
        }

        if (r.VramUsageMaxPercent is >= 95)
            lines.Add(new LocText("Пик VRAM достиг {0:0}% — снижение качества текстур может убрать микрофризы.", r.VramUsageMaxPercent));
        if (r.GpuHotspotMaxC is >= 95)
            lines.Add(new LocText("Горячая точка GPU доходила до {0:0}°C — стоит сделать кривую вентилятора агрессивнее.", r.GpuHotspotMaxC));

        return lines;
    }

    /// <summary>Средний FPS самых медленных кадров: доля 0,01 — «1% low», 0,001 — «0,1% low».</summary>
    private static double? LowFromFramesUnsafe(ActiveSession s, double share)
    {
        int n = s.FrameStored;
        if (n <= 0) return null;
        var arr = new double[n];
        Array.Copy(s.FrameRing, arr, n);
        Array.Sort(arr);
        int k = Math.Max(1, (int)Math.Ceiling(n * share));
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
        return CompactSeconds(list, MaxStoredPoints);
    }

    /// <summary>
    /// Укрупняет посекундный график длинной сессии до <paramref name="maxPoints"/> точек: FPS усредняется по времени кадров,
    /// худший кадр остаётся худшим, температуры и загрузка — средние.
    /// </summary>
    internal static List<SessionSecondSample> CompactSeconds(List<SessionSecondSample> seconds, int maxPoints)
    {
        int step = (seconds.Count + maxPoints - 1) / maxPoints;
        return seconds.Chunk(Math.Max(1, step)).Select(chunk =>
        {
            var framed = chunk.Where(x => x.Frames > 0 && x.Fps is > 0).ToList();
            double frameSeconds = framed.Sum(x => x.Frames / x.Fps!.Value);
            return new SessionSecondSample
            {
                TimestampUtc = chunk[0].TimestampUtc,
                Frames = chunk.Sum(x => x.Frames),
                Fps = Round(frameSeconds > 0 ? framed.Sum(x => x.Frames) / frameSeconds : chunk.Average(x => x.Fps)),
                MaxFrameMs = Round(chunk.Max(x => x.MaxFrameMs)),
                GpuTempC = Round(chunk.Average(x => x.GpuTempC)),
                CpuTempC = Round(chunk.Average(x => x.CpuTempC)),
                GpuLoadPercent = Round(chunk.Average(x => x.GpuLoadPercent)),
                CpuLoadPercent = Round(chunk.Average(x => x.CpuLoadPercent)),
            };
        }).ToList();

        static double? Round(double? v) => v.HasValue ? Math.Round(v.Value, 1) : null;
    }

    private void ApplyEnvironmentUnsafe(ActiveSession s, DateTime ts, SessionEnvironmentSample sample)
    {
        if (ts != s.LastSampleUtc) (s.PreviousSampleUtc, s.LastSampleUtc) = (s.LastSampleUtc, ts);
        double? gpuTemp = SessionEnvironmentSample.Positive(sample.GpuTempC);
        double? gpuHot = SessionEnvironmentSample.Positive(sample.GpuHotspotC);
        double? cpuTemp = SessionEnvironmentSample.Positive(sample.CpuTempC);
        double? gpuLoad = SessionEnvironmentSample.Finite(sample.GpuLoadPercent);
        double? cpuLoad = SessionEnvironmentSample.Finite(sample.CpuLoadPercent);
        double? vramPct = SessionEnvironmentSample.Finite(sample.VramUsagePercent);
        double? gpuBusy = SessionEnvironmentSample.Positive(sample.GpuBusyMs);
        double? ftMs = SessionEnvironmentSample.Positive(sample.FrametimeMs);
        if (gpuTemp.HasValue) s.GpuTemp.Add(gpuTemp.Value);
        if (gpuHot.HasValue) s.GpuHotspot.Add(gpuHot.Value);
        if (cpuTemp.HasValue) s.CpuTemp.Add(cpuTemp.Value);
        if (vramPct.HasValue) s.VramPct.Add(vramPct.Value);
        if (gpuBusy.HasValue) s.GpuBusy.Add(gpuBusy.Value);
        if (ftMs.HasValue) s.FrameMsEnv.Add(ftMs.Value);
        if (sample.WorstFrameMs is double wm && wm > s.MaxWorstFrameEnvMs) s.MaxWorstFrameEnvMs = wm;

        if (gpuBusy.HasValue && ftMs.HasValue && ftMs.Value > 0.5)
        {
            s.BottleneckSamples++;
            double ratio = gpuBusy.Value / ftMs.Value;
            if (ratio >= 0.85) s.GpuBoundSamples++;
            else if (ratio <= 0.65) s.CpuBoundSamples++;
        }

        if (!string.IsNullOrWhiteSpace(sample.ThrottleReasons))
            ApplyThrottleUnsafe(s, sample.ThrottleReasons, ts);

        if (sample.StutterCountDelta > 0)
        {
            int st = sample.StutterCountDelta;
            s.StutterCount += st;
            bool recentThrottle = (ts - s.LastThrottleUtc).TotalSeconds <= 3.0;
            if (vramPct is >= 95.0) s.StutterVramCount += st;
            if ((recentThrottle && s.LastThrottleThermal) || gpuHot is >= 96 || gpuTemp is >= 85 || cpuTemp is >= 92)
                s.StutterThermalCount += st;
            if (recentThrottle && s.LastThrottlePower) s.StutterPowerCount += st;
            if (!string.IsNullOrWhiteSpace(sample.TopBgProcessName) && sample.TopBgProcessCpu is >= 12.0)
            {
                s.StutterBgProcessCount += st;
                string pn = sample.TopBgProcessName!;
                double pcpu = sample.TopBgProcessCpu.Value;
                if (s.BgCulprits.TryGetValue(pn, out var cur))
                    s.BgCulprits[pn] = (cur.Hits + st, Math.Max(cur.PeakCpu, pcpu));
                else
                    s.BgCulprits[pn] = (st, pcpu);
            }
        }

        if (gpuTemp.HasValue || cpuTemp.HasValue || gpuLoad.HasValue || cpuLoad.HasValue)
        {
            var b = GetBucketUnsafe(s, ts);
            if (gpuTemp.HasValue) { b.GpuTempSum += gpuTemp.Value; b.GpuTempCount++; }
            if (cpuTemp.HasValue) { b.CpuTempSum += cpuTemp.Value; b.CpuTempCount++; }
            if (gpuLoad.HasValue) { b.GpuLoadSum += gpuLoad.Value; b.GpuLoadCount++; }
            if (cpuLoad.HasValue) { b.CpuLoadSum += cpuLoad.Value; b.CpuLoadCount++; }
        }
    }

    private void ApplyThrottleUnsafe(ActiveSession s, string? reasonMask, DateTime ts)
    {
        if (string.IsNullOrWhiteSpace(reasonMask)) return;
        var reasons = new List<string>();
        foreach (var token in reasonMask.Split(new[] { '|', ',', ';', '+', ' ', '\t', '\r', '\n' },
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string r = token.ToUpperInvariant();
            if (r is "NONE" or "NO" or "FALSE" or "NULL" || !r.Any(char.IsLetter)) continue;
            if (!reasons.Contains(r, StringComparer.Ordinal)) reasons.Add(r);
        }
        if (reasons.Count == 0) return;

        // Троттлинг длился с предыдущего замера, каким бы ни был шаг опроса; событие — только начало троттлинга, а не каждый замер.
        DateTime previous = s.LastSampleUtc == ts ? s.PreviousSampleUtc : s.LastSampleUtc;
        if (previous < s.LastThrottleUtc) previous = s.LastThrottleUtc;
        double elapsed = previous == DateTime.MinValue ? double.PositiveInfinity : (ts - previous).TotalSeconds;
        double step = elapsed <= MaxThrottleStepSeconds ? Math.Max(0, elapsed) : _throttleSampleSeconds;
        bool Continues(DateTime last) => last != DateTime.MinValue && last >= previous && elapsed <= MaxThrottleStepSeconds;

        if (!Continues(s.LastThrottleUtc)) s.ThrottleEvents++;
        s.ThrottleSeconds += step;
        foreach (var reason in reasons)
        {
            if (!s.Throttles.TryGetValue(reason, out var state))
            {
                state = new ThrottleState();
                s.Throttles[reason] = state;
            }
            if (!Continues(state.LastUtc)) state.Events++;
            state.Seconds += step;
            state.LastUtc = ts;
        }
        s.LastThrottleUtc = ts;
        s.LastThrottleThermal = reasons.Any(r => r.Contains("THERMAL", StringComparison.Ordinal));
        s.LastThrottlePower = reasons.Any(r => r.Contains("POWER", StringComparison.Ordinal));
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
        _unreadFile = false;
        if (_reportsFilePath == null || !File.Exists(_reportsFilePath)) return;
        try
        {
            string json = File.ReadAllText(_reportsFilePath);
            var stored = JsonSerializer.Deserialize<StoredReports>(json, JsonOptions);
            var loaded = new List<SessionReport>();
            foreach (var r in (stored?.Reports ?? throw new JsonException("no reports")).Where(r => r != null))
            {
                r.AppName ??= "";
                // Старые версии сохраняли в отчёты кадры обоев, браузеров и служб периферии — не показываем этот шум.
                if (!GameSessionDetector.IsRecognizedGameReport(r.AppName)) continue;
                if (_ignored.Contains(NormalizeApp(r.AppName))) continue;
                r.ThrottleReasons = (r.ThrottleReasons ?? new()).Where(t => t?.Reason != null && t.Reason.Any(char.IsLetter)).ToList();
                r.Seconds = CompactSeconds((r.Seconds ?? new()).Where(x => x != null).ToList(), MaxStoredPoints);
                r.TopStutterCulprits ??= new List<LocText>();
                r.AutopsySummary ??= new List<LocText>();
                r.BottleneckVerdict ??= "";
                if (r.StartUtc.Kind != DateTimeKind.Utc) r.StartUtc = DateTime.SpecifyKind(r.StartUtc, DateTimeKind.Utc);
                if (r.EndUtc.Kind != DateTimeKind.Utc) r.EndUtc = DateTime.SpecifyKind(r.EndUtc, DateTimeKind.Utc);
                loaded.Add(r);
            }
            _reports.AddRange(loaded);
            TrimReportsUnsafe();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Файл цел, но сейчас занят (антивирус, синхронизация): дочитаем его перед первой записью.
            _lastError = "session reports load: " + ex.Message;
            _unreadFile = true;
        }
        catch (Exception ex)
        {
            // Повреждённый файл сохраняем рядом: из него ещё можно достать старые отчёты.
            _lastError = "session reports load: " + ex.Message;
            try
            {
                string copy = _reportsFilePath + ".bad-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                File.Move(_reportsFilePath, copy, overwrite: true);
            }
            catch { _unreadFile = true; }
        }
    }

    private void TrimReportsUnsafe()
    {
        if (_reports.Count > MaxStoredSessions)
            _reports.RemoveRange(MaxStoredSessions, _reports.Count - MaxStoredSessions);
    }

    private void SaveReportsUnsafe()
    {
        if (_reportsFilePath != null && _unreadFile)
        {
            LoadReportsUnsafe();
            // Прежние отчёты так и не прочитаны и не отложены: лучше не сохранить новый, чем стереть все старые.
            if (_unreadFile) return;
        }
        TrimReportsUnsafe();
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

/// <summary>Сравнение двух игровых сессий A vs B («до драйвера / андервольта» vs «после»).</summary>
public sealed record SessionDiff(
    string BaselineLabel,
    string CandidateLabel,
    double AvgFpsDelta,
    double? AvgFpsDeltaPct,
    double? Low1FpsDelta,
    double? Low1FpsDeltaPct,
    double? WorstFrameMsDelta,
    double? GpuTempMaxDelta,
    double? CpuTempMaxDelta,
    int StutterDelta,
    LocText Verdict);

public static class SessionComparer
{
    public static SessionDiff Compare(SessionReport baseline, SessionReport candidate)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidate);

        double avgDelta = Math.Round(candidate.AvgFps - baseline.AvgFps, 1);
        double? avgPct = baseline.AvgFps > 0.1 ? Math.Round(avgDelta * 100.0 / baseline.AvgFps, 1) : null;

        double? low1Delta = baseline.Low1Fps.HasValue && candidate.Low1Fps.HasValue
            ? Math.Round(candidate.Low1Fps.Value - baseline.Low1Fps.Value, 1) : null;
        double? low1Pct = low1Delta.HasValue && baseline.Low1Fps!.Value > 0.1
            ? Math.Round(low1Delta.Value * 100.0 / baseline.Low1Fps.Value, 1) : null;

        double? worstDelta = baseline.WorstFrameMs.HasValue && candidate.WorstFrameMs.HasValue
            ? Math.Round(candidate.WorstFrameMs.Value - baseline.WorstFrameMs.Value, 1) : null;
        double? gpuTempDelta = baseline.GpuTempMaxC.HasValue && candidate.GpuTempMaxC.HasValue
            ? Math.Round(candidate.GpuTempMaxC.Value - baseline.GpuTempMaxC.Value, 1) : null;
        double? cpuTempDelta = baseline.CpuTempMaxC.HasValue && candidate.CpuTempMaxC.HasValue
            ? Math.Round(candidate.CpuTempMaxC.Value - baseline.CpuTempMaxC.Value, 1) : null;
        int stutterDelta = candidate.StutterCount - baseline.StutterCount;

        var parts = new List<LocText>();
        if (avgPct.HasValue && Math.Abs(avgPct.Value) >= 1.5)
            parts.Add(new LocText("средний FPS {0:+0.0;-0.0;0.0} ({1:+0.0;-0.0;0.0}%)", avgDelta, avgPct));
        if (low1Pct.HasValue && Math.Abs(low1Pct.Value) >= 1.5)
            parts.Add(new LocText("1% low {0:+0.0;-0.0;0.0} ({1:+0.0;-0.0;0.0}%)", low1Delta, low1Pct));
        if (gpuTempDelta.HasValue && Math.Abs(gpuTempDelta.Value) >= 1.0)
            parts.Add(new LocText("макс. температура GPU {0:+0.0;-0.0;0.0}°C", gpuTempDelta));
        if (stutterDelta != 0)
            parts.Add(new LocText("статтеры {0:+0;-0;0}", stutterDelta));

        LocText verdict = parts.Count == 0
            ? "Показатели практически одинаковы (в пределах погрешности)."
            : LocText.Join(" · ", parts);

        return new SessionDiff(
            $"{baseline.AppName} ({Fmt.DayTime(baseline.StartLocal)})",
            $"{candidate.AppName} ({Fmt.DayTime(candidate.StartLocal)})",
            avgDelta, avgPct, low1Delta, low1Pct, worstDelta, gpuTempDelta, cpuTempDelta, stutterDelta, verdict);
    }
}
