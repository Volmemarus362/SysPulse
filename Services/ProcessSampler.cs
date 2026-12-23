using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace SysPulse.Services;

/// <summary>Which top list to return from <see cref="ProcessSampler.SampleTop"/>.</summary>
public enum ProcessSort
{
    Cpu,
    Ram,
    Gpu,
}

/// <summary>
/// One process row. All numeric fields are safe to bind directly:
///   CpuPercent      – 0..100 normalized across ALL logical CPUs (100 = the whole machine is busy).
///   RamWorkingSetMb – physical RAM currently resident (working set).
///   RamPrivateMb    – private committed memory.
///   GpuPercent      – null when GPU Engine counters are unavailable; otherwise 0..100
///                     (sum of all GPU engine instances of the process, clamped to 100).
///   VramMb          – null when GPU Process Memory counters are unavailable; otherwise the
///                     sum of "Dedicated Usage" over all adapter instances of the process.
/// </summary>
public sealed record ProcessUsage
{
    public int Pid { get; init; }
    public string Name { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public double RamWorkingSetMb { get; init; }
    public double RamPrivateMb { get; init; }
    public double CpuPercent { get; init; }
    public double? GpuPercent { get; init; }
    public double? VramMb { get; init; }
}

/// <summary>Immutable result of one <see cref="ProcessSampler.TakeSnapshot"/> call.</summary>
public sealed class ProcessSnapshot
{
    public DateTime Time { get; init; } = DateTime.Now;
    public IReadOnlyList<ProcessUsage> TopCpu { get; init; } = Array.Empty<ProcessUsage>();
    public IReadOnlyList<ProcessUsage> TopRam { get; init; } = Array.Empty<ProcessUsage>();
    public IReadOnlyList<ProcessUsage> TopGpu { get; init; } = Array.Empty<ProcessUsage>();
    /// <summary>All sampled processes (merged CPU/RAM/GPU fields), CPU descending.</summary>
    public IReadOnlyList<ProcessUsage> All { get; init; } = Array.Empty<ProcessUsage>();
    /// <summary>True when at least one GPU counter category (usage or VRAM) is readable.</summary>
    public bool GpuAvailable { get; init; }
    /// <summary>True when CpuPercent values are real (a previous sample exists). First call: false.</summary>
    public bool CpuReady { get; init; }
    /// <summary>True when GpuPercent values are real (GPU Engine counters primed).</summary>
    public bool GpuReady { get; init; }
    /// <summary>Short technical status line: "CPU ok (1.00s); GPU ok; 312 processes; 9 ms".</summary>
    public string Status { get; init; } = "";

    public IReadOnlyList<ProcessUsage> Top(ProcessSort sort) => sort switch
    {
        ProcessSort.Ram => TopRam,
        ProcessSort.Gpu => TopGpu,
        _ => TopCpu,
    };
}

/// <summary>
/// Read-only top-process sampler for SysPulse ("why is CPU at 100% / who ate RAM / VRAM / GPU").
/// Thread-safe; all public methods take an internal lock, so the UI may poll from a background thread.
///
/// CPU/RAM are sampled on every call with one NtQuerySystemInformation request: it needs no process handles, so
/// services and protected processes (dwm, svchost, antivirus) report real CPU usage without administrator rights.
/// CPU % is the share of processor cycles, as in Task Manager. User/kernel times are only charged on timer ticks,
/// and on some systems they miss most of a real load.
/// GPU data comes from Windows PDH wildcard counters (same source as Task Manager):
///     \GPU Engine(*)\Utilization Percentage      -> per-process GpuPercent (sum over engtype instances of a pid)
///     \GPU Process Memory(*)\Dedicated Usage     -> per-process VramMb
/// PDH is read in bulk (~1 ms for 400 instances) through PdhCollectQueryData +
/// PdhGetFormattedCounterArray, and is refreshed at most once per GpuRefreshIntervalMs (default 2000 ms);
/// between refreshes the previous GPU map is reused. Engine utilization is a rate counter, so the very first
/// collect primes it (GpuReady=false) and values appear from the next refresh. If the categories are missing
/// or localized, GpuAvailable=false and the rest keeps working. No process is ever modified.
///
/// Contract:
///   TakeSnapshot(top)              – one combined snapshot (TopCpu/TopRam/TopGpu + Status).
///   SampleTop(count, sort)         – just one sorted top list.
///   SampleCpuRam()                 – all processes with CPU + RAM fields (GPU fields null), CPU desc.
///   SampleGpu()                    – GPU-active processes only (GpuPercent/VramMb), refreshed at most every 2 s.
/// First CPU call only primes baselines (CpuPercent = 0, CpuReady=false); call again after >= 20 ms
/// (the UI polls every 1-2 s) to get real percentages.
/// </summary>
public sealed class ProcessSampler : IDisposable
{
    private const double Mb = 1024.0 * 1024.0;
    private const double MinCpuSampleSeconds = 0.02;
    private const double MinVramCandidateMb = 0.5;
    private const double MinGpuPercentCandidate = 0.01;
    private const double EnginePrimeWaitMs = 500;

