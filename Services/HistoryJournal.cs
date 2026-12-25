using System.Globalization;
using System.IO;
using System.Text;

namespace PulseEye.Services;

/// <summary>
/// Один сэмпл журнала. Все показания датчиков nullable: отсутствующий датчик = null.
/// Timestamp — локальное время замера (DateTime.Now).
/// </summary>
public sealed record HistorySample
{
    public DateTime Timestamp { get; init; }
    public double? CpuLoadPercent { get; init; }
    public double? CpuTempC { get; init; }
    public double? RamLoadPercent { get; init; }
    public double? RamUsedGb { get; init; }
    public double? RamTotalGb { get; init; }

    public bool GpuValid { get; init; }
    public double? GpuLoadPercent { get; init; }
    public double? GpuTempC { get; init; }
    public double? GpuPowerW { get; init; }
    public double? GpuFanPercent { get; init; }
    public double? GpuMemUsedMb { get; init; }
    public double? GpuMemTotalMb { get; init; }
    public double? GpuClockMhz { get; init; }

    public double? Fps { get; init; }
    public string? FpsApp { get; init; }
    public double? FrametimeMs { get; init; }
    public double? NetDownMbps { get; init; }
    public double? NetUpMbps { get; init; }
    public double? PingMs { get; init; }

    /// <summary>Снимок -> сэмпл. Время по умолчанию — DateTime.Now.</summary>
    public static HistorySample FromSnapshot(SensorSnapshot snapshot, DateTime? at = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        bool gpu = snapshot.GpuOk;
        // В снимке 0 означает и «ноль», и «датчика нет». Работающая карта не потребляет 0 Вт и не стоит на 0 МГц,
        // а 0% кулера возможен, только если кулер вообще найден.
        bool vram = gpu && snapshot.GpuMemTotalMb > 0;
        bool fan = gpu && (snapshot.GpuFanCount > 0 || snapshot.GpuFanPercent > 0);
        bool fps = snapshot.FpsOk && double.IsFinite(snapshot.Fps) && snapshot.Fps > 0;
        bool ram = double.IsFinite(snapshot.RamTotalGb) && snapshot.RamTotalGb > 0;
        return new HistorySample
        {
            Timestamp = at ?? DateTime.Now,
            CpuLoadPercent = Finite(snapshot.CpuLoad),
            CpuTempC = Positive(snapshot.CpuTempC),
            RamLoadPercent = ram ? Finite(snapshot.RamLoadPercent) : null,
            RamUsedGb = ram ? Finite(snapshot.RamUsedGb) : null,
            RamTotalGb = ram ? Finite(snapshot.RamTotalGb) : null,
            GpuValid = gpu,
            GpuLoadPercent = gpu ? Finite(snapshot.GpuLoad) : null,
            GpuTempC = gpu ? Positive(snapshot.GpuTemp) : null,
            GpuPowerW = gpu ? Positive(snapshot.GpuPowerW) : null,
            GpuFanPercent = fan ? Finite(snapshot.GpuFanPercent) : null,
            GpuMemUsedMb = vram || gpu && snapshot.GpuMemUsedMb > 0 ? Finite(snapshot.GpuMemUsedMb) : null,
            GpuMemTotalMb = vram ? Finite(snapshot.GpuMemTotalMb) : null,
            GpuClockMhz = gpu ? Positive(snapshot.GpuClockMhz) : null,
            Fps = fps ? snapshot.Fps : null,
            FpsApp = fps && !string.IsNullOrWhiteSpace(snapshot.FpsLabel) ? snapshot.FpsLabel.Trim() : null,
            FrametimeMs = fps && snapshot.FrametimeMs is double ft && ft > 0 ? ft : null,
            NetDownMbps = snapshot.NetOk ? Finite(snapshot.NetDownMbps) : null,
            NetUpMbps = snapshot.NetOk ? Finite(snapshot.NetUpMbps) : null,
            PingMs = snapshot.PingOk ? Finite(snapshot.PingMs) : null,
        };
    }

    private static double? Finite(double v) => double.IsFinite(v) ? v : null;
    private static double? Finite(double? v) => v.HasValue && double.IsFinite(v.Value) ? v.Value : null;
    private static double? Positive(double v) => double.IsFinite(v) && v > 0 ? v : null;
    private static double? Positive(double? v) => v.HasValue && double.IsFinite(v.Value) && v.Value > 0 ? v.Value : null;
}

