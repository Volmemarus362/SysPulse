using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PulseEye.Services.Fans;

/// <summary>
/// Константы и DTO канала команд управления вентиляторами (main → повышенный помощник).
/// Канал отдельный от одностороннего канала телеметрии HelperProtocol.PipeName.
/// </summary>
public static class FanProtocol
{
    /// <summary>Имя локального именованного канала команд (создаёт повышенный помощник).</summary>
    public const string ControlPipeName = "PulseEye.Fans.Control.v1";

    /// <summary>Отдельный канал команд GPU (NVML Power Limit / GPU Fan), не конкурирующий с LHM-сессией.</summary>
    public const string GpuControlPipeName = "PulseEye.Gpu.Control.v1";

    public const int Version = 1;

    /// <summary>Максимальный размер одной JSON-строки запроса (байты).</summary>
    public const int MaxRequestBytes = 4096;

    /// <summary>Максимальный размер одной JSON-строки ответа (байты).</summary>
    public const int MaxResponseBytes = 262144;

    /// <summary>Если от main нет валидных команд дольше этого времени — все каналы возвращаются в Auto.</summary>
    public const int HeartbeatTimeoutMs = 10_000;

    /// <summary>Порог перегрева (таймер помощника переводит все каналы в Auto).</summary>
    public const double OverheatLimitC = 90.0;

    /// <summary>Гистерезис снятия блокировки перегрева (лимит минус это значение).</summary>
    public const double OverheatHysteresisC = 5.0;

    /// <summary>Гистерезис по проценту для пресетов (не переприменять, пока цель не отклонилась на эту величину).</summary>
    public const double DefaultHysteresisPercent = 4.0;

    /// <summary>Ниже этого процента вентиляторы корпуса и процессора не опускаются: часть моделей на меньших оборотах останавливается.</summary>
    public const double MinimumManualPercent = 20.0;

    public const int MaxTargetsPerCommand = 32;
    public const int MaxChannelIdLength = 128;
    public const int WatchdogTickMs = 100;

    /// <summary>Единые JSON-настройки обеих сторон (camelCase, без null-полей).</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        MaxDepth = 8,
    };
}

/// <summary>Запрос к повышенному помощнику. Одна строка JSON = один запрос.</summary>
public sealed class FanCommandRequest
{
    /// <summary>hello | status | heartbeat | ping | apply | set_auto | release | gpu_power_limit | gpu_fan.</summary>
    public string Cmd { get; set; } = "";
    public string? Channel { get; set; }
    public double? Percent { get; set; }
    public double? Watts { get; set; }
    public List<FanTarget>? Targets { get; set; }
    public string? ClientVersion { get; set; }
    public int? Protocol { get; set; }
}

/// <summary>Целевое значение одного канала для команды apply.</summary>
public sealed class FanTarget
{
    public string Channel { get; set; } = "";
    public double Percent { get; set; }
}

/// <summary>Ответ повышенного помощника.</summary>
public sealed class FanCommandResponse
{
    public bool Ok { get; set; }
    public string Cmd { get; set; } = "";
    /// <summary>Пояснение для пользователя: ключ и аргументы, переводятся уже в основном процессе.</summary>
    public LocText Error { get; set; }
    public int Protocol { get; set; }
    public bool Overheat { get; set; }
    /// <summary>Непустая причина, если с прошлого ответа помощник выполнил аварийный возврат в Auto (сообщается один раз).</summary>
    public string SafetyResetReason { get; set; } = "";
    /// <summary>Кулер GPU сейчас держит помощник (только в ответах канала GPU); false — им управляет прошивка.</summary>
    public bool GpuFanOwned { get; set; }
    public int? GpuFanPercent { get; set; }
    public double? CpuTempC { get; set; }
    public double? GpuTempC { get; set; }
    public double? MaxTempC { get; set; }
    public double OverheatLimitC { get; set; }
    public int HeartbeatTimeoutMs { get; set; }
    public List<FanDeviceInfo> Devices { get; set; } = new();
}

/// <summary>
/// Строгий разбор запроса на стороне помощника: только известные команды и поля,
/// без дублей, без лишних/null-полей, проценты — конечные числа 0..100, каналы — короткие идентификаторы.
/// Пояснения об ошибках — технические, на английском: из интерфейса PulseEye такие запросы не возникают.
/// </summary>
internal static class FanCommandParser
{
    private static readonly HashSet<string> AllowedProperties = new(StringComparer.Ordinal)
    {
        "cmd", "channel", "percent", "watts", "targets", "clientVersion", "protocol",
    };

    private static readonly HashSet<string> TargetProperties = new(StringComparer.Ordinal) { "channel", "percent" };

