using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace SysPulse.Services;

public sealed class NetworkReading
{
    public double DownloadMbps { get; init; }
    public double UploadMbps { get; init; }
    public string AdapterName { get; init; } = "";
    public bool NetworkAvailable { get; init; }
    public double? PingMs { get; init; }
    public double? JitterMs { get; init; }
    public double PacketLossPercent { get; init; }
    public string PingHost { get; init; } = "1.1.1.1";
    public bool PingOk { get; init; }
}

/// <summary>Строка таблицы сетевых интерфейсов Windows: счётчики байт и признаки, по которым трафик считается один раз.</summary>
internal readonly record struct AdapterCounters(ulong Id, string Name, bool Up, bool Hardware, bool Filter, bool Pseudo, long Rx, long Tx);

/// <summary>
/// Лёгкий датчик сети и качества соединения (без прав администратора):
///  * реальная скорость приёма/отдачи (Мбит/с) по активным физическим адаптерам, каждый байт — один раз;
///  * фоновый ICMP ping с расчётом джиттера (мс) и потерь пакетов (%) за скользящее окно.
/// </summary>
public sealed class NetworkSensor : IDisposable
{
    private const int PingWindowSize = 30;

    private readonly object _sync = new();
    private readonly Queue<double?> _pingWindow = new(PingWindowSize);
    private Dictionary<ulong, AdapterCounters> _prevAdapters = new();
    private long _lastByteSampleTicks;
    private double _downMbps;
    private double _upMbps;
    private string _adapterName = "";
    private bool _netAvailable;

    private string _pingHost = "1.1.1.1";
    private bool _pingEnabled;
    // Меняется вместе с сервером и выключателем: ответ на запрос, отправленный до смены, в новую статистику не попадает.
    private int _pingEpoch;
    private double? _lastPingMs;
    private double? _jitterMs;
    private double _packetLossPct;
    private bool _pingOk;

    private System.Threading.Timer? _pingTimer;
    private int _pingInFlight;
    private volatile bool _disposed;

    /// <summary>Пинг выключен, пока его явно не включат: без согласия пользователя в сеть ничего не уходит.</summary>
    public NetworkSensor(string? pingHost = null, bool pingEnabled = false)
    {
        try
        {
            _prevAdapters = SelectAdapters(ReadAdapters()).ToDictionary(a => a.Id);
            _lastByteSampleTicks = Stopwatch.GetTimestamp();
        }
        catch { }
        Configure(pingHost, pingEnabled);
    }

    public void Configure(string? pingHost, bool pingEnabled)
    {
        string normalized = string.IsNullOrWhiteSpace(pingHost) ? "1.1.1.1" : pingHost.Trim();
        lock (_sync)
        {
            if (_disposed) return;
            if (!string.Equals(_pingHost, normalized, StringComparison.OrdinalIgnoreCase) || _pingEnabled != pingEnabled)
            {
                _pingHost = normalized;
                _pingEnabled = pingEnabled;
                _pingEpoch++;
                _pingWindow.Clear();
                _lastPingMs = null;
                _jitterMs = null;
                _packetLossPct = 0;
                _pingOk = false;
            }
            if (!pingEnabled)
            {
                _pingTimer?.Dispose();
                _pingTimer = null;
            }
            else _pingTimer ??= new System.Threading.Timer(_ => _ = PingTickAsync(), null, TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(2));
        }
    }

    public NetworkReading Sample()
    {
        SampleThroughput();
        lock (_sync)
        {
            return new NetworkReading
            {
                DownloadMbps = _downMbps,
                UploadMbps = _upMbps,
                AdapterName = _adapterName,
                NetworkAvailable = _netAvailable,
                PingMs = _lastPingMs,
                JitterMs = _jitterMs,
                PacketLossPercent = _packetLossPct,
                PingHost = _pingHost,
                PingOk = _pingEnabled && _pingOk,
            };
        }
    }

    /// <summary>Чистый расчёт джиттера и % потерь по окну пингов (покрыт автотестами).</summary>
    public static (double? LastMs, double? JitterMs, double LossPercent) ComputePingStats(IReadOnlyList<double?> window)
    {
        if (window == null || window.Count == 0) return (null, null, 0);
        int lost = 0;
        double? lastOk = null;
        double? prevOk = null;
        double jitterSum = 0;
        int jitterPairs = 0;

        for (int i = 0; i < window.Count; i++)
        {
            double? v = window[i];
            if (!v.HasValue || !double.IsFinite(v.Value) || v.Value < 0)
            {
                lost++;
                continue;
            }
            if (prevOk.HasValue)
            {
                jitterSum += Math.Abs(v.Value - prevOk.Value);
                jitterPairs++;
            }
            prevOk = v.Value;
            lastOk = v.Value;
        }

        double loss = Math.Round(lost * 100.0 / window.Count, 1);
        double? jitter = jitterPairs > 0 ? Math.Round(jitterSum / jitterPairs, 1) : (lastOk.HasValue ? 0.0 : null);
        return (lastOk.HasValue ? Math.Round(lastOk.Value, 1) : null, jitter, loss);
    }

    /// <summary>
    /// Адаптеры, по которым считается скорость. Трафик VPN, моста и виртуального коммутатора проходит и через сетевую карту,
    /// поэтому при работающей карте берём только карты. Без неё (например, модем через Bluetooth) — виртуальные с трафиком.
    /// </summary>
    internal static List<AdapterCounters> SelectAdapters(IEnumerable<AdapterCounters> all)
    {
        var up = all.Where(a => a.Up && !a.Filter && !a.Pseudo).ToList();
        var physical = up.Where(a => a.Hardware).ToList();
        return physical.Count > 0 ? physical : up.Where(a => a.Rx > 0 || a.Tx > 0).ToList();
    }

