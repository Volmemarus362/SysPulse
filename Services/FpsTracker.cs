using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace PulseEye.Services;

public sealed record FpsReading(
    bool Ok,
    double Fps,
    double? FrametimeMs,
    double? Low1Fps,
    double? Low01Fps,
    double? GpuBusyMs,
    double? WorstFrameMs,
    int StutterCountDelta,
    double[] RecentFrameTimesMs,
    double[] FrameTimesMs,
    string App,
    uint Pid,
    string? Error);

/// <summary>
/// Считает FPS, фреймтайм, 1% / 0.1% low, GPU Busy и статтеры активного приложения через PresentMon 2.x (ETW).
/// Требует повышенных прав, поэтому работает внутри повышенного помощника. Без инжекта в игры (безопасно для античитов).
/// </summary>
public sealed class FpsTracker : IDisposable
{
    /// <summary>Кадры для 1% low: при 60–144 FPS это последние 20–50 секунд.</summary>
    private const int RingSize = 3000;
    private const double SmoothingAlpha = 0.10;
    /// <summary>Кадр длиннее — это зависание: он считается статтером, но не участвует в текущем FPS.</summary>
    private const double FreezeMs = 2000;
    private const double MaxFrameMs = 60_000;
    /// <summary>Сколько кадров одного интервала уходит в отчёт сессии: предел размера показания в канале.</summary>
    internal const int MaxIntervalFrames = 4000;
    private const int RecentFrames = 16;
    /// <summary>PresentMon отдаёт строки порциями примерно раз в секунду, поэтому пауза короче — ещё не остановка игры.</summary>
    private static readonly TimeSpan LiveGap = TimeSpan.FromSeconds(1.5);
    /// <summary>Сколько ждать замолчавшую фоновую игру, прежде чем измерять другое приложение.</summary>
    private static readonly TimeSpan StickyGap = TimeSpan.FromSeconds(5);

    /// <summary>Кадры одной цепочки показа (swap chain): у процесса их бывает несколько, и смешивать их нельзя.</summary>
    private sealed class Window
    {
        public string App = "";
        public uint Pid;
        public string SwapChain = "";
        public DateTime LastFrameUtc;
        public long Samples;
        /// <summary>Когда на экране впереди в последний раз видели другую программу: свёрнутая игра стоит на паузе, а не зависла.</summary>
        public DateTime LastBackgroundUtc = DateTime.MinValue;
        public bool WasForeground;
        public double SmoothedMs;
        private readonly (double Ms, double GpuMs)[] _ring = new (double, double)[RingSize];
        private int _head;
        private int _count;
        public double IntervalWorstMs;
        public int IntervalStutters;
        public readonly List<double> IntervalFrames = new();

        public void PushFrame(double ms, double? gpuBusyMs, DateTime now)
        {
            LastFrameUtc = now;
            Samples++;
            bool freeze = ms > FreezeMs;
            if (freeze && now - LastBackgroundUtc < TimeSpan.FromMilliseconds(ms)) return;

            if (freeze || SmoothedMs > 0 && ms >= Math.Max(33.3, SmoothedMs * 2.2)) IntervalStutters++;
            if (!freeze) SmoothedMs = SmoothedMs > 0 ? SmoothedMs * (1 - SmoothingAlpha) + ms * SmoothingAlpha : ms;
            if (ms > IntervalWorstMs) IntervalWorstMs = ms;
            _ring[_head] = (ms, gpuBusyMs ?? 0);
            _head = (_head + 1) % RingSize;
            if (_count < RingSize) _count++;
            AppendCapped(IntervalFrames, Math.Round(ms, 2));
        }

        /// <summary>FPS, время кадра и GPU Busy за последнюю секунду кадров; null — после зависания обычных кадров ещё не было.</summary>
        public (double Fps, double FrametimeMs, double? GpuBusyMs)? Live()
        {
            double total = 0, gpu = 0;
            int frames = 0, gpuFrames = 0;
            for (int i = 1; i <= _count; i++)
            {
                var (ms, gpuMs) = _ring[(_head - i + RingSize) % RingSize];
                if (ms > FreezeMs || frames > 0 && total + ms > 1000) break;
                total += ms;
                frames++;
                if (gpuMs > 0) { gpu += gpuMs; gpuFrames++; }
            }
            if (frames == 0) return null;
            return (frames * 1000.0 / total, total / frames, gpuFrames > 0 ? gpu / gpuFrames : null);
        }

