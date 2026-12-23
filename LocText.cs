using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SysPulse;

/// <summary>
/// Текст сервиса, который переводится в момент показа, а не в момент создания: хранит русский ключ и аргументы.
/// Благодаря этому статусы, журнал алертов, разбор сессий и ответы помощника (он живёт в отдельном процессе
/// и не знает языка интерфейса) меняют язык сразу вместе с окном.
/// Обычная строка неявно превращается в <see cref="LocText"/>, а <see cref="LocText"/> — в перевод на текущий язык.
/// </summary>
[JsonConverter(typeof(LocTextJsonConverter))]
public readonly struct LocText : IEquatable<LocText>
{
    private readonly string? _key;
    private readonly object?[]? _args;

    public LocText(string? key, params object?[] args)
    {
        _key = key;
        _args = args is { Length: > 0 } ? args : null;
    }

    public static readonly LocText Empty = default;

    /// <summary>Русский текст-ключ словаря (для сообщений без аргументов совпадает с русским текстом).</summary>
    public string Key => _key ?? "";
    public IReadOnlyList<object?> Args => _args ?? Array.Empty<object?>();
    public bool IsEmpty => string.IsNullOrEmpty(_key);
    /// <summary>Длина и поиск — по тексту на текущем языке, как у обычной строки.</summary>
    public int Length => ToString().Length;
    public bool Contains(string value, StringComparison comparison = StringComparison.Ordinal) => ToString().Contains(value, comparison);

    /// <summary>Текст на текущем языке интерфейса.</summary>
    public override string ToString() => _args == null ? Loc.T(Key) : Loc.Format(Key, _args);

    /// <summary>Сообщение исключения: переводимое, если его создал SysPulse, и как есть — если его дала система.</summary>
    public static LocText From(Exception ex) => ex is LocException own ? own.Text : new LocText(ex.Message);

    /// <summary>Склеивает части в один текст; каждая часть переводится отдельно.</summary>
    public static LocText Join(string separator, IEnumerable<LocText> parts)
    {
        var args = parts.Where(p => !p.IsEmpty).Select(p => (object?)p).ToArray();
        if (args.Length == 0) return Empty;
        string escaped = separator.Replace("{", "{{").Replace("}", "}}");
        return new LocText(string.Join(escaped, Enumerable.Range(0, args.Length).Select(i => "{" + i.ToString(CultureInfo.InvariantCulture) + "}")), args);
    }

    public static implicit operator LocText(string? key) => new(key);
    public static implicit operator string(LocText text) => text.ToString();

    public bool Equals(LocText other) => string.Equals(Key, other.Key, StringComparison.Ordinal) && Args.SequenceEqual(other.Args);
    public override bool Equals(object? obj) => obj is LocText other && Equals(other);
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Key);
    public static bool operator ==(LocText a, LocText b) => a.Equals(b);
    public static bool operator !=(LocText a, LocText b) => !a.Equals(b);
}

/// <summary>Исключение с переводимым текстом: <see cref="Exception.Message"/> всегда на текущем языке интерфейса.</summary>
public sealed class LocException : InvalidOperationException
{
    public LocText Text { get; }
    public LocException(LocText text, Exception? inner = null) : base(null, inner) => Text = text;
    public override string Message => Text.ToString();
}

/// <summary>Без аргументов — обычная строка (совместимо со старыми файлами и помощником), с аргументами — {"k": ключ, "a": [...]}.</summary>
public sealed class LocTextJsonConverter : JsonConverter<LocText>
{
    private const int MaxDepth = 4;

    public override bool HandleNull => true;

    public override LocText Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        return FromElement(doc.RootElement, 0);
    }

    private static LocText FromElement(JsonElement e, int depth)
    {
        if (e.ValueKind == JsonValueKind.String) return new LocText(e.GetString());
        if (e.ValueKind != JsonValueKind.Object || depth >= MaxDepth) return LocText.Empty;
        string key = e.TryGetProperty("k", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() ?? "" : "";
        if (!e.TryGetProperty("a", out var a) || a.ValueKind != JsonValueKind.Array) return new LocText(key);
        var args = new List<object?>(a.GetArrayLength());
        foreach (var item in a.EnumerateArray())
        {
            args.Add(item.ValueKind switch
            {
                JsonValueKind.String => item.GetString(),
                JsonValueKind.Number => item.TryGetInt64(out long n) ? n : item.GetDouble(),
                JsonValueKind.Object => FromElement(item, depth + 1),
                _ => null,
            });
        }
        return new LocText(key, args.ToArray());
    }

    public override void Write(Utf8JsonWriter writer, LocText value, JsonSerializerOptions options)
    {
        if (value.Args.Count == 0) { writer.WriteStringValue(value.Key); return; }
        writer.WriteStartObject();
        writer.WriteString("k", value.Key);
        writer.WriteStartArray("a");
        foreach (var arg in value.Args)
        {
            switch (arg)
            {
                case null: writer.WriteNullValue(); break;
                case LocText nested: Write(writer, nested, options); break;
                case int i: writer.WriteNumberValue(i); break;
                case long l: writer.WriteNumberValue(l); break;
                case double d when double.IsFinite(d): writer.WriteNumberValue(d); break;
                default: writer.WriteStringValue(Convert.ToString(arg, CultureInfo.InvariantCulture)); break;
            }
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }
}

/// <summary>Для выгрузки наружу (JSON-экспорт отчётов): сразу готовый текст на языке интерфейса.</summary>
public sealed class LocTextPlainJsonConverter : JsonConverter<LocText>
{
    public override LocText Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => new(reader.GetString());
    public override void Write(Utf8JsonWriter writer, LocText value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
}
