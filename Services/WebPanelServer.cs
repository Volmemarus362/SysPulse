using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SysPulse.Services;

/// <summary>
/// Встроенный локальный HTTP + WebSocket (RFC 6455) сервер для:
///  * Web SensorPanel (телефон, планшет, 5" мини-экран внутри корпуса) — /
///  * Прозрачного OBS Browser Source оверлея для стримеров — /obs
///  * JSON API телеметрии (Stream Deck, Rainmeter, скрипты) — /api/snapshot
///  * Живого WebSocket-потока телеметрии — /ws
/// Работает поверх TcpListener без прав администратора и без netsh urlacl (сразу доступен по LAN!).
/// Защита: по сети — только с PIN и с ограничением подбора, без сети — только сам компьютер
/// (чужие сайты в браузере не могут прочитать показания: проверяются Host и Origin).
/// </summary>
public sealed class WebPanelServer : IDisposable
{
    private const string WsMagicGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private const int MaxWsClients = 16;
    private const int MaxActiveHttp = 32;
    private const int MaxRequestHeaderBytes = 16384;
    private const int MaxClientFrameBytes = 4096;
    private const int MaxPinFailures = 10;
    private const int MaxTrackedAddresses = 512;
    private static readonly TimeSpan PinLockout = TimeSpan.FromMinutes(5);
    public const int MinTokenLength = 4;
    public const int MaxTokenLength = 32;
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed class WsClient : IDisposable
    {
        public readonly TcpClient Tcp;
        public readonly SemaphoreSlim WriteLock = new(1, 1);
        public int Sending;
        private int _disposed;

        public WsClient(TcpClient tcp) => Tcp = tcp;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { Tcp.Close(); } catch { }
            try { WriteLock.Dispose(); } catch { }
        }
    }

    private readonly object _sync = new();
    private readonly Func<DateTime> _clock;
    private readonly Dictionary<IPAddress, (int Count, DateTime LastUtc, string LastPin)> _pinFailures = new();
    private readonly ConcurrentDictionary<int, WsClient> _wsClients = new();
    private int _activeHttp;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private int _nextClientId;
    private string _latestJson = "{}";
    private int _port;
    private bool _lanAccess;
    private string _accessToken = "";
    private string _defaultTheme = "horizon";
    private LocText _startError;

    public WebPanelServer(Func<DateTime>? clock = null) => _clock = clock ?? (() => DateTime.UtcNow);

    /// <summary>PIN для доступа по сети: 4–32 латинские буквы и цифры, чтобы его можно было набрать на телефоне и передать в адресе.</summary>
    public static bool IsValidToken(string? token) =>
        token is { Length: >= MinTokenLength and <= MaxTokenLength } && token.All(char.IsAsciiLetterOrDigit);

    public static string NewToken() => RandomNumberGenerator.GetInt32(100000, 1000000).ToString(CultureInfo.InvariantCulture);

    public static string SanitizeTheme(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "horizon" => "horizon",
        "obsidian" => "obsidian",
        "ember" => "ember",
        "neon" => "neon",
        _ => "horizon",
    };

    public static string SanitizeLayout(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "stack" => "stack",
        "compact" => "compact",
        _ => "bar",
    };

    public bool IsRunning { get { lock (_sync) return _listener != null; } }
    public int Port { get { lock (_sync) return _port; } }
    public bool LanAccess { get { lock (_sync) return _lanAccess; } }
    public string AccessToken { get { lock (_sync) return _accessToken; } }
    public int ConnectedClients => _wsClients.Count;
    public LocText Status
    {
        get
        {
            bool running, lan;
            LocText error;
            lock (_sync) { running = _listener != null; lan = _lanAccess; error = _startError; }
            if (!running) return error.IsEmpty ? "Выключен" : error;
            return lan ? new LocText("Доступна в локальной сети: {0}", LanUrl) : new LocText("Доступна только на этом компьютере: {0}", LocalUrl);
        }
    }

    /// <summary>Тема страницы, если в адресе она не указана. Меняется без перезапуска сервера.</summary>
    public string DefaultTheme
    {
        get => Volatile.Read(ref _defaultTheme);
        set => Volatile.Write(ref _defaultTheme, SanitizeTheme(value));
    }

    public string LocalUrl => $"http://127.0.0.1:{Port}";
    public string LanUrl => $"http://{GetPreferredLanIp()}:{Port}";
    public string PhoneAccessUrl => WithToken(LanAccess ? LanUrl : LocalUrl, "/");
    /// <summary>Панель в браузере этого же компьютера; PIN уже в адресе, вводить его не нужно.</summary>
    public string BrowserUrl => WithToken(LocalUrl, "/");
    public string ApiUrl => WithToken(LocalUrl, "/api/snapshot");
    private string WithToken(string baseUrl, string path)
    {
        string tok = AccessToken;
        return LanAccess && !string.IsNullOrEmpty(tok) ? $"{baseUrl}{path}?token={Uri.EscapeDataString(tok)}" : baseUrl + path.TrimEnd('/');
    }
    public string ObsUrl
    {
        get
        {
            string tok = AccessToken;
            string q = LanAccess && !string.IsNullOrEmpty(tok) ? $"&token={Uri.EscapeDataString(tok)}" : "";
            return $"{LocalUrl}/obs?theme={DefaultTheme}{q}";
        }
    }

    public bool Start(int port, bool lanAccess, string defaultTheme = "horizon", string? accessToken = null)
    {
        Stop();
        port = Math.Clamp(port, 1024, 65535);
        DefaultTheme = defaultTheme;
        string token = (accessToken ?? "").Trim();
        if (lanAccess && !IsValidToken(token)) token = NewToken();
        try
        {
            var bindAddr = lanAccess ? IPAddress.Any : IPAddress.Loopback;
            var listener = new TcpListener(bindAddr, port);
            listener.Start();
            var cts = new CancellationTokenSource();
            lock (_sync)
            {
                _listener = listener;
                _cts = cts;
                _port = port;
                _lanAccess = lanAccess;
                _accessToken = token;
                _startError = LocText.Empty;
                _pinFailures.Clear();
                _acceptTask = Task.Run(() => AcceptLoopAsync(listener, cts.Token));
            }
            return true;
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            lock (_sync) _startError = new LocText("Порт {0} уже занят или зарезервирован Windows — выберите другой.", port);
            return false;
        }
        catch (Exception ex)
        {
            lock (_sync) _startError = new LocText("Ошибка запуска: {0}", ex.Message);
            return false;
        }
    }

    public void Stop()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        lock (_sync)
        {
            listener = _listener;
            cts = _cts;
            _listener = null;
            _cts = null;
            _startError = LocText.Empty;
        }
        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        foreach (var kv in _wsClients)
        {
            if (_wsClients.TryRemove(kv.Key, out var c))
                try { c.Dispose(); } catch { }
        }
        try { cts?.Dispose(); } catch { }
    }

    /// <summary>Публикует свежий снимок датчиков в JSON API и неблокирующе рассылает всем подключённым WebSocket-клиентам.</summary>
    public void PublishSnapshot(SensorSnapshot s)
    {
        if (!IsRunning) return;
        string json = SerializeSnapshot(s);
        Volatile.Write(ref _latestJson, json);
        if (_wsClients.IsEmpty) return;

        byte[] frame = EncodeWebSocketTextFrame(json);
        foreach (var kv in _wsClients)
        {
            int cid = kv.Key;
            var client = kv.Value;
            if (!client.Tcp.Connected)
            {
                if (_wsClients.TryRemove(cid, out var dead)) dead.Dispose();
                continue;
            }
            // Неблокирующий backpressure: если предыдущая отправка клиенту ещё идёт, пропускаем кадр, не тормозя MonitorService.
            if (Interlocked.CompareExchange(ref client.Sending, 1, 0) != 0)
                continue;

            _ = SendFrameAsync(cid, client, frame);
        }
    }

    private async Task SendFrameAsync(int cid, WsClient client, byte[] frame)
    {
        try
        {
            using var sendCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await client.WriteLock.WaitAsync(sendCts.Token).ConfigureAwait(false);
            try
            {
                if (!client.Tcp.Connected) throw new IOException("disconnected");
                var ns = client.Tcp.GetStream();
                await ns.WriteAsync(frame, sendCts.Token).ConfigureAwait(false);
            }
            finally
            {
                client.WriteLock.Release();
            }
        }
        catch
        {
            if (_wsClients.TryRemove(cid, out var dead)) dead.Dispose();
        }
        finally
        {
            Volatile.Write(ref client.Sending, 0);
        }
    }

    public static string SerializeSnapshot(SensorSnapshot s)
    {
        var dto = new
        {
            time = s.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            lang = Loc.Language,
            gpu = new
            {
                ok = s.GpuOk,
                name = s.GpuTitle,
                vendor = s.GpuVendor,
                load = Math.Round(s.GpuLoad, 1),
                temp = Math.Round(s.GpuTemp, 1),
                hotspot = s.GpuHotspotC,
                vramUsedGb = Math.Round(s.GpuMemUsedMb / 1024.0, 2),
                vramTotalGb = Math.Round(s.GpuMemTotalMb / 1024.0, 2),
                powerW = Math.Round(s.GpuPowerW, 1),
                fanPct = Math.Round(s.GpuFanPercent, 0),
                fanRpm = Math.Round(s.GpuFanRpm, 0),
                clockMhz = Math.Round(s.GpuClockGraphicsMhz, 0),
                throttle = s.GpuThrottleThermal || s.GpuThrottlePower ? s.GpuThrottleText : "",
            },
            cpu = new
            {
                name = s.CpuName,
                load = Math.Round(s.CpuLoad, 1),
                temp = s.CpuTempC,
                cores = s.CpuCores.Select(c => Math.Round(c, 0)).ToArray(),
            },
            ram = new
            {
                load = Math.Round(s.RamLoadPercent, 1),
                usedGb = Math.Round(s.RamUsedGb, 1),
                totalGb = Math.Round(s.RamTotalGb, 1),
                speed = s.RamSpeedText,
            },
            fps = new
            {
                ok = s.FpsOk,
                value = Math.Round(s.Fps, 1),
                frametimeMs = s.FrametimeMs,
                low1 = s.Low1Fps,
                low01 = s.Low01Fps,
                gpuBusyMs = s.GpuBusyMs,
                bottleneck = Loc.T(s.BottleneckLabel),
                app = Loc.T(s.FpsLabel),
                history = s.FrametimeHistory.Where(x => x > 0).TakeLast(36).Select(x => Math.Round(x, 1)).ToArray(),
            },
            network = new
            {
                ok = s.NetOk,
                downMbps = s.NetDownMbps,
                upMbps = s.NetUpMbps,
                adapter = s.NetAdapterName,
                pingOk = s.PingOk,
                pingMs = s.PingMs,
                jitterMs = s.JitterMs,
                lossPct = s.PacketLossPercent,
                host = s.PingHost,
            },
            board = new { temp = s.BoardTempC },
            disks = s.Disks.Select(d => new { letter = d.Letter, model = d.ShortModel, temp = d.TempC, load = d.ActivityPercent }).ToArray(),
            batteries = s.WirelessBatteries.Where(b => b.ReportsLevel).Select(b => new { name = b.Name, kind = b.DeviceKind, percent = b.Percent, charging = b.IsCharging, transport = b.Transport }).ToArray(),
        };
        return JsonSerializer.Serialize(dto, JsonOpts);
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
            catch (SocketException) when (!ct.IsCancellationRequested)
            {
                // Клиент оборвал соединение ещё до приёма (обычное дело для Wi-Fi) — сервер работает дальше.
                try { await Task.Delay(100, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                continue;
            }
            catch { break; }
            if (Interlocked.Increment(ref _activeHttp) > MaxActiveHttp)
            {
                Interlocked.Decrement(ref _activeHttp);
                try { client.Close(); } catch { }
                continue;
            }
            // Без токена: отменённая до старта задача не закрыла бы соединение и навсегда заняла бы место в лимите.
            _ = Task.Run(() => HandleClientAsync(client, ct));
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        bool keepOpenForWs = false;
        try
        {
            client.ReceiveTimeout = 5000;
            client.SendTimeout = 5000;
            var stream = client.GetStream();
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(TimeSpan.FromSeconds(5));
            var req = await ReadHttpRequestAsync(stream, reqCts.Token).ConfigureAwait(false);
            if (req == null) return;

            string path = req.Path;
            int qIdx = path.IndexOf('?');
            string route = (qIdx >= 0 ? path[..qIdx] : path).ToLowerInvariant();
            string query = qIdx >= 0 ? path[(qIdx + 1)..] : "";

            if (!IsHostAllowed(req.Headers) || (route == "/ws" && !IsOriginAllowed(req.Headers)))
            {
                await WriteHttpResponseAsync(stream, "403 Forbidden", "text/plain; charset=utf-8", "Forbidden", reqCts.Token).ConfigureAwait(false);
                return;
            }

            var access = CheckAccess(client, query, req.Headers);
            if (access == Access.LockedOut)
            {
                await WriteHttpResponseAsync(stream, "429 Too Many Requests", "text/plain; charset=utf-8",
                    Loc.T("Слишком много неверных PIN. Подождите 5 минут и попробуйте снова."), reqCts.Token).ConfigureAwait(false);
                return;
            }
            if (access == Access.PinRequired)
            {
                if (route is "/" or "/index.html")
                {
                    await WriteHttpResponseAsync(stream, "401 Unauthorized", "text/html; charset=utf-8", BuildPinPromptHtml(), reqCts.Token).ConfigureAwait(false);
                }
                else
                {
                    await WriteHttpResponseAsync(stream, "401 Unauthorized", "application/json; charset=utf-8", "{\"error\":\"PIN token required (?token=... or X-SysPulse-Token)\"}", reqCts.Token).ConfigureAwait(false);
                }
                return;
            }

            if (route == "/ws" && req.Headers.TryGetValue("sec-websocket-key", out string? wsKey) && !string.IsNullOrWhiteSpace(wsKey))
            {
                if (_wsClients.Count >= MaxWsClients)
                {
                    await WriteHttpResponseAsync(stream, "503 Service Unavailable", "text/plain; charset=utf-8", "Too many clients", reqCts.Token).ConfigureAwait(false);
                    return;
                }
                string accept = ComputeWebSocketAcceptKey(wsKey.Trim());
                string upgrade =
                    "HTTP/1.1 101 Switching Protocols\r\n" +
                    "Upgrade: websocket\r\n" +
                    "Connection: Upgrade\r\n" +
                    $"Sec-WebSocket-Accept: {accept}\r\n\r\n";
                byte[] hdr = Encoding.ASCII.GetBytes(upgrade);
                await stream.WriteAsync(hdr, reqCts.Token).ConfigureAwait(false);

                // Отправляем первый снимок сразу после подключения.
                byte[] first = EncodeWebSocketTextFrame(Volatile.Read(ref _latestJson));
                await stream.WriteAsync(first, reqCts.Token).ConfigureAwait(false);

                int cid = Interlocked.Increment(ref _nextClientId);
                var wsClient = new WsClient(client);
                _wsClients[cid] = wsClient;
                keepOpenForWs = true;
                Interlocked.Decrement(ref _activeHttp);
                await DrainWebSocketAsync(wsClient, cid, stream, ct).ConfigureAwait(false);
                return;
            }

            if (route == "/api/snapshot")
            {
                await WriteHttpResponseAsync(stream, "200 OK", "application/json; charset=utf-8", Volatile.Read(ref _latestJson), reqCts.Token).ConfigureAwait(false);
                return;
            }
            if (route == "/obs")
            {
                string theme = SanitizeTheme(ParseQueryParam(query, "theme") ?? DefaultTheme);
                string layout = SanitizeLayout(ParseQueryParam(query, "layout"));
                await WriteHttpResponseAsync(stream, "200 OK", "text/html; charset=utf-8", BuildObsHtml(theme, layout), reqCts.Token).ConfigureAwait(false);
                return;
            }
            if (route is "/" or "/index.html")
            {
                string theme = SanitizeTheme(ParseQueryParam(query, "theme") ?? DefaultTheme);
                await WriteHttpResponseAsync(stream, "200 OK", "text/html; charset=utf-8", BuildPanelHtml(theme), reqCts.Token).ConfigureAwait(false);
                return;
            }

            await WriteHttpResponseAsync(stream, "404 Not Found", "text/plain; charset=utf-8", "Not Found", reqCts.Token).ConfigureAwait(false);
        }
        catch { }
        finally
        {
            if (!keepOpenForWs)
            {
                Interlocked.Decrement(ref _activeHttp);
                try { client.Close(); } catch { }
            }
        }
    }

    /// <summary>Читает кадры клиента: на Ping отвечает Pong с теми же данными, на Close — закрытием (RFC 6455, 5.5).</summary>
    private async Task DrainWebSocketAsync(WsClient wsClient, int cid, NetworkStream stream, CancellationToken ct)
    {
        try
        {
            wsClient.Tcp.ReceiveTimeout = 0;
            while (!ct.IsCancellationRequested && wsClient.Tcp.Connected)
            {
                var (opcode, payload) = await ReadClientFrameAsync(stream, ct).ConfigureAwait(false);
                byte[]? reply = opcode switch
                {
                    0x08 => EncodeControlFrame(0x08, payload.Length >= 2 ? payload[..2] : Array.Empty<byte>()),
                    0x09 => EncodeControlFrame(0x0A, payload),
                    _ => null,
                };
                if (reply != null)
                {
                    await wsClient.WriteLock.WaitAsync(ct).ConfigureAwait(false);
                    try { await stream.WriteAsync(reply, ct).ConfigureAwait(false); }
                    finally { wsClient.WriteLock.Release(); }
                }
                if (opcode == 0x08) break;
            }
        }
        catch { }
        finally
        {
            if (_wsClients.TryRemove(cid, out var removed)) removed.Dispose();
            else wsClient.Dispose();
        }
    }

    private static async Task<(int Opcode, byte[] Payload)> ReadClientFrameAsync(Stream stream, CancellationToken ct)
    {
        var head = new byte[8];
        await stream.ReadExactlyAsync(head.AsMemory(0, 2), ct).ConfigureAwait(false);
        int opcode = head[0] & 0x0F;
        bool masked = (head[1] & 0x80) != 0;
        long length = head[1] & 0x7F;
        if (length == 126)
        {
            await stream.ReadExactlyAsync(head.AsMemory(0, 2), ct).ConfigureAwait(false);
            length = BinaryPrimitives.ReadUInt16BigEndian(head);
        }
        else if (length == 127)
        {
            await stream.ReadExactlyAsync(head.AsMemory(0, 8), ct).ConfigureAwait(false);
            length = BinaryPrimitives.ReadInt64BigEndian(head);
        }
        // Клиент обязан маскировать кадры, а панели нечего присылать, кроме коротких служебных.
        if (!masked || length is < 0 or > MaxClientFrameBytes || (opcode >= 0x08 && length > 125))
            throw new InvalidDataException("bad websocket frame");
        var mask = new byte[4];
        await stream.ReadExactlyAsync(mask, ct).ConfigureAwait(false);
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        for (int i = 0; i < payload.Length; i++) payload[i] ^= mask[i & 3];
        return (opcode, payload);
    }

    private static byte[] EncodeControlFrame(int opcode, byte[] payload)
    {
        var frame = new byte[2 + payload.Length];
        frame[0] = (byte)(0x80 | opcode);
        frame[1] = (byte)payload.Length;
        payload.CopyTo(frame, 2);
        return frame;
    }

    private sealed record HttpRequest(string Method, string Path, Dictionary<string, string> Headers);

    private static async Task<HttpRequest?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[MaxRequestHeaderBytes];
        int total = 0;
        while (total < buf.Length)
        {
            int n = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), ct).ConfigureAwait(false);
            if (n <= 0) break;
            total += n;
            string s = Encoding.ASCII.GetString(buf, 0, total);
            int idx = s.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (idx >= 0)
            {
                var lines = s[..idx].Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0) return null;
                var parts = lines[0].Split(' ');
                if (parts.Length < 2) return null;
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 1; i < lines.Length; i++)
                {
                    int col = lines[i].IndexOf(':');
                    if (col > 0) headers[lines[i][..col].Trim()] = lines[i][(col + 1)..].Trim();
                }
                return new HttpRequest(parts[0], parts[1], headers);
            }
        }
        return null;
    }

    /// <summary>
    /// Без сети сервер отвечает только на обращения к самому компьютеру. Иначе чужой сайт мог бы направить свой домен
    /// на 127.0.0.1 (DNS rebinding) и прочитать показания. В сети от этого защищает PIN.
    /// </summary>
    private bool IsHostAllowed(Dictionary<string, string> headers)
    {
        if (LanAccess) return true;
        if (!headers.TryGetValue("host", out string? host)) return true;
        return Uri.TryCreate("http://" + host, UriKind.Absolute, out var uri) && uri.IsLoopback;
    }

    /// <summary>WebSocket открывает либо страница самой панели, либо программа без браузера (она не присылает Origin).</summary>
    private static bool IsOriginAllowed(Dictionary<string, string> headers)
    {
        if (!headers.TryGetValue("origin", out string? origin)) return true;
        return headers.TryGetValue("host", out string? host)
            && Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            && string.Equals(uri.Authority, new Uri("http://" + host).Authority, StringComparison.OrdinalIgnoreCase);
    }

    private enum Access { Granted, PinRequired, LockedOut }

    /// <summary>По сети PIN обязателен для всех, включая сам компьютер; без сети сервер слушает только 127.0.0.1 и PIN не нужен.</summary>
    private Access CheckAccess(TcpClient client, string query, Dictionary<string, string> headers)
    {
        if (!LanAccess) return Access.Granted;
        IPAddress address = client.Client.RemoteEndPoint is IPEndPoint ep ? ep.Address : IPAddress.None;
        lock (_sync)
        {
            if (_pinFailures.TryGetValue(address, out var f))
            {
                if (_clock() - f.LastUtc >= PinLockout) _pinFailures.Remove(address);
                else if (f.Count >= MaxPinFailures) return Access.LockedOut;
            }
        }

        string? provided = ParseQueryParam(query, "token");
        if (string.IsNullOrEmpty(provided) && headers.TryGetValue("x-syspulse-token", out string? fromHeader)) provided = fromHeader;
        if (string.IsNullOrWhiteSpace(provided)) return Access.PinRequired;

        byte[] a = Encoding.UTF8.GetBytes(AccessToken);
        byte[] b = Encoding.UTF8.GetBytes(provided.Trim());
        bool ok = a.Length > 0 && CryptographicOperations.FixedTimeEquals(a, b);
        lock (_sync)
        {
            if (ok)
            {
                _pinFailures.Remove(address);
                return Access.Granted;
            }
            // Подбор: 10 попыток за 5 минут — на все шестизначные PIN уйдёт почти год.
            if (_pinFailures.Count >= MaxTrackedAddresses && !_pinFailures.ContainsKey(address))
                _pinFailures.Remove(_pinFailures.MinBy(x => x.Value.LastUtc).Key);
            // Повтор того же PIN — не подбор, а старая вкладка или источник OBS, которые переподключаются после смены PIN.
            string wrong = provided.Trim();
            bool known = _pinFailures.TryGetValue(address, out var previous);
            if (!known || previous.LastPin != wrong) _pinFailures[address] = (known ? previous.Count + 1 : 1, _clock(), wrong);
            return Access.PinRequired;
        }
    }

    private static string BuildPinPromptHtml() => $$"""
<!doctype html>
<html lang="{{Loc.Language}}"><head><meta charset="utf-8"/><meta name="viewport" content="width=device-width,initial-scale=1"/>
<title>SysPulse · PIN</title>
<style>*{box-sizing:border-box;font-family:'Segoe UI',system-ui,sans-serif}body{margin:0;min-height:100vh;display:grid;place-items:center;background:#07101d;color:#f1f5f9}
form{background:#0d1a2c;border:1px solid #1d3552;border-radius:16px;padding:24px;width:min(340px,92vw);text-align:center}
h2{margin:0 0 8px;font-size:18px}p{margin:0 0 16px;color:#90a7c2;font-size:13px}
input{width:100%;padding:10px 12px;border-radius:10px;border:1px solid #2b506e;background:#081223;color:#f1f5f9;font-size:18px;text-align:center;letter-spacing:3px;margin-bottom:12px}
button{width:100%;padding:10px;border:0;border-radius:10px;background:#2dd4bf;color:#04111d;font-weight:700;font-size:14px;cursor:pointer}</style>
</head><body><form method="get" action="/"><h2>SysPulse SensorPanel</h2><p>{{Html("Введите PIN из Центра управления SysPulse: вкладка «Web / Профили».")}}</p>
<input name="token" type="password" autocomplete="off" autocapitalize="off" placeholder="PIN" required autofocus/>
<button type="submit">{{Html("Открыть")}}</button></form></body></html>
""";

    private static string Html(string key) => WebUtility.HtmlEncode(Loc.T(key));

    private static async Task WriteHttpResponseAsync(NetworkStream stream, string status, string contentType, string body, CancellationToken ct)
    {
        byte[] payload = Encoding.UTF8.GetBytes(body);
        string header =
            $"HTTP/1.1 {status}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {payload.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "Referrer-Policy: no-referrer\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "Connection: close\r\n\r\n";
        byte[] hdrBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(hdrBytes, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
    }

    public static string ComputeWebSocketAcceptKey(string secWebSocketKey)
    {
        byte[] hash = SHA1.HashData(Encoding.ASCII.GetBytes(secWebSocketKey + WsMagicGuid));
        return Convert.ToBase64String(hash);
    }

    public static byte[] EncodeWebSocketTextFrame(string text)
    {
        byte[] payload = Encoding.UTF8.GetBytes(text);
        int headerLen = payload.Length < 126 ? 2 : (payload.Length <= 65535 ? 4 : 10);
        byte[] frame = new byte[headerLen + payload.Length];
        frame[0] = 0x81; // FIN + Text
        if (payload.Length < 126)
        {
            frame[1] = (byte)payload.Length;
        }
        else if (payload.Length <= 65535)
        {
            frame[1] = 126;
            frame[2] = (byte)(payload.Length >> 8);
            frame[3] = (byte)(payload.Length & 0xFF);
        }
        else
        {
            frame[1] = 127;
            long len = payload.Length;
            for (int i = 0; i < 8; i++) frame[9 - i] = (byte)((len >> (8 * i)) & 0xFF);
        }
        Array.Copy(payload, 0, frame, headerLen, payload.Length);
        return frame;
    }

    private static string? ParseQueryParam(string query, string key)
    {
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2 && kv[0].Equals(key, StringComparison.OrdinalIgnoreCase))
                return Uri.UnescapeDataString(kv[1].Replace('+', ' ')).Trim();
        }
        return null;
    }

    private static readonly object LanIpSync = new();
    private static string _lanIp = "127.0.0.1";
    private static DateTime _lanIpAtUtc = DateTime.MinValue;
    private static readonly string[] VirtualAdapterMarks =
    {
        "virtual", "hyper-v", "vmware", "virtualbox", "wsl", "docker", "vpn", "tap-", "wintun", "wireguard", "tailscale", "zerotier", "hamachi", "radmin", "bluetooth",
    };

    /// <summary>
    /// Адрес компьютера в домашней сети. Настоящий адаптер с выходом в интернет важнее виртуальных (Hyper-V, WSL, VPN):
    /// по их адресам телефон до панели не достучится. Результат кэшируется: перечисление адаптеров небыстрое.
    /// </summary>
    public static string GetPreferredLanIp()
    {
        lock (LanIpSync)
        {
            if (DateTime.UtcNow - _lanIpAtUtc < TimeSpan.FromSeconds(10)) return _lanIp;
            _lanIp = FindLanIp() ?? "127.0.0.1";
            _lanIpAtUtc = DateTime.UtcNow;
            return _lanIp;
        }
    }

    private static string? FindLanIp()
    {
        string? best = null;
        int bestScore = -1;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var props = nic.GetIPProperties();
                string label = (nic.Name + " " + nic.Description).ToLowerInvariant();
                int score = (VirtualAdapterMarks.Any(label.Contains) ? 0 : 2)
                    + (props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)) ? 1 : 0);
                if (score <= bestScore) continue;
                var address = props.UnicastAddresses.Select(u => u.Address).FirstOrDefault(IsPrivateIPv4);
                if (address == null) continue;
                best = address.ToString();
                bestScore = score;
            }
        }
        catch { }
        return best;
    }

    /// <summary>Частные диапазоны RFC 1918: 10/8, 172.16/12, 192.168/16.</summary>
    public static bool IsPrivateIPv4(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        byte[] b = address.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
    }

    public static string BuildPanelHtml(string theme)
    {
        string safeTheme = SanitizeTheme(theme);
        string i18nJson = JsonSerializer.Serialize(new
        {
            threads = Loc.T("потоков"),
            noGame = Loc.T("нет игры"),
            game = Loc.T("Игра"),
            na = Loc.T("н/д"),
            netPing = Loc.T("СЕТЬ · ПИНГ"),
            hidTitle = Loc.T("ПЕРИФЕРИЯ · HID"),
            noHid = Loc.T("Беспроводные устройства не найдены"),
            bottleneck = Loc.T("Упор"),
            balanced = Loc.T("Сбалансировано"),
            loss = Loc.T("потери"),
            gb = Loc.T("ГБ"),
            w = Loc.T("Вт"),
            ms = Loc.T("мс"),
            mbps = Loc.T("Мбит/с"),
        }, JsonOpts);
        return $$$"""
<!doctype html>
<html lang="{{{Loc.Language}}}">
<head>
<meta charset="utf-8"/>
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no"/>
<title>SysPulse · SensorPanel</title>
<style>
  :root{--bg1:#081223;--bg2:#040a14;--card:#0d1a2c;--stroke:#1d3552;--ink:#f1f5f9;--muted:#90a7c2;--a1:#2dd4bf;--a2:#38bdf8;--warn:#fbbf24;--bad:#f87171;--good:#34d399}
  body.t-obsidian{--bg1:#0e1015;--bg2:#040507;--card:#14171f;--stroke:#2a3140;--a1:#cbd5e1;--a2:#7dd3fc}
  body.t-ember{--bg1:#211114;--bg2:#0c0608;--card:#281417;--stroke:#4a262c;--a1:#fb923c;--a2:#fbbf24}
  body.t-neon{--bg1:#110b22;--bg2:#060410;--card:#18102e;--stroke:#3b2166;--a1:#ff4fd8;--a2:#22d3ee}
  *{box-sizing:border-box;margin:0;padding:0;font-family:'Segoe UI',system-ui,-apple-system,sans-serif}
  body{min-height:100vh;background:radial-gradient(circle at 85% 5%,color-mix(in srgb,var(--a1) 18%,transparent),transparent 42%),linear-gradient(180deg,var(--bg1),var(--bg2));color:var(--ink);padding:14px}
  .top{display:flex;align-items:center;justify-content:space-between;margin-bottom:12px;gap:10px;flex-wrap:wrap}
  .brand{display:flex;align-items:center;gap:10px;font-weight:800;font-size:18px;letter-spacing:.3px}
  .dot{width:10px;height:10px;border-radius:50%;background:var(--good);box-shadow:0 0 10px var(--good)}
  .dot.off{background:var(--bad);box-shadow:none}
  .themes{display:flex;gap:6px;flex-wrap:wrap}
  .themes button{background:var(--card);color:var(--muted);border:1px solid var(--stroke);border-radius:8px;padding:4px 9px;font-size:11px;cursor:pointer}
  .themes button.on{color:var(--ink);border-color:var(--a1)}
  .grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(220px,1fr));gap:12px}
  .card{background:linear-gradient(180deg,color-mix(in srgb,var(--card) 92%,var(--a1) 8%),var(--card));border:1px solid var(--stroke);border-radius:16px;padding:14px 16px;position:relative;overflow:hidden}
  .card::before{content:'';position:absolute;top:0;left:16px;width:36%;height:2px;background:linear-gradient(90deg,var(--a1),transparent)}
  .lbl{font-size:11px;font-weight:700;letter-spacing:.7px;color:var(--muted);text-transform:uppercase;display:flex;justify-content:space-between;gap:8px}
  .big{font-size:34px;font-weight:800;margin:8px 0 4px;font-variant-numeric:tabular-nums;line-height:1.05}
  .sub{font-size:12px;color:var(--muted);display:flex;gap:10px;flex-wrap:wrap}
  .pill{display:inline-block;padding:2px 8px;border-radius:999px;font-size:11px;font-weight:700;background:color-mix(in srgb,var(--a1) 18%,transparent);color:var(--a1);border:1px solid color-mix(in srgb,var(--a1) 45%,transparent)}
  .bar{height:7px;background:rgba(255,255,255,.08);border-radius:99px;overflow:hidden;margin-top:10px}
  .bar>i{display:block;height:100%;background:linear-gradient(90deg,var(--a1),var(--a2));border-radius:99px;transition:width .25s}
  .gauge-wrap{display:flex;align-items:center;justify-content:space-between;gap:12px}
  svg.g{width:84px;height:84px;flex:none}
  canvas.ft{width:100%;height:42px;margin-top:8px;display:block}
  .bats{display:flex;gap:8px;flex-wrap:wrap;margin-top:8px}
  .bat{background:rgba(255,255,255,.04);border:1px solid var(--stroke);border-radius:10px;padding:6px 10px;font-size:12px}
</style>
</head>
<body class="t-{{{safeTheme}}}">
<div class="top">
  <div class="brand"><span id="dot" class="dot off"></span>SysPulse SensorPanel <span id="clock" style="font-weight:600;color:var(--muted);font-size:13px">--:--:--</span></div>
  <div class="themes">
    <button onclick="setTheme('horizon')" id="b-horizon">Horizon</button>
    <button onclick="setTheme('obsidian')" id="b-obsidian">Obsidian</button>
    <button onclick="setTheme('ember')" id="b-ember">Ember</button>
    <button onclick="setTheme('neon')" id="b-neon">Neon</button>
  </div>
</div>
<div class="grid">
  <div class="card">
    <div class="lbl"><span id="g-name">GPU</span><span id="g-temp" style="color:var(--a1)">—°C</span></div>
    <div class="gauge-wrap">
      <div><div class="big" id="g-load">—%</div><div class="sub"><span id="g-vram">VRAM —</span><span id="g-pow"></span><span id="g-hot"></span></div></div>
      <svg class="g" viewBox="0 0 100 100"><circle cx="50" cy="50" r="40" fill="none" stroke="rgba(255,255,255,.1)" stroke-width="9"/><circle id="arc-g" cx="50" cy="50" r="40" fill="none" stroke="var(--a1)" stroke-width="9" stroke-linecap="round" stroke-dasharray="251.2" stroke-dashoffset="251.2" transform="rotate(-90 50 50)"/></svg>
    </div>
  </div>
  <div class="card">
    <div class="lbl"><span id="c-name">CPU</span><span id="c-temp" style="color:var(--a2)">—°C</span></div>
    <div class="gauge-wrap">
      <div><div class="big" id="c-load">—%</div><div class="sub"><span id="c-cores">—</span></div></div>
      <svg class="g" viewBox="0 0 100 100"><circle cx="50" cy="50" r="40" fill="none" stroke="rgba(255,255,255,.1)" stroke-width="9"/><circle id="arc-c" cx="50" cy="50" r="40" fill="none" stroke="var(--a2)" stroke-width="9" stroke-linecap="round" stroke-dasharray="251.2" stroke-dashoffset="251.2" transform="rotate(-90 50 50)"/></svg>
    </div>
  </div>
  <div class="card">
    <div class="lbl"><span>FPS · FRAMETIME</span><span id="f-bn" class="pill" style="display:none"></span></div>
    <div class="big" id="f-val">—</div>
    <div class="sub"><span id="f-low">1% —</span><span id="f-ms">—</span><span id="f-app">—</span></div>
    <canvas id="ft" class="ft" width="260" height="42"></canvas>
  </div>
  <div class="card">
    <div class="lbl"><span>RAM</span><span id="r-spd">—</span></div>
    <div class="big" id="r-load">—%</div>
    <div class="sub"><span id="r-gb">—</span></div>
    <div class="bar"><i id="r-bar" style="width:0%"></i></div>
  </div>
  <div class="card">
    <div class="lbl"><span id="lbl-net">NET · PING</span><span id="n-host">—</span></div>
    <div class="big" id="n-ping">—</div>
    <div class="sub"><span id="n-dl">↓ —</span><span id="n-ul">↑ —</span><span id="n-loss"></span></div>
  </div>
  <div class="card">
    <div class="lbl"><span id="lbl-hid">HID</span><span id="b-cnt">0</span></div>
    <div class="bats" id="bats"></div>
  </div>
</div>
<script>
const I18N={{{i18nJson}}};
const LANG=document.documentElement.lang;
let langMiss=0;
const n1=v=>Number(v).toLocaleString(LANG,{minimumFractionDigits:1,maximumFractionDigits:1});
document.getElementById('lbl-net').textContent=I18N.netPing;
document.getElementById('lbl-hid').textContent=I18N.hidTitle;
document.getElementById('f-app').textContent=I18N.noGame;
function setTheme(t){document.body.className='t-'+t;document.querySelectorAll('.themes button').forEach(b=>b.classList.toggle('on',b.id==='b-'+t))}
setTheme('{{{safeTheme}}}');
function setArc(id,pct){const c=251.2;document.getElementById(id).style.strokeDashoffset=c*(1-Math.max(0,Math.min(100,pct))/100)}
function drawFt(arr){const cv=document.getElementById('ft'),ctx=cv.getContext('2d');ctx.clearRect(0,0,cv.width,cv.height);if(!arr||arr.length<2)return;const mx=Math.max(33,Math.max(...arr));ctx.strokeStyle='#2dd4bf';ctx.lineWidth=2;ctx.beginPath();arr.forEach((v,i)=>{const x=i/(arr.length-1)*cv.width,y=cv.height-Math.min(1,v/mx)*(cv.height-4)-2;i?ctx.lineTo(x,y):ctx.moveTo(x,y)});ctx.stroke()}
function renderBatteries(list){
  const host=document.getElementById('bats');
  host.textContent='';
  if(!list||!list.length){
    const s=document.createElement('span');s.className='sub';s.textContent=I18N.noHid;host.appendChild(s);return;
  }
  for(const b of list){
    const d=document.createElement('div');d.className='bat';
    const pct=document.createElement('b');pct.textContent=String(b.percent)+'%';
    d.appendChild(pct);
    d.appendChild(document.createTextNode((b.charging?' ⚡':'')+' · '+String(b.name||'')));
    host.appendChild(d);
  }
}
renderBatteries([]);
function render(d){
  // Второй снимок подряд на другом языке: первый после перезагрузки мог остаться от прежнего.
  langMiss=d.lang&&d.lang!==LANG?langMiss+1:0;
  if(langMiss>1){location.reload();return}
  document.getElementById('clock').textContent=d.time||'';
  if(d.gpu){
    document.getElementById('g-name').textContent=d.gpu.name||'GPU';
    document.getElementById('g-load').textContent=d.gpu.ok?Math.round(d.gpu.load)+'%':'—';
    document.getElementById('g-temp').textContent=d.gpu.ok&&d.gpu.temp>0?Math.round(d.gpu.temp)+'°C':'—';
    document.getElementById('g-vram').textContent=d.gpu.vramTotalGb>0?`VRAM ${n1(d.gpu.vramUsedGb)}/${n1(d.gpu.vramTotalGb)} ${I18N.gb}`:'VRAM —';
    document.getElementById('g-pow').textContent=d.gpu.powerW>0?Math.round(d.gpu.powerW)+' '+I18N.w:'';
    document.getElementById('g-hot').textContent=d.gpu.hotspot?`HOT ${Math.round(d.gpu.hotspot)}°`:'';
    setArc('arc-g',d.gpu.ok?d.gpu.load:0);
  }
  if(d.cpu){
    document.getElementById('c-name').textContent=d.cpu.name||'CPU';
    document.getElementById('c-load').textContent=Math.round(d.cpu.load)+'%';
    document.getElementById('c-temp').textContent=d.cpu.temp?Math.round(d.cpu.temp)+'°C':I18N.na;
    document.getElementById('c-cores').textContent=(d.cpu.cores?d.cpu.cores.length:0)+' '+I18N.threads;
    setArc('arc-c',d.cpu.load);
  }
  if(d.fps){
    document.getElementById('f-val').textContent=d.fps.ok?Math.round(d.fps.value)+' FPS':'—';
    document.getElementById('f-low').textContent=d.fps.low1?'1% '+Math.round(d.fps.low1):'1% —';
    document.getElementById('f-ms').textContent=d.fps.frametimeMs?n1(d.fps.frametimeMs)+' '+I18N.ms:'—';
    document.getElementById('f-app').textContent=d.fps.ok?(d.fps.app||I18N.game):I18N.noGame;
    const bn=document.getElementById('f-bn');
    if(d.fps.ok&&d.fps.bottleneck){bn.style.display='';bn.textContent=/^[GC]PU$/.test(d.fps.bottleneck)?I18N.bottleneck+': '+d.fps.bottleneck:I18N.balanced}else bn.style.display='none';
    drawFt(d.fps.history);
  }
  if(d.ram){
    document.getElementById('r-load').textContent=Math.round(d.ram.load)+'%';
    document.getElementById('r-gb').textContent=`${n1(d.ram.usedGb)} / ${n1(d.ram.totalGb)} ${I18N.gb}`;
    document.getElementById('r-spd').textContent=d.ram.speed||'';
    document.getElementById('r-bar').style.width=Math.min(100,d.ram.load)+'%';
  }
  if(d.network){
    document.getElementById('n-host').textContent=d.network.host||'';
    document.getElementById('n-ping').textContent=d.network.pingOk&&d.network.pingMs!=null?Math.round(d.network.pingMs)+' '+I18N.ms:'—';
    document.getElementById('n-dl').textContent='↓ '+n1(d.network.downMbps)+' '+I18N.mbps;
    document.getElementById('n-ul').textContent='↑ '+n1(d.network.upMbps)+' '+I18N.mbps;
    document.getElementById('n-loss').textContent=d.network.pingOk?I18N.loss+' '+Math.round(d.network.lossPct)+'%':'';
  }
  const list=d.batteries||[];
  document.getElementById('b-cnt').textContent=list.length;
  renderBatteries(list);
}
function connect(){
  const proto=location.protocol==='https:'?'wss':'ws';
  const tok=new URLSearchParams(location.search).get('token');
  const qs=tok?`?token=${encodeURIComponent(tok)}`:'';
  const ws=new WebSocket(`${proto}://${location.host}/ws${qs}`);
  ws.onopen=()=>document.getElementById('dot').classList.remove('off');
  ws.onmessage=e=>{try{render(JSON.parse(e.data))}catch{}};
  ws.onclose=()=>{document.getElementById('dot').classList.add('off');setTimeout(connect,1500)};
}
connect();
</script>
</body>
</html>
""";
    }

    public static string BuildObsHtml(string theme, string layout)
    {
        string safeTheme = SanitizeTheme(theme);
        string safeLayout = SanitizeLayout(layout);
        return $$$"""
<!doctype html>
<html lang="{{{Loc.Language}}}">
<head>
<meta charset="utf-8"/>
<title>SysPulse · OBS Overlay</title>
<style>
  :root{--bg:rgba(9,18,34,.82);--br:rgba(45,212,191,.45);--k:#38bdf8}
  body.t-obsidian{--bg:rgba(12,14,19,.86);--br:rgba(148,163,184,.45);--k:#cbd5e1}
  body.t-ember{--bg:rgba(30,14,17,.86);--br:rgba(251,146,60,.5);--k:#fb923c}
  body.t-neon{--bg:rgba(18,10,36,.86);--br:rgba(255,79,216,.55);--k:#ff4fd8}
  *{box-sizing:border-box;margin:0;padding:0;font-family:'Segoe UI',system-ui,sans-serif}
  html,body{background:transparent!important;overflow:hidden;color:#f8fafc}
  .bar{display:inline-flex;align-items:center;gap:14px;padding:8px 16px;border-radius:14px;background:var(--bg);border:1px solid var(--br);backdrop-filter:blur(8px);font-variant-numeric:tabular-nums}
  .bar.compact{gap:10px;padding:5px 12px;border-radius:10px}
  .bar.compact .v{font-size:15px}
  .bar.stack{flex-direction:column;align-items:flex-start;gap:6px;padding:10px 14px}
  .bar.stack .sep{width:100%;height:1px}
  .m{display:flex;align-items:baseline;gap:5px}
  .k{font-size:10px;font-weight:800;letter-spacing:.7px;color:var(--k)}
  .v{font-size:18px;font-weight:800}
  .s{font-size:12px;font-weight:700;color:#94a3b8}
  .sep{width:1px;height:18px;background:rgba(148,163,184,.28)}
</style>
</head>
<body class="t-{{{safeTheme}}}">
<div class="bar {{{safeLayout}}}" id="bar">
  <div class="m"><span class="k">FPS</span><span class="v" id="fps">—</span><span class="s" id="low1"></span></div>
  <div class="sep"></div>
  <div class="m"><span class="k">GPU</span><span class="v" id="gpu">—</span><span class="s" id="gtemp"></span></div>
  <div class="sep"></div>
  <div class="m"><span class="k">CPU</span><span class="v" id="cpu">—</span><span class="s" id="ctemp"></span></div>
  <div class="sep"></div>
  <div class="m"><span class="k">PING</span><span class="v" id="ping">—</span></div>
</div>
<script>
function render(d){
  if(d.fps){document.getElementById('fps').textContent=d.fps.ok?Math.round(d.fps.value):'—';document.getElementById('low1').textContent=d.fps.low1?'1% '+Math.round(d.fps.low1):''}
  if(d.gpu){document.getElementById('gpu').textContent=d.gpu.ok?Math.round(d.gpu.load)+'%':'—';document.getElementById('gtemp').textContent=d.gpu.ok&&d.gpu.temp>0?Math.round(d.gpu.temp)+'°':''}
  if(d.cpu){document.getElementById('cpu').textContent=Math.round(d.cpu.load)+'%';document.getElementById('ctemp').textContent=d.cpu.temp?Math.round(d.cpu.temp)+'°':''}
  if(d.network){document.getElementById('ping').textContent=d.network.pingOk&&d.network.pingMs!=null?Math.round(d.network.pingMs)+'ms':'—'}
}
function connect(){
  const proto=location.protocol==='https:'?'wss':'ws';
  const tok=new URLSearchParams(location.search).get('token');
  const qs=tok?`?token=${encodeURIComponent(tok)}`:'';
  const ws=new WebSocket(`${proto}://${location.host}/ws${qs}`);
  ws.onmessage=e=>{try{render(JSON.parse(e.data))}catch{}};
  ws.onclose=()=>setTimeout(connect,1500);
}
connect();
</script>
</body>
</html>
""";
    }

    public void Dispose() => Stop();
}
