using System.Diagnostics;

namespace SysPulse.Services;

/// <summary>
/// Attack Shark X11/X6 (VID 1D57): 2.4 ГГц-донгл сообщает заряд сам, без запроса,
/// пятибайтовым interrupt-IN отчётом 03 55 40|41 <состояние> <процент>.
/// Протокол восстановлен сообществом OpenSharkX11 / ATKsoft; устройство только читается.
/// </summary>
internal static class AttackSharkProtocol
{
    public const ushort VendorId = 0x1D57;
    public const ushort WirelessPid = 0xFA60;
    public const ushort WiredPid = 0xFA55;
    public const string Transport = "Attack Shark HID";

    public static bool IsDevice(ushort vendorId, ushort productId) =>
        vendorId == VendorId && productId is WirelessPid or WiredPid;

    public static string FriendlyName(ushort productId) => productId == WirelessPid
        ? "Attack Shark X11 / X6 (2.4 GHz)"
        : "Attack Shark X11 (USB)";

    /// <summary>
    /// Разбирает событие заряда. Состояния: 1 — работа от батареи, 2 — заряжено, 3 — идёт зарядка.
    /// Неизвестные/обрезанные отчёты игнорируются и не превращаются в ложные проценты.
    /// </summary>
    public static bool TryParseBattery(ReadOnlySpan<byte> report, out int percent, out bool? charging)
    {
        percent = 0;
        charging = null;
        if (report.Length < 5 || report[0] != 0x03 || report[1] != 0x55 || report[2] is not (0x40 or 0x41)) return false;
        int value = report[4];
        if (value > 100) return false;
        bool? charge = report[3] switch { 0x01 => false, 0x02 => true, 0x03 => true, _ => null };
        if (charge == null) return false;
        percent = value;
        charging = charge;
        return true;
    }
}

/// <summary>
/// Лёгкий фоновый слушатель одного HID-интерфейса. Держит один overlapped handle и блокируется
/// на чтении, поэтому не тратит CPU; событие может прийти в любой момент между опросами службы.
/// Последнее достоверное значение сохраняется, пока интерфейс присутствует (мышь могла уснуть).
/// </summary>
internal sealed class AttackSharkBatteryWatcher : IDisposable
{
    private readonly string _path;
    private readonly int _reportLength;
    private readonly object _sync = new();
    private CancellationTokenSource? _cts;
    private Task? _task;
    private int _percent = -1;
    private bool? _charging;
    private long _reports;
    private bool _disposed;

    public AttackSharkBatteryWatcher(string path, int reportLength)
    {
        _path = path;
        _reportLength = Math.Max(5, reportLength);
    }

    public bool TryGet(out int percent, out bool? charging, out long reports)
    {
        lock (_sync) { percent = _percent; charging = _charging; reports = _reports; return percent is >= 0 and <= 100; }
    }

    public void EnsureStarted()
    {
        lock (_sync)
        {
            if (_disposed || (_task != null && !_task.IsCompleted)) return;
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _task = Task.Factory.StartNew(() => Run(token), token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
    }

    private async Task Run(CancellationToken token)
    {
        byte[] buffer = new byte[_reportLength];
        while (!token.IsCancellationRequested)
        {
            IntPtr handle = IntPtr.Zero;
            try
            {
                if (!WirelessBatteryService.HidNative.OpenOverlapped(_path, out handle))
                {
                    await Task.Delay(1500, token).ConfigureAwait(false);
                    continue;
                }
                while (!token.IsCancellationRequested)
                {
                    long started = Stopwatch.GetTimestamp();
                    bool read = WirelessBatteryService.HidNative.ReadWithTimeout(handle, buffer, 500, out int got);
                    if (read && got >= 5 && AttackSharkProtocol.TryParseBattery(buffer.AsSpan(0, got), out int percent, out bool? charging))
                    {
                        lock (_sync) { _percent = percent; _charging = charging; _reports++; }
                    }
                    else if (Stopwatch.GetElapsedTime(started).TotalMilliseconds < 80)
                    {
                        // Отключённый/спящий интерфейс завершает чтение сразу — не крутимся вхолостую.
                        await Task.Delay(180, token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception) { try { await Task.Delay(1200, token).ConfigureAwait(false); } catch (OperationCanceledException) { } }
            finally
            {
                if (handle != IntPtr.Zero) WirelessBatteryService.HidNative.Close(handle);
            }
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_sync) { if (_disposed) return; _disposed = true; cts = _cts; _cts = null; }
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        cts?.Dispose();
    }
}