    private static readonly Regex PidRegex = new(@"^pid_(\d+)_", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Friendly product names for well-known executables; unknown names fall back to the process name itself.
    private static readonly Dictionary<string, string> KnownNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome"] = "Google Chrome",
        ["msedge"] = "Microsoft Edge",
        ["msedgewebview2"] = "Microsoft Edge WebView2",
        ["firefox"] = "Mozilla Firefox",
        ["opera"] = "Opera",
        ["opera_gx"] = "Opera GX",
        ["brave"] = "Brave",
        ["vivaldi"] = "Vivaldi",
        ["yandex"] = "Yandex Browser",
        ["browser"] = "Browser",
        ["telegram"] = "Telegram Desktop",
        ["discord"] = "Discord",
        ["slack"] = "Slack",
        ["steam"] = "Steam",
        ["steamwebhelper"] = "Steam Web Helper",
        ["explorer"] = "Windows Explorer",
        ["dwm"] = "Desktop Window Manager",
        ["svchost"] = "Service Host",
        ["csrss"] = "Client Server Runtime Process",
        ["wininit"] = "Windows Start-Up Application",
        ["services"] = "Service Control Manager",
        ["lsass"] = "Local Security Authority Process",
        ["winlogon"] = "Windows Logon Application",
        ["taskhostw"] = "Task Host Window",
        ["taskhost"] = "Task Host",
        ["searchindexer"] = "Windows Search Indexer",
        ["searchapp"] = "Windows Search",
        ["shellexperiencehost"] = "Shell Experience Host",
        ["startmenuexperiencehost"] = "Start Menu",
        ["systemsettings"] = "Settings",
        ["applicationframehost"] = "Application Frame Host",
        ["runtimebroker"] = "Runtime Broker",
        ["conhost"] = "Console Window Host",
        ["fontdrvhost"] = "Font Driver Host",
        ["smss"] = "Session Manager",
        ["memory compression"] = "Memory Compression",
        ["registry"] = "Registry",
        ["secure system"] = "Secure System",
        ["system"] = "System",
        ["idle"] = "System Idle Process",
        ["sihost"] = "Shell Infrastructure Host",
        ["ctfmon"] = "CTF Loader",
        ["dllhost"] = "COM Surrogate",
        ["spoolsv"] = "Print Spooler",
        ["audiodg"] = "Windows Audio Device Graph",
        ["backgroundtaskhost"] = "Background Task Host",
        ["code"] = "Visual Studio Code",
        ["devenv"] = "Visual Studio",
        ["rider"] = "JetBrains Rider",
        ["idea64"] = "IntelliJ IDEA",
        ["pycharm64"] = "PyCharm",
        ["webstorm64"] = "WebStorm",
        ["windowsterminal"] = "Windows Terminal",
        ["powershell"] = "Windows PowerShell",
        ["pwsh"] = "PowerShell",
        ["cmd"] = "Command Prompt",
        ["taskmgr"] = "Task Manager",
        ["msiexec"] = "Windows Installer",
        ["nvcontainer"] = "NVIDIA Container",
        ["nvidia overlay"] = "NVIDIA Overlay",
        ["nvidiashare"] = "NVIDIA Share",
        ["radeonsoftware"] = "AMD Radeon Software",
        ["presentmon"] = "PresentMon",
        ["syspulse"] = "SysPulse",
        ["notepad"] = "Notepad",
        ["calculator"] = "Calculator",
        ["mspaint"] = "Paint",
        ["snippingtool"] = "Snipping Tool",
        ["photos"] = "Photos",
        ["spotify"] = "Spotify",
        ["vlc"] = "VLC media player",
        ["obs64"] = "OBS Studio",
        ["obs32"] = "OBS Studio",
        ["zoom"] = "Zoom",
        ["teams"] = "Microsoft Teams",
        ["ms-teams"] = "Microsoft Teams",
        ["wmplayer"] = "Windows Media Player",
        ["utorrent"] = "uTorrent",
        ["qbittorrent"] = "qBittorrent",
        ["transmission"] = "Transmission",
        ["msmpeng"] = "Microsoft Defender Antivirus",
        ["nissrv"] = "Microsoft Defender Antivirus",
        ["securityhealthservice"] = "Windows Security",
        ["securityhealthsystray"] = "Windows Security",
        ["widgets"] = "Widgets",
        ["widgetservice"] = "Widgets",
        ["gamebar"] = "Xbox Game Bar",
        ["gamebarftserver"] = "Xbox Game Bar",
        ["armourycrate"] = "Armoury Crate",
        ["lghub"] = "Logitech G HUB",
        ["lghub_agent"] = "Logitech G HUB",
        ["icue"] = "Corsair iCUE",
        ["wallpaper32"] = "Wallpaper Engine",
        ["wallpaper64"] = "Wallpaper Engine",
        ["everything"] = "Everything",
        ["7zfm"] = "7-Zip",
        ["winrar"] = "WinRAR",
        ["acrobat"] = "Adobe Acrobat",
        ["acrord32"] = "Adobe Acrobat Reader",
        ["photoshop"] = "Adobe Photoshop",
        ["illustrator"] = "Adobe Illustrator",
        ["winword"] = "Microsoft Word",
        ["excel"] = "Microsoft Excel",
        ["powerpnt"] = "Microsoft PowerPoint",
        ["outlook"] = "Microsoft Outlook",
        ["node"] = "Node.js",
        ["python"] = "Python",
        ["pythonw"] = "Python",
        ["java"] = "Java",
        ["javaw"] = "Java",
        ["dotnet"] = "dotnet",
        ["vmmem"] = "VM Memory (WSL/Hyper-V)",
        ["vmmemwsl"] = "VM Memory (WSL)",
        ["git"] = "Git",
        ["cl"] = "cl",
    };

