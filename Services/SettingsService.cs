using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.IO;

namespace SysPulse.Services;

/// <summary>
/// Хранит настройки рядом с пользователем. Если основной каталог недоступен для записи
/// (ограниченные права, песочница, портативный запуск), сохраняет в следующий доступный:
/// %APPDATA%\SysPulse → %LOCALAPPDATA%\SysPulse → <папка с exe>\data.
/// При загрузке выбирает самый свежий читаемый файл, поэтому настройки не теряются
/// между запусками и не перекрываются старым файлом в Roaming.
/// </summary>
public sealed class SettingsService
{
    private const string FileName = "settings.json";

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly List<string> _directories = new();

    /// <summary>Основной каталог настроек (для совместимости и диагностики).</summary>
    public string DirectoryPath => _directories[0];
    public string FilePath => Path.Combine(DirectoryPath, FileName);
    public IReadOnlyList<string> CandidateDirectories => _directories;
    public string? LoadedFromPath { get; private set; }
    public string? LastSavePath { get; private set; }
    public string? LastError { get; private set; }
    /// <summary>Что случилось с файлом настроек при загрузке — для сообщения пользователю. Пусто, если всё прочиталось.</summary>
    public LocText LoadProblem { get; private set; }

    // Файл, который существует, но не прочитался: перед первой записью поверх него делаем копию.
    private string? _unreadPath;
    // Каталог, из которого прочитан действующий профиль. Туда и сохраняем в первую очередь:
    // иначе при нескольких копиях (Roaming и портативный data рядом с exe) чтение брало бы
    // свежий файл из одного каталога, а запись уходила в другой и профили расходились.
    private string? _loadedDirectory;

    internal SettingsService(IEnumerable<string> directories)
    {
        foreach (string directory in directories) AddCandidate(directory);
    }

