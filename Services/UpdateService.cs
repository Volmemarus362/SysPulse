using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace SysPulse.Services;

public sealed record UpdateAsset(string Name, string DownloadUrl, long Size);

public sealed class UpdateCheckResult
{
    public bool Ok { get; init; }
    public string Message { get; init; } = "";
    public Version CurrentVersion { get; init; } = new(0, 0);
    public Version? LatestVersion { get; init; }
    public bool UpdateAvailable { get; init; }
    public string? ReleaseTitle { get; init; }
    public string? ReleaseNotes { get; init; }
    public string? ReleaseUrl { get; init; }
    public UpdateAsset? Installer { get; init; }
    public UpdateAsset? Checksums { get; init; }
    public string CurrentText => Format(CurrentVersion);
    public string LatestText => LatestVersion == null ? "—" : Format(LatestVersion);
    public static string Format(Version v) => $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
}

/// <summary>
/// Проверка обновлений в публичном GitHub Releases и загрузка установщика с проверкой SHA-256.
/// Сетевые ошибки возвращаются как понятный результат, а не как исключение в UI.
/// </summary>
public static class UpdateService
{
    public const string Repository = "Volmemarus362/SysPulse";
    public const string ReleasesPage = "https://github.com/" + Repository + "/releases";
    public const string LatestReleaseApi = "https://api.github.com/repos/" + Repository + "/releases/latest";
    private static readonly HttpClient Http = CreateClient();
    public static Version CurrentVersion => typeof(UpdateService).Assembly.GetName().Version ?? new Version(2, 0);

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("SysPulse-Updater/1.0");
        c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        c.DefaultRequestHeaders.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        return c;
    }

    public static async Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await Http.GetAsync(LatestReleaseApi, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests &&
                resp.Headers.TryGetValues("X-RateLimit-Remaining", out var remain) && string.Join("", remain).Trim() == "0")
            {
                return Fail(CurrentVersion, "GitHub временно ограничил число проверок. Попробуйте позже или откройте страницу релизов.");
            }
            if (!resp.IsSuccessStatusCode)
                return Fail(CurrentVersion, $"GitHub вернул ошибку {(int)resp.StatusCode}. Проверьте подключение к интернету и повторите.");
            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseReleaseJson(json, CurrentVersion);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (TaskCanceledException)
        {
            return Fail(CurrentVersion, "GitHub не ответил вовремя. Проверьте интернет и повторите проверку.");
        }
        catch (HttpRequestException ex)
        {
            return Fail(CurrentVersion, "Нет связи с GitHub: " + ex.Message);
        }
        catch (Exception ex)
        {
            return Fail(CurrentVersion, "Не удалось проверить обновления: " + ex.Message);
        }
    }

    /// <summary>Разбор ответа GitHub Releases API. Отдельная чистая функция для тестируемости.</summary>
    public static UpdateCheckResult ParseReleaseJson(string json, Version currentVersion)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
            if (!TryParseTag(tag, out var latest))
                return Fail(currentVersion, $"Не удалось распознать версию последнего релиза ({tag}).");
            string title = root.TryGetProperty("name", out var n) ? n.GetString() ?? tag : tag;
            string notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
            string url = root.TryGetProperty("html_url", out var h) ? h.GetString() ?? ReleasesPage : ReleasesPage;
            UpdateAsset? installer = null, checksums = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    string name = a.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
                    string dl = a.TryGetProperty("browser_download_url", out var ad) ? ad.GetString() ?? "" : "";
                    long size = a.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var len) ? len : 0;
                    if (dl.Length == 0) continue;
                    if (name.StartsWith("SysPulse-Setup-", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        installer ??= new UpdateAsset(name, dl, size);
                    else if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                        checksums = new UpdateAsset(name, dl, size);
                }
            }
            bool newer = latest > Normalize(currentVersion);
            string msg = newer
                ? $"Доступна новая версия {UpdateCheckResult.Format(latest)} (у вас {UpdateCheckResult.Format(currentVersion)})."
                : $"У вас установлена последняя версия {UpdateCheckResult.Format(currentVersion)}.";
            return new UpdateCheckResult
            {
                Ok = true, Message = msg, CurrentVersion = Normalize(currentVersion), LatestVersion = latest,
                UpdateAvailable = newer, ReleaseTitle = title, ReleaseNotes = notes, ReleaseUrl = url,
                Installer = installer, Checksums = checksums,
            };
        }
        catch (JsonException ex)
        {
            return Fail(currentVersion, "GitHub прислал неожиданный ответ: " + ex.Message);
        }
    }

    public static bool TryParseTag(string tag, out Version version)
    {
        string s = (tag ?? "").Trim().TrimStart('v', 'V');
        int dash = s.IndexOfAny(new[] { '-', '+' });
        if (dash >= 0) s = s[..dash];
        if (Version.TryParse(s, out var parsed)) { version = Normalize(parsed); return true; }
        version = new Version(0, 0);
        return false;
    }

    private static Version Normalize(Version v) => new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));
    private static UpdateCheckResult Fail(Version current, string message) => new() { Ok = false, Message = message, CurrentVersion = Normalize(current) };

    /// <summary>Скачивает установщик во временную папку и сверяет SHA-256 с SHA256SUMS.txt релиза.</summary>
    public static async Task<string> DownloadInstallerAsync(UpdateCheckResult info, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (info.Installer == null) throw new InvalidOperationException("В последнем релизе пока нет EXE-установщика. Откройте страницу релиза.");
        if (info.Checksums == null) throw new InvalidOperationException("В релизе отсутствует SHA256SUMS.txt — загрузка без проверки целостности отменена.");
        string dir = Path.Combine(Path.GetTempPath(), "SysPulse", "Updates");
        Directory.CreateDirectory(dir);
        string target = Path.Combine(dir, Path.GetFileName(info.Installer.Name));
        string part = target + ".part";

        string sums = await Http.GetStringAsync(info.Checksums.DownloadUrl, ct).ConfigureAwait(false);
        string? expected = null;
        foreach (string raw in sums.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length < 66) continue;
            string hash = line[..64];
            string file = line[64..].TrimStart(' ', '*').Trim();
            if (Path.GetFileName(file).Equals(Path.GetFileName(info.Installer.Name), StringComparison.OrdinalIgnoreCase) &&
                hash.All(Uri.IsHexDigit)) { expected = hash.ToLowerInvariant(); break; }
        }
        if (expected == null) throw new InvalidOperationException("В SHA256SUMS.txt нет контрольной суммы установщика.");

        try
        {
            using var resp = await Http.GetAsync(info.Installer.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? info.Installer.Size;
            await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                long done = 0;
                int read;
                while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    done += read;
                    if (total > 0) progress?.Report(Math.Clamp((double)done / total, 0, 1) * 100.0);
                }
            }
            string actual;
            await using (var fs = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true))
                actual = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false)).ToLowerInvariant();
            if (!string.Equals(actual, expected, StringComparison.Ordinal))
            {
                try { File.Delete(part); } catch { }
                throw new InvalidOperationException("SHA-256 скачанного установщика не совпал с суммой из релиза. Установка отменена.");
            }
            File.Move(part, target, true);
            return target;
        }
        catch
        {
            try { if (File.Exists(part)) File.Delete(part); } catch { }
            throw;
        }
    }

    /// <summary>After 2 seconds, runs the installer silently. Used after SysPulse exits. Installer relaunches SysPulse via /RUN=1.</summary>
    public static void ScheduleInstaller(string installerPath)
    {
        string exe = Path.GetFullPath(installerPath);
        if (!File.Exists(exe)) throw new FileNotFoundException("Установщик не найден", exe);
        string args = $"/d /s /c \"ping -n 3 127.0.0.1 >nul & \"\"{exe}\"\" /SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /RUN\"";
        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe", Arguments = args, UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
        });
    }

    public static string NotesPreview(UpdateCheckResult info, int maxChars = 2600)
    {
        string notes = (info.ReleaseNotes ?? "").Replace("\r\n", "\n").Trim();
        if (notes.Length > maxChars) notes = notes[..maxChars].TrimEnd() + "…";
        return notes;
    }
}
