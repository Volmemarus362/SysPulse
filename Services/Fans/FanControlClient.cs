using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SysPulse.Services.Fans;

/// <summary>
/// Низкоуровневый клиент канала команд управления вентиляторами (основной процесс, medium).
/// Протокол: один запрос — одна JSON-строка, один ответ — одна JSON-строка.
/// При обрыве/таймауте соединение сбрасывается (следующий вызов должен переподключиться).
/// </summary>
public sealed class FanControlClient : IDisposable
{
    private readonly SemaphoreSlim _io = new(1, 1);
    private readonly string _pipeName;
    private NamedPipeClientStream? _pipe;
    private FanLineReader? _reader;
    private volatile bool _connected;
    private int _disposed;

    public FanControlClient(string pipeName = FanProtocol.ControlPipeName)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? FanProtocol.ControlPipeName : pipeName;
    }

    public bool IsConnected => _connected && _pipe != null;

    /// <summary>Подключиться к каналу команд (создаётся повышенным помощником).</summary>
    public async Task ConnectAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        int timeoutMs = (int)Math.Clamp(timeout.TotalMilliseconds, 1, 60_000);
        await _io.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            DisconnectCore();
            var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(timeoutMs, ct).ConfigureAwait(false);
            }
            catch
            {
                try { pipe.Dispose(); } catch { }
                throw;
            }
            _pipe = pipe;
            _reader = new FanLineReader(pipe, FanProtocol.MaxResponseBytes);
            _connected = true;
        }
        finally
        {
            _io.Release();
        }
    }

    /// <summary>Отправить одну команду и получить ответ. Ошибка канала/таймаут → исключение + Disconnect().</summary>
    public async Task<FanCommandResponse> SendAsync(FanCommandRequest request, TimeSpan timeout, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (request == null) throw new ArgumentNullException(nameof(request));
        string payload = JsonSerializer.Serialize(request, FanProtocol.Json);
        if (Encoding.UTF8.GetByteCount(payload) > FanProtocol.MaxRequestBytes)
            throw new LocException("Команда превышает допустимый размер.");

        await _io.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var pipe = _pipe;
            var reader = _reader;
            if (pipe == null || reader == null || !_connected)
                throw new LocException("Канал управления вентиляторами не подключён");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout <= TimeSpan.Zero ? TimeSpan.FromSeconds(3) : timeout);
            try
            {
                await FanPipeIo.WriteLineAsync(pipe, payload, timeoutCts.Token).ConfigureAwait(false);
                string? line = await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false);
                if (line == null)
                {
                    DisconnectCore();
                    throw new LocException("Помощник закрыл канал управления вентиляторами.");
                }
                var response = JsonSerializer.Deserialize<FanCommandResponse>(line, FanProtocol.Json);
                if (response == null)
                {
                    DisconnectCore();
                    throw new LocException("Пустой ответ помощника в канале управления вентиляторами.");
                }
                return response;
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                DisconnectCore();
                throw new LocException("Помощник не ответил на команду вентиляторов вовремя.", ex);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException or JsonException or NotSupportedException)
            {
                DisconnectCore();
                if (ex is IOException) throw;
                throw new LocException(new LocText("Ошибка канала управления вентиляторами: {0}", ex.Message), ex);
            }
        }
        finally
        {
            _io.Release();
        }
    }

    /// <summary>Разорвать соединение (следующий Send потребует ConnectAsync).</summary>
    public void Disconnect() => DisconnectCore();

    private void DisconnectCore()
    {
        _connected = false;
        var pipe = Interlocked.Exchange(ref _pipe, null);
        _reader = null;
        try { pipe?.Dispose(); } catch { }
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(FanControlClient));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        DisconnectCore();
        try { _io.Dispose(); } catch { }
    }
}
