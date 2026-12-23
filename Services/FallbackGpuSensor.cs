using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace SysPulse.Services;

/// <summary>
/// Показания GPU без прав администратора через Windows WMI + PDH (PdhAddEnglishCounterW —
/// работает на любой локализации Windows без создания десятков PerformanceCounter).
/// Резервный источник для AMD Radeon / Intel Arc / iGPU, когда NVML недоступна и помощник не запущен.
/// </summary>
public sealed class FallbackGpuReading
{
    public string Name { get; init; } = "";
    public string Vendor { get; init; } = "";
    public string DriverVersion { get; init; } = "";
    public double LoadPercent { get; init; }
    public double MemUsedMb { get; init; }
    /// <summary>0 — объём неизвестен.</summary>
    public double MemTotalMb { get; init; }
    public bool HasLoad { get; init; }
    /// <summary>Есть данные о занятой видеопамяти.</summary>
    public bool HasMemory { get; init; }
}

/// <summary>
/// Кросс-вендорный резервный датчик GPU (AMD / Intel / iGPU) без прав администратора.
/// Берёт имя, вендора, драйвер и объём VRAM из DXGI (WMI Win32_VideoController — если DXGI не ответил), а текущую
/// загрузку и занятую видеопамять — через wildcard PDH-запрос с PdhAddEnglishCounterW. Показания относятся к одному
/// адаптеру: он выбирается при обнаружении и узнаётся в счётчиках по LUID.
/// </summary>
public sealed class FallbackGpuSensor : IDisposable
{
    /// <summary>Загрузка — это доля времени между двумя замерами: на меньшем промежутке она недостоверна.</summary>
    internal const int MinSampleMs = 100;
    private const int RetrySeconds = 30;

    private readonly object _sync = new();
    private string _name = "";
    private string _vendor = "";
    private string _driverVersion = "";
    private double _vramTotalMb;
    private string? _luid;
    private long _nextDiscovery;
    private long _nextPdhInit;
    private long _lastCollect;
    private double? _load;
    private double? _memUsedMb;
    private volatile bool _disposed;

    private IntPtr _pdhQuery;
    private IntPtr _pdhEngineCounter;
    private IntPtr _pdhMemCounter;

    public bool Available
    {
        get
        {
            EnsureDiscovered();
            lock (_sync) return _name.Length > 0;
        }
    }

    public string Vendor
    {
        get
        {
            EnsureDiscovered();
            lock (_sync) return _vendor;
        }
    }

    public string Name
    {
        get
        {
            EnsureDiscovered();
            lock (_sync) return _name;
        }
    }

    public bool TryRead(out FallbackGpuReading reading)
    {
        reading = new FallbackGpuReading();
        if (_disposed) return false;
        EnsureDiscovered();

        string name, vendor, driver;
        double totalMb;
        lock (_sync)
        {
            if (_name.Length == 0) return false;
            name = _name;
            vendor = _vendor;
            driver = _driverVersion;
            totalMb = _vramTotalMb;
        }

        double? load, usedMb;
        lock (_sync)
        {
            CollectLocked();
            load = _load;
            usedMb = _memUsedMb;
        }

        reading = new FallbackGpuReading
        {
            Name = name,
            Vendor = vendor,
            DriverVersion = driver,
            LoadPercent = Math.Round(load ?? 0, 1),
            MemUsedMb = Math.Round(usedMb ?? 0, 1),
            MemTotalMb = Math.Round(totalMb, 1),
            HasLoad = load.HasValue,
            HasMemory = usedMb.HasValue,
        };
        return true;
    }

    private void CollectLocked()
    {
        EnsurePdhInitializedLocked();
        if (_pdhQuery == IntPtr.Zero) return;
        if (_lastCollect != 0 && Stopwatch.GetElapsedTime(_lastCollect).TotalMilliseconds < MinSampleMs) return;
        bool primed = _lastCollect != 0;
        _load = null;
        _memUsedMb = null;
        if (PdhCollectQueryData(_pdhQuery) != 0) return;
        _lastCollect = Stopwatch.GetTimestamp();

        if (TryReadCounterArray(_pdhMemCounter, out var memory))
        {
            _memUsedMb = AdapterMemoryMb(memory, _luid);
            // После перезапуска драйвера у адаптера новый LUID: опознаём его заново.
            if (_luid != null && memory.Count > 0 && _memUsedMb == null && _nextDiscovery == long.MaxValue)
                _nextDiscovery = Environment.TickCount64 + 5000;
        }
        // Адаптер на месте, но движков у него нет — им никто не пользуется (спящая дискретная карта ноутбука).
        if (primed && TryReadCounterArray(_pdhEngineCounter, out var engines))
            _load = BusiestEngineLoad(engines, _luid) ?? (_memUsedMb.HasValue ? 0 : null);
    }