    private readonly object _gate = new();

    // ---- CPU state -------------------------------------------------------
    private sealed record CpuBaseline(string Name, double Cycles, long StartTicks);

    private Dictionary<int, CpuBaseline> _prevCpu = new();
    private Dictionary<int, double> _lastCpu = new();
    private Dictionary<int, string> _nameCache = new();
    private long _lastCpuTimestamp;
    private bool _cpuReady;
    private double _lastElapsedSeconds;
    private IntPtr _processBuffer;
    private int _processBufferSize = 512 * 1024;
    private string _cpuError = "";
    private bool _disposed;

    private int _gpuRefreshIntervalMs = 2000;

    // ---- GPU / PDH state -------------------------------------------------
    private IntPtr _pdhQuery;
    private IntPtr _pdhEngineCounter;
    private IntPtr _pdhMemoryCounter;
    private bool _gpuInitialized;
    private bool _engineCounterAvailable;
    private bool _memoryCounterAvailable;
    private bool _engineDataValid;
    private bool _memoryDataValid;
    private long _lastGpuTimestamp;
    private Dictionary<int, double> _gpuEngineByPid = new();
    private Dictionary<int, double> _gpuVramByPid = new();
    private string _gpuStatusDetail = "not initialized";

    /// <summary>Minimum time between GPU counter refreshes (clamped 200..60000 ms, default 2000).</summary>
    public int GpuRefreshIntervalMs
    {
        get => Volatile.Read(ref _gpuRefreshIntervalMs);
        set => Volatile.Write(ref _gpuRefreshIntervalMs, Math.Clamp(value, 200, 60000));
    }

    /// <summary>True when at least one GPU counter category could be opened.</summary>
    public bool GpuAvailable
    {
        get
        {
            lock (_gate)
            {
                EnsureGpuInitializedCore();
                return _engineCounterAvailable || _memoryCounterAvailable;
            }
        }
    }

    /// <summary>Diagnostic description of the GPU counter state.</summary>
    public string GpuStatus
    {
        get
        {
            lock (_gate)
            {
                EnsureGpuInitializedCore();
                return DescribeGpuCore();
            }
        }
    }

