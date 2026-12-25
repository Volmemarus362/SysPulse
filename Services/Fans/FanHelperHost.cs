using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace PulseEye.Services.Fans;

/// <summary>
/// Хост канала команд управления вентиляторами внутри повышенного помощника.
/// Отдельный именованный канал (не затрагивает односторонний канал телеметрии), DACL:
/// SYSTEM + Administrators + текущий пользователь, NETWORK запрещён; строгие JSON-команды;
/// сторожевой таймер: нет валидных команд дольше HeartbeatTimeoutMs, потеря клиента,
/// перегрев, исключение или выход процесса — все каналы немедленно в Auto (SetDefault).
/// Кулер NVIDIA (канал GpuControlPipeName) живёт отдельно: его держит собственный heartbeat MonitorService,
/// поэтому закрытие Центра управления не сбрасывает ручной режим и кривую видеокарты.
/// </summary>
internal sealed class FanHelperHost : IDisposable
{
    private static readonly LocText OverheatLocked = "перегрев: программное управление заблокировано, вентиляторы в Auto";
    private const int MaxGpuClients = 4;
    /// <summary>PulseEye подключается к каналу GPU на одну команду; молчащее соединение не должно занимать место.</summary>
    private static readonly TimeSpan GpuClientIdleLimit = TimeSpan.FromSeconds(5);

    private readonly FanHardwareController _controller;
    private readonly Action<string> _log;
    private readonly string _pipeName;
    private readonly string _gpuPipeName;
    private readonly Func<IGpuFanDevice> _gpuFactory;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _clientSync = new();
    // Владение кулером NVIDIA: проверка, запись в NVML и смена флага идут под одним замком,
    // иначе сторож мог бы вернуть Auto между применением и отметкой «кулер наш».
    private readonly object _gpuSync = new();
    private IGpuFanDevice? _gpu;
    private bool _gpuFanOwned;
    private int? _gpuFanPercent;
    private bool _gpuRestorePending;
    private DateTime _gpuNextRestoreUtc = DateTime.MinValue;
    private string _gpuSafetyReason = "";
    private long _gpuLastActivityUtcTicks;
    private volatile bool _overheat;
    private Task? _serverTask;
    private Task? _gpuServerTask;
    private readonly SemaphoreSlim _gpuClients = new(MaxGpuClients);
    private Thread? _watchdogThread;
    private Thread? _gpuWatchdogThread;
    private CancellationTokenSource? _clientCts;
    private volatile bool _clientConnected;
    private long _lastActivityUtcTicks;
    private long _foreignLoggedAt;
    private int _started;
    private int _disposed;
    private readonly EventHandler _processExitHandler;
    private readonly UnhandledExceptionEventHandler _unhandledHandler;

    /// <param name="gpuFactory">Управление кулером NVIDIA; по умолчанию NVML, в тестах — подделка.</param>
    public FanHelperHost(IFanHardware hardware, Action<string>? log = null, Func<IGpuFanDevice>? gpuFactory = null,
        string pipeName = FanProtocol.ControlPipeName, string gpuPipeName = FanProtocol.GpuControlPipeName)
    {
        _log = log ?? (_ => { });
        _gpuFactory = gpuFactory ?? (() => new NvmlSensor());
        _pipeName = pipeName;
        _gpuPipeName = gpuPipeName;
        _controller = new FanHardwareController(hardware, _log);
        _processExitHandler = (_, _) => SafeExitRestore("process-exit");
        _unhandledHandler = (_, _) => SafeExitRestore("unhandled-exception");
        try { AppDomain.CurrentDomain.ProcessExit += _processExitHandler; } catch { }
        try { AppDomain.CurrentDomain.UnhandledException += _unhandledHandler; } catch { }
    }