    // Имя экземпляра: pid_1234_luid_0x00000000_0x0000DE0D_phys_0_eng_3_engtype_3D (у памяти адаптера — без pid и eng).
    private static readonly Regex InstanceRegex = new(@"(?<luid>luid_0x[0-9a-f]+_0x[0-9a-f]+)_phys_(?<phys>\d+)(_eng_(?<eng>\d+))?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Загрузка как в Диспетчере задач: движок складывается по процессам, и берётся самый занятый движок адаптера.
    /// Без известного LUID (данные из WMI) — самый занятый среди всех. null — счётчиков у этого адаптера нет.
    /// </summary>
    internal static double? BusiestEngineLoad(IReadOnlyDictionary<string, double> instances, string? luid)
    {
        var engines = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in instances)
        {
            var m = InstanceRegex.Match(name);
            if (!m.Success || !m.Groups["eng"].Success) continue;
            if (luid != null && !string.Equals(m.Groups["luid"].Value, luid, StringComparison.OrdinalIgnoreCase)) continue;
            engines[m.Value] = engines.GetValueOrDefault(m.Value) + Math.Max(0, value);
        }
        return engines.Count > 0 ? Math.Min(100, engines.Values.Max()) : null;
    }

    internal static double? AdapterMemoryMb(IReadOnlyDictionary<string, double> instances, string? luid)
    {
        double? bytes = null;
        foreach (var (name, value) in instances)
        {
            var m = InstanceRegex.Match(name);
            if (!m.Success || luid != null && !string.Equals(m.Groups["luid"].Value, luid, StringComparison.OrdinalIgnoreCase)) continue;
            bytes = Math.Max(bytes ?? 0, value);
        }
        return bytes / (1024.0 * 1024.0);
    }

    internal readonly record struct Adapter(string Name, string Vendor, string Driver, double VramMb, string? Luid);

    private void EnsureDiscovered()
    {
        lock (_sync)
        {
            if (_disposed || Environment.TickCount64 < _nextDiscovery) return;
            // Служба WMI или драйвер могли ещё не подняться: неудачу повторяем, а не считаем окончательной.
            _nextDiscovery = Environment.TickCount64 + RetrySeconds * 1000;
        }
        Adapter? best = null;
        try { best = PickPrimary(ReadDxgiAdapters()); } catch { }
        if (best == null)
        {
            try { best = PickPrimary(ReadWmiAdapters()); } catch { }
        }
        if (best is not { } found) return;
        lock (_sync)
        {
            _name = found.Name;
            _vendor = found.Vendor;
            _driverVersion = found.Driver;
            _vramTotalMb = found.VramMb;
            _luid = found.Luid;
            _nextDiscovery = long.MaxValue;
        }
    }

    /// <summary>Дискретная карта важнее встроенной; среди равных — та, у которой больше видеопамяти.</summary>
    internal static Adapter? PickPrimary(IEnumerable<Adapter> adapters)
    {
        var sorted = adapters.Where(a => a.Name.Length > 0)
            .OrderByDescending(a => ScoreAdapter(a.Name, a.Vendor)).ThenByDescending(a => a.VramMb).ToList();
        return sorted.Count > 0 ? sorted[0] : null;
    }

    private static List<Adapter> ReadWmiAdapters()
    {
        var list = new List<Adapter>();
        using var searcher = new ManagementObjectSearcher("SELECT Name, AdapterCompatibility, DriverVersion, AdapterRAM, PNPDeviceID FROM Win32_VideoController");
        foreach (var obj in searcher.Get().Cast<ManagementObject>())
        {
            string Text(string property) => (obj[property]?.ToString() ?? "").Trim();
            string name = Text("Name");
            double vramMb = ulong.TryParse(Text("AdapterRAM"), out ulong bytes) ? WmiVramMb(bytes) : 0;
            list.Add(new Adapter(name, DetectVendor(name, Text("AdapterCompatibility"), Text("PNPDeviceID")), Text("DriverVersion"), vramMb, null));
        }
        return list;
    }

    /// <summary>AdapterRAM — 32-битное поле: у карт от 4 ГБ в нём предельное значение, а не объём. 0 — неизвестно.</summary>
    internal static double WmiVramMb(ulong adapterRam)
    {
        double mb = adapterRam / (1024.0 * 1024.0);
        return mb < 4095 ? mb : 0;
    }