    /// <summary>
    /// Full snapshot: samples CPU/RAM now, refreshes GPU if its cache expired, merges by PID,
    /// and returns TopCpu (CPU desc), TopRam (working set desc), TopGpu (GPU % desc, then VRAM desc),
    /// All (CPU desc), GpuAvailable, CpuReady, GpuReady and Status.
    /// </summary>
    public ProcessSnapshot TakeSnapshot(int top = 5)
    {
        lock (_gate)
        {
            var sw = Stopwatch.StartNew();
            if (_disposed)
            {
                return new ProcessSnapshot { Status = "ProcessSampler disposed" };
            }
            top = Math.Max(0, top);

            var cpuRam = SampleCpuRamCore();
            var gpu = SampleGpuCore();

            var gpuByPid = new Dictionary<int, ProcessUsage>(gpu.Count);
            foreach (var g in gpu) gpuByPid[g.Pid] = g;

            bool engineAvailable = _engineCounterAvailable;
            bool memoryAvailable = _memoryCounterAvailable;

            var merged = new List<ProcessUsage>(cpuRam.Count + 4);
            var mergedByPid = new Dictionary<int, ProcessUsage>(cpuRam.Count + 4);
            foreach (var u in cpuRam)
            {
                ProcessUsage row;
                if (gpuByPid.TryGetValue(u.Pid, out var g))
                {
                    row = u with { GpuPercent = g.GpuPercent, VramMb = g.VramMb };
                }
                else
                {
                    row = u with
                    {
                        GpuPercent = engineAvailable ? 0.0 : null,
                        VramMb = memoryAvailable ? 0.0 : null,
                    };
                }
                merged.Add(row);
                mergedByPid[u.Pid] = row;
            }
            // GPU-active PIDs that disappeared between the CPU sample and now (rare): keep the GPU row.
            foreach (var g in gpu)
            {
                if (mergedByPid.ContainsKey(g.Pid)) continue;
                merged.Add(g);
                mergedByPid[g.Pid] = g;
            }
            // PDH can report GPU engine instances for PID 4. If the CPU sample did not
            // include it, the merged row has no image name; Windows still calls it System.
            if (mergedByPid.TryGetValue(4, out var systemRow) && string.IsNullOrWhiteSpace(systemRow.Name))
            {
                systemRow = systemRow with { Name = "System", DisplayName = "System" };
                mergedByPid[4] = systemRow;
                int systemIndex = merged.FindIndex(static u => u.Pid == 4);
                if (systemIndex >= 0) merged[systemIndex] = systemRow;
            }

            merged.Sort(static (a, b) =>
            {
                int c = b.CpuPercent.CompareTo(a.CpuPercent);
                if (c != 0) return c;
                c = b.RamWorkingSetMb.CompareTo(a.RamWorkingSetMb);
                if (c != 0) return c;
                return a.Pid.CompareTo(b.Pid);
            });

            List<ProcessUsage> topCpu = top > 0 && merged.Count > 0
                ? merged.GetRange(0, Math.Min(top, merged.Count))
                : new List<ProcessUsage>();

            List<ProcessUsage> topRam = top > 0 && merged.Count > 0
                ? merged.OrderByDescending(u => u.RamWorkingSetMb)
                        .ThenByDescending(u => u.RamPrivateMb)
                        .ThenBy(u => u.Pid)
                        .Take(top)
                        .ToList()
                : new List<ProcessUsage>();

            List<ProcessUsage> topGpu = new();
            if (top > 0 && gpu.Count > 0)
            {
                foreach (var g in gpu
                             .OrderByDescending(g => g.GpuPercent ?? 0.0)
                             .ThenByDescending(g => g.VramMb ?? 0.0)
                             .ThenBy(g => g.Pid)
                             .Take(top))
                {
                    topGpu.Add(mergedByPid.TryGetValue(g.Pid, out var row) ? row : g);
                }
            }

            string cpuText = _cpuReady
                ? "CPU ok (" + _lastElapsedSeconds.ToString("0.00", CultureInfo.InvariantCulture) + "s)"
                : (_cpuError.Length > 0 ? "CPU error: " + _cpuError : "CPU warming up");
            string gpuText = DescribeGpuCore();
            string status = cpuText + "; " + gpuText + "; " + merged.Count.ToString(CultureInfo.InvariantCulture) +
                            " processes; " + sw.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + " ms";

            return new ProcessSnapshot
            {
                Time = DateTime.Now,
                TopCpu = topCpu,
                TopRam = topRam,
                TopGpu = topGpu,
                All = merged,
                GpuAvailable = engineAvailable || memoryAvailable,
                CpuReady = _cpuReady,
                GpuReady = _engineDataValid,
                Status = status,
            };
        }
    }

    /// <summary>One sorted top list (equivalent to TakeSnapshot(count).Top(sort)).</summary>
    public IReadOnlyList<ProcessUsage> SampleTop(int count = 5, ProcessSort sort = ProcessSort.Cpu)
    {
        var snapshot = TakeSnapshot(count);
        return snapshot.Top(sort);
    }

    /// <summary>
    /// Samples all processes' CPU and RAM now and returns them sorted by CPU descending.
    /// GPU fields are null here (use TakeSnapshot/SampleGpu for those). First call primes CPU baselines.
    /// </summary>
    public IReadOnlyList<ProcessUsage> SampleCpuRam()
    {
        lock (_gate)
        {
            if (_disposed) return Array.Empty<ProcessUsage>();
            return SampleCpuRamCore();
        }
    }