    public static bool TryParse(string? line, out FanCommandRequest? request, out string error)
    {
        request = null;
        error = "";
        if (string.IsNullOrWhiteSpace(line))
        {
            error = "empty command";
            return false;
        }
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line, new JsonDocumentOptions
            {
                MaxDepth = 6,
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
            });
        }
        catch (JsonException)
        {
            error = "invalid JSON";
            return false;
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "JSON object expected";
                return false;
            }
            var props = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var p in root.EnumerateObject())
            {
                if (!AllowedProperties.Contains(p.Name))
                {
                    error = "unknown field: " + p.Name;
                    return false;
                }
                if (!props.TryAdd(p.Name, p.Value))
                {
                    error = "duplicate field: " + p.Name;
                    return false;
                }
            }
            if (!props.TryGetValue("cmd", out var cmdEl) || cmdEl.ValueKind != JsonValueKind.String)
            {
                error = "cmd is required and must be a string";
                return false;
            }
            string cmd = cmdEl.GetString() ?? "";
            if (cmd != "hello" && cmd != "status" && cmd != "heartbeat" && cmd != "ping"
                && cmd != "apply" && cmd != "set_auto" && cmd != "release"
                && cmd != "gpu_power_limit" && cmd != "gpu_fan")
            {
                error = "unknown command";
                return false;
            }
            switch (cmd)
            {
                case "apply":
                    if (props.ContainsKey("channel") || props.ContainsKey("percent") || props.ContainsKey("watts"))
                    {
                        error = "apply takes targets";
                        return false;
                    }
                    break;
                case "set_auto":
                    if (props.ContainsKey("percent") || props.ContainsKey("targets") || props.ContainsKey("watts"))
                    {
                        error = "unexpected fields for set_auto";
                        return false;
                    }
                    break;
                case "gpu_power_limit":
                    if (props.ContainsKey("channel") || props.ContainsKey("percent") || props.ContainsKey("targets"))
                    {
                        error = "unexpected fields for gpu_power_limit";
                        return false;
                    }
                    break;
                case "gpu_fan":
                    if (props.ContainsKey("channel") || props.ContainsKey("watts") || props.ContainsKey("targets"))
                    {
                        error = "unexpected fields for gpu_fan";
                        return false;
                    }
                    break;
                default:
                    if (props.ContainsKey("channel") || props.ContainsKey("percent") || props.ContainsKey("targets") || props.ContainsKey("watts"))
                    {
                        error = "unexpected fields for " + cmd;
                        return false;
                    }
                    break;
            }

            string? clientVersion = null;
            if (props.TryGetValue("clientVersion", out var cv))
            {
                if (cv.ValueKind != JsonValueKind.String)
                {
                    error = "clientVersion must be a string";
                    return false;
                }
                clientVersion = cv.GetString();
                if (clientVersion != null && clientVersion.Length > 64)
                {
                    error = "clientVersion is too long";
                    return false;
                }
            }
            int? protocol = null;
            if (props.TryGetValue("protocol", out var pr))
            {
                if (pr.ValueKind != JsonValueKind.Number || !pr.TryGetInt32(out int pv))
                {
                    error = "protocol must be an integer";
                    return false;
                }
                if (pv != FanProtocol.Version)
                {
                    error = "incompatible protocol version";
                    return false;
                }
                protocol = pv;
            }

            var req = new FanCommandRequest { Cmd = cmd, ClientVersion = clientVersion, Protocol = protocol };
            if (cmd == "apply")
            {
                if (!props.TryGetValue("targets", out var tg) || tg.ValueKind != JsonValueKind.Array)
                {
                    error = "apply requires a targets array";
                    return false;
                }
                int count = tg.GetArrayLength();
                if (count < 1 || count > FanProtocol.MaxTargetsPerCommand)
                {
                    error = "targets: invalid count";
                    return false;
                }
                var list = new List<FanTarget>(count);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in tg.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        error = "targets: object expected";
                        return false;
                    }
                    string? ch = null;
                    double? pct = null;
                    bool haveCh = false, havePct = false;
                    foreach (var p in item.EnumerateObject())
                    {
                        if (!TargetProperties.Contains(p.Name))
                        {
                            error = "targets: unknown field " + p.Name;
                            return false;
                        }
                        if (p.Name == "channel")
                        {
                            if (haveCh)
                            {
                                error = "targets: duplicate field channel";
                                return false;
                            }
                            if (p.Value.ValueKind != JsonValueKind.String)
                            {
                                error = "targets.channel must be a string";
                                return false;
                            }
                            ch = p.Value.GetString();
                            haveCh = true;
                        }
                        else
                        {
                            if (havePct)
                            {
                                error = "targets: duplicate field percent";
                                return false;
                            }
                            if (!TryParsePercent(p.Value, out double parsed))
                            {
                                error = "targets.percent: finite number 0..100 expected";
                                return false;
                            }
                            pct = parsed;
                            havePct = true;
                        }
                    }
                    if (!haveCh || ch == null || !IsValidChannelId(ch))
                    {
                        error = "targets.channel: invalid identifier";
                        return false;
                    }
                    if (!havePct || pct == null)
                    {
                        error = "targets.percent is required";
                        return false;
                    }
                    if (!seen.Add(ch))
                    {
                        error = "targets: duplicate channel";
                        return false;
                    }
                    list.Add(new FanTarget { Channel = ch, Percent = pct.Value });
                }
                req.Targets = list;
            }
            else if (cmd == "set_auto")
            {
                string channel = "*";
                if (props.TryGetValue("channel", out var chEl))
                {
                    if (chEl.ValueKind != JsonValueKind.String)
                    {
                        error = "channel must be a string";
                        return false;
                    }
                    channel = chEl.GetString() ?? "";
                    if (channel != "*" && !IsValidChannelId(channel))
                    {
                        error = "channel: invalid identifier";
                        return false;
                    }
                }
                req.Channel = channel;
            }
            else if (cmd == "gpu_power_limit")
            {
                if (props.TryGetValue("watts", out var wEl) && wEl.ValueKind != JsonValueKind.Null)
                {
                    if (wEl.ValueKind != JsonValueKind.Number || !wEl.TryGetDouble(out double w) || !double.IsFinite(w) || w < 0 || w > 2000)
                    {
                        error = "watts: finite number 0..2000 expected";
                        return false;
                    }
                    req.Watts = w;
                }
            }
            else if (cmd == "gpu_fan")
            {
                if (props.TryGetValue("percent", out var pEl) && pEl.ValueKind != JsonValueKind.Null)
                {
                    if (!TryParsePercent(pEl, out double pct))
                    {
                        error = "percent: finite number 0..100 expected";
                        return false;
                    }
                    req.Percent = pct;
                }
            }
            request = req;
            return true;
        }
    }

    private static bool TryParsePercent(JsonElement value, out double percent)
    {
        percent = 0;
        if (value.ValueKind != JsonValueKind.Number) return false;
        if (!value.TryGetDouble(out double d)) return false;
        if (!double.IsFinite(d) || d < 0 || d > 100) return false;
        percent = d;
        return true;
    }

    internal static bool IsValidChannelId(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > FanProtocol.MaxChannelIdLength) return false;
        foreach (char c in id)
        {
            bool ok = char.IsLetterOrDigit(c) || c is '/' or '_' or '-' or '.' or '#' or ':' or ' ';
            if (!ok) return false;
        }
        return true;
    }
}