        public (double? Low1, double? Low01) ComputeLows()
        {
            var sorted = new double[_count];
            for (int i = 0; i < _count; i++) sorted[i] = _ring[i].Ms;
            Array.Sort(sorted);
            // Доля процента имеет смысл, только когда в неё попадает хотя бы один целый кадр (для 0,1% — несколько).
            return (_count >= 100 ? Low(0.01) : null, _count >= 3000 ? Low(0.001) : null);

            double Low(double share)
            {
                int k = (int)Math.Ceiling(sorted.Length * share);
                return Math.Round(1000.0 * k / sorted[^k..].Sum(), 1);
            }
        }

        public void ResetInterval()
        {
            IntervalWorstMs = 0;
            IntervalStutters = 0;
            IntervalFrames.Clear();
        }
    }

    /// <summary>Добавляет кадр, выбрасывая самые старые сверх <see cref="MaxIntervalFrames"/>.</summary>
    private static void AppendCapped(List<double> frames, double ms)
    {
        if (frames.Count >= MaxIntervalFrames) frames.RemoveRange(0, MaxIntervalFrames / 4);
        frames.Add(ms);
    }

    private static readonly HashSet<string> NonGameApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "wallpaper32", "wallpaper64", "wallpaper_engine", "DeepSeek Harness", "DeepSeekHarness", "dsh", "electron",
        "Code", "devenv", "notepad", "Notepad", "Taskmgr", "CalculatorApp", "ApplicationFrameHost",
        "dwm", "explorer", "csrss", "SearchHost", "SearchApp", "StartMenuExperienceHost",
        "ShellExperienceHost", "TextInputHost", "SystemSettings",
        "LockApp", "Widgets", "WidgetService", "sihost", "taskhostw", "RuntimeBroker",
        "dllhost", "Registry", "Microsoft.Photos", "Video.UI", "Music.UI",
        "chrome", "msedge", "firefox", "opera", "brave", "yandex", "browser", "iexplore",
        "Discord", "Telegram", "WhatsApp", "slack", "Teams", "ms-teams", "Skype",
        "steam", "steamwebhelper", "EpicGamesLauncher", "EpicWebHelper", "Battle.net",
        "PulseEye", "powershell", "pwsh", "conhost", "WindowsTerminal", "OpenConsole",
        "NVIDIA Overlay", "nvsphelper64", "RadeonSoftware", "ArmouryCrate.UserSessionHelper",
        // Браузеры и встроенные веб-окна
        "msedgewebview2", "opera_gx", "vivaldi", "librewolf", "waterfox", "thorium", "chromium",
        // Запись и трансляция экрана
        "obs64", "obs32", "obs", "Streamlabs OBS", "Streamlabs Desktop", "XSplit.Core", "bdcam", "fraps", "Medal",
        "MedalEncoder", "ShareX", "NVIDIA Share", "GameBar", "GameBarFTServer", "SnippingTool", "ScreenClippingHost", "CamtasiaStudio",
        // Видео, музыка и фото
        "vlc", "mpc-hc", "mpc-hc64", "mpc-be", "mpc-be64", "PotPlayer", "PotPlayer64", "PotPlayerMini", "PotPlayerMini64", "mpv", "mpvnet",
        "kodi", "wmplayer", "Microsoft.Media.Player", "Plex", "Plex HTPC", "smplayer", "KMPlayer", "KMPlayer64", "Spotify", "iTunes",
        "AppleMusic", "AIMP", "foobar2000", "PhotosApp", "Photos", "IrfanView", "i_view64",
        // Монтаж, графика и документы
        "Photoshop", "Illustrator", "AfterFX", "Adobe Premiere Pro", "Lightroom", "Resolve", "CapCut", "Figma", "mspaint", "PaintStudio.View",
        "WINWORD", "EXCEL", "POWERPNT", "OUTLOOK", "olk", "ONENOTE", "Acrobat", "AcroRd32", "SumatraPDF", "Notion", "Obsidian",
        // Редакторы кода и чаты с ИИ
        "Cursor", "Code - Insiders", "rider64", "idea64", "pycharm64", "webstorm64", "clion64", "studio64", "sublime_text", "notepad++",
        "claude", "ChatGPT",
        // Связь и удалённый доступ
        "zoom", "webex", "Signal", "Viber", "TeamViewer", "AnyDesk", "rustdesk", "mstsc",
        // Магазины игр и утилиты
        "GalaxyClient", "upc", "UbisoftConnect", "EADesktop", "EALauncher", "RiotClientServices", "RiotClientUx", "Riot Client",
        "XboxPcApp", "Playnite.DesktopApp", "Playnite.FullscreenApp", "MSIAfterburner", "RTSS", "HWiNFO64", "CapFrameX", "PresentMon",
        "LosslessScaling", "NVIDIA App", "NVIDIA GeForce Experience", "iCUE", "lghub", "RazerAppEngine", "ArmouryCrate", "Rainmeter", "LogonUI",
        // Фоновые сервисы периферии и оболочки, которые тоже умеют рисовать кадры через PresentMon.
        "HAPP", "RazerAppEngineService", "RazerCentral", "RazerCentralService", "Razer Synapse", "Razer Synapse 3",
        "Razer Synapse Service Process", "Razer Cortex", "Razer Chroma", "Razer Axon", "HWiNFO", "RTSSHooksLoader64",
    };

    public static bool IsGameActivity(string? app) => !string.IsNullOrWhiteSpace(app) && !IsNonGame(app);

    /// <summary>Служебное приложение/оверлей, а не игра: такие кадры не должны попадать в отчёты сессий.</summary>
    public static bool IsNonGameActivity(string? app) => IsNonGame(app);
    internal static bool IsKnownNonGame(string? app) => IsNonGame(app);

    /// <summary>Техническая метка «нет PresentMon.exe»: MonitorService по ней показывает понятную причину.</summary>
    public const string PresentMonMissing = "PresentMon.exe not found";

    private readonly object _sync = new();
    private readonly Dictionary<(uint Pid, string SwapChain), Window> _windows = new();
    private (uint Pid, string SwapChain) _picked;
    private readonly StringBuilder _stderr = new();
    private Process? _process;
    private string? _error;
    private DateTime _startedUtc;
    private int _generation;
    private bool _started;
    private bool _disposed;

    public string? Error { get { lock (_sync) return _error; } }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder name, int maxCount);

    public void Start()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _started = true;
        }
        StartProcess();
    }

    private void StartProcess()
    {
        string exe = Path.Combine(AppContext.BaseDirectory, "Resources", "PresentMon.exe");
        int gen;
        Process? old;
        lock (_sync)
        {
            if (_disposed || !_started) return;
            old = _process;
            _process = null;
            gen = ++_generation;
            _error = null;
            _windows.Clear();
            _stderr.Clear();
            _startedUtc = DateTime.UtcNow;
        }
        try { if (old is { HasExited: false }) old.Kill(entireProcessTree: true); } catch { }
        try { old?.Dispose(); } catch { }

        if (!File.Exists(exe))
        {
            lock (_sync) if (_generation == gen) _error = PresentMonMissing;
            return;
        }

        Process? proc = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                // PresentMon 2.x --v2_metrics отдаёт FrameTime, GPUBusy, GPUTime, CPUBusy и т.д.
                Arguments = "--output_stdout --no_console_stats --v2_metrics --session_name PulseEyeFps --stop_existing_session",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
            };
            proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (string.IsNullOrWhiteSpace(e.Data)) return;
                lock (_sync)
                {
                    if (_generation != gen) return;
                    if (_stderr.Length > 1800) _stderr.Remove(0, _stderr.Length - 900);
                    _stderr.AppendLine(e.Data);
                }
            };
            proc.Exited += (_, _) =>
            {
                _ = Task.Run(() =>
                {
                    Thread.Sleep(150);
                    lock (_sync)
                    {
                        if (_disposed || _generation != gen) return;
                        string last = LastErrorLine();
                        if (string.IsNullOrWhiteSpace(last))
                        {
                            string code;
                            try { code = proc.ExitCode.ToString(CultureInfo.InvariantCulture); }
                            catch { code = "?"; }
                            last = $"PresentMon exited (code {code})";
                        }
                        _error = "FPS: " + Short(last);
                    }
                });
            };
            lock (_sync)
            {
                if (_disposed || _generation != gen)
                {
                    proc.Dispose();
                    return;
                }
                _process = proc;
            }
            proc.Start();
            proc.BeginErrorReadLine();
            var reader = new Thread(() => ReadLoop(proc, gen)) { IsBackground = true, Name = "PulseEye.PresentMonReader" };
            reader.Start();
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                if (_generation == gen) _error = "PresentMon did not start: " + Short(ex.Message);
            }
            try { proc?.Dispose(); } catch { }
        }
    }

    private string LastErrorLine()
    {
        var lines = _stderr.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            string s = lines[i].Trim();
            if (s.StartsWith("error", StringComparison.OrdinalIgnoreCase)) return s;
        }
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            string s = lines[i].Trim();
            if (s.Length > 0) return s;
        }
        return "";
    }

    private static string Short(string s)
    {
        s = s.Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length > 80 ? s[..80] : s;
    }

    public static List<string> SplitCsv(string line)
    {
        var cells = new List<string>();
        var sb = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else quoted = !quoted;
            }
            else if (c == ',' && !quoted)
            {
                cells.Add(sb.ToString());
                sb.Clear();
            }
            else sb.Append(c);
        }
        cells.Add(sb.ToString());
        return cells;
    }

    public sealed class CsvHeaderMap
    {
        public int ColApp = -1;
        public int ColPid = -1;
        public int ColSwapChain = -1;
        public int ColFrame = -1;
        public int ColGpuBusy = -1;

        public bool Ready => ColPid >= 0 && ColFrame >= 0;

        public bool TryParseHeader(string line)
        {
            var head = SplitCsv(line);
            for (int i = 0; i < head.Count; i++)
            {
                string h = head[i].Trim().Trim('\uFEFF', '"', ' ');
                if (h.Equals("Application", StringComparison.OrdinalIgnoreCase) || h.Equals("ProcessName", StringComparison.OrdinalIgnoreCase))
                    ColApp = i;
                else if (h.Equals("ProcessID", StringComparison.OrdinalIgnoreCase))
                    ColPid = i;
                else if (h.Equals("SwapChainAddress", StringComparison.OrdinalIgnoreCase))
                    ColSwapChain = i;
                else if (h.Equals("FrameTime", StringComparison.OrdinalIgnoreCase) ||
                         h.Equals("MsBetweenPresents", StringComparison.OrdinalIgnoreCase) ||
                         h.Equals("MsBetweenDisplayChange", StringComparison.OrdinalIgnoreCase))
                {
                    if (ColFrame < 0 || h.Equals("FrameTime", StringComparison.OrdinalIgnoreCase) || h.Equals("MsBetweenPresents", StringComparison.OrdinalIgnoreCase))
                        ColFrame = i;
                }
                else if (h.Equals("GPUBusy", StringComparison.OrdinalIgnoreCase) ||
                         h.Equals("GPUTime", StringComparison.OrdinalIgnoreCase) ||
                         h.Equals("MsGPUActive", StringComparison.OrdinalIgnoreCase))
                {
                    if (ColGpuBusy < 0 || h.Equals("GPUBusy", StringComparison.OrdinalIgnoreCase))
                        ColGpuBusy = i;
                }
            }
            return Ready;
        }

        public bool TryParseRow(string line, out uint pid, out string app, out double frameMs, out double? gpuBusyMs) =>
            TryParseRow(line, out pid, out app, out frameMs, out gpuBusyMs, out _);

        public bool TryParseRow(string line, out uint pid, out string app, out double frameMs, out double? gpuBusyMs, out string swapChain)
        {
            pid = 0; app = ""; frameMs = 0; gpuBusyMs = null; swapChain = "";
            var cells = SplitCsv(line);
            if (ColPid < 0 || ColFrame < 0 || ColPid >= cells.Count || ColFrame >= cells.Count) return false;
            if (!uint.TryParse(cells[ColPid].Trim().Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out pid)) return false;
            if (!double.TryParse(cells[ColFrame].Trim().Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out frameMs)) return false;
            if (!double.IsFinite(frameMs) || frameMs <= 0.05 || frameMs > MaxFrameMs) return false;
            if (1000.0 / frameMs > 1000) return false;
            app = ColApp >= 0 && ColApp < cells.Count ? cells[ColApp].Trim().Trim('"') : pid.ToString(CultureInfo.InvariantCulture);
            if (ColGpuBusy >= 0 && ColGpuBusy < cells.Count &&
                double.TryParse(cells[ColGpuBusy].Trim().Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out double gb) &&
                double.IsFinite(gb) && gb > 0 && gb < 2000)
            {
                gpuBusyMs = gb;
            }
            if (ColSwapChain >= 0 && ColSwapChain < cells.Count) swapChain = cells[ColSwapChain].Trim().Trim('"');
            return true;
        }
    }

    private void ApplyRow(string line, CsvHeaderMap map, int gen)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        if (!map.Ready)
        {
            map.TryParseHeader(line);
            return;
        }
        if (!map.TryParseRow(line, out uint pid, out string app, out double ms, out double? gpuBusyMs, out string swapChain)) return;
        lock (_sync)
        {
            if (_disposed || _generation != gen) return;
            PushFrame(pid, app, swapChain, ms, gpuBusyMs, DateTime.UtcNow);
        }
    }

    internal void PushFrame(uint pid, string app, string swapChain, double ms, double? gpuBusyMs, DateTime now)
    {
        if (IsNonGame(app)) return;
        lock (_sync)
        {
            // Номер завершённого процесса Windows отдаёт новому: чужая статистика ему не нужна.
            if (!_windows.TryGetValue((pid, swapChain), out var w) || !string.Equals(w.App, app, StringComparison.OrdinalIgnoreCase))
                _windows[(pid, swapChain)] = w = new Window { App = app, Pid = pid, SwapChain = swapChain };
            w.PushFrame(ms, gpuBusyMs, now);
        }
    }

    private void ReadLoop(Process proc, int gen)
    {
        try
        {
            var map = new CsvHeaderMap();
            string? line;
            while ((line = proc.StandardOutput.ReadLine()) != null)
            {
                ApplyRow(line, map, gen);
            }
            lock (_sync)
            {
                if (!_disposed && _generation == gen && _error == null)
                    _error = "PresentMon stopped";
            }
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                if (!_disposed && _generation == gen) _error = "PresentMon read: " + Short(ex.Message);
            }
        }
    }

    /// <summary>Совместимый кортеж FPS для прежних вызовов.</summary>
    public (bool ok, double fps, string app, uint pid, string? error) Read()
    {
        var r = ReadDetailed();
        return (r.Ok, r.Fps, r.App, r.Pid, r.Error);
    }

    /// <summary>Полный снимок PresentMon v2: FPS, фреймтайм, 1%/0.1% low, GPU Busy, статтеры и все кадры с прошлого чтения.</summary>
    public FpsReading ReadDetailed()
    {
        DateTime now = DateTime.UtcNow;
        bool needRestart;
        lock (_sync)
        {
            needRestart = _started && !_disposed && _error != null && (now - _startedUtc).TotalSeconds >= 3;
        }
        if (needRestart) StartProcess();
        return ReadDetailed(now, ForegroundPid());
    }

    /// <summary>0 — неизвестно: окна впереди нет или это подмена зависшего окна, которую Windows рисует сама.</summary>
    private static uint ForegroundPid()
    {
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return 0;
            var name = new StringBuilder(16);
            if (GetClassNameW(hwnd, name, name.Capacity) > 0 && name.ToString() == "Ghost") return 0;
            GetWindowThreadProcessId(hwnd, out uint pid);
            return pid;
        }
        catch { return 0; }
    }

    internal FpsReading ReadDetailed(DateTime now, uint foregroundPid)
    {
        lock (_sync)
        {
            foreach (var stale in _windows.Where(kv => (now - kv.Value.LastFrameUtc).TotalMilliseconds > MaxFrameMs).Select(kv => kv.Key).ToList())
                _windows.Remove(stale);
            if (foregroundPid != 0)
            {
                foreach (var w in _windows.Values)
                {
                    if (w.Pid == foregroundPid) w.WasForeground = true;
                    else w.LastBackgroundUtc = now;
                }
            }

            var picked = PickWindow(now, foregroundPid);
            if (picked != null) _picked = (picked.Pid, picked.SwapChain);
            // Кадры остальных окон в отчёт не идут: иначе после переключения накопленное за минуты пришло бы одной порцией.
            foreach (var w in _windows.Values)
            {
                if (!ReferenceEquals(w, picked)) w.ResetInterval();
            }

            var live = picked?.Live();
            if (picked == null || live == null || live.Value.Fps < 0.5 || picked.Samples < 2 || !HasNewFrames(picked, now))
                return new FpsReading(false, 0, null, null, null, null, null, 0, Array.Empty<double>(), Array.Empty<double>(), "", 0, _error);

            var (fps, frametimeMs, gpuBusyMs) = live.Value;
            var (low1, low01) = picked.ComputeLows();
            double? worst = picked.IntervalWorstMs > 0 ? Math.Round(picked.IntervalWorstMs, 1) : null;
            int stutters = picked.IntervalStutters;
            double[] frames = picked.IntervalFrames.ToArray();
            picked.ResetInterval();

            return new FpsReading(
                true,
                Math.Round(fps, 1),
                Math.Round(frametimeMs, 2),
                low1,
                low01,
                gpuBusyMs.HasValue ? Math.Round(gpuBusyMs.Value, 2) : null,
                worst,
                stutters,
                frames.Length > RecentFrames ? frames[^RecentFrames..] : frames,
                frames,
                CleanAppName(picked.App),
                picked.Pid,
                null);
        }
    }

    private static bool HasNewFrames(Window w, DateTime now) => w.IntervalFrames.Count > 0 || now - w.LastFrameUtc < LiveGap;

    /// <summary>
    /// Измеряемое окно: игра впереди, иначе прежняя, пока она рисует кадры, иначе самое активное.
    /// Без привязки к прежней выбор между двумя фоновыми программами менялся бы каждую секунду и дробил сессию.
    /// </summary>
    private Window? PickWindow(DateTime now, uint foregroundPid)
    {
        if (foregroundPid != 0 && BusiestChain(foregroundPid, now) is { } front && HasNewFrames(front, now)) return front;
        // Замолчавшая игра впереди — это зависание: ждём её, а не переходим на фоновую программу.
        if (BusiestChain(_picked.Pid, now) is { } previous && (previous.Pid == foregroundPid || now - previous.LastFrameUtc < StickyGap)) return previous;
        return _windows.Values.Where(w => w.Samples >= 2 && HasNewFrames(w, now))
            .OrderByDescending(w => w.WasForeground).ThenByDescending(w => w.IntervalFrames.Count).FirstOrDefault();
    }

    /// <summary>
    /// Основная цепочка показа процесса — с наибольшим числом кадров. Прежняя уступает, только если отстала заметно
    /// и не просто зависла рядом с медленным вторым окном (карта, лаунчер, веб-вставка).
    /// </summary>
    private Window? BusiestChain(uint pid, DateTime now)
    {
        var chains = _windows.Values.Where(w => w.Pid == pid).ToList();
        var best = chains.OrderByDescending(w => w.IntervalFrames.Count).ThenByDescending(w => w.LastFrameUtc).FirstOrDefault();
        var current = chains.FirstOrDefault(w => w.Pid == _picked.Pid && w.SwapChain == _picked.SwapChain);
        if (current == null || best == null) return best;
        bool frozen = now - current.LastFrameUtc < StickyGap && best.SmoothedMs > current.SmoothedMs * 2;
        return frozen || best.IntervalFrames.Count <= current.IntervalFrames.Count * 1.25 ? current : best;
    }

    private static string CleanAppName(string app)
    {
        if (string.IsNullOrWhiteSpace(app)) return "Активное приложение";
        if (app.All(char.IsDigit)) return "Активное приложение";
        // Только «.exe»: у «Microsoft.Photos» после точки — часть имени.
        string name = Path.GetFileName(app.Trim());
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return string.IsNullOrWhiteSpace(name) ? "Активное приложение" : name;
    }

    private static bool IsNonGame(string? app)
    {
        if (string.IsNullOrWhiteSpace(app)) return true;
        string name = CleanAppName(app);
        if (NonGameApps.Contains(name)) return true;
        // Razer Synapse/App Engine и HAPP меняют имена между версиями — отсекаем всё их семейство.
        return name.StartsWith("Razer", StringComparison.OrdinalIgnoreCase)
            || name.Equals("HAPP", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("HAPP ", StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        Process? old;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _started = false;
            _generation++;
            old = _process;
            _process = null;
        }
        try { if (old is { HasExited: false }) old.Kill(entireProcessTree: true); } catch { }
        try { old?.Dispose(); } catch { }
    }
}