    /// <summary>
    /// Returns processes with GPU activity or dedicated VRAM (partial rows: only Pid/Name/DisplayName/
    /// GpuPercent/VramMb populated), sorted by GPU percent descending then VRAM descending.
    /// Uses the cached GPU map unless GpuRefreshIntervalMs has elapsed. Empty when GPU counters are unavailable.
    /// </summary>
    public IReadOnlyList<ProcessUsage> SampleGpu()
    {
        lock (_gate)
        {
            if (_disposed) return Array.Empty<ProcessUsage>();
            return SampleGpuCore();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_pdhQuery != IntPtr.Zero)
            {
                try { PdhCloseQuery(_pdhQuery); } catch { /* ignore */ }
                _pdhQuery = IntPtr.Zero;
            }
            _pdhEngineCounter = IntPtr.Zero;
            _pdhMemoryCounter = IntPtr.Zero;
            _engineCounterAvailable = false;
            _memoryCounterAvailable = false;
            _gpuStatusDetail = "disposed";
            Marshal.FreeHGlobal(_processBuffer);
            _processBuffer = IntPtr.Zero;
        }
    }

    // =====================================================================
    // CPU / RAM
    // =====================================================================

    private List<ProcessUsage> SampleCpuRamCore()
    {
        _cpuError = "";
        List<NativeProcess> procs;
        try
        {
            procs = ReadProcessesCore();
        }
        catch (Exception ex)
        {
            _cpuReady = false;
            _cpuError = ex.GetType().Name + ": " + ex.Message;
            return new List<ProcessUsage>();
        }

        long now = Stopwatch.GetTimestamp();
        double elapsed = _lastCpuTimestamp == 0
            ? 0
            : (now - _lastCpuTimestamp) / (double)Stopwatch.Frequency;

        // Calls arriving faster than MinCpuSampleSeconds reuse the previous percentages and keep the
        // baseline untouched, so a tight polling loop can neither flood the math with 1 ms deltas
        // nor starve the real measurement window.
        bool tooSoon = _lastCpuTimestamp != 0 && _prevCpu.Count > 0 && elapsed < MinCpuSampleSeconds;
        bool haveBaseline = !tooSoon && _lastCpuTimestamp != 0 && _prevCpu.Count > 0 && elapsed > 0;

        var next = new Dictionary<int, CpuBaseline>(procs.Count);
        var lastCpu = new Dictionary<int, double>(procs.Count);
        var names = new Dictionary<int, string>(procs.Count);
        var list = new List<ProcessUsage>(procs.Count);

        double totalCycles = haveBaseline ? TotalCycles(procs) : 0;
        foreach (var p in procs)
        {
            double cpuPercent = 0;
            if (totalCycles > 0 && _prevCpu.TryGetValue(p.Pid, out var b) && b.StartTicks == p.StartTicks)
            {
                cpuPercent = Math.Clamp((p.Cycles - b.Cycles) / totalCycles * 100.0, 0.0, 100.0);
            }
            next[p.Pid] = new CpuBaseline(p.Name, p.Cycles, p.StartTicks);
            // PID 0 is the idle process: its cycles are needed for the total, but it is not a load.
            if (p.Pid == 0) continue;

            if (tooSoon)
            {
                // Too soon for a new delta: reuse the last computed percentage, keep the baseline.
                cpuPercent = _lastCpu.TryGetValue(p.Pid, out var cached) ? cached : 0.0;
            }
            cpuPercent = Math.Round(cpuPercent, 2);

            names[p.Pid] = p.Name;
            lastCpu[p.Pid] = cpuPercent;
            list.Add(new ProcessUsage
            {
                Pid = p.Pid,
                Name = p.Name,
                DisplayName = FriendlyName(p.Name),
                RamWorkingSetMb = Math.Round(p.WorkingSet / Mb, 2),
                RamPrivateMb = Math.Round(p.PrivateBytes / Mb, 2),
                CpuPercent = cpuPercent,
                GpuPercent = null,
                VramMb = null,
            });
        }

        if (!tooSoon)
        {
            _cpuReady = haveBaseline && elapsed >= MinCpuSampleSeconds;
            _prevCpu = next;
            _lastCpu = lastCpu;
            _nameCache = names;
            _lastCpuTimestamp = now;
            _lastElapsedSeconds = elapsed;
        }

        list.Sort(static (a, b) =>
        {
            int c = b.CpuPercent.CompareTo(a.CpuPercent);
            if (c != 0) return c;
            c = b.RamWorkingSetMb.CompareTo(a.RamWorkingSetMb);
            if (c != 0) return c;
            return a.Pid.CompareTo(b.Pid);
        });
        return list;
    }

    private readonly record struct NativeProcess(int Pid, string Name, double Cycles, long StartTicks, long WorkingSet, long PrivateBytes);