    /// <summary>Запустить сервер команд и сторожа. Повторный вызов безопасен.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        _log("FAN: запуск хоста вентиляторов, канал команд " + _pipeName);
        // Старт помощника — только обнаружение. Ни одна запись в канал не выполняется,
        // пока пользователь явно не применит режим; восстанавливаем только собственные записи.
        _serverTask = Task.Run(ServerLoopAsync);
        _gpuServerTask = Task.Run(GpuServerLoopAsync);
        _watchdogThread = new Thread(WatchdogLoop) { IsBackground = true, Name = "PulseEye-FanWatchdog" };
        _watchdogThread.Start();
        _gpuWatchdogThread = new Thread(GpuWatchdogLoop) { IsBackground = true, Name = "PulseEye-GpuFanWatchdog" };
        _gpuWatchdogThread.Start();
    }

    /// <summary>Передать сторожу свежие температуры CPU/платы из цикла телеметрии.</summary>
    public void OnTemperatures(double? cpuC, double? boardC)
    {
        try { _controller.ReportTemperatures(cpuC, boardC); }
        catch (Exception ex) { _log("FAN report temps: " + ex.Message); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _log("FAN: остановка хоста вентиляторов — возвращаем все каналы в Auto");
        try { _cts.Cancel(); } catch { }
        try
        {
            CancellationTokenSource? cts;
            lock (_clientSync) { cts = _clientCts; }
            cts?.Cancel();
        }
        catch { }
        try
        {
            if (_serverTask != null && !_serverTask.Wait(1500))
                _log("FAN: сервер команд не остановился за 1.5 с");
        }
        catch { }
        try
        {
            if (_gpuServerTask != null && !_gpuServerTask.Wait(1000))
                _log("FAN: сервер GPU-команд не остановился за 1 с");
        }
        catch { }
        try { _watchdogThread?.Join(1000); } catch { }
        try { _gpuWatchdogThread?.Join(1000); } catch { }
        try { _controller.RestoreAll("helper-exit", safety: true); }
        catch (Exception ex) { _log("FAN restore on dispose: " + ex); }
        RestoreGpuFanIfOwned("helper-exit", force: true);
        lock (_gpuSync) { try { _gpu?.Dispose(); } catch { } _gpu = null; }
        try { AppDomain.CurrentDomain.ProcessExit -= _processExitHandler; } catch { }
        try { AppDomain.CurrentDomain.UnhandledException -= _unhandledHandler; } catch { }
        try { _cts.Dispose(); } catch { }
    }

    private void SafeExitRestore(string reason)
    {
        try { _controller.RestoreAll(reason, safety: true); }
        catch { }
        RestoreGpuFanIfOwned(reason, force: true);
    }

    private async Task GpuServerLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            bool slotTaken = false;
            try
            {
                await _gpuClients.WaitAsync(_cts.Token).ConfigureAwait(false);
                slotTaken = true;
                pipe = NamedPipeServerStreamAcl.Create(_gpuPipeName, PipeDirection.InOut, MaxGpuClients,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous,
                    FanProtocol.MaxRequestBytes, FanProtocol.MaxResponseBytes, CreatePipeSecurity());
                await pipe.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
                var clientPipe = pipe;
                pipe = null;
                slotTaken = false;
                // Без токена отмены у самого Task.Run: иначе при остановке место и канал не освободились бы.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (IsOwnClient(clientPipe)) await ServeGpuClientAsync(clientPipe, _cts.Token).ConfigureAwait(false);
                    }
                    catch { }
                    finally
                    {
                        try { clientPipe.Dispose(); } catch { }
                        _gpuClients.Release();
                    }
                });
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { if (_cts.IsCancellationRequested) break; }
            catch (Exception ex)
            {
                if (_cts.IsCancellationRequested) break;
                _log("FAN gpu-server: " + ex.Message);
                try { await Task.Delay(1000, _cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
            finally
            {
                try { pipe?.Dispose(); } catch { }
                if (slotTaken) _gpuClients.Release();
            }
        }
    }

    private async Task ServeGpuClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        var reader = new FanLineReader(pipe, FanProtocol.MaxRequestBytes);
        while (!ct.IsCancellationRequested)
        {
            string? line;
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                idle.CancelAfter(GpuClientIdleLimit);
                try { line = await reader.ReadLineAsync(idle.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                catch (InvalidDataException ex)
                {
                    await TryWriteAsync(pipe, BuildGpuResponse("", false, Rejected(ex.Message)), ct).ConfigureAwait(false);
                    return;
                }
            }
            if (line == null) return;

            if (!FanCommandParser.TryParse(line, out var request, out var parseError) || request == null)
            {
                await TryWriteAsync(pipe, BuildGpuResponse("", false, Rejected(parseError)), ct).ConfigureAwait(false);
                continue;
            }

            Volatile.Write(ref _gpuLastActivityUtcTicks, DateTime.UtcNow.Ticks);
            FanCommandResponse response;
            try
            {
                response = HandleGpuCommand(request);
            }
            catch (Exception ex)
            {
                _log("FAN GPU-команда " + request.Cmd + ": " + ex);
                RestoreGpuFanIfOwned("exception");
                response = BuildGpuResponse(request.Cmd, false, new LocText("внутренняя ошибка помощника: {0}", ex.Message));
            }
            await FanPipeIo.WriteLineAsync(pipe, JsonSerializer.Serialize(response, FanProtocol.Json), ct).ConfigureAwait(false);
        }
    }

    private async Task ServerLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = NamedPipeServerStreamAcl.Create(_pipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous,
                    FanProtocol.MaxRequestBytes, FanProtocol.MaxResponseBytes, CreatePipeSecurity());
                await pipe.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
                if (!IsOwnClient(pipe)) continue;

                var clientCts = new CancellationTokenSource();
                lock (_clientSync) { _clientCts = clientCts; }
                _clientConnected = true;
                Volatile.Write(ref _lastActivityUtcTicks, DateTime.UtcNow.Ticks);
                _log("FAN: клиент канала команд подключён");

                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, clientCts.Token))
                {
                    try { await ServeClientAsync(pipe, linked.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                    catch (InvalidDataException ex) { _log("FAN протокол: " + ex.Message); }
                    catch (IOException ex) { _log("FAN канал: " + ex.Message); }
                    catch (Exception ex)
                    {
                        _log("FAN ошибка обслуживания клиента: " + ex);
                        try { _controller.RestoreAll("exception", safety: true); } catch { }
                    }
                }
                _clientConnected = false;
                try { _controller.RestoreAll("client-disconnected", safety: true); }
                catch (Exception ex) { _log("FAN restore on disconnect: " + ex); }
                _log("FAN: клиент канала команд отключён — все каналы в Auto");
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { if (_cts.IsCancellationRequested) break; }
            catch (Exception ex)
            {
                if (_cts.IsCancellationRequested) break;
                _log("FAN server: " + ex.Message);
                try { await Task.Delay(200, _cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
            finally
            {
                _clientConnected = false;
                lock (_clientSync) { _clientCts = null; }
                try { pipe?.Dispose(); } catch { }
            }
        }
    }

    private async Task ServeClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        var reader = new FanLineReader(pipe, FanProtocol.MaxRequestBytes);
        while (!ct.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            }
            catch (InvalidDataException ex)
            {
                // Слишком длинная/битая строка: отвечаем ошибкой и закрываем соединение.
                _log("FAN протокол: " + ex.Message);
                await TryWriteAsync(pipe, BuildResponse("", false, Rejected(ex.Message)), ct).ConfigureAwait(false);
                return;
            }
            if (line == null) return;

            if (!FanCommandParser.TryParse(line, out var request, out var parseError) || request == null)
            {
                // Некорректная команда: отвечаем ошибкой, соединение не рвём, активность не засчитываем.
                await TryWriteAsync(pipe, BuildResponse("", false, Rejected(parseError)), ct).ConfigureAwait(false);
                continue;
            }

            Volatile.Write(ref _lastActivityUtcTicks, DateTime.UtcNow.Ticks);
            FanCommandResponse response;
            try
            {
                response = HandleCommand(request);
            }
            catch (Exception ex)
            {
                _log("FAN команда " + request.Cmd + ": " + ex);
                try { _controller.RestoreAll("exception", safety: true); } catch { }
                response = BuildResponse(request.Cmd, false, new LocText("внутренняя ошибка помощника: {0}", ex.Message));
            }
            await FanPipeIo.WriteLineAsync(pipe, JsonSerializer.Serialize(response, FanProtocol.Json), ct).ConfigureAwait(false);
        }
    }

    private static LocText Rejected(string detail) => new("помощник отклонил команду: {0}", detail);

    private FanCommandResponse HandleCommand(FanCommandRequest request)
    {
        switch (request.Cmd)
        {
            case "hello":
                _controller.Refresh();
                return BuildResponse("hello", true, LocText.Empty);
            case "status":
            case "heartbeat":
            case "ping":
                return BuildResponse(request.Cmd, true, LocText.Empty);
            case "apply":
            {
                var res = _controller.ApplyTargets(request.Targets);
                return BuildResponse("apply", res.Ok, res.Error);
            }
            case "set_auto":
            {
                var res = _controller.SetAuto(string.IsNullOrEmpty(request.Channel) ? "*" : request.Channel);
                return BuildResponse("set_auto", res.Ok, res.Error);
            }
            case "release":
            {
                var res = _controller.SetAuto("*");
                return BuildResponse("release", res.Ok, res.Error);
            }
            default:
                return BuildResponse(request.Cmd, false, Rejected("GPU commands go to " + _gpuPipeName));
        }
    }

    /// <summary>Команды канала GPU. Не трогают LHM: чтение датчиков держит его замок сотни миллисекунд.</summary>
    private FanCommandResponse HandleGpuCommand(FanCommandRequest request)
    {
        switch (request.Cmd)
        {
            case "gpu_power_limit":
            {
                FanCommandResult res;
                lock (_gpuSync)
                {
                    var gpu = _gpu ??= _gpuFactory();
                    res = request.Watts is > 0 ? gpu.SetPowerLimitWatts(request.Watts.Value) : gpu.ResetPowerLimitDefault();
                }
                return BuildGpuResponse(request.Cmd, res.Ok, res.Message);
            }
            case "gpu_fan" when request.Percent.HasValue:
            {
                if (_overheat) return BuildGpuResponse(request.Cmd, false, OverheatLocked);
                FanCommandResult res;
                lock (_gpuSync)
                {
                    var gpu = _gpu ??= _gpuFactory();
                    // Отмечаем владение до записи: если NVML изменил только часть вентиляторов, вернуть нужно и их.
                    bool wasOwned = _gpuFanOwned;
                    _gpuFanOwned = true;
                    res = gpu.SetFanManual((int)Math.Round(request.Percent.Value));
                    if (res.Ok)
                    {
                        _gpuFanPercent = res.AppliedPercent;
                        _gpuRestorePending = false;
                        _gpuSafetyReason = "";
                    }
                    else if (!wasOwned)
                    {
                        // Без прав NVML не меняет ничего — возвращать нечего, и повторять попытки незачем.
                        if (res.ErrorCode == NvmlSensor.NoPermission) _gpuFanOwned = false;
                        else RestoreGpuFanLocked(FanSafety.ApplyError, safety: false, force: true);
                    }
                }
                return BuildGpuResponse(request.Cmd, res.Ok, res.Message);
            }
            case "gpu_fan":
            {
                FanCommandResult res;
                lock (_gpuSync)
                {
                    var gpu = _gpu ??= _gpuFactory();
                    res = gpu.SetFanAuto();
                    _gpuRestorePending = _gpuFanOwned && !res.Ok;
                    if (res.Ok) _gpuFanOwned = false;
                }
                return BuildGpuResponse(request.Cmd, res.Ok, res.Message);
            }
            case "release":
                RestoreGpuFanIfOwned("release", safety: false, force: true);
                return BuildGpuResponse(request.Cmd, true, LocText.Empty);
            case "heartbeat":
            case "ping":
            case "status":
                return BuildGpuResponse(request.Cmd, true, LocText.Empty);
            default:
                return BuildGpuResponse(request.Cmd, false, Rejected("only GPU commands are accepted here"));
        }
    }

    private void RestoreGpuFanIfOwned(string reason, bool safety = true, bool force = false)
    {
        lock (_gpuSync) RestoreGpuFanLocked(reason, safety, force);
    }

    /// <summary>Вернуть кулер NVIDIA прошивке, если его менял помощник. Неудача не забывается: сторож повторит через секунду.</summary>
    private void RestoreGpuFanLocked(string reason, bool safety, bool force)
    {
        if (!_gpuFanOwned || _gpu == null) return;
        if (!force && DateTime.UtcNow < _gpuNextRestoreUtc) return;
        FanCommandResult res;
        try { res = _gpu.SetFanAuto(); }
        catch (Exception ex) { res = new FanCommandResult(false, ex.Message, null); }
        _gpuFanOwned = !res.Ok;
        _gpuRestorePending = !res.Ok;
        _gpuNextRestoreUtc = res.Ok ? DateTime.MinValue : DateTime.UtcNow.AddSeconds(1);
        if (safety && _gpuSafetyReason.Length == 0) _gpuSafetyReason = reason;
        _log("FAN NVML auto-restore (" + reason + "): " + (res.Ok ? "ok" : res.Message.Key));
    }

    private FanCommandResponse BuildGpuResponse(string cmd, bool ok, LocText message)
    {
        string safety;
        bool owned;
        int? percent;
        lock (_gpuSync)
        {
            safety = _gpuSafetyReason;
            _gpuSafetyReason = "";
            owned = _gpuFanOwned && !_gpuRestorePending;
            percent = owned ? _gpuFanPercent : null;
        }
        return new FanCommandResponse
        {
            Ok = ok,
            Cmd = cmd ?? "",
            Error = ok ? LocText.Empty : message,
            Protocol = FanProtocol.Version,
            Overheat = _overheat,
            SafetyResetReason = safety,
            GpuFanOwned = owned,
            GpuFanPercent = percent,
            OverheatLimitC = FanProtocol.OverheatLimitC,
            HeartbeatTimeoutMs = FanProtocol.HeartbeatTimeoutMs,
        };
    }

    private FanCommandResponse BuildResponse(string cmd, bool ok, LocText error)
    {
        var thermals = _controller.GetThermals();
        return new FanCommandResponse
        {
            Ok = ok,
            Cmd = cmd ?? "",
            Error = error,
            Protocol = FanProtocol.Version,
            Overheat = _controller.OverheatLatched,
            SafetyResetReason = _controller.TakeSafetyReason(),
            CpuTempC = thermals.CpuC,
            GpuTempC = thermals.GpuC,
            MaxTempC = thermals.MaxC,
            OverheatLimitC = _controller.OverheatLimitC,
            HeartbeatTimeoutMs = FanProtocol.HeartbeatTimeoutMs,
            Devices = _controller.GetDevices(),
        };
    }

    private async Task TryWriteAsync(Stream pipe, FanCommandResponse response, CancellationToken ct)
    {
        try
        {
            await FanPipeIo.WriteLineAsync(pipe, JsonSerializer.Serialize(response, FanProtocol.Json), ct).ConfigureAwait(false);
        }
        catch { }
    }

    private void WatchdogLoop()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                bool overheat = _controller.UpdateOverheat();
                _overheat = overheat;
                if (overheat)
                {
                    if (_controller.HasSoftwareChannels())
                    {
                        _controller.RestoreAll("overheat", safety: true);
                        _log("FAN: перегрев — все каналы возвращены в Auto");
                    }
                }
                if (_controller.IsRestorePending) _controller.RetryPendingRestore();

                if (_clientConnected)
                {
                    long last = Volatile.Read(ref _lastActivityUtcTicks);
                    bool stale = (DateTime.UtcNow.Ticks - last) / TimeSpan.TicksPerMillisecond > FanProtocol.HeartbeatTimeoutMs;
                    if (stale)
                    {
                        if (_controller.HasSoftwareChannels())
                        {
                            _controller.RestoreAll("heartbeat-timeout", safety: true);
                            _log("FAN: нет обновлений от main — все каналы в Auto, соединение сбрасывается");
                        }
                        CancellationTokenSource? cts;
                        lock (_clientSync) { cts = _clientCts; }
                        try { cts?.Cancel(); } catch { }
                    }
                }
                else if (_controller.HasSoftwareChannels())
                {
                    _controller.RestoreAll("no-client", safety: true);
                    _log("FAN: нет клиента управления при активном software-режиме — все каналы в Auto");
                }
            }
            catch (Exception ex)
            {
                _log("FAN watchdog: " + ex);
                try { _controller.RestoreAll("watchdog-exception", safety: true); } catch { }
            }
            try { Thread.Sleep(FanProtocol.WatchdogTickMs); } catch { }
        }
    }

    /// <summary>
    /// Сторож кулера NVIDIA на отдельном потоке: он не ждёт замок датчиков материнской платы,
    /// который чтение LHM держит до нескольких секунд, и потому срабатывает вовремя.
    /// </summary>
    private void GpuWatchdogLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                bool owned, pending;
                lock (_gpuSync) { owned = _gpuFanOwned; pending = _gpuRestorePending; }
                if (owned)
                {
                    long last = Volatile.Read(ref _gpuLastActivityUtcTicks);
                    if (_overheat) RestoreGpuFanIfOwned(FanSafety.Overheat);
                    else if ((DateTime.UtcNow.Ticks - last) / TimeSpan.TicksPerMillisecond > FanProtocol.HeartbeatTimeoutMs)
                        RestoreGpuFanIfOwned(FanSafety.HeartbeatTimeout);
                    else if (pending)
                        RestoreGpuFanIfOwned("retry", safety: false);
                }
            }
            catch (Exception ex) { _log("FAN gpu-watchdog: " + ex); }
            try { Thread.Sleep(FanProtocol.WatchdogTickMs); } catch { }
        }
    }

    /// <summary>
    /// Команды принимаются только от самого PulseEye: клиент канала должен быть запущен из того же exe, что и помощник.
    /// </summary>
    private bool IsOwnClient(NamedPipeServerStream pipe)
    {
        string client = PipeClient.GetImagePath(pipe);
        try
        {
            if (client.Length > 0 && Environment.ProcessPath is { Length: > 0 } own
                && string.Equals(Path.GetFullPath(client), Path.GetFullPath(own), StringComparison.OrdinalIgnoreCase)) return true;
        }
        catch { }
        // Не чаще раза в минуту: иначе посторонняя программа раздула бы журнал.
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _foreignLoggedAt);
        if ((last == 0 || now - last > 60_000) && Interlocked.CompareExchange(ref _foreignLoggedAt, now, last) == last)
            _log("FAN: отклонён посторонний клиент канала: " + (client.Length > 0 ? client : "?"));
        return false;
    }

    /// <summary>
    /// DACL канала команд: только SYSTEM, Administrators и текущий пользователь (владелец процесса помощника);
    /// удалённый доступ (NETWORK) запрещён. Другие интерактивные пользователи доступа не получают.
    /// </summary>
    private static PipeSecurity CreatePipeSecurity()
    {
        var security = new PipeSecurity();
        security.SetSecurityDescriptorSddlForm("D:P(A;;GA;;;SY)(A;;GA;;;BA)", AccessControlSections.Access);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeRights(), AccessControlType.Deny));
        try
        {
            var user = WindowsIdentity.GetCurrent().User;
            if (user != null)
                security.AddAccessRule(new PipeAccessRule(user, PipeRights(), AccessControlType.Allow));
        }
        catch { }
        return security;
    }

    // Обычному процессу достаточно читать и писать; создавать экземпляры канала вправе только сам помощник.
    // Без повышения (отладка, тесты) помощник работает от имени того же пользователя, и права нужны полные.
    private static PipeAccessRights PipeRights() => TrustedPath.IsElevated
        ? PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize
        : PipeAccessRights.FullControl;
}

/// <summary>Кто подключился к именованному каналу.</summary>
internal static class PipeClient
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref uint size);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>Полный путь exe подключившегося процесса или пустая строка.</summary>
    public static string GetImagePath(NamedPipeServerStream pipe)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid)) return "";
        IntPtr process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process == IntPtr.Zero) return "";
        try
        {
            var name = new StringBuilder(1024);
            uint size = (uint)name.Capacity;
            return QueryFullProcessImageName(process, 0, name, ref size) ? name.ToString() : "";
        }
        finally { CloseHandle(process); }
    }
}
