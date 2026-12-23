using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace SysPulse.Services;

/// <summary>
/// Считает FPS активного приложения через PresentMon (ETW). Требует повышенных прав,
/// поэтому работает только внутри повышенного помощника. При аварийном завершении
/// PresentMon трекер сам поднимает его заново.
/// </summary>
public sealed class FpsTracker : IDisposable
{
    private sealed class Window
    {
        public double Fps;
        public DateTime LastFrameUtc;
        public string App = "";
        public uint Pid;
        public long Samples;
    }

    private const double SmoothingAlpha = 0.10;
    // Оболочка Windows, браузеры, мессенджеры и мы сами тоже выводят кадры через DWM,
    // но их Present-события — не «FPS в игре». Их не показываем и в резервном выборе.
    private static readonly HashSet<string> NonGameApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "wallpaper32", "wallpaper64", "wallpaper_engine", "DeepSeek Harness", "DeepSeekHarness", "dsh", "electron",
        "Code", "devenv", "notepad", "Notepad", "Taskmgr", "CalculatorApp", "ApplicationFrameHost",
        "dwm", "explorer", "csrss", "SearchHost", "SearchApp", "StartMenuExperienceHost",
        "ShellExperienceHost", "TextInputHost", "ApplicationFrameHost", "SystemSettings",
        "LockApp", "Widgets", "WidgetService", "sihost", "taskhostw", "RuntimeBroker",
        "dllhost", "Registry", "Microsoft.Photos", "Video.UI", "Music.UI",
        "chrome", "msedge", "firefox", "opera", "brave", "yandex", "browser", "iexplore",
        "Discord", "Telegram", "WhatsApp", "slack", "Teams", "ms-teams", "Skype",
        "steam", "steamwebhelper", "EpicGamesLauncher", "EpicWebHelper", "Battle.net",
        "SysPulse", "powershell", "pwsh", "conhost", "WindowsTerminal", "OpenConsole",
        "NVIDIA Overlay", "nvsphelper64", "RadeonSoftware", "ArmouryCrate.UserSessionHelper",
    };
    /// <summary>Единый фильтр для FPS и игровых сессий: рабочие столы, браузеры, мессенджеры и инструменты — не игры.</summary>
    public static bool IsGameActivity(string? app) => !string.IsNullOrWhiteSpace(app) && !IsNonGame(app);

    private readonly object _sync = new();
    private readonly Dictionary<uint, Window> _windows = new();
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
            lock (_sync) if (_generation == gen) _error = "PresentMon.exe не найден";
            return;
        }

        Process? proc = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                // --v1_metrics даёт стабильный CSV: Application, ProcessID, msBetweenPresents…
                Arguments = "--output_stdout --no_console_stats --v1_metrics --session_name SysPulseFps --stop_existing_session",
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
                // Exited может сработать раньше, чем будут прочитаны последние строки stderr.
                // Даём потоку диагностики немного времени и только потом формируем ошибку.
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
                            last = $"PresentMon завершился (код {code})";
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
            var reader = new Thread(() => ReadLoop(proc, gen)) { IsBackground = true, Name = "SysPulse.PresentMonReader" };
            reader.Start();
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                if (_generation == gen) _error = "PresentMon не запущен: " + Short(ex.Message);
            }
            try { proc?.Dispose(); } catch { }
        }
    }

    private string LastErrorLine()
    {
        var lines = _stderr.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        // У PresentMon после строки "error: ..." идут пояснения в несколько строк.
        // Берём именно строку с ошибкой, а не последнюю строку-подсказку.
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

    private static List<string> SplitCsv(string line)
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

    /// <summary>Обновляет статистику по одной строке CSV PresentMon (выделено для самопроверки парсера).</summary>
    private bool ApplyRow(string line, ref int colApp, ref int colPid, ref int colFrame, int gen)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;
        if (colFrame < 0)
        {
            // Заголовок CSV: ищем нужные колонки. PresentMon может добавить BOM или пробелы.
            var head = SplitCsv(line);
            for (int i = 0; i < head.Count; i++)
            {
                string h = head[i].Trim().Trim('\uFEFF', '"', ' ');
                if (h.Equals("Application", StringComparison.OrdinalIgnoreCase) || h.Equals("ProcessName", StringComparison.OrdinalIgnoreCase)) colApp = i;
                else if (h.Equals("ProcessID", StringComparison.OrdinalIgnoreCase)) colPid = i;
                else if (h.Equals("MsBetweenPresents", StringComparison.OrdinalIgnoreCase) || h.Equals("FrameTime", StringComparison.OrdinalIgnoreCase) || h.Equals("MsBetweenDisplayChange", StringComparison.OrdinalIgnoreCase))
                {
                    if (colFrame < 0 || h.Equals("MsBetweenPresents", StringComparison.OrdinalIgnoreCase)) colFrame = i;
                }
            }
            return false;
        }
        var cells = SplitCsv(line);
        if (colPid < 0 || colFrame < 0 || colPid >= cells.Count || colFrame >= cells.Count) return false;
        if (!uint.TryParse(cells[colPid].Trim().Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint pid)) return false;
        if (!double.TryParse(cells[colFrame].Trim().Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out double ms)) return false;
        if (ms <= 0.05 || ms > 2000) return false;
        double inst = 1000.0 / ms;
        if (inst > 1000) return false;
        string app = colApp >= 0 && colApp < cells.Count ? cells[colApp].Trim().Trim('"') : pid.ToString(CultureInfo.InvariantCulture);
        lock (_sync)
        {
            if (_disposed || _generation != gen) return false;
            if (!_windows.TryGetValue(pid, out var w))
            {
                w = new Window { Fps = inst, App = app, Pid = pid };
                _windows[pid] = w;
            }
            else
            {
                // Экспоненциальное сглаживание, чтобы цифра не дёргалась каждый кадр.
                w.Fps = w.Fps * (1 - SmoothingAlpha) + inst * SmoothingAlpha;
                w.App = app;
            }
            w.LastFrameUtc = DateTime.UtcNow;
            w.Samples++;
        }
        return true;
    }

    private void ReadLoop(Process proc, int gen)
    {
        try
        {
            int colApp = -1, colPid = -1, colFrame = -1;
            string? line;
            while ((line = proc.StandardOutput.ReadLine()) != null)
            {
                if (ApplyRow(line, ref colApp, ref colPid, ref colFrame, gen)) continue;
            }
            lock (_sync)
            {
                // Поток вывода закрылся, а событие Exited ещё не пришло: не оставляем «тишину» без диагностики.
                if (!_disposed && _generation == gen && _error == null)
                    _error = "PresentMon остановлен";
            }
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                if (!_disposed && _generation == gen) _error = "Чтение PresentMon: " + Short(ex.Message);
            }
        }
    }

    /// <summary>FPS приложения на переднем плане; ok=false, если оно сейчас не выводит кадры.</summary>
    public (bool ok, double fps, string app, uint pid, string? error) Read()
    {
        DateTime now = DateTime.UtcNow;
        bool needRestart;
        lock (_sync)
        {
            needRestart = _started && !_disposed && _error != null && (now - _startedUtc).TotalSeconds >= 3;
        }
        if (needRestart) StartProcess();

        uint fgPid = 0;
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd != IntPtr.Zero) GetWindowThreadProcessId(hwnd, out fgPid);
        }
        catch { }

        lock (_sync)
        {
            foreach (var stale in _windows.Where(kv => (now - kv.Value.LastFrameUtc).TotalSeconds > 2.2).Select(kv => kv.Key).ToList())
                _windows.Remove(stale);

            string? error = _error;
            // 1) Активное окно на переднем плане. Требуем хотя бы несколько свежих кадров,
            //    чтобы одиночный «мусорный» present не превратился в FPS.
            if (fgPid != 0 && _windows.TryGetValue(fgPid, out var w) && !IsNonGame(w.App)
                && w.Fps >= 0.5 && w.Samples >= 2)
                return (true, w.Fps, CleanAppName(w.App), w.Pid, null);

            // 2) Иногда переднее окно — оболочка/оверлей, а кадры выводит другое приложение.
            var best = _windows.Values.Where(x => x.Fps >= 1 && x.Samples >= 2 && !IsNonGame(x.App))
                .OrderByDescending(x => x.LastFrameUtc).FirstOrDefault();
            if (best != null && (now - best.LastFrameUtc).TotalMilliseconds < 1200)
            {
                string app = CleanAppName(best.App);
                if (app.Length > 0) return (true, best.Fps, app, best.Pid, null);
            }
            return (false, 0, "", 0, error);
        }
    }

    private static string CleanAppName(string app)
    {
        if (string.IsNullOrWhiteSpace(app)) return "Активное приложение";
        if (app.All(char.IsDigit)) return "Активное приложение";
        string name = Path.GetFileNameWithoutExtension(app.Trim());
        return string.IsNullOrWhiteSpace(name) ? "Активное приложение" : name;
    }

    private static bool IsNonGame(string? app)
    {
        if (string.IsNullOrWhiteSpace(app)) return true;
        string name = CleanAppName(app);
        return NonGameApps.Contains(name);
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