/// <summary>
/// Чтение одной строки (до '\n') из потока с ограничением длины; строгий UTF-8.
/// Буферизует остаток, поэтому безопасен при сколь угодно дробных чтениях.
/// </summary>
internal sealed class FanLineReader
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly Stream _stream;
    private readonly int _maxBytes;
    private readonly byte[] _buf = new byte[4096];
    private int _start;
    private int _end;

    public FanLineReader(Stream stream, int maxBytes)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _maxBytes = Math.Max(1, maxBytes);
    }

    public async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        using var line = new MemoryStream(256);
        while (true)
        {
            if (_start < _end)
            {
                int nl = Array.IndexOf(_buf, (byte)'\n', _start, _end - _start);
                int chunkEnd = nl >= 0 ? nl : _end;
                int len = chunkEnd - _start;
                if (line.Length + len > _maxBytes)
                    throw new InvalidDataException("protocol line is too long");
                line.Write(_buf, _start, len);
                if (nl >= 0)
                {
                    _start = nl + 1;
                    return Decode(line);
                }
                _start = _end = 0;
            }
            int n = await _stream.ReadAsync(_buf.AsMemory(0, _buf.Length), ct).ConfigureAwait(false);
            if (n <= 0)
            {
                if (line.Length == 0) return null;
                return Decode(line);
            }
            _start = 0;
            _end = n;
        }
    }

    private static string Decode(MemoryStream line)
    {
        byte[] bytes = line.ToArray();
        try
        {
            return StrictUtf8.GetString(bytes).TrimEnd('\r');
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException("invalid UTF-8 in protocol line");
        }
    }
}

internal static class FanPipeIo
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static async Task WriteLineAsync(Stream stream, string line, CancellationToken ct)
    {
        byte[] bytes = Utf8NoBom.GetBytes(line + "\n");
        await stream.WriteAsync(bytes.AsMemory(0, bytes.Length), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }
}