/// <summary>Метрика, по которой выбираются min/max при прореживании графика.</summary>
public enum HistoryMetric
{
    CpuLoad,
    CpuTemp,
    RamLoadPercent,
    GpuLoad,
    GpuTemp,
    GpuPower,
    GpuFanPercent,
    GpuMemUsedMb,
    GpuMemTotalMb,
    GpuClockMhz,
    Fps,
    FrametimeMs,
    NetDownMbps,
    NetUpMbps,
    PingMs,
}

/// <summary>Итоги по всем сэмплам окна, в которых показатель был.</summary>
public readonly record struct HistoryStats(int Count, double Min, double Average, double Max);

/// <summary>
/// Кольцевой журнал сэмплов с фиксированной частотой (по умолчанию 1 с) и окном хранения
/// от 1 минуты до 24 часов. Память ограничена: CapacitySamples = Retention/Cadence + 1
/// (не более HardCapacityLimit сэмплов). Все публичные методы потокобезопасны.
/// </summary>
public sealed class HistoryJournal
{
    public const int HardCapacityLimit = 250_000;
    public static readonly TimeSpan MinRetention = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaxRetention = TimeSpan.FromMinutes(1440);
    public static readonly TimeSpan MinCadence = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan MaxCadence = TimeSpan.FromSeconds(60);

    private const string CsvHeader =
        "TimestampLocal,TimestampUtc,CpuLoadPercent,CpuTempC,RamLoadPercent,RamUsedGb,RamTotalGb," +
        "GpuValid,GpuLoadPercent,GpuTempC,GpuPowerW,GpuFanPercent,GpuMemUsedMb,GpuMemTotalMb,GpuClockMhz,Fps,FpsApp,FrametimeMs,NetDownMbps,NetUpMbps,PingMs";

    /// <summary>Отставание больше этого — не опоздавший сэмпл, а перевод часов Windows назад.</summary>
    private static readonly TimeSpan ClockSetBack = TimeSpan.FromSeconds(3);

    private readonly object _sync = new();
    private HistorySample?[] _buffer;
    private int _head;   // следующий слот записи
    private int _count;

    public TimeSpan Retention { get; private set; }
    public TimeSpan Cadence { get; }
    public int CapacitySamples { get; private set; }

    /// <param name="retention">Окно хранения (1 мин … 24 ч), по умолчанию 60 минут.</param>
    /// <param name="cadence">Ожидаемый шаг сэмплов (0.1 … 60 с), по умолчанию 1 секунда. Влияет только на CapacitySamples.</param>
    /// <param name="maxSamples">Дополнительный предел ёмкости (&gt; 0), иначе только по окну/шагу.</param>
    public HistoryJournal(TimeSpan? retention = null, TimeSpan? cadence = null, int maxSamples = 0)
    {
        var r = retention ?? TimeSpan.FromMinutes(60);
        if (!double.IsFinite(r.TotalSeconds) || r <= TimeSpan.Zero) r = TimeSpan.FromMinutes(60);
        Retention = r < MinRetention ? MinRetention : (r > MaxRetention ? MaxRetention : r);

        var c = cadence ?? TimeSpan.FromSeconds(1);
        if (!double.IsFinite(c.TotalSeconds) || c <= TimeSpan.Zero) c = TimeSpan.FromSeconds(1);
        Cadence = c < MinCadence ? MinCadence : (c > MaxCadence ? MaxCadence : c);

        int fromWindow = (int)Math.Ceiling(Retention.TotalSeconds / Cadence.TotalSeconds) + 1;
        int cap = maxSamples > 0 ? Math.Min(maxSamples, fromWindow) : fromWindow;
        CapacitySamples = Math.Clamp(cap, 2, HardCapacityLimit);
        _buffer = new HistorySample?[CapacitySamples];
    }

    public int Count { get { lock (_sync) return _count; } }
    public HistorySample? Oldest { get { lock (_sync) return _count > 0 ? At(0) : null; } }
    public HistorySample? Newest { get { lock (_sync) return _count > 0 ? At(_count - 1) : null; } }

    /// <summary>Добавляет снимок с отметкой DateTime.Now.</summary>
    public bool Add(SensorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Add(HistorySample.FromSnapshot(snapshot));
    }