    private void EnsurePdhInitializedLocked()
    {
        if (_pdhQuery != IntPtr.Zero || _disposed || Environment.TickCount64 < _nextPdhInit) return;
        _nextPdhInit = Environment.TickCount64 + RetrySeconds * 1000;
        _lastCollect = 0;
        try
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out IntPtr q) != 0 || q == IntPtr.Zero) return;
            _pdhQuery = q;

            if (!TryAddEnglishOrLocal(q, @"\GPU Engine(*)\Utilization Percentage", out _pdhEngineCounter))
                _pdhEngineCounter = IntPtr.Zero;
            if (!TryAddEnglishOrLocal(q, @"\GPU Adapter Memory(*)\Dedicated Usage", out _pdhMemCounter))
                _pdhMemCounter = IntPtr.Zero;

            if (_pdhEngineCounter == IntPtr.Zero && _pdhMemCounter == IntPtr.Zero)
            {
                PdhCloseQuery(_pdhQuery);
                _pdhQuery = IntPtr.Zero;
            }
        }
        catch
        {
            if (_pdhQuery != IntPtr.Zero) { try { PdhCloseQuery(_pdhQuery); } catch { } _pdhQuery = IntPtr.Zero; }
            _pdhEngineCounter = IntPtr.Zero;
            _pdhMemCounter = IntPtr.Zero;
        }
    }

    private static bool TryAddEnglishOrLocal(IntPtr query, string path, out IntPtr counter)
    {
        if (PdhAddEnglishCounterW(query, path, IntPtr.Zero, out counter) == 0 && counter != IntPtr.Zero)
            return true;
        if (PdhAddCounterW(query, path, IntPtr.Zero, out counter) == 0 && counter != IntPtr.Zero)
            return true;
        counter = IntPtr.Zero;
        return false;
    }

    /// <summary>
    /// Вендор — по коду PCI, если он известен, иначе по тексту. «ATI» ищется отдельным словом:
    /// оно есть внутри «Corporation», и любая карта Intel считалась бы AMD.
    /// </summary>
    public static string DetectVendor(string name, string compat = "", string pnp = "")
    {
        string id = pnp.ToUpperInvariant();
        if (id.Contains("VEN_10DE")) return "NVIDIA";
        if (id.Contains("VEN_1002")) return "AMD";
        if (id.Contains("VEN_8086")) return "Intel";
        string text = $"{name} {compat}".ToUpperInvariant();
        if (text.Contains("NVIDIA")) return "NVIDIA";
        if (text.Contains("INTEL")) return "Intel";
        if (Regex.IsMatch(text, @"\b(AMD|ATI|RADEON|ADVANCED MICRO DEVICES)\b")) return "AMD";
        if (Regex.IsMatch(text, @"\bARC\b")) return "Intel";
        return "GPU";
    }

    private static int ScoreAdapter(string name, string vendor)
    {
        string u = name.ToUpperInvariant();
        if (u.Contains("BASIC DISPLAY") || u.Contains("VIRTUAL") || u.Contains("PARSEC") || u.Contains("REMOTE"))
            return 0;
        // «… Graphics» у AMD — встроенная графика процессора, в том числе «RX Vega 11 Graphics».
        if (vendor == "AMD" && u.EndsWith("GRAPHICS")) return 60;
        if (vendor == "AMD" && (u.Contains("RX ") || u.Contains("RADEON PRO") || u.Contains("VEGA"))) return 90;
        if (vendor == "Intel" && u.Contains("ARC")) return 85;
        if (vendor == "NVIDIA" && (u.Contains("RTX") || u.Contains("GTX") || u.Contains("QUADRO"))) return 80;
        if (vendor is "AMD" or "NVIDIA") return 70;
        if (vendor == "Intel") return 50;
        return 20;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_sync)
        {
            if (_pdhQuery != IntPtr.Zero)
            {
                try { PdhCloseQuery(_pdhQuery); } catch { }
                _pdhQuery = IntPtr.Zero;
                _pdhEngineCounter = IntPtr.Zero;
                _pdhMemCounter = IntPtr.Zero;
            }
        }
    }

    // ---- DXGI: 64-битный объём видеопамяти, код вендора и LUID, по которому адаптер узнаётся в счётчиках ----

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public uint LuidLow;
        public int LuidHigh;
        public uint Flags;
    }

    private const uint DxgiAdapterFlagSoftware = 2;
    private static readonly Guid DxgiDeviceId = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");

    // Методы, которые не вызываются, объявлены ради порядка в таблице COM.
    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDxgiFactory1
    {
        void SetPrivateData();
        void SetPrivateDataInterface();
        void GetPrivateData();
        void GetParent();
        void EnumAdapters();
        void MakeWindowAssociation();
        void GetWindowAssociation();
        void CreateSwapChain();
        void CreateSoftwareAdapter();
        [PreserveSig] int EnumAdapters1(uint index, out IDxgiAdapter1? adapter);
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDxgiAdapter1
    {
        void SetPrivateData();
        void SetPrivateDataInterface();
        void GetPrivateData();
        void GetParent();
        void EnumOutputs();
        void GetDesc();
        [PreserveSig] int CheckInterfaceSupport(in Guid interfaceId, out long driverVersion);
        [PreserveSig] int GetDesc1(out DxgiAdapterDesc1 desc);
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(in Guid interfaceId, [MarshalAs(UnmanagedType.Interface)] out IDxgiFactory1 factory);

    internal static List<Adapter> ReadDxgiAdapters()
    {
        var list = new List<Adapter>();
        Marshal.ThrowExceptionForHR(CreateDXGIFactory1(typeof(IDxgiFactory1).GUID, out var factory));
        try
        {
            for (uint i = 0; factory.EnumAdapters1(i, out var adapter) == 0 && adapter != null; i++)
            {
                try
                {
                    if (adapter.GetDesc1(out var d) != 0 || (d.Flags & DxgiAdapterFlagSoftware) != 0) continue;
                    string name = (d.Description ?? "").Trim();
                    string driver = adapter.CheckInterfaceSupport(DxgiDeviceId, out long v) == 0
                        ? $"{(v >> 48) & 0xFFFF}.{(v >> 32) & 0xFFFF}.{(v >> 16) & 0xFFFF}.{v & 0xFFFF}" : "";
                    list.Add(new Adapter(name, DetectVendor(name, "", $"VEN_{d.VendorId:X4}"), driver,
                        d.DedicatedVideoMemory / (1024.0 * 1024.0), $"luid_0x{d.LuidHigh:X8}_0x{d.LuidLow:X8}"));
                }
                finally { Marshal.ReleaseComObject(adapter); }
            }
        }
        finally { Marshal.ReleaseComObject(factory); }
        return list;
    }

    // ---- PDH interop (locale-independent via PdhAddEnglishCounterW) ----

    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhFmtNoCap100 = 0x00008000;
    private const uint PdhMoreData = 0x800007D2;
    private const uint PdhCStatusValidData = 0x00000000;
    private const uint PdhCStatusNewData = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValue
    {
        public uint CStatus;
        public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValueItem
    {
        public IntPtr Name;
        public PdhFmtCounterValue Value;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhAddCounterW(IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhCloseQuery(IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr hCounter, uint dwFormat, ref uint lpdwBufferSize,
        ref uint lpdwItemCount, IntPtr itemBuffer);

    private static bool TryReadCounterArray(IntPtr counter, out Dictionary<string, double> result)
    {
        result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (counter == IntPtr.Zero) return false;

        uint format = PdhFmtDouble | PdhFmtNoCap100;
        uint bufferSize = 0;
        uint itemCount = 0;
        uint rc = PdhGetFormattedCounterArrayW(counter, format, ref bufferSize, ref itemCount, IntPtr.Zero);
        if (rc == 0 && (bufferSize == 0 || itemCount == 0)) return true;
        if (rc != PdhMoreData) return false;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (bufferSize == 0 || itemCount == 0) return true;
            IntPtr buffer = Marshal.AllocHGlobal((int)bufferSize);
            try
            {
                uint size = bufferSize;
                uint count = itemCount;
                rc = PdhGetFormattedCounterArrayW(counter, format, ref size, ref count, buffer);
                if (rc == PdhMoreData)
                {
                    bufferSize = size;
                    itemCount = count;
                    continue;
                }
                if (rc != 0) return false;

                int itemSize = Marshal.SizeOf<PdhFmtCounterValueItem>();
                for (int i = 0; i < count; i++)
                {
                    var item = Marshal.PtrToStructure<PdhFmtCounterValueItem>(IntPtr.Add(buffer, i * itemSize));
                    uint cs = item.Value.CStatus;
                    if (cs != PdhCStatusValidData && cs != PdhCStatusNewData) continue;
                    string? instance = Marshal.PtrToStringUni(item.Name);
                    if (string.IsNullOrEmpty(instance)) continue;
                    double value = item.Value.DoubleValue;
                    if (double.IsFinite(value)) result[instance!] = value;
                }
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        return false;
    }
}
