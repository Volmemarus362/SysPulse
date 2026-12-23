using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;
using SysPulse.Services.Fans;

namespace SysPulse.Services;

/// <summary>
/// Процесс повышенных прав: читает температуры через LibreHardwareMonitor и FPS через PresentMon,
/// отдавая раз в секунду JSON-строки основному приложению через именованный канал.
/// </summary>
public static class SensorsHost
{
    private static readonly object LogSync = new();

    /// <summary>Где искать журнал помощника: он работает с правами администратора и пишет в защищённую папку.</summary>
    public const string LogLocation = @"%ProgramData%\SysPulse\helper.log";

    private static readonly Lazy<string?> LogPath = new(ResolveLogPath);

    /// <summary>
    /// Помощник пишет журнал с правами администратора, поэтому ни переменная среды, ни папка профиля не годятся:
    /// через них обычная программа заставила бы его перезаписать чужой файл. Без прав (отладка) путь можно задать.
    /// </summary>
    private static string? ResolveLogPath()
    {
        try
        {
            if (TrustedPath.IsElevated)
            {
                string? adminDir = TrustedPath.EnsureAdminDataDirectory();
                return adminDir == null ? null : Path.Combine(adminDir, "helper.log");
            }
            string? overridePath = Environment.GetEnvironmentVariable("SYSPULSE_HELPER_LOG");
            if (!string.IsNullOrWhiteSpace(overridePath)) return overridePath;
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SysPulse");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "helper.log");
        }
        catch { return null; }
    }

    internal static void Log(string message)
    {
        if (LogPath.Value is not { } path) return;
        try
        {
            lock (LogSync)
            {
                File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
            }
        }
        catch { }
    }