    private List<NativeProcess> ReadProcessesCore()
    {
        while (true)
        {
            if (_processBuffer == IntPtr.Zero) _processBuffer = Marshal.AllocHGlobal(_processBufferSize);
            int status = NtQuerySystemInformation(SystemProcessInformation, _processBuffer, _processBufferSize, out int needed);
            if (status == 0) break;
            if (status != StatusInfoLengthMismatch || _processBufferSize > 64 * 1024 * 1024)
                throw new InvalidOperationException("NtQuerySystemInformation 0x" + status.ToString("X8", CultureInfo.InvariantCulture));
            Marshal.FreeHGlobal(_processBuffer);
            _processBuffer = IntPtr.Zero;
            _processBufferSize = Math.Max(needed, _processBufferSize) + 128 * 1024;
        }

        var list = new List<NativeProcess>(_prevCpu.Count + 16);
        for (IntPtr entry = _processBuffer; ;)
        {
            var info = Marshal.PtrToStructure<SystemProcessEntry>(entry);
            int pid = (int)info.UniqueProcessId;
            string name = _prevCpu.TryGetValue(pid, out var known) && known.StartTicks == info.CreateTime
                ? known.Name
                : ProcessName(info, pid);
            list.Add(new NativeProcess(pid, name, info.CycleTime, info.CreateTime,
                (long)info.WorkingSetSize, (long)info.PrivatePageCount));
            if (info.NextEntryOffset == 0) return list;
            entry += (int)info.NextEntryOffset;
        }
    }

    /// <summary>All cycles of all processors since the baseline: every process plus the idle one.</summary>
    private double TotalCycles(List<NativeProcess> procs)
    {
        double total = 0;
        foreach (var p in procs)
        {
            double before = _prevCpu.TryGetValue(p.Pid, out var b) && b.StartTicks == p.StartTicks ? b.Cycles : 0;
            total += Math.Max(0, p.Cycles - before);
        }
        return total;
    }

    /// <summary>Same rule as Process.ProcessName: the file name without ".exe"; PID 4 has no image name.</summary>
    private static string ProcessName(in SystemProcessEntry info, int pid)
    {
        // PID 4 is always the Windows System process, regardless of the image buffer quirks.
        if (pid == 4) return "System";
        string name = info.ImageNameLength > 0 ? Marshal.PtrToStringUni(info.ImageNameBuffer, info.ImageNameLength / 2) : "";
        if (name.Length == 0) return pid == 4 ? "System" : pid.ToString(CultureInfo.InvariantCulture);
        name = name[(name.LastIndexOf('\\') + 1)..];
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        // On some Windows 11 builds the kernel reports PID 4 with a non-empty image
        // buffer that contains only a separator/NUL. It is still the System process.
        return string.IsNullOrWhiteSpace(name) && pid == 4 ? "System" : name;
    }

    private const int SystemProcessInformation = 5;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

    /// <summary>Leading part of SYSTEM_PROCESS_INFORMATION; the thread array that follows is skipped.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct SystemProcessEntry
    {
        public uint NextEntryOffset;
        public uint NumberOfThreads;
        public long WorkingSetPrivateSize;
        public uint HardFaultCount;
        public uint NumberOfThreadsHighWatermark;
        public ulong CycleTime;
        public long CreateTime;
        public long UserTime;
        public long KernelTime;
        public ushort ImageNameLength;
        public ushort ImageNameMaximumLength;
        public IntPtr ImageNameBuffer;
        public int BasePriority;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
        public uint HandleCount;
        public uint SessionId;
        public UIntPtr UniqueProcessKey;
        public UIntPtr PeakVirtualSize;
        public UIntPtr VirtualSize;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
        public UIntPtr PrivatePageCount;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int systemInformationClass, IntPtr systemInformation, int systemInformationLength, out int returnLength);

    private static string FriendlyName(string name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        return KnownNames.TryGetValue(name, out var friendly) ? friendly : name;
    }

    // =====================================================================
    // GPU (PDH wildcard counters)
    // =====================================================================

    private void EnsureGpuInitializedCore()
    {
        if (_gpuInitialized || _disposed) return;
        _gpuInitialized = true;

        try
        {
            uint rc = PdhOpenQueryW(null, IntPtr.Zero, out var query);
            if (rc != 0)
            {
                _pdhQuery = IntPtr.Zero;
                _gpuStatusDetail = "GPU n/a: PDH open failed (0x" + rc.ToString("X8", CultureInfo.InvariantCulture) + ")";
                return;
            }
            _pdhQuery = query;

            _engineCounterAvailable = TryAddCounterCore(@"\GPU Engine(*)\Utilization Percentage", out _pdhEngineCounter);
            _memoryCounterAvailable = TryAddCounterCore(@"\GPU Process Memory(*)\Dedicated Usage", out _pdhMemoryCounter);

            if (!_engineCounterAvailable && !_memoryCounterAvailable)
            {
                // Nothing usable (no WDDM GPU counters, or counter names are localized and the English
                // lookup failed). Release the query and stay disabled - CPU/RAM sampling is unaffected.
                PdhCloseQuery(_pdhQuery);
                _pdhQuery = IntPtr.Zero;
                _gpuStatusDetail = "GPU n/a: GPU Engine / GPU Process Memory counters unavailable";
                return;
            }

            if (!_engineCounterAvailable)
                _gpuStatusDetail = "GPU: VRAM only (GPU Engine counter unavailable)";
            else if (!_memoryCounterAvailable)
                _gpuStatusDetail = "GPU: usage only (GPU Process Memory counter unavailable)";
            else
                _gpuStatusDetail = "GPU warming up";
        }
        catch (Exception ex)
        {
            // DllNotFoundException, EntryPointNotFoundException, etc. - disable GPU, never crash.
            if (_pdhQuery != IntPtr.Zero)
            {
                try { PdhCloseQuery(_pdhQuery); } catch { /* ignore */ }
                _pdhQuery = IntPtr.Zero;
            }
            _pdhEngineCounter = IntPtr.Zero;
            _pdhMemoryCounter = IntPtr.Zero;
            _engineCounterAvailable = false;
            _memoryCounterAvailable = false;
            _gpuStatusDetail = "GPU n/a: " + ex.GetType().Name;
        }
    }

