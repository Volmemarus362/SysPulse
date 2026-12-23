using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace SysPulse.Services.Fans;

/// <summary>
/// Хост канала команд управления вентиляторами внутри повышенного помощника.
/// Отдельный именованный канал (не затрагивает односторонний канал телеметрии), DACL:
/// SYSTEM + Administrators + текущий пользователь, NETWORK запрещён; строгие JSON-команды;
/// сторожевой таймер: нет валидных команд дольше HeartbeatTimeoutMs, потеря клиента,
/// перегрев, исключение или выход процесса — все каналы немедленно в Auto (SetDefault).
/// </summary>
internal sealed class FanHelperHost : IDisposable
{
    private readonly FanHardwareController _controller;
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _clientSync = new();
    private Task? _serverTask;
    private Thread? _watchdogThread;
    private CancellationTokenSource? _clientCts;
    private volatile bool _clientConnected;
    private long _lastActivityUtcTicks;
    private int _started;
    private int _disposed;
    private readonly EventHandler _processExitHandler;
    private readonly UnhandledExceptionEventHandler _unhandledHandler;

    public FanHelperHost(IFanHardware hardware, Action<string>? log = null)
    {
        _log = log ?? (_ => { });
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
        _log("FAN: запуск хоста вентиляторов, канал команд " + FanProtocol.ControlPipeName);
        // Старт помощника — только обнаружение. Ни одна запись в канал не выполняется,
        // пока пользователь явно не применит режим; восстанавливаем только собственные записи.
        _serverTask = Task.Run(ServerLoopAsync);
        _watchdogThread = new Thread(WatchdogLoop) { IsBackground = true, Name = "SysPulse-FanWatchdog" };
        _watchdogThread.Start();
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
        try { _watchdogThread?.Join(1000); } catch { }
        try { _controller.RestoreAll("helper-exit", safety: true); }
        catch (Exception ex) { _log("FAN restore on dispose: " + ex); }
        try { AppDomain.CurrentDomain.ProcessExit -= _processExitHandler; } catch { }
        try { AppDomain.CurrentDomain.UnhandledException -= _unhandledHandler; } catch { }
        try { _cts.Dispose(); } catch { }
    }

    private void SafeExitRestore(string reason)
    {
        try { _controller.RestoreAll(reason, safety: true); }
        catch { }
    }

    private async Task ServerLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = NamedPipeServerStreamAcl.Create(FanProtocol.ControlPipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous,
                    FanProtocol.MaxRequestBytes, FanProtocol.MaxResponseBytes, CreatePipeSecurity());
                await pipe.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);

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
                await TryWriteAsync(pipe, BuildResponse("", false, ex.Message), ct).ConfigureAwait(false);
                return;
            }
            if (line == null) return;

            if (!FanCommandParser.TryParse(line, out var request, out var parseError) || request == null)
            {
                // Некорректная команда: отвечаем ошибкой, соединение не рвём, активность не засчитываем.
                await TryWriteAsync(pipe, BuildResponse("", false, parseError), ct).ConfigureAwait(false);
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
                response = BuildResponse(request.Cmd, false, "внутренняя ошибка: " + ex.Message);
            }
            await FanPipeIo.WriteLineAsync(pipe, JsonSerializer.Serialize(response, FanProtocol.Json), ct).ConfigureAwait(false);
        }
    }

    private FanCommandResponse HandleCommand(FanCommandRequest request)
    {
        switch (request.Cmd)
        {
            case "hello":
                _controller.Refresh();
                return BuildResponse("hello", true, "");
            case "status":
            case "heartbeat":
            case "ping":
                return BuildResponse(request.Cmd, true, "");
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
                return BuildResponse(request.Cmd, false, "неизвестная команда");
        }
    }

    private FanCommandResponse BuildResponse(string cmd, bool ok, string? error)
    {
        var thermals = _controller.GetThermals();
        return new FanCommandResponse
        {
            Ok = ok,
            Cmd = cmd ?? "",
            Error = error ?? "",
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
                if (overheat && _controller.HasSoftwareChannels())
                {
                    _controller.RestoreAll("overheat", safety: true);
                    _log("FAN: перегрев — все каналы возвращены в Auto");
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

    private static PipeAccessRights PipeRights() => PipeAccessRights.FullControl;
}