    public static int Run()
    {
        try
        {
            try { if (LogPath.Value is { } path) File.WriteAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] helper start, pid={Environment.ProcessId}{Environment.NewLine}"); } catch { }
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            using var pipe = CreatePipe();
            try
            {
                pipe.WaitForConnectionAsync(cts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                Log("никто не подключился за 90 с — выходим");
                return 3;
            }

            Log("клиент подключён");
            var writer = new PayloadWriter(pipe);
            EnsurePawnIo();
            using var hardware = new HardwareSensors();
            using var fps = new FpsTracker();
            using var fanHost = new FanHelperHost(hardware, Log);
            fanHost.Start();
            fps.Start();

            while (true)
            {
                SensorPayload payload;
                try { payload = hardware.Read(); }
                catch (Exception ex)
                {
                    payload = new SensorPayload { Status = new LocText("Ошибка датчиков: {0}", ex.Message) };
                    Log("read error: " + ex);
                }
                try { fanHost.OnTemperatures(payload.CpuTempC, payload.BoardTempC); }
                catch (Exception ex) { Log("fan thermals error: " + ex.Message); }

                try
                {
                    var fr = fps.ReadDetailed();
                    payload.FpsAvailable = fr.Ok;
                    payload.Fps = fr.Ok ? Math.Round(fr.Fps, 1) : null;
                    payload.FrametimeMs = fr.Ok ? fr.FrametimeMs : null;
                    payload.Low1Fps = fr.Ok ? fr.Low1Fps : null;
                    payload.Low01Fps = fr.Ok ? fr.Low01Fps : null;
                    payload.GpuBusyMs = fr.Ok ? fr.GpuBusyMs : null;
                    payload.WorstFrameMs = fr.Ok ? fr.WorstFrameMs : null;
                    payload.StutterCountDelta = fr.Ok ? fr.StutterCountDelta : 0;
                    payload.RecentFrameTimesMs = fr.Ok && fr.RecentFrameTimesMs.Length > 0 ? fr.RecentFrameTimesMs : null;
                    payload.FrameTimesMs = fr.Ok ? fr.FrameTimesMs : null;
                    payload.FpsApp = fr.App;
                    payload.FpsAppPath = fr.Ok ? HardwareSensors.GetProcessPath(fr.Pid) : "";
                    payload.FpsError = fr.Error ?? "";

                }
                catch (Exception ex)
                {
                    Log("fps error: " + ex.Message);
                }

                writer.Send(payload);
                if (writer.WaitClosed(1000))
                {
                    Log("канал закрыт основным приложением — выходим");
                    break;
                }
            }
            return 0;
        }
        catch (Exception ex)
        {
            Log("fatal: " + ex);
            return 1;
        }
    }

    /// <summary>Прежний помощник после остановки ещё пару секунд возвращает вентиляторы в Auto и держит канал — подождём его.</summary>
    private static NamedPipeServerStream CreatePipe()
    {
        var deadline = DateTime.UtcNow.AddSeconds(12);
        while (true)
        {
            try
            {
                return NamedPipeServerStreamAcl.Create(HelperProtocol.PipeName, PipeDirection.Out, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 65536, 65536, CreatePipeSecurity());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(300);
            }
        }
    }

    /// <summary>
    /// Явная DACL канала: владелец канала (повышенный помощник) и вошедший пользователь.
    /// CurrentUserOnly давал отказ, если UAC подтверждался под другой учётной записью администратора.
    /// Канал односторонний (только показания датчиков), удалённый доступ (NETWORK) запрещён.
    /// </summary>
    private static PipeSecurity CreatePipeSecurity()
    {
        var security = new PipeSecurity();
        security.SetSecurityDescriptorSddlForm("D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;AU)", AccessControlSections.Access);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        try
        {
            var user = WindowsIdentity.GetCurrent().User;
            if (user != null)
                security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        }
        catch { }
        return security;
    }

    /// <summary>
    /// LibreHardwareMonitor 0.9.6 читает датчики через драйвер PawnIO. Помощник уже работает с правами
    /// администратора, поэтому при отсутствии драйвера молча устанавливает официальный PawnIO.
    /// </summary>
    private static bool EnsurePawnIo()
    {
        try
        {
            if (IsPawnIoInstalled())
            {
                Log("PawnIO: драйвер уже установлен");
                return true;
            }

            string installer = Path.Combine(AppContext.BaseDirectory, "Resources", "PawnIO_setup.exe");
            if (!File.Exists(installer))
            {
                Log("PawnIO: установщик не найден: " + installer);
                return false;
            }

            Log("PawnIO: драйвер не найден, запускаем установщик -install -silent");
            var psi = new ProcessStartInfo
            {
                FileName = installer,
                Arguments = "-install -silent",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(installer) ?? AppContext.BaseDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(psi);
            if (process == null)
            {
                Log("PawnIO: не удалось запустить установщик");
                return false;
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(120_000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                Log("PawnIO: установщик не завершился за 120 с");
                return false;
            }
            process.WaitForExit();

            int code = process.ExitCode;
            string stdout = stdoutTask.GetAwaiter().GetResult().Trim();
            string stderr = stderrTask.GetAwaiter().GetResult().Trim();
            Log($"PawnIO: установщик завершён, код {code}; stdout='{stdout}'; stderr='{stderr}'");

            bool installed = IsPawnIoInstalled();
            if (code == 3010 || code == 1641) Log("PawnIO: для полного завершения установки может потребоваться перезагрузка Windows");
            if (installed)
            {
                Log("PawnIO: драйвер установлен");
                return true;
            }
            Log("PawnIO: после установки драйвер не обнаружен");
            return false;
        }
        catch (Exception ex)
        {
            Log("PawnIO: ошибка установки/проверки: " + ex.Message);
            return false;
        }
    }

    private static bool IsPawnIoInstalled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO");
            return key != null;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// Отправляет показания в канал из своего потока. Если приложение читает медленно, ждёт только этот поток:
/// опрос датчиков и защита вентиляторов по температуре идут дальше, а неотправленные показания склеиваются.
/// </summary>
internal sealed class PayloadWriter
{
    private readonly StreamWriter _writer;
    private readonly PayloadQueue _queue = new();
    private readonly AutoResetEvent _hasData = new(false);
    private readonly ManualResetEvent _closed = new(false);

    public PayloadWriter(Stream stream)
    {
        _writer = new StreamWriter(stream, new UTF8Encoding(false), 8192);
        new Thread(WriteLoop) { IsBackground = true, Name = "SysPulse.PayloadWriter" }.Start();
    }

    public void Send(SensorPayload payload)
    {
        _queue.Add(payload);
        _hasData.Set();
    }

    /// <summary>true — приложение закрыло канал, отправлять больше некому.</summary>
    public bool WaitClosed(int milliseconds) => _closed.WaitOne(milliseconds);

    private void WriteLoop()
    {
        try
        {
            while (true)
            {
                _hasData.WaitOne();
                while (_queue.Take() is { } payload)
                {
                    _writer.WriteLine(JsonSerializer.Serialize(payload));
                    _writer.Flush();
                }
            }
        }
        catch (Exception ex)
        {
            if (ex is not (IOException or ObjectDisposedException)) SensorsHost.Log("payload write error: " + ex);
        }
        finally { _closed.Set(); }
    }
}

/// <summary>Обёртка над LibreHardwareMonitor: температуры CPU, платы и накопителей + каналы вентиляторов.</summary>
public sealed class HardwareSensors : IDisposable, IFanHardware
{
    private readonly Computer? _computer;
    private readonly List<IHardware> _all = new();
    private readonly object _syncRoot = new();
    private readonly string _error = "";
    private readonly string _cpuName = "";
    private string _lastBoardSource = "";
    private bool _disposed;

    // Единый Computer LHM используется и телеметрией, и менеджером вентиляторов.
    // Доступ к нему всегда сериализуется по SyncRoot.
    object IFanHardware.SyncRoot => _syncRoot;
    IReadOnlyList<IHardware> IFanHardware.Hardware => _all;

    // LHM создаёт часть дочерних устройств (SuperIO материнской платы) только после
    // первого Update. Поэтому после каждого цикла пересобираем дерево, не кэшируя
    // пустой список подустройств навсегда.
    private void RefreshTreeLocked()
    {
        if (_computer == null) return;
        _all.Clear();
        foreach (var root in _computer.Hardware) Walk(root);
    }

    void IFanHardware.UpdateAll()
    {
        lock (_syncRoot)
        {
            if (_disposed || _computer == null) return;
            foreach (var hw in _all.ToList())
            {
                try { hw.Update(); } catch { }
            }
            RefreshTreeLocked();
        }
    }

    public HardwareSensors()
    {
        try
        {
            _computer = new Computer
            {
                IsCpuEnabled = true,
                IsMotherboardEnabled = true,
                IsStorageEnabled = true,
                IsControllerEnabled = true,
                // Управление вентиляторами GPU (LHM/NVAPI) и чтение AMD/Intel GPU.
                IsGpuEnabled = true,
            };
            _computer.Open();
            foreach (var hw in _computer.Hardware)
            {
                if (hw.HardwareType == HardwareType.Cpu) _cpuName = hw.Name;
                Walk(hw);
                SensorsHost.Log($"HW {hw.HardwareType}: {hw.Name}");
                DumpSensors(hw, "  ");
            }
        }
        catch (Exception ex)
        {
            _error = "LHM: " + ex.Message;
            SensorsHost.Log("LHM open error: " + ex);
            _computer = null;
        }
    }

    private void Walk(IHardware hw)
    {
        _all.Add(hw);
        foreach (var sub in hw.SubHardware) Walk(sub);
    }

    private static void DumpSensors(IHardware hw, string indent)
    {
        foreach (var s in hw.Sensors)
        {
            if (s.SensorType == SensorType.Temperature)
            {
                SensorsHost.Log($"{indent}{s.Name} = {(s.Value.HasValue ? s.Value.Value.ToString("0.0", CultureInfo.InvariantCulture) : "null")}");
            }
            else if (s.SensorType is SensorType.Fan or SensorType.Control)
            {
                string ctl = "";
                try
                {
                    if (s.Control != null)
                        ctl = $" control[{s.Control.Identifier}] {s.Control.MinSoftwareValue:0.#}..{s.Control.MaxSoftwareValue:0.#}% mode={s.Control.ControlMode}";
                }
                catch (Exception ex) { ctl = " control-error=" + ex.Message; }
                SensorsHost.Log($"{indent}{s.SensorType} {s.Name} = {(s.Value.HasValue ? s.Value.Value.ToString("0.0", CultureInfo.InvariantCulture) : "null")}{ctl}");
            }
        }
        foreach (var sub in hw.SubHardware)
        {
            SensorsHost.Log($"{indent}SUB {sub.HardwareType}: {sub.Name}");
            DumpSensors(sub, indent + "  ");
        }
    }

    public SensorPayload Read()
    {
        var payload = new SensorPayload { Status = _error };
        if (_computer == null) return payload;
        lock (_syncRoot)
        {
        if (_disposed) return payload;
        try
        {
            foreach (var hw in _all)
            {
                try { hw.Update(); } catch { }
            }
            RefreshTreeLocked();
            payload.HardwareInventory = _all
                .Select(hw => $"{hw.HardwareType}|{hw.Name}")
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var hotspot = _all
                .Where(hw => hw.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel)
                .SelectMany(hw => hw.Sensors)
                .FirstOrDefault(s => s.SensorType == SensorType.Temperature && s.Value is > 0 and < 150
                    && (Lower(s.Name).Contains("hot spot") || Lower(s.Name).Contains("hotspot") || Lower(s.Name).Contains("junction")));
            payload.GpuHotspotC = hotspot?.Value is float hs ? Math.Round(hs, 1) : null;
            payload.Gpu = ReadLhmGpu();

            // --- CPU: пакетная температура (Tctl/Tdie, Tdie, Package), запасной вариант — максимум ядер.
            double? best = null;
            string bestName = "";
            foreach (var hw in _all.Where(h => h.HardwareType == HardwareType.Cpu))
            {
                var temps = hw.Sensors.Where(s => s.SensorType == SensorType.Temperature && s.Value is > 0 and < 130).ToList();
                ISensor? Pick(Func<ISensor, bool> pred, int priority) => temps.Where(pred).OrderByDescending(s => s.Value ?? 0).FirstOrDefault();
                var candidate = Pick(s => Lower(s.Name).Contains("tctl/tdie"), 5)
                                ?? Pick(s => Lower(s.Name).Contains("tdie") && !Lower(s.Name).Contains("ccd") && !Lower(s.Name).Contains("l3"), 4)
                                ?? Pick(s => Lower(s.Name).Contains("package"), 3)
                                ?? Pick(s => Lower(s.Name).Contains("tctl") && !Lower(s.Name).Contains("ccd"), 2)
                                ?? Pick(s => Lower(s.Name).Contains("cpu"), 1);
                if (candidate?.Value != null)
                {
                    best = candidate.Value;
                    bestName = candidate.Name;
                    break;
                }
                var maxCore = temps.Where(s => Lower(s.Name).StartsWith("core")).OrderByDescending(s => s.Value ?? 0).FirstOrDefault();
                if (maxCore?.Value != null && (best == null || maxCore.Value > best))
                {
                    best = maxCore.Value;
                    bestName = maxCore.Name;
                }
            }
            payload.CpuTempC = best.HasValue ? Math.Round(best.Value, 1) : null;
            payload.CpuTempSource = bestName;

            // --- Материнская плата: датчик SuperIO (обычно "System"/"SYSTIN"/"Motherboard").
            double? board = null;
            string boardName = "";
            foreach (var hw in _all.Where(h => h.HardwareType is not HardwareType.Cpu and not HardwareType.Storage))
            {
                var temps = hw.Sensors.Where(s => s.SensorType == SensorType.Temperature && s.Value is > 0 and < 130).ToList();
                var candidate = temps.FirstOrDefault(s => Lower(s.Name) is "system" or "systin" or "motherboard" or "mainboard" or "board")
                                ?? temps.FirstOrDefault(s => Lower(s.Name).Contains("system") || Lower(s.Name).Contains("systin") || Lower(s.Name).Contains("motherboard"));
                if (candidate?.Value != null)
                {
                    board = candidate.Value;
                    boardName = hw.Name + " / " + candidate.Name;
                    break;
                }
            }
            if (!string.Equals(boardName, _lastBoardSource, StringComparison.Ordinal))
            {
                _lastBoardSource = boardName;
                if (boardName.Length > 0) SensorsHost.Log("Выбран датчик платы: " + boardName);
            }
            payload.BoardTempC = board.HasValue ? Math.Round(board.Value, 1) : null;
            payload.BoardTempSource = boardName;

            // --- Накопители.
            foreach (var hw in _all.Where(h => h.HardwareType == HardwareType.Storage))
            {
                double? t = null;
                var actual = hw.Sensors.Where(s =>
                    s.SensorType == SensorType.Temperature
                    && s.Value is > 0 and < 130
                    && !IsTemperatureLimit(s.Name)).ToList();
                // NVMe отдаёт вместе с реальной температурой пороги Warning/Critical.
                // Берём Composite Temperature, а если её нет — максимальную из реальных.
                var composite = actual.FirstOrDefault(s =>
                    s.Name.Contains("Composite", StringComparison.OrdinalIgnoreCase));
                if (composite?.Value is float compositeValue)
                {
                    t = compositeValue;
                }
                else
                {
                    foreach (var s in actual)
                    {
                        if (s.Value is float v && (t == null || v > t.Value)) t = v;
                    }
                }
                payload.Disks.Add(new HelperDiskTemp { Name = hw.Name, TempC = t.HasValue ? Math.Round(t.Value, 1) : null });
            }
            if (payload.CpuTempC == null && _error.Length == 0)
            {
                payload.Status = "Температура ЦП недоступна (нужен драйвер PawnIO)";
            }
        }
        catch (Exception ex)
        {
            payload.Status = new LocText("Ошибка датчиков: {0}", ex.Message);
            SensorsHost.Log("HardwareSensors.Read: " + ex.Message);
        }
        return payload;
        }
    }

    private HelperGpuReading? ReadLhmGpu()
    {
        var gpus = _all.Where(hw => hw.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel).ToList();
        if (gpus.Count == 0) return null;
        // Предпочитаем дискретные карты (NVIDIA/AMD/Intel Arc), затем любую доступную.
        IHardware gpu = gpus
            .OrderByDescending(hw =>
            {
                string n = (hw.Name ?? "").ToUpperInvariant();
                if (hw.HardwareType == HardwareType.GpuNvidia) return 100;
                if (hw.HardwareType == HardwareType.GpuAmd) return n.Contains("RX ") || n.Contains("RADEON PRO") ? 95 : 80;
                return n.Contains("ARC") ? 90 : 50;
            })
            .First();

        var sensors = gpu.Sensors;
        double? PickVal(SensorType type, Func<ISensor, bool> pred, double min = double.NegativeInfinity, double max = double.PositiveInfinity)
        {
            var s = sensors.FirstOrDefault(x => x.SensorType == type && x.Value is float v && double.IsFinite(v) && v >= min && v <= max && pred(x));
            return s?.Value is float fv ? Math.Round(fv, 1) : null;
        }

        double? load = PickVal(SensorType.Load, s => Lower(s.Name).Contains("gpu core") || Lower(s.Name).Contains("d3d 3d"), 0, 100)
                    ?? PickVal(SensorType.Load, s => Lower(s.Name).Contains("core") || Lower(s.Name) == "gpu", 0, 100);
        double? temp = PickVal(SensorType.Temperature, s => Lower(s.Name).Contains("gpu core") || Lower(s.Name) == "core", 1, 130)
                    ?? PickVal(SensorType.Temperature, s => !Lower(s.Name).Contains("hot") && !Lower(s.Name).Contains("junction") && !Lower(s.Name).Contains("mem"), 1, 130);
        double? hotspot = PickVal(SensorType.Temperature, s => Lower(s.Name).Contains("hot spot") || Lower(s.Name).Contains("hotspot") || Lower(s.Name).Contains("junction"), 1, 150);
        double? memUsed = PickVal(SensorType.SmallData, s => Lower(s.Name).Contains("gpu memory used") || Lower(s.Name).Contains("d3d dedicated memory used"), 0, 1_000_000)
                       ?? PickVal(SensorType.SmallData, s => Lower(s.Name).Contains("memory used"), 0, 1_000_000);
        double? memTotal = PickVal(SensorType.SmallData, s => Lower(s.Name).Contains("gpu memory total"), 1, 1_000_000)
                        ?? PickVal(SensorType.SmallData, s => Lower(s.Name).Contains("memory total"), 1, 1_000_000);
        double? power = PickVal(SensorType.Power, s => Lower(s.Name).Contains("package") || Lower(s.Name).Contains("core") || Lower(s.Name).Contains("total"), 0, 2000)
                     ?? PickVal(SensorType.Power, _ => true, 0, 2000);
        double? fanPct = PickVal(SensorType.Control, _ => true, 0, 100);
        double? fanRpm = PickVal(SensorType.Fan, _ => true, 0, 20000);
        double? clkCore = PickVal(SensorType.Clock, s => Lower(s.Name).Contains("gpu core") || Lower(s.Name).Contains("core"), 1, 10000);
        double? clkMem = PickVal(SensorType.Clock, s => Lower(s.Name).Contains("memory"), 1, 50000);

        string vendor = gpu.HardwareType switch
        {
            HardwareType.GpuNvidia => "NVIDIA",
            HardwareType.GpuAmd => "AMD",
            HardwareType.GpuIntel => "Intel",
            _ => FallbackGpuSensor.DetectVendor(gpu.Name ?? ""),
        };

        return new HelperGpuReading
        {
            Name = gpu.Name ?? "",
            Vendor = vendor,
            Load = load,
            TempC = temp,
            HotspotC = hotspot,
            MemUsedMb = memUsed,
            MemTotalMb = memTotal,
            PowerW = power,
            FanPercent = fanPct,
            FanRpm = fanRpm,
            ClockGraphicsMhz = clkCore,
            ClockMemMhz = clkMem,
        };
    }

    internal static string GetProcessPath(uint pid)
    {
        try
        {
            using var process = Process.GetProcessById(unchecked((int)pid));
            return process.MainModule?.FileName ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static bool IsTemperatureLimit(string name) =>
        name.Contains("Warning", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Critical", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Threshold", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Limit", StringComparison.OrdinalIgnoreCase);

    private static string Lower(string s) => s.ToLowerInvariant();

    public void Dispose()
    {
        lock (_syncRoot)
        {
            if (_disposed) return;
            _disposed = true;
            try { _computer?.Close(); } catch { }
        }
    }
}