    /// <summary>Скорость между двумя замерами. Виртуальные адаптеры не складываются: один и тот же трафик идёт сквозь несколько.</summary>
    internal static (double DownMbps, double UpMbps, string Name) ComputeThroughput(
        IReadOnlyDictionary<ulong, AdapterCounters> previous, IReadOnlyList<AdapterCounters> current, double seconds)
    {
        if (current.Count == 0 || !(seconds > 0)) return (0, 0, "");
        var deltas = current.Select(a => previous.TryGetValue(a.Id, out var p)
            ? (a.Name, Rx: Math.Max(0, a.Rx - p.Rx), Tx: Math.Max(0, a.Tx - p.Tx))
            : (a.Name, Rx: 0L, Tx: 0L)).ToList();
        var busiest = deltas.MaxBy(d => d.Rx + d.Tx);
        bool physical = current[0].Hardware;
        double rx = physical ? deltas.Sum(d => (double)d.Rx) : busiest.Rx;
        double tx = physical ? deltas.Sum(d => (double)d.Tx) : busiest.Tx;
        double toMbps = 8.0 / 1_000_000.0 / seconds;
        return (Math.Round(rx * toMbps, 2), Math.Round(tx * toMbps, 2), busiest.Name);
    }

    private void SampleThroughput()
    {
        try
        {
            long now = Stopwatch.GetTimestamp();
            double dt = (now - _lastByteSampleTicks) / (double)Stopwatch.Frequency;
            if (dt < 0.15) return;
            var current = SelectAdapters(ReadAdapters());
            var (down, up, name) = ComputeThroughput(_prevAdapters, current, dt);
            _lastByteSampleTicks = now;
            _prevAdapters = current.ToDictionary(a => a.Id);

            lock (_sync)
            {
                _netAvailable = current.Count > 0;
                _downMbps = down;
                _upMbps = up;
                if (name.Length > 0) _adapterName = name;
            }
        }
        catch
        {
            // Счётчики не прочитались: честнее показать «нет сети», чем застывшую скорость.
            lock (_sync) { _netAvailable = false; _downMbps = _upMbps = 0; }
        }
    }

    private async Task PingTickAsync()
    {
        if (_disposed) return;
        string host;
        bool enabled;
        int epoch;
        lock (_sync)
        {
            host = _pingHost;
            enabled = _pingEnabled;
            epoch = _pingEpoch;
        }
        if (!enabled || string.IsNullOrWhiteSpace(host)) return;
        if (Interlocked.Exchange(ref _pingInFlight, 1) != 0) return;

        try
        {
            double? rtt = null;
            try
            {
                using var ping = new Ping();
                var reply = await ping.SendPingAsync(host, 1200).ConfigureAwait(false);
                if (reply.Status == IPStatus.Success)
                    rtt = reply.RoundtripTime;
            }
            catch
            {
                rtt = null;
            }

            lock (_sync)
            {
                if (_disposed || _pingEpoch != epoch) return;
                if (_pingWindow.Count >= PingWindowSize) _pingWindow.Dequeue();
                _pingWindow.Enqueue(rtt);
                var stats = ComputePingStats(_pingWindow.ToArray());
                _lastPingMs = rtt.HasValue ? Math.Round(rtt.Value, 1) : stats.LastMs;
                _jitterMs = stats.JitterMs;
                _packetLossPct = stats.LossPercent;
                _pingOk = rtt.HasValue;
            }
        }
        finally
        {
            Interlocked.Exchange(ref _pingInFlight, 0);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _pingTimer?.Dispose();
            _pingTimer = null;
        }
    }

    // ---- Таблица интерфейсов (iphlpapi): в отличие от NetworkInterface отличает карту от фильтров NDIS поверх неё ----

    private const int IfTypeLoopback = 24, IfTypeTunnel = 131, IfOperStatusUp = 1;
    private const byte FlagHardware = 0x01, FlagFilter = 0x02;

    /// <summary>MIB_IF_ROW2: только нужные поля. Строки имени и описания лежат внутри записи и читаются отдельно.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 1352)]
    private struct MibIfRow2
    {
        [FieldOffset(0)] public ulong InterfaceLuid;
        [FieldOffset(1128)] public int Type;
        [FieldOffset(1152)] public byte Flags;
        [FieldOffset(1156)] public int OperStatus;
        [FieldOffset(1208)] public long InOctets;
        [FieldOffset(1280)] public long OutOctets;
    }

    private const int MibIfRow2Alias = 28;

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int GetIfTable2(out IntPtr table);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern void FreeMibTable(IntPtr table);

    internal static List<AdapterCounters> ReadAdapters()
    {
        int error = GetIfTable2(out IntPtr table);
        if (error != 0) throw new System.ComponentModel.Win32Exception(error);
        try
        {
            int count = Marshal.ReadInt32(table), rowSize = Marshal.SizeOf<MibIfRow2>();
            var list = new List<AdapterCounters>(count);
            for (int i = 0; i < count; i++)
            {
                IntPtr row = table + 8 + i * rowSize;
                var r = Marshal.PtrToStructure<MibIfRow2>(row);
                list.Add(new AdapterCounters(r.InterfaceLuid, Marshal.PtrToStringUni(row + MibIfRow2Alias) ?? "",
                    r.OperStatus == IfOperStatusUp, (r.Flags & FlagHardware) != 0, (r.Flags & FlagFilter) != 0,
                    r.Type is IfTypeLoopback or IfTypeTunnel, r.InOctets, r.OutOctets));
            }
            return list;
        }
        finally { FreeMibTable(table); }
    }
}
