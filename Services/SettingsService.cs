using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.IO;

namespace PulseEye.Services;

/// <summary>
/// Хранит настройки рядом с пользователем. Если основной каталог недоступен для записи
/// (ограниченные права, песочница, портативный запуск), сохраняет в следующий доступный:
/// %APPDATA%\PulseEye → %LOCALAPPDATA%\PulseEye → <папка с exe>\data.
/// При загрузке выбирает самый свежий профиль по собственному штампу SavedAtUtc (у старых
/// файлов — по времени изменения), поэтому настройки не теряются между запусками и не
/// перекрываются старым файлом в Roaming.
/// Профиль прежнего имени приложения (SysPulse) читается только как запасной вариант, если
/// профиля PulseEye ещё нет, и при первом запуске переносится в %APPDATA%\PulseEye.
/// </summary>
public sealed class SettingsService
{
    private const string FileName = "settings.json";
    // Имена каталогов и системных объектов прежнего бренда. Это исторические данные для миграции,
    // а не текущие имена приложения, поэтому они намеренно не заменяются на PulseEye.
    private const string LegacyFolderName = "SysPulse";
    private static readonly string[] LegacyDataFiles = { "session-reports.json", "power-plan.restore", "gpu-power-limit.restore" };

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
    private readonly List<string> _legacyDirectories = new();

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
        : this(directories, Array.Empty<string>())
    {
    }

    // Для тестов: явные каталоги текущего профиля и каталоги прежнего имени (только для чтения).
    internal SettingsService(IEnumerable<string> directories, IEnumerable<string> legacyDirectories)
    {
        foreach (string directory in directories) AddCandidate(directory);
        foreach (string directory in legacyDirectories) AddLegacy(directory);
    }