    private bool TryAddCounterCore(string path, out IntPtr counter)
    {
        // PdhAddEnglishCounterW resolves English counter names even on localized Windows.
        uint rc = PdhAddEnglishCounterW(_pdhQuery, path, IntPtr.Zero, out counter);
        if (rc == 0) return true;
        // Fallback for systems where the English variant is not supported.
        rc = PdhAddCounterW(_pdhQuery, path, IntPtr.Zero, out counter);
        if (rc == 0) return true;
        counter = IntPtr.Zero;
        return false;
    }

    private void RefreshGpuCore()
    {
        EnsureGpuInitializedCore();
        if (_pdhQuery == IntPtr.Zero || (!_engineCounterAvailable && !_memoryCounterAvailable)) return;

        long now = Stopwatch.GetTimestamp();
        if (_lastGpuTimestamp != 0)
        {
            double sinceMs = (now - _lastGpuTimestamp) * 1000.0 / Stopwatch.Frequency;
            // Engine utilization is a rate counter: while it has not produced a valid value yet,
            // retry after 500 ms instead of the full interval so the second UI poll has numbers.
            double requiredMs = _engineCounterAvailable && !_engineDataValid
                ? Math.Min(GpuRefreshIntervalMs, EnginePrimeWaitMs)
                : GpuRefreshIntervalMs;
            if (sinceMs < requiredMs - 0.5) return; // cache still fresh
        }

        uint collect = PdhCollectQueryData(_pdhQuery);
        _lastGpuTimestamp = now;
        if (collect != 0)
        {
            _gpuStatusDetail = "GPU error: PDH collect failed (0x" + collect.ToString("X8", CultureInfo.InvariantCulture) + ")";
            return;
        }

        bool engineOk = _engineCounterAvailable;
        if (_engineCounterAvailable)
        {
            var raw = ReadCounterArray(_pdhEngineCounter, out uint status);
            if (status == 0)
            {
                _gpuEngineByPid = AggregateByPid(raw, 1.0);
                _engineDataValid = true;
            }
            else
            {
                engineOk = false;
                // First collect: rate counters have no previous sample yet.
                if (!_engineDataValid) _gpuEngineByPid = new Dictionary<int, double>();
            }
        }

        bool memOk = _memoryCounterAvailable;
        if (_memoryCounterAvailable)
        {
            var raw = ReadCounterArray(_pdhMemoryCounter, out uint status);
            if (status == 0)
            {
                _gpuVramByPid = AggregateByPid(raw, Mb);
                _memoryDataValid = true;
            }
            else
            {
                memOk = false;
                if (!_memoryDataValid) _gpuVramByPid = new Dictionary<int, double>();
            }
        }

        if (_engineCounterAvailable && _memoryCounterAvailable)
        {
            if (_engineDataValid && _memoryDataValid) _gpuStatusDetail = "GPU ok";
            else if (_engineDataValid) _gpuStatusDetail = "GPU: usage ok, VRAM warming up";
            else if (_memoryDataValid) _gpuStatusDetail = "GPU: VRAM ok, usage warming up";
            else if (!engineOk || !memOk) _gpuStatusDetail = "GPU: counters returned no data yet";
        }
    }

    private string DescribeGpuCore()
    {
        EnsureGpuInitializedCore();
        if (!_engineCounterAvailable && !_memoryCounterAvailable) return _gpuStatusDetail;
        if (_engineCounterAvailable && !_engineDataValid)
        {
            return _memoryDataValid ? "GPU warming up (VRAM ok)" : "GPU warming up";
        }
        return _gpuStatusDetail;
    }

