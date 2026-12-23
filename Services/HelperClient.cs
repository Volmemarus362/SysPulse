using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace SysPulse.Services;

/// <summary>
/// Сторона основного приложения: запускает elevated-помощника (UAC), читает его показания
/// из именованного канала и предоставляет последние данные датчиков.
/// </summary>
public sealed class HelperClient : IDisposable
{
    private readonly object _gate = new();
    private NamedPipeClientStream? _pipe;
    private Process? _process;
    private CancellationTokenSource? _cts;
    private volatile SensorPayload? _payload;
    private readonly PayloadQueue _pending = new();
    private long _lastReceivedTicks;
    private volatile bool _connected;
    private volatile bool _busy;
    private volatile bool _disposed;
    private LocText _error;
    private int _sessionId;

    /// <summary>Состояние подключения/ошибка изменились (может приходить из фонового потока).</summary>
    public event Action? StateChanged;

    public bool IsBusy => _busy;

    public bool IsConnected
    {
        get
        {
            if (!_connected) return false;
            long last = Volatile.Read(ref _lastReceivedTicks);
            return (DateTime.UtcNow.Ticks - last) < TimeSpan.TicksPerSecond * 4;
        }
    }

    public bool IsActive => IsBusy || IsConnected;

    public bool HasError
    {
        get { lock (_gate) return !_error.IsEmpty; }
    }

    public LocText StatusText
    {
        get
        {
            lock (_gate)
            {
                if (_busy) return "Запуск помощника…";
                if (IsConnected) return "Помощник активен: температуры ЦП, платы и FPS";
                if (!_error.IsEmpty) return _error;
                return "Помощник выключен";
            }
        }
    }

    public SensorPayload? Payload => IsConnected ? _payload : null;

    /// <summary>
    /// Показания, пришедшие с прошлого вызова, одним пакетом: при редком опросе кадры и фризы не теряются.
    /// null — новых нет. Если за это время сменилась игра, вторая часть придёт со следующим вызовом.
    /// </summary>
    internal SensorPayload? TakePending() => _pending.Take();

    public Task ToggleAsync()
    {
        if (IsActive) return StopAsync();
        return StartAsync();
    }