    public SettingsService()
    {
        // SYSPULSE_DATA_DIR — изолированный профиль (портативный режим и автотесты).
        // Он намеренно исключительный: тестовый экземпляр не трогает основные настройки.
        string? customDir = Environment.GetEnvironmentVariable("SYSPULSE_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(customDir))
        {
            AddCandidate(Path.GetFullPath(customDir));
            return;
        }
        AddCandidate(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SysPulse"));
        AddCandidate(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SysPulse"));
        AddCandidate(Path.Combine(AppContext.BaseDirectory, "data"));
    }

    private void AddCandidate(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return;
        try
        {
            string full = Path.GetFullPath(directory);
            if (!_directories.Contains(full, StringComparer.OrdinalIgnoreCase)) _directories.Add(full);
        }
        catch { }
    }

    public bool HasAnySavedSettings => _directories.Any(d => File.Exists(Path.Combine(d, FileName)));

    public AppSettings Load()
    {
        LoadedFromPath = null;
        LastError = null;
        LoadProblem = LocText.Empty;
        _unreadPath = null;
        _loadedDirectory = null;

        // Сначала пробуем самый свежий файл. Повреждённый или недоступный файл пропускаем
        // и переходим к следующему кандидату, а не сбрасываем настройки сразу.
        var candidates = new List<(string Path, DateTime Modified)>();
        foreach (var dir in _directories)
        {
            string path = Path.Combine(dir, FileName);
            try
            {
                if (File.Exists(path)) candidates.Add((path, File.GetLastWriteTimeUtc(path)));
            }
            catch (Exception ex) { LastError = ex.Message; }
        }

        foreach (var candidate in candidates.OrderByDescending(c => c.Modified))
        {
            try
            {
                string json = ReadWithRetry(candidate.Path);
                var loaded = Parse(json, out var dropped);
                loaded.Normalize();
                LoadedFromPath = candidate.Path;
                _loadedDirectory = Path.GetDirectoryName(candidate.Path);
                if (dropped.Count > 0)
                {
                    string copy = BackUp(candidate.Path);
                    LoadProblem = new LocText("Часть настроек не прочиталась и сброшена: {0}. Копия прежнего файла: {1}", string.Join(", ", dropped), copy);
                    // Иначе та же копия и то же сообщение появлялись бы при каждом запуске.
                    if (copy != "—") Save(loaded);
                }
                return loaded;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                TryLog($"не удалось прочитать {candidate.Path}: {ex.Message}");
                if (ex is JsonException) LoadProblem = new LocText("Файл настроек повреждён, загружены запасные значения. Его копия: {0}", BackUp(candidate.Path));
                else
                {
                    _unreadPath = candidate.Path;
                    LoadProblem = new LocText("Файл настроек сейчас недоступен, загружены запасные значения: {0}", ex.Message);
                }
            }
        }

        var defaults = new AppSettings();
        defaults.Normalize();
        return defaults;
    }

    /// <summary>Файл бывает кратко занят антивирусом или синхронизацией — это не повод сбрасывать настройки.</summary>
    private static string ReadWithRetry(string path)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { return File.ReadAllText(path); }
            catch (IOException) when (attempt < 5) { Thread.Sleep(100 * attempt); }
        }
    }

    /// <summary>
    /// Читает настройки. Если испорчено отдельное значение (правка руками, файл от другой версии),
    /// теряется только оно, а не весь файл. Полностью нечитаемый файл — <see cref="JsonException"/>.
    /// </summary>
    internal static AppSettings Parse(string json, out List<string> dropped)
    {
        dropped = new List<string>();
        try
        {
            if (JsonSerializer.Deserialize<AppSettings>(json, Options) is { } whole) return whole;
            throw new JsonException("null");
        }
        catch (JsonException)
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw;
            var result = new AppSettings();
            var known = typeof(AppSettings).GetProperties()
                .Where(p => p.SetMethod is { IsPublic: true } && !Attribute.IsDefined(p, typeof(System.Text.Json.Serialization.JsonIgnoreAttribute)))
                .ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var item in doc.RootElement.EnumerateObject())
            {
                if (!known.TryGetValue(item.Name, out var property)) continue;
                try { property.SetValue(result, item.Value.Deserialize(property.PropertyType, Options)); }
                catch (JsonException) { dropped.Add(item.Name); }
            }
            return result;
        }
    }

    private static string BackUp(string path)
    {
        string copy = path + ".bad-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        try { File.Copy(path, copy, overwrite: true); return copy; }
        catch (Exception ex) { TryLog($"не удалось скопировать {path}: {ex.Message}"); return "—"; }
    }

    public bool Save(AppSettings settings)
    {
        LastSavePath = null;
        LastError = null;
        string json;
        try { json = JsonSerializer.Serialize(settings, Options); }
        catch (Exception ex)
        {
            LastError = ex.Message;
            TryLog("сериализация: " + ex.Message);
            return false;
        }

        foreach (var dir in SaveOrder())
        {
            string tmp = Path.Combine(dir, FileName + "." + Environment.ProcessId + ".tmp");
            try
            {
                Directory.CreateDirectory(dir);
                // Пишем во временный файл в том же каталоге, затем атомарно заменяем основной:
                // сбой питания или закрытие окна посреди записи не оставит обрезанный JSON.
                File.WriteAllText(tmp, json, Utf8NoBom);
                if (_unreadPath != null)
                {
                    if (string.Equals(_unreadPath, Path.Combine(dir, FileName), StringComparison.OrdinalIgnoreCase)) BackUp(_unreadPath);
                    _unreadPath = null;
                }
                File.Move(tmp, Path.Combine(dir, FileName), overwrite: true);
                LastSavePath = Path.Combine(dir, FileName);
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                TryLog($"не удалось сохранить в {dir}: {ex.Message}");
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
        return false;
    }

    /// <summary>Каталог, откуда прочитан профиль, пробуем первым; остальные — запасные.</summary>
    private IEnumerable<string> SaveOrder()
    {
        if (_loadedDirectory == null) return _directories;
        return new[] { _loadedDirectory }
            .Concat(_directories.Where(d => !string.Equals(d, _loadedDirectory, StringComparison.OrdinalIgnoreCase)));
    }

    private static void TryLog(string message)
    {
        try
        {
            string log = Path.Combine(Path.GetTempPath(), "SysPulse-settings.log");
            File.AppendAllText(log, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}", Utf8NoBom);
        }
        catch { }
    }
}