    private List<ProcessUsage> SampleGpuCore()
    {
        EnsureGpuInitializedCore();
        RefreshGpuCore();

        var list = new List<ProcessUsage>();
        if (!_engineCounterAvailable && !_memoryCounterAvailable) return list;

        var pids = new HashSet<int>();
        if (_engineCounterAvailable) pids.UnionWith(_gpuEngineByPid.Keys);
        if (_memoryCounterAvailable) pids.UnionWith(_gpuVramByPid.Keys);

        bool engineAvailable = _engineCounterAvailable;
        bool memoryAvailable = _memoryCounterAvailable;

        foreach (int pid in pids)
        {
            double gpuPct = 0;
            double vramMb = 0;
            if (engineAvailable) _gpuEngineByPid.TryGetValue(pid, out gpuPct);
            if (memoryAvailable) _gpuVramByPid.TryGetValue(pid, out vramMb);

            // Engine percentages are summed over all engines (a process can use 3D + Copy + VideoDecode);
            // clamp to 0..100 so the value stays a share of the whole GPU.
            double? gpuPercent = engineAvailable
                ? Math.Round(Math.Clamp(gpuPct, 0.0, 100.0), 2)
                : null;
            double? vram = memoryAvailable ? Math.Round(Math.Max(0.0, vramMb), 1) : null;

            if ((gpuPercent ?? 0.0) < MinGpuPercentCandidate && (vram ?? 0.0) < MinVramCandidateMb)
            {
                continue; // idle processes with no meaningful GPU footprint
            }

            string name = ResolveProcessName(pid);
            list.Add(new ProcessUsage
            {
                Pid = pid,
                Name = name,
                // A GPU-active PID can already be gone (or unreadable); still give the UI a label.
                DisplayName = string.IsNullOrEmpty(name) ? "Process " + pid.ToString(CultureInfo.InvariantCulture) : FriendlyName(name),
                GpuPercent = gpuPercent,
                VramMb = vram,
            });
        }

        list.Sort(static (a, b) =>
        {
            int c = (b.GpuPercent ?? 0.0).CompareTo(a.GpuPercent ?? 0.0);
            if (c != 0) return c;
            c = (b.VramMb ?? 0.0).CompareTo(a.VramMb ?? 0.0);
            if (c != 0) return c;
            return a.Pid.CompareTo(b.Pid);
        });
        return list;
    }

    private string ResolveProcessName(int pid)
    {
        if (_nameCache.TryGetValue(pid, out var name)) return name;
        // The cache holds every live process, so an unknown PID has already exited: opening it would only throw.
        if (_nameCache.Count > 0) return "";
        try
        {
            using var p = Process.GetProcessById(pid);
            name = p.ProcessName;
            if (!string.IsNullOrEmpty(name)) _nameCache[pid] = name;
            return name ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static Dictionary<int, double> AggregateByPid(Dictionary<string, double> raw, double divisor)
    {
        var result = new Dictionary<int, double>();
        foreach (var pair in raw)
        {
            double value = pair.Value;
            if (!double.IsFinite(value) || value <= 0) continue;
            var m = PidRegex.Match(pair.Key);
            if (!m.Success) continue;
            if (!int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid < 0) continue;
            result.TryGetValue(pid, out double current);
            result[pid] = current + value / divisor;
        }
        return result;
    }

    // ---- PDH interop ------------------------------------------------------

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

    /// <summary>
    /// Reads all instances of a wildcard PDH counter in one call. Returns instance name -> formatted double.
    /// status == 0 means a complete array was read (items with invalid status are skipped);
    /// any other status means the data is not usable this round (e.g. 0xC0000BBA on the priming collect).
    /// </summary>
    private static Dictionary<string, double> ReadCounterArray(IntPtr counter, out uint status)
    {
        var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        status = 0;
        if (counter == IntPtr.Zero)
        {
            status = 0x80070057; // E_INVALIDARG
            return result;
        }

        uint format = PdhFmtDouble | PdhFmtNoCap100;
        uint bufferSize = 0;
        uint itemCount = 0;
        uint rc = PdhGetFormattedCounterArrayW(counter, format, ref bufferSize, ref itemCount, IntPtr.Zero);
        if (rc == 0 && (bufferSize == 0 || itemCount == 0)) return result;
        if (rc != PdhMoreData)
        {
            status = rc;
            return result;
        }

        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (bufferSize == 0 || itemCount == 0) return result;
            IntPtr buffer = Marshal.AllocHGlobal((int)bufferSize);
            try
            {
                uint size = bufferSize;
                uint count = itemCount;
                rc = PdhGetFormattedCounterArrayW(counter, format, ref size, ref count, buffer);
                if (rc == PdhMoreData)
                {
                    // The instance list grew between the sizing call and now - resize and retry.
                    bufferSize = size;
                    itemCount = count;
                    continue;
                }
                if (rc != 0)
                {
                    status = rc;
                    return result;
                }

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
                return result;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        status = PdhMoreData;
        return result;
    }
}