    public Task StartAsync()
    {
        int id;
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_disposed || _busy || _connected || _process != null) return Task.CompletedTask;
            _error = LocText.Empty;
            _busy = true;
            _payload = null;
            _pending.Clear();
            _connected = false;
            id = ++_sessionId;
            cts = new CancellationTokenSource();
            _cts = cts;
        }
        Notify();
        // Планировщик и окно UAC отвечают секундами, поэтому запуск целиком идёт в фоне.
        _ = Task.Run(() => RunAsync(id, cts.Token));
        return Task.CompletedTask;
    }

    /// <summary>SYSPULSE_HELPER_NOELEVATE=1 — только для отладки: помощник без UAC, чтобы проверить канал без прав администратора.</summary>
    private static bool NoElevate => Environment.GetEnvironmentVariable("SYSPULSE_HELPER_NOELEVATE") == "1";

    private static Process StartProcess()
    {
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) throw new LocException("Не удалось определить путь к SysPulse.exe.");
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = HelperProtocol.HelperArgument,
            UseShellExecute = !NoElevate,
            Verb = NoElevate ? null : "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = AppContext.BaseDirectory,
            CreateNoWindow = NoElevate,
        };
        try { return Process.Start(psi) ?? throw new LocException("Процесс помощника не был создан"); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new LocException("Запуск отменён: для датчиков нужны права администратора", ex);
        }
        catch (Exception ex) when (ex is not LocException)
        {
            throw new LocException(new LocText("Не удалось запустить помощника: {0}", ex.Message), ex);
        }
    }

    /// <summary>
    /// Ждёт канал помощника. null — за отведённое время канал не появился.
    /// <paramref name="repeat"/> вызывается раз в несколько секунд: Планировщик молча пропускает запуск,
    /// пока прежний экземпляр помощника ещё завершается.
    /// </summary>
    private static async Task<NamedPipeClientStream?> WaitForPipeAsync(Process? proc, TimeSpan timeout, Action? repeat, CancellationToken token)
    {
        var deadline = DateTime.UtcNow + timeout;
        var nextRepeat = DateTime.UtcNow + SilentRepeat;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var pipe = new NamedPipeClientStream(".", HelperProtocol.PipeName, PipeDirection.In, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(350, token).ConfigureAwait(false);
                return pipe;
            }
            catch (UnauthorizedAccessException ex)
            {
                pipe.Dispose();
                throw new LocException("Windows не разрешила подключение к повышенному помощнику. Запустите SysPulse и подтвердите UAC под той же учётной записью.", ex);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException)
            {
                pipe.Dispose();
            }
            catch
            {
                pipe.Dispose();
                throw;
            }

            // У повышенного процесса чтение HasExited может быть недоступно из
            // обычного процесса: это не должно обрывать ожидание канала.
            if (proc != null && SafeHasExited(proc))
                throw new LocException(new LocText("Помощник завершился до подключения (код {0}). Подробности: {1}", SafeExitCode(proc), SensorsHost.LogLocation));
            if (DateTime.UtcNow > deadline) return null;
            if (repeat != null && DateTime.UtcNow > nextRepeat)
            {
                nextRepeat = DateTime.UtcNow + SilentRepeat;
                repeat();
            }
        }
    }

    private static readonly TimeSpan SilentRepeat = TimeSpan.FromSeconds(4);

    private async Task RunAsync(int id, CancellationToken token)
    {
        try
        {
            NamedPipeClientStream? pipe = null;
            // Сначала тихий запуск через Планировщик (без окна UAC) — только если задача указывает точно
            // на этот SysPulse.exe в папке, которую обычная программа изменить не может.
            if (!NoElevate && ScheduledTaskHelper.VerifyTaskTargetMatches(Environment.ProcessPath) && ScheduledTaskHelper.TryRunSilent())
                pipe = await WaitForPipeAsync(null, TimeSpan.FromSeconds(13), () => ScheduledTaskHelper.TryRunSilent(), token).ConfigureAwait(false);

            if (pipe == null)
            {
                var proc = StartProcess();
                bool current;
                lock (_gate)
                {
                    current = id == _sessionId && !_disposed;
                    if (current) _process = proc;
                }
                if (!current)
                {
                    // Пока пользователь отвечал на запрос UAC, запуск отменили: помощник без клиента завершится сам.
                    proc.Dispose();
                    return;
                }
                pipe = await WaitForPipeAsync(proc, TimeSpan.FromSeconds(50), null, token).ConfigureAwait(false)
                    ?? throw new LocException("Помощник не подключился за 50 секунд");
            }

            lock (_gate)
            {
                if (id != _sessionId || token.IsCancellationRequested)
                {
                    pipe.Dispose();
                    return;
                }
                _pipe = pipe;
                _connected = true;
                _busy = false;
                _error = LocText.Empty;
                Volatile.Write(ref _lastReceivedTicks, DateTime.UtcNow.Ticks);
            }
            Notify();

            using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, 8192, leaveOpen: true);
            while (!token.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                if (line == null) break;
                if (line.Length == 0) continue;
                SensorPayload? payload;
                try { payload = JsonSerializer.Deserialize<SensorPayload>(line); }
                catch (JsonException) { continue; }
                if (payload != null)
                {
                    lock (_gate)
                    {
                        if (id != _sessionId) return;
                        _payload = payload;
                        _pending.Add(payload);
                    }
                    Volatile.Write(ref _lastReceivedTicks, DateTime.UtcNow.Ticks);
                }
            }
            token.ThrowIfCancellationRequested();
            EndSession(id, "Связь с помощником потеряна. Запустите его снова в настройках.");
        }
        catch (OperationCanceledException)
        {
            // Штатная остановка пользователем.
        }
        catch (Exception ex)
        {
            EndSession(id, LocText.From(ex));
        }
    }

    private static string SafeExitCode(Process p)
    {
        try { return p.ExitCode.ToString(); } catch { return "?"; }
    }

    private static bool SafeHasExited(Process p)
    {
        try { return p.HasExited; } catch { return false; }
    }

    public Task StopAsync()
    {
        int id;
        lock (_gate)
        {
            id = ++_sessionId;
            _cts?.Cancel();
        }
        EndSession(id, null, clearError: true);
        return Task.CompletedTask;
    }

    private void EndSession(int id, LocText? error, bool clearError = false)
    {
        bool notify = false;
        lock (_gate)
        {
            if (id != _sessionId) return;
            _sessionId++;
            bool wasActive = _busy || _connected || _process != null;
            _busy = false;
            _connected = false;
            _payload = null;
            _pending.Clear();
            if (error is LocText problem) _error = problem;
            else if (clearError) _error = LocText.Empty;
            try { _cts?.Cancel(); } catch { }
            try { _pipe?.Dispose(); } catch { }
            _pipe = null;
            if (_process != null) _ = RetireAsync(_process);
            _process = null;
            try { _cts?.Dispose(); } catch { }
            _cts = null;
            notify = wasActive || error != null || clearError;
        }
        if (notify) Notify();
    }

    /// <summary>
    /// Помощник сам замечает закрытый канал и перед выходом возвращает вентиляторы прошивке. Убивать его сразу нельзя:
    /// каналы материнской платы остались бы на последнем ручном проценте. Принудительно — только если он завис.
    /// </summary>
    private static async Task RetireAsync(Process process)
    {
        try
        {
            using (process)
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                try { await process.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { process.Kill(); }
            }
        }
        catch { /* у повышенного процесса ожидание и завершение могут быть запрещены — он выйдет сам */ }
    }

    private void Notify()
    {
        try { StateChanged?.Invoke(); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { StopAsync(); } catch { }
    }
}
