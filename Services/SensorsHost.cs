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

    private static string LogPath
    {
        get
        {
            try
            {
                string? overridePath = Environment.GetEnvironmentVariable("SYSPULSE_HELPER_LOG");
                if (!string.IsNullOrWhiteSpace(overridePath)) return overridePath!;
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SysPulse");
                Directory.CreateDirectory(dir);
                return Path.Combine(dir, "helper.log");
            }
            catch
            {
                return Path.Combine(Path.GetTempPath(), "SysPulse-helper.log");
            }
        }
    }

    internal static void Log(string message)
    {
        try
        {
            lock (LogSync)
            {
                File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
            }
        }
        catch { }
    }

    public static int Run()
    {
        try
        {
            try { File.WriteAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] helper start, pid={Environment.ProcessId}{Environment.NewLine}"); } catch { }
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            using var pipe = NamedPipeServerStreamAcl.Create(HelperProtocol.PipeName, PipeDirection.Out, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 65536, 65536, CreatePipeSecurity());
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
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 8192) { AutoFlush = true };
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
                    payload = new SensorPayload { Status = "Ошибка датчиков: " + ex.Message };
                    Log("read error: " + ex);
                }
                try { fanHost.OnTemperatures(payload.CpuTempC, payload.BoardTempC); }
                catch (Exception ex) { Log("fan thermals error: " + ex.Message); }

                try
                {
                    var (ok, fpsValue, app, appPid, fpsError) = fps.Read();
                    payload.FpsAvailable = ok;
                    payload.Fps = ok ? Math.Round(fpsValue, 1) : null;
                    payload.FpsApp = app;
                    payload.FpsAppPath = ok ? HardwareSensors.GetProcessPath(appPid) : "";
                    payload.FpsError = fpsError ?? "";
                    if (!string.IsNullOrEmpty(fpsError)) payload.Status = string.IsNullOrEmpty(payload.Status) ? fpsError : payload.Status + " · " + fpsError;
                }
                catch (Exception ex)
                {
                    Log("fps error: " + ex.Message);
                }

                try
                {
                    writer.WriteLine(JsonSerializer.Serialize(payload));
                }
                catch (IOException)
                {
                    Log("канал закрыт основным приложением — выходим");
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                Thread.Sleep(1000);
            }
            return 0;
        }
        catch (Exception ex)
        {
            Log("fatal: " + ex);
            return 1;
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
                IsControllerEnabled = false,
                // Управление вентиляторами GPU (LHM/NVAPI) идёт через те же IControl-сенсоры.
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
                .Where(hw => hw.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd)
                .SelectMany(hw => hw.Sensors)
                .FirstOrDefault(s => s.SensorType == SensorType.Temperature && s.Value is > 0 and < 150
                    && (Lower(s.Name).Contains("hot spot") || Lower(s.Name).Contains("hotspot") || Lower(s.Name).Contains("junction")));
            payload.GpuHotspotC = hotspot?.Value is float hs ? Math.Round(hs, 1) : null;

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
            payload.Status = "Ошибка LHM: " + ex.Message;
            SensorsHost.Log("HardwareSensors.Read: " + ex.Message);
        }
        return payload;
        }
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