    /// <summary>
    /// Добавляет сэмпл. Сэмпл с тем же временем заменяет последний; более старый, чем последний,
    /// отбрасывается (журнал хранит монотонную последовательность). Если часы перевели назад, прежние сэмплы
    /// сдвигаются вслед за ними: история остаётся непрерывной, а запись не ждёт, пока часы догонят старое время.
    /// Возвращает true, если сэмпл принят.
    /// </summary>
    public bool Add(HistorySample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        lock (_sync)
        {
            if (_count > 0)
            {
                var newest = At(_count - 1);
                if (newest.Timestamp - sample.Timestamp > ClockSetBack)
                {
                    ShiftUnsafe(sample.Timestamp - Cadence - newest.Timestamp);
                    newest = At(_count - 1);
                }
                if (sample.Timestamp < newest.Timestamp) return false;
                if (sample.Timestamp == newest.Timestamp)
                {
                    _buffer[(_head - 1 + CapacitySamples) % CapacitySamples] = sample;
                    return true;
                }
            }

            _buffer[_head] = sample;
            _head = (_head + 1) % CapacitySamples;
            if (_count < CapacitySamples) _count++;
            TrimUnsafe();
            return true;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            Array.Clear(_buffer, 0, _buffer.Length);
            _head = 0;
            _count = 0;
        }
    }

    /// <summary>Меняет окно хранения на лету. Более старые сэмплы отбрасываются, история до них сохраняется.</summary>
    public void Resize(TimeSpan retention)
    {
        if (!double.IsFinite(retention.TotalSeconds) || retention <= TimeSpan.Zero) return;
        var clamped = retention < MinRetention ? MinRetention : (retention > MaxRetention ? MaxRetention : retention);
        lock (_sync)
        {
            if (clamped == Retention) return;
            int newCap = Math.Clamp((int)Math.Ceiling(clamped.TotalSeconds / Cadence.TotalSeconds) + 1, 2, HardCapacityLimit);
            var next = new HistorySample?[newCap];
            int keep = Math.Min(_count, newCap);
            int start = _count - keep;
            for (int i = 0; i < keep; i++) next[i] = At(start + i);
            _buffer = next;
            _head = keep % newCap;
            _count = keep;
            CapacitySamples = newCap;
            Retention = clamped;
        }
    }

    /// <summary>Все удерживаемые сэмплы, от старых к новым (копия).</summary>
    public IReadOnlyList<HistorySample> GetAll()
    {
        lock (_sync)
        {
            var list = new List<HistorySample>(_count);
            for (int i = 0; i < _count; i++) list.Add(At(i));
            return list;
        }
    }

    /// <summary>Сэмплы в диапазоне [fromLocal, toLocal] включительно, от старых к новым.</summary>
    public IReadOnlyList<HistorySample> GetRange(DateTime fromLocal, DateTime toLocal)
    {
        if (toLocal < fromLocal) return Array.Empty<HistorySample>();
        lock (_sync)
        {
            var list = new List<HistorySample>();
            for (int i = 0; i < _count; i++)
            {
                var s = At(i);
                if (s.Timestamp < fromLocal || s.Timestamp > toLocal) continue;
                list.Add(s);
            }
            return list;
        }
    }

    /// <summary>Сэмплы за последние <paramref name="window"/> относительно nowLocal (по умолчанию DateTime.Now).</summary>
    public IReadOnlyList<HistorySample> GetLast(TimeSpan window, DateTime? nowLocal = null)
    {
        if (window <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(window));
        DateTime to = nowLocal ?? DateTime.Now;
        return GetRange(to - window, to);
    }

    /// <summary>Сэмплы за последние N минут (1 … retention).</summary>
    public IReadOnlyList<HistorySample> GetLastMinutes(double minutes, DateTime? nowLocal = null)
    {
        if (!(minutes > 0) || double.IsInfinity(minutes)) throw new ArgumentOutOfRangeException(nameof(minutes));
        double capped = Math.Min(minutes, Retention.TotalMinutes);
        return GetLast(TimeSpan.FromMinutes(capped), nowLocal);
    }

    /// <summary>Прореженные точки для графика за последние <paramref name="window"/> (не более maxPoints).</summary>
    public IReadOnlyList<HistorySample> GetGraph(TimeSpan window, int maxPoints = 600,
        HistoryMetric metric = HistoryMetric.CpuLoad, DateTime? nowLocal = null)
    {
        var raw = GetLast(window, nowLocal);
        return Downsample(raw, maxPoints, metric);
    }

