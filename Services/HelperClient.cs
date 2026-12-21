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
    private long _lastReceivedTicks;
    private volatile bool _connected;
    private volatile bool _busy;
    private volatile bool _disposed;
    private string _error = "";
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
        get { lock (_gate) return _error.Length > 0; }
    }

    public string StatusText
    {
        get
        {
            lock (_gate)
            {
                if (_busy) return "Запуск помощника…";
                if (IsConnected) return "Помощник активен: температуры ЦП, платы и FPS";
                if (_error.Length > 0) return _error;
                return "Помощник выключен";
            }
        }
    }

    public SensorPayload? Payload => IsConnected ? _payload : null;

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
            _error = "";
            _busy = true;
            _payload = null;
            _connected = false;
            id = ++_sessionId;
            cts = new CancellationTokenSource();
            _cts = cts;
        }
        Notify();

        Process? proc;
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) throw new InvalidOperationException("Не удалось определить путь к SysPulse.exe");
            // SYSPULSE_HELPER_NOELEVATE=1 — только для отладки: запускает помощника без UAC,
            // чтобы проверить канал и библиотеку датчиков в среде без прав администратора.
            bool noElevate = Environment.GetEnvironmentVariable("SYSPULSE_HELPER_NOELEVATE") == "1";
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = HelperProtocol.HelperArgument,
                UseShellExecute = !noElevate,
                Verb = noElevate ? null : "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = AppContext.BaseDirectory,
            };
            if (noElevate)
            {
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
            }
            proc = Process.Start(psi);
            if (proc == null) throw new InvalidOperationException("Процесс помощника не был создан");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            EndSession(id, "Запуск отменён: для датчиков нужны права администратора");
            return Task.CompletedTask;
        }
        catch (Exception ex)
        {
            EndSession(id, "Не удалось запустить помощника: " + ex.Message);
            return Task.CompletedTask;
        }

        bool stillCurrent;
        lock (_gate)
        {
            stillCurrent = id == _sessionId && !_disposed;
            if (stillCurrent) _process = proc;
        }
        if (!stillCurrent)
        {
            try { if (!proc.HasExited) proc.Kill(); } catch { }
            try { proc.Dispose(); } catch { }
            return Task.CompletedTask;
        }
        _ = Task.Run(() => RunAsync(id, proc, cts.Token));
        return Task.CompletedTask;
    }

    private async Task RunAsync(int id, Process proc, CancellationToken token)
    {
        var deadline = DateTime.UtcNow.AddSeconds(50);
        try
        {
            NamedPipeClientStream pipe;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                pipe = new NamedPipeClientStream(".", HelperProtocol.PipeName, PipeDirection.In, PipeOptions.Asynchronous);
                try
                {
                    await pipe.ConnectAsync(350, token).ConfigureAwait(false);
                    break;
                }
                catch (TimeoutException)
                {
                    pipe.Dispose();
                }
                catch (IOException)
                {
                    pipe.Dispose();
                }
                catch (UnauthorizedAccessException)
                {
                    pipe.Dispose();
                    throw new UnauthorizedAccessException("Windows не разрешила подключение к повышенному помощнику. Запустите SysPulse и подтвердите UAC под той же учётной записью.");
                }

                // У повышенного процесса чтение HasExited может быть недоступно из
                // обычного процесса: это не должно обрывать ожидание канала.
                if (SafeHasExited(proc))
                {
                    throw new IOException("Помощник завершился до подключения (код " + SafeExitCode(proc) + "). Подробности: %LOCALAPPDATA%\\SysPulse\\helper.log");
                }
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException("Помощник не подключился за 50 секунд");
                }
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
                _error = "";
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
                    _payload = payload;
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
            EndSession(id, ex.Message);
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

    private void EndSession(int id, string? error, bool clearError = false)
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
            if (error != null) _error = error;
            else if (clearError) _error = "";
            try { _cts?.Cancel(); } catch { }
            try { _pipe?.Dispose(); } catch { }
            _pipe = null;
            try { if (_process is { HasExited: false }) _process.Kill(); } catch { }
            try { _process?.Dispose(); } catch { }
            _process = null;
            try { _cts?.Dispose(); } catch { }
            _cts = null;
            notify = wasActive || error != null || clearError;
        }
        if (notify) Notify();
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
