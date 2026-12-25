using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace PulseEye.Services;

public sealed record UpdateAsset(string Name, string DownloadUrl, long Size);

public sealed class UpdateCheckResult
{
    public bool Ok { get; init; }
    public LocText Message { get; init; }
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
    public const string Repository = "Volmemarus362/PulseEye";
    public const string ReleasesPage = "https://github.com/" + Repository + "/releases";
    public const string LatestReleaseApi = "https://api.github.com/repos/" + Repository + "/releases/latest";
    /// <summary>С этим ключом прежняя версия запускается снова, если установщик не справился.</summary>
    public const string UpdateFailedArgument = "--update-failed";
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);
    private static readonly HttpClient Http = CreateClient();
    public static Version CurrentVersion => typeof(UpdateService).Assembly.GetName().Version ?? new Version(2, 0);

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("PulseEye-Updater/1.0");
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
                return Fail(CurrentVersion, new LocText("GitHub вернул ошибку {0}. Проверьте подключение к интернету и повторите.", (int)resp.StatusCode));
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
            return Fail(CurrentVersion, new LocText("Нет связи с GitHub: {0}", ex.Message));
        }
        catch (Exception ex)
        {
            return Fail(CurrentVersion, new LocText("Не удалось проверить обновления: {0}", ex.Message));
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
                return Fail(currentVersion, new LocText("Не удалось распознать версию последнего релиза ({0}).", tag));
            string title = root.TryGetProperty("name", out var n) ? n.GetString() ?? tag : tag;
            string notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
            string url = root.TryGetProperty("html_url", out var h) ? h.GetString() ?? ReleasesPage : ReleasesPage;
            if (!IsTrustedDownloadUrl(url)) url = ReleasesPage; // адрес откроется в браузере — чужих ссылок быть не должно
            UpdateAsset? installer = null, checksums = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    string name = a.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
                    string dl = a.TryGetProperty("browser_download_url", out var ad) ? ad.GetString() ?? "" : "";
                    long size = a.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var len) ? len : 0;
                    if (dl.Length == 0) continue;
                    if (name.StartsWith("PulseEye-Setup-", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        installer ??= new UpdateAsset(name, dl, size);
                    else if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                        checksums = new UpdateAsset(name, dl, size);
                }
            }
            bool newer = latest > Normalize(currentVersion);
            var msg = newer
                ? new LocText("Доступна новая версия {0} (у вас {1}).", UpdateCheckResult.Format(latest), UpdateCheckResult.Format(currentVersion))
                : new LocText("У вас установлена последняя версия {0}.", UpdateCheckResult.Format(currentVersion));
            return new UpdateCheckResult
            {
                Ok = true, Message = msg, CurrentVersion = Normalize(currentVersion), LatestVersion = latest,
                UpdateAvailable = newer, ReleaseTitle = title, ReleaseNotes = notes, ReleaseUrl = url,
                Installer = installer, Checksums = checksums,
            };
        }
        catch (JsonException ex)
        {
            return Fail(currentVersion, new LocText("GitHub прислал неожиданный ответ: {0}", ex.Message));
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
    private static UpdateCheckResult Fail(Version current, LocText message) => new() { Ok = false, Message = message, CurrentVersion = Normalize(current) };

    public static bool IsTrustedDownloadUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        string host = uri.Host;
        // На самом github.com лежат и чужие проекты, поэтому там годится только наш репозиторий.
        if (string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase))
            return uri.AbsolutePath.StartsWith("/" + Repository + "/", StringComparison.OrdinalIgnoreCase);
        return IsReleaseStorage(uri);
    }

    /// <summary>Хранилища, куда GitHub перенаправляет загрузку файлов релиза.</summary>
    private static bool IsReleaseStorage(Uri uri) =>
        string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && (string.Equals(uri.Host, "objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, "release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, "github-releases.githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    private static void RequireTrusted(Uri? address)
    {
        if (!IsTrustedDownloadUrl(address?.AbsoluteUri))
            throw new LocException("Недоверенный адрес загрузки обновления: допускаются только HTTPS-ссылки GitHub.");
    }

    /// <summary>
    /// Эта копия поставлена установщиком, значит он обновит именно её. Распакованный архив или пакет Scoop
    /// установщик не заменит, а поставит рядом вторую программу — такие копии обновляются со страницы релиза.
    /// </summary>
    public static bool IsInstalledCopy(string? directory = null)
    {
        try { return Directory.EnumerateFiles(directory ?? AppContext.BaseDirectory, "unins*.exe").Any(); }
        catch { return false; }
    }

    /// <summary>Скачивает установщик во временную папку и сверяет SHA-256 с SHA256SUMS.txt релиза.</summary>
    public static async Task<string> DownloadInstallerAsync(UpdateCheckResult info, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (info.Installer == null) throw new LocException("В последнем релизе пока нет EXE-установщика. Откройте страницу релиза.");
        if (info.Checksums == null) throw new LocException("В релизе отсутствует SHA256SUMS.txt — загрузка без проверки целостности отменена.");
        if (!IsTrustedDownloadUrl(info.Installer.DownloadUrl) || !IsTrustedDownloadUrl(info.Checksums.DownloadUrl)) RequireTrusted(null);
        string dir = Path.Combine(Path.GetTempPath(), "PulseEye", "Updates");
        Directory.CreateDirectory(dir);
        string target = Path.Combine(dir, Path.GetFileName(info.Installer.Name));
        string part = target + ".part";

        string sums;
        using (var resp = await Http.GetAsync(info.Checksums.DownloadUrl, ct).ConfigureAwait(false))
        {
            resp.EnsureSuccessStatusCode();
            RequireTrusted(resp.RequestMessage?.RequestUri);
            sums = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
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
        if (expected == null) throw new LocException("В SHA256SUMS.txt нет контрольной суммы установщика.");

        // Общий таймаут клиента не действует на тело ответа: следим, чтобы данные не переставали приходить.
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            using var resp = await Http.GetAsync(info.Installer.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            RequireTrusted(resp.RequestMessage?.RequestUri);
            long total = resp.Content.Headers.ContentLength ?? info.Installer.Size;
            await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                long done = 0;
                int read;
                while (true)
                {
                    stall.CancelAfter(ReadTimeout);
                    read = await src.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
                    if (read == 0) break;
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
                throw new LocException("SHA-256 скачанного установщика не совпал с суммой из релиза. Установка отменена.");
            }
            File.Move(part, target, true);
            return target;
        }
        catch (Exception ex)
        {
            try { if (File.Exists(part)) File.Delete(part); } catch { }
            if (ex is OperationCanceledException && !ct.IsCancellationRequested)
                throw new LocException("Загрузка остановилась: данные не приходят больше 30 секунд. Проверьте интернет и повторите.", ex);
            throw;
        }
    }

    // Пути передаются переменными окружения, а не текстом сценария: никакой символ в имени папки не станет командой.
    // Установщика ждёт WaitForExit, а не -Wait: тот ждал бы и новую PulseEye, которую запускает установщик.
    // Без обращения к Handle PowerShell не сохранит код выхода.
    // Сценарий ждёт закрытия программы и её помощника (он держит DLL), а при неудаче возвращает прежнюю версию с сообщением.
    private const string InstallScript = """
        $ok = $false
        try {
          Wait-Process -Id $env:PULSEEYE_UPDATE_PID -Timeout 30 -ErrorAction SilentlyContinue
          $until = (Get-Date).AddSeconds(20)
          while ((Get-Date) -lt $until -and (Get-Process -Name PulseEye -ErrorAction SilentlyContinue | Where-Object { -not $_.Path -or $_.Path -eq $env:PULSEEYE_UPDATE_EXE })) { Start-Sleep -Milliseconds 400 }
          $log = '/LOG="' + $env:PULSEEYE_UPDATE_SETUP + '.log"'
          $p = Start-Process -FilePath $env:PULSEEYE_UPDATE_SETUP -ArgumentList '/SILENT','/SUPPRESSMSGBOXES','/NORESTART','/CLOSEAPPLICATIONS','/UPDATE=1',$log -PassThru -ErrorAction Stop
          $null = $p.Handle
          $p.WaitForExit()
          $ok = $p.ExitCode -eq 0
        } catch { }
        if (-not $ok) { Start-Process -FilePath $env:PULSEEYE_UPDATE_EXE -ArgumentList '--update-failed' }
        """;

    /// <summary>
    /// Готовит тихую установку: она начнётся, когда PulseEye закроется. После успеха новую версию запустит установщик,
    /// после ошибки снова откроется прежняя — с ключом <see cref="UpdateFailedArgument"/>.
    /// </summary>
    public static void ScheduleInstaller(string installerPath)
    {
        string setup = Path.GetFullPath(installerPath);
        if (!File.Exists(setup)) throw new LocException(new LocText("Установщик не найден: {0}", setup));
        string encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(InstallScript));
        string ps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
        var psi = new ProcessStartInfo
        {
            FileName = File.Exists(ps) ? ps : "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        psi.ArgumentList.Add("-NoLogo");
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-EncodedCommand");
        psi.ArgumentList.Add(encoded);
        psi.Environment["PULSEEYE_UPDATE_PID"] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        psi.Environment["PULSEEYE_UPDATE_EXE"] = Environment.ProcessPath ?? "";
        psi.Environment["PULSEEYE_UPDATE_SETUP"] = setup;
        using var started = Process.Start(psi) ?? throw new LocException("Windows не запустила установку обновления.");
    }

    public static string NotesPreview(UpdateCheckResult info, int maxChars = 2600)
    {
        string notes = (info.ReleaseNotes ?? "").Replace("\r\n", "\n").Trim();
        if (notes.Length > maxChars) notes = notes[..maxChars].TrimEnd() + "…";
        return notes;
    }
}