    /// <summary>
    /// Минимум, среднее и максимум показателя по всем исходным сэмплам за последние <paramref name="window"/>; null — данных нет.
    /// По точкам графика их считать нельзя: прореживание оставляет только крайние значения.
    /// </summary>
    public HistoryStats? GetStats(TimeSpan window, HistoryMetric metric, DateTime? nowLocal = null)
    {
        int count = 0;
        double min = double.PositiveInfinity, max = double.NegativeInfinity, sum = 0;
        foreach (var sample in GetLast(window, nowLocal))
        {
            if (GetMetric(sample, metric) is not double v || !double.IsFinite(v)) continue;
            count++;
            sum += v;
            min = Math.Min(min, v);
            max = Math.Max(max, v);
        }
        return count > 0 ? new HistoryStats(count, min, sum / count, max) : null;
    }

    /// <summary>
    /// Прореживание: точки группируются по времени, из каждой группы берутся сэмпл с минимумом
    /// и сэмпл с максимумом выбранной метрики (до 2 точек на группу, порядок сохраняется).
    /// Так пики не теряются. Результат содержит не более maxPoints точек.
    /// </summary>
    public static IReadOnlyList<HistorySample> Downsample(IReadOnlyList<HistorySample> samples,
        int maxPoints = 600, HistoryMetric metric = HistoryMetric.CpuLoad)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (maxPoints <= 0) throw new ArgumentOutOfRangeException(nameof(maxPoints));
        int n = samples.Count;
        if (n == 0) return Array.Empty<HistorySample>();
        if (n <= maxPoints)
        {
            var copy = new HistorySample[n];
            for (int i = 0; i < n; i++) copy[i] = samples[i];
            return copy;
        }
        if (maxPoints == 1) return new[] { samples[n - 1] };

        int bucketCount = Math.Max(1, maxPoints / 2);
        DateTime t0 = samples[0].Timestamp, t1 = samples[n - 1].Timestamp;
        double span = (t1 - t0).TotalSeconds;
        var result = new List<HistorySample>(maxPoints);

