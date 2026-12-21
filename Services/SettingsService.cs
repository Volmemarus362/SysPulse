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

    public SettingsService()
    {
        // SYSPULSE_DATA_DIR — изолированный профиль (портативный режим и автотесты).
        // Он намеренно исключительный: тестовый экземпляр не трогает основные настройки.
        string? customDir = Environment.GetEnvironmentVariable("SYSPULSE_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(customDir))
        {
            AddCandidate(Path.GetFullPath(customDir));
        }
        else
        {
            AddCandidate(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SysPulse"));
            AddCandidate(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SysPulse"));
            AddCandidate(Path.Combine(AppContext.BaseDirectory, "data"));
        }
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
                string json = File.ReadAllText(candidate.Path);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, Options);
                if (loaded == null) continue;
                loaded.Normalize();
                LoadedFromPath = candidate.Path;
                return loaded;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                TryLog($"не удалось прочитать {candidate.Path}: {ex.Message}");
            }
        }

        var defaults = new AppSettings();
        defaults.Normalize();
        return defaults;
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

        foreach (var dir in _directories)
        {
            string tmp = Path.Combine(dir, FileName + "." + Environment.ProcessId + ".tmp");
            try
            {
                Directory.CreateDirectory(dir);
                // Пишем во временный файл в том же каталоге, затем атомарно заменяем основной:
                // сбой питания или закрытие окна посреди записи не оставит обрезанный JSON.
                File.WriteAllText(tmp, json, Utf8NoBom);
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