    public SettingsService()
    {
        // PULSEEYE_DATA_DIR — изолированный профиль (портативный режим и автотесты).
        // Он намеренно исключительный: тестовый экземпляр не трогает основные настройки.
        string? customDir = Environment.GetEnvironmentVariable("PULSEEYE_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(customDir))
        {
            AddCandidate(Path.GetFullPath(customDir));
            return;
        }
        AddCandidate(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PulseEye"));
        AddCandidate(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PulseEye"));
        AddCandidate(Path.Combine(AppContext.BaseDirectory, "data"));
        // Профиль прежнего имени приложения: читаем, только если профиля PulseEye ещё нет.
        AddLegacy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), LegacyFolderName));
        AddLegacy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), LegacyFolderName));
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

    private void AddLegacy(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return;
        try
        {
            string full = Path.GetFullPath(directory);
            if (!_directories.Contains(full, StringComparer.OrdinalIgnoreCase) && !_legacyDirectories.Contains(full, StringComparer.OrdinalIgnoreCase))
                _legacyDirectories.Add(full);
        }
        catch { }
    }

    public bool HasAnySavedSettings => _directories.Concat(_legacyDirectories).Any(d => File.Exists(Path.Combine(d, FileName)));

    public AppSettings Load()
    {
        LoadedFromPath = null;
        LastError = null;
        LoadProblem = LocText.Empty;
        _unreadPath = null;
        _loadedDirectory = null;

        // Сначала ищем профиль текущего имени, и только если его нет вовсе — профиль SysPulse,
        // оставшийся от прежней версии. Старый каталог никогда не перекрывает новый профиль:
        // даже если файл PulseEye старше, он принадлежит действующей версии и важнее.
        return LoadFrom(_directories) ?? LoadFrom(_legacyDirectories) ?? Defaults();
    }

    private static AppSettings Defaults()
    {
        var defaults = new AppSettings();
        defaults.Normalize();
        return defaults;
    }

    // Возвращает null, только если в этих каталогах нет ни одного settings.json (тогда можно
    // пробовать следующий набор каталогов). Если файлы есть, но ни один не прочитался, это
    // проблема профиля: возвращаем запасные значения с сообщением, а не подсовываем чужой старый профиль.
    private AppSettings? LoadFrom(List<string> directories)
    {
        if (directories.Count == 0) return null;
        // Читаем все существующие файлы. Повреждённый или недоступный пропускаем, а не
        // сбрасываем настройки сразу: если рядом есть читаемый профиль, работаем с ним.
        var candidates = new List<(string Path, DateTime Modified)>();
        foreach (var dir in directories)
        {
            string path = Path.Combine(dir, FileName);
            try
            {
                if (File.Exists(path)) candidates.Add((path, File.GetLastWriteTimeUtc(path)));
            }
            catch (Exception ex) { LastError = ex.Message; }
        }
        if (candidates.Count == 0) return null;

        // Свежесть определяем по собственному штампу профиля SavedAtUtc. Время изменения файла
        // ненадёжно: копирование, синхронизация и переустановка его меняют, и после перезагрузки
        // старый профиль в Roaming мог «перебить» более новый файл из запасного каталога.
        // Профили без штампа (от старых версий) сравниваем по времени изменения файла.
        var readable = new List<(string Path, AppSettings Settings, List<string> Dropped, DateTime Stamp, DateTime Modified)>();
        (string Path, Exception Error, DateTime Modified)? failed = null;
        foreach (var candidate in candidates)
        {
            try
            {
                string json = ReadWithRetry(candidate.Path);
                var loaded = Parse(json, out var dropped);
                loaded.Normalize();
                DateTime stamp = loaded.SavedAtUtc?.ToUniversalTime() ?? candidate.Modified;
                readable.Add((candidate.Path, loaded, dropped, stamp, candidate.Modified));
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                TryLog($"не удалось прочитать {candidate.Path}: {ex.Message}");
                // Для сообщения пользователю важнее самый свежий по времени файла из нечитаемых.
                if (failed == null || candidate.Modified > failed.Value.Modified)
                    failed = (candidate.Path, ex, candidate.Modified);
            }
        }

        if (readable.Count == 0)
        {
            if (failed is { } bad)
            {
                if (bad.Error is JsonException) LoadProblem = new LocText("Файл настроек повреждён, загружены запасные значения. Его копия: {0}", BackUp(bad.Path));
                else
                {
                    _unreadPath = bad.Path;
                    LoadProblem = new LocText("Файл настроек сейчас недоступен, загружены запасные значения: {0}", bad.Error.Message);
                }
            }
            return Defaults();
        }

        // OrderByDescending устойчив: при равных штампах побеждает каталог, стоящий раньше
        // (Roaming — основной), а не случайный порядок файловой системы.
        var best = readable.OrderByDescending(r => r.Stamp).First();
        LoadedFromPath = best.Path;
        _loadedDirectory = Path.GetDirectoryName(best.Path);
        Diag($"загружен профиль {best.Path} (штамп {best.Stamp:O}, файл изменён {best.Modified:O}); файлов {candidates.Count}, прочитано {readable.Count}"
            + (_legacyDirectories.Contains(_loadedDirectory ?? "", StringComparer.OrdinalIgnoreCase) ? "; профиль прежнего имени приложения" : "")
            + (failed is { } fail ? $"; не прочитан {fail.Path}: {fail.Error.Message}" : ""));

        // Если не прочитался файл, который по времени файла свежее выбранного, сообщаем об этом:
        // возможно, в нём были более новые настройки. Более старые сбои только пишем в журнал.
        if (failed is { } problem && problem.Modified > best.Modified && LoadProblem.IsEmpty)
        {
            if (problem.Error is JsonException) LoadProblem = new LocText("Файл настроек повреждён, загружены запасные значения. Его копия: {0}", BackUp(problem.Path));
            else
            {
                _unreadPath = problem.Path;
                LoadProblem = new LocText("Файл настроек сейчас недоступен, загружены запасные значения: {0}", problem.Error.Message);
            }
        }

        if (best.Dropped.Count > 0)
        {
            string copy = BackUp(best.Path);
            LoadProblem = new LocText("Часть настроек не прочиталась и сброшена: {0}. Копия прежнего файла: {1}", string.Join(", ", best.Dropped), copy);
            // Иначе та же копия и то же сообщение появлялись бы при каждом запуске.
            if (copy != "—") Save(best.Settings);
        }
        return best.Settings;
    }

    /// <summary>
    /// Закрепляет действующий профиль в основном каталоге (первый кандидат), если он прочитан
    /// из запасного. Иначе сохранения уходят в запасной файл, а после перезагрузки старый файл
    /// в основном каталоге может снова оказаться свежее (или равнее) и профили разойдутся.
    /// При неудаче остаёмся на рабочем каталоге — настройки продолжат сохраняться туда.
    /// </summary>
    public bool TryUsePrimary(AppSettings settings)
    {
        if (_loadedDirectory == null || _directories.Count == 0) return false;
        string primary = _directories[0];
        if (string.Equals(_loadedDirectory, primary, StringComparison.OrdinalIgnoreCase)) return true;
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
        if (TrySaveTo(primary, json))
        {
            _loadedDirectory = primary;
            Diag($"профиль перенесён в основной каталог {primary} (был {LoadedFromPath})");
            return true;
        }
        Diag($"не удалось перенести профиль в основной каталог {primary}: {LastError}");
        return false;
    }

    /// <summary>
    /// Переносит из каталогов прежнего имени (SysPulse) историю игровых сессий и файлы
    /// восстановления питания/лимита ГП в действующий каталог PulseEye. settings.json переносит
    /// <see cref="TryUsePrimary"/>; старые файлы не удаляются и остаются резервной копией.
    /// </summary>
    public void MigrateLegacyFiles()
    {
        if (_directories.Count == 0 || _legacyDirectories.Count == 0) return;
        // Целевой каталог — тот, куда реально сохраняются настройки (загруженный или основной).
        string target = _directories.FirstOrDefault(d => string.Equals(d, _loadedDirectory, StringComparison.OrdinalIgnoreCase)) ?? _directories[0];
        foreach (string name in LegacyDataFiles)
        {
            string dest = Path.Combine(target, name);
            try { if (File.Exists(dest)) continue; } catch { continue; }
            foreach (string legacy in _legacyDirectories)
            {
                string src = Path.Combine(legacy, name);
                try
                {
                    if (!File.Exists(src)) continue;
                    Directory.CreateDirectory(target);
                    File.Copy(src, dest, overwrite: false);
                    Diag($"перенесён {name} из {src} в {dest}");
                    break;
                }
                catch (Exception ex) { TryLog($"не удалось перенести {src}: {ex.Message}"); }
            }
        }
    }

    /// <summary>Файл бывает кратко занят антивирусом или синхронизацией — это не повод сбрасывать настройки.</summary>
    private static string ReadWithRetry(string path)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { return File.ReadAllText(path); }
            catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < 5) { Thread.Sleep(100 * attempt); }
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
        // Штамп — единственный надёжный признак свежести профиля: время файла меняют
        // копирование, синхронизация и переустановка, а штамп меняется только при сохранении.
        settings.SavedAtUtc = DateTime.UtcNow;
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
            if (TrySaveTo(dir, json)) return true;
        }
        return false;
    }

    private bool TrySaveTo(string dir, string json)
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
            return false;
        }
    }

    /// <summary>Каталог, откуда прочитан профиль, пробуем первым; остальные — запасные.</summary>
    private IEnumerable<string> SaveOrder()
    {
        if (_loadedDirectory == null) return _directories;
        // Профиль прежнего имени только читаем: сохранения всегда уходят в каталоги PulseEye.
        if (_legacyDirectories.Contains(_loadedDirectory, StringComparer.OrdinalIgnoreCase)) return _directories;
        return new[] { _loadedDirectory }
            .Concat(_directories.Where(d => !string.Equals(d, _loadedDirectory, StringComparison.OrdinalIgnoreCase)));
    }

    private static void TryLog(string message)
    {
        try
        {
            string log = Path.Combine(Path.GetTempPath(), "PulseEye-settings.log");
            File.AppendAllText(log, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}", Utf8NoBom);
        }
        catch { }
        Diag(message);
    }

    // Отдельный журнал рядом с autostart.log: TEMP у бут-процесса может быть недоступен,
    // а LocalAppData\PulseEye — тот каталог, куда пишет и автослужба.
    private static void Diag(string message)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PulseEye");
            Directory.CreateDirectory(dir);
            string log = Path.Combine(dir, "settings.log");
            try
            {
                var info = new FileInfo(log);
                if (info.Exists && info.Length > 64 * 1024) File.Delete(log);
            }
            catch { }
            File.AppendAllText(log, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}", Utf8NoBom);
        }
        catch { }
    }
}