        int idx = 0;
        while (idx < n)
        {
            int b = BucketIndex(samples[idx].Timestamp, t0, span, bucketCount);
            int end = idx + 1;
            while (end < n && BucketIndex(samples[end].Timestamp, t0, span, bucketCount) == b) end++;

            int minI = -1, maxI = -1;
            double minV = 0, maxV = 0;
            for (int j = idx; j < end; j++)
            {
                double? v = GetMetric(samples[j], metric);
                if (!v.HasValue || !double.IsFinite(v.Value)) continue;
                double d = v.Value;
                if (minI < 0 || d < minV) { minI = j; minV = d; }
                if (maxI < 0 || d > maxV) { maxI = j; maxV = d; }
            }

            if (minI < 0) result.Add(samples[idx]);
            else if (minI == maxI) result.Add(samples[minI]);
            else if (minI < maxI) { result.Add(samples[minI]); result.Add(samples[maxI]); }
            else { result.Add(samples[maxI]); result.Add(samples[minI]); }

            idx = end;
        }
        return result;
    }

    /// <summary>Значение метрики сэмпла для выбора min/max.</summary>
    public static double? GetMetric(HistorySample sample, HistoryMetric metric)
    {
        ArgumentNullException.ThrowIfNull(sample);
        return metric switch
        {
            HistoryMetric.CpuLoad => sample.CpuLoadPercent,
            HistoryMetric.CpuTemp => sample.CpuTempC,
            HistoryMetric.RamLoadPercent => sample.RamLoadPercent,
            HistoryMetric.GpuLoad => sample.GpuLoadPercent,
            HistoryMetric.GpuTemp => sample.GpuTempC,
            HistoryMetric.GpuPower => sample.GpuPowerW,
            HistoryMetric.GpuFanPercent => sample.GpuFanPercent,
            HistoryMetric.GpuMemUsedMb => sample.GpuMemUsedMb,
            HistoryMetric.GpuMemTotalMb => sample.GpuMemTotalMb,
            HistoryMetric.GpuClockMhz => sample.GpuClockMhz,
            HistoryMetric.Fps => sample.Fps,
            HistoryMetric.FrametimeMs => sample.FrametimeMs,
            HistoryMetric.NetDownMbps => sample.NetDownMbps,
            HistoryMetric.NetUpMbps => sample.NetUpMbps,
            HistoryMetric.PingMs => sample.PingMs,
            _ => null,
        };
    }

    /// <summary>CSV полного журнала или выбранного диапазона (включительно). InvariantCulture, заголовок, экранирование.</summary>
    public string ExportCsv(DateTime? fromLocal = null, DateTime? toLocal = null)
    {
        var list = new List<HistorySample>();
        lock (_sync)
        {
            for (int i = 0; i < _count; i++)
            {
                var s = At(i);
                if (fromLocal.HasValue && s.Timestamp < fromLocal.Value) continue;
                if (toLocal.HasValue && s.Timestamp > toLocal.Value) continue;
                list.Add(s);
            }
        }
        return ToCsv(list);
    }

    /// <summary>CSV из произвольной последовательности сэмплов (public для тестов и внешних источников).</summary>
    public static string ToCsv(IEnumerable<HistorySample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var sb = new StringBuilder();
        sb.Append(CsvHeader).Append("\r\n");
        foreach (var s in samples)
        {
            sb.Append(Escape(s.Timestamp.ToString("O", CultureInfo.InvariantCulture))).Append(',');
            sb.Append(Escape(s.Timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture))).Append(',');
            sb.Append(Number(s.CpuLoadPercent)).Append(',');
            sb.Append(Number(s.CpuTempC)).Append(',');
            sb.Append(Number(s.RamLoadPercent)).Append(',');
            sb.Append(Number(s.RamUsedGb)).Append(',');
            sb.Append(Number(s.RamTotalGb)).Append(',');
            sb.Append(s.GpuValid ? "true" : "false").Append(',');
            sb.Append(Number(s.GpuLoadPercent)).Append(',');
            sb.Append(Number(s.GpuTempC)).Append(',');
            sb.Append(Number(s.GpuPowerW)).Append(',');
            sb.Append(Number(s.GpuFanPercent)).Append(',');
            sb.Append(Number(s.GpuMemUsedMb)).Append(',');
            sb.Append(Number(s.GpuMemTotalMb)).Append(',');
            sb.Append(Number(s.GpuClockMhz)).Append(',');
            sb.Append(Number(s.Fps)).Append(',');
            sb.Append(Escape(s.FpsApp)).Append(',');
            sb.Append(Number(s.FrametimeMs)).Append(',');
            sb.Append(Number(s.NetDownMbps)).Append(',');
            sb.Append(Number(s.NetUpMbps)).Append(',');
            sb.Append(Number(s.PingMs)).Append("\r\n");
        }
        return sb.ToString();
    }

    /// <summary>
    /// Асинхронно пишет CSV в файл (UTF-8 без BOM) через временный файл в том же каталоге
    /// и атомарную замену. Диалоги не открываются; каталог создаётся при необходимости.
    /// </summary>
    public async Task ExportCsvToFileAsync(string path, DateTime? fromLocal = null, DateTime? toLocal = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Path is required.", nameof(path));
        string csv = ExportCsv(fromLocal, toLocal);
        await AtomicWriteAllTextAsync(path, csv, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Синхронная атомарная запись текста (UTF-8 без BOM): временный файл + замена.</summary>
    public static void AtomicWriteAllText(string path, string content)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Path is required.", nameof(path));
        string full = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string temp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temp, full, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }
    }

    /// <summary>Асинхронный вариант атомарной записи текста.</summary>
    public static async Task AtomicWriteAllTextAsync(string path, string content,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Path is required.", nameof(path));
        string full = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string temp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, content,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken).ConfigureAwait(false);
            File.Move(temp, full, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }
    }

    private static int BucketIndex(DateTime t, DateTime t0, double spanSeconds, int bucketCount)
    {
        if (!(spanSeconds > 0)) return 0;
        double frac = (t - t0).TotalSeconds / spanSeconds;
        int idx = (int)(frac * bucketCount);
        if (idx < 0) idx = 0;
        if (idx >= bucketCount) idx = bucketCount - 1;
        return idx;
    }

    private static string Number(double? v) =>
        v.HasValue && double.IsFinite(v.Value) ? v.Value.ToString("R", CultureInfo.InvariantCulture) : "";

    private static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        bool needsQuote = value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0
                          || char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]);
        if (!needsQuote) return value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private HistorySample At(int logicalIndex) =>
        _buffer[(_head - _count + logicalIndex + CapacitySamples) % CapacitySamples]!;

    private void ShiftUnsafe(TimeSpan offset)
    {
        for (int i = 0; i < _count; i++)
        {
            int slot = (_head - _count + i + CapacitySamples) % CapacitySamples;
            _buffer[slot] = _buffer[slot]! with { Timestamp = _buffer[slot]!.Timestamp + offset };
        }
    }

    private void TrimUnsafe()
    {
        while (_count > 0)
        {
            var newest = At(_count - 1);
            var oldest = At(0);
            if (newest.Timestamp - oldest.Timestamp <= Retention) break;
            _buffer[(_head - _count + CapacitySamples) % CapacitySamples] = null;
            _count--;
        }
    }
}
