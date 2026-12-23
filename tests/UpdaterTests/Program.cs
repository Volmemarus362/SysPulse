using System.Text.Json;
using System.IO;
using SysPulse.Services;

static void Check(bool condition, string name)
{
    Console.WriteLine((condition ? "PASS " : "FAIL ") + name);
    if (!condition) Environment.ExitCode = 1;
}

Version current = UpdateService.CurrentVersion;
    Check(UpdateCheckResult.Format(current) == "3.1.2", "assembly version is 3.1.2: " + current);
Version next = new(current.Major, current.Minor + 1, 0);
string nextTag = "v" + UpdateCheckResult.Format(next);
Check(UpdateService.TryParseTag("v2.5.1-beta", out var parsed) && parsed == new Version(2, 5, 1), "prerelease tag strips suffix");
Check(!UpdateService.TryParseTag("latest", out _), "invalid tag rejected");

string json = JsonSerializer.Serialize(new
{
    tag_name = nextTag,
    name = "SysPulse " + UpdateCheckResult.Format(next),
    body = new string('x', 3000),
    html_url = "https://github.com/Volmemarus362/SysPulse/releases/tag/" + nextTag,
    assets = new object[]
    {
        new { name = "SHA256SUMS.txt", browser_download_url = "https://example.test/SHA256SUMS.txt", size = 128L },
        new { name = $"SysPulse-Setup-{UpdateCheckResult.Format(next)}.exe", browser_download_url = "https://example.test/SysPulse-Setup-next.exe", size = 123456L },
        new { name = $"SysPulse-{UpdateCheckResult.Format(next)}-win-x64.zip", browser_download_url = "https://example.test/archive.zip", size = 99L },
    },
});
var newer = UpdateService.ParseReleaseJson(json, current);
Check(newer.Ok && newer.UpdateAvailable && newer.LatestVersion == next, "newer release detected");
Check(newer.Installer?.Name == $"SysPulse-Setup-{UpdateCheckResult.Format(next)}.exe" && newer.Checksums?.Name == "SHA256SUMS.txt", "installer and checksums selected");
Check(UpdateService.NotesPreview(newer).Length <= 2601 && UpdateService.NotesPreview(newer).EndsWith("…"), "release notes bounded");
var same = UpdateService.ParseReleaseJson(json.Replace(nextTag, "v" + UpdateCheckResult.Format(current)), current);
Check(same.Ok && !same.UpdateAvailable, "same version is not an update");
var missing = UpdateService.ParseReleaseJson("""{"tag_name":"v3.2.0","assets":[{"name":"readme.txt","browser_download_url":"https://example.test/readme"}]}""", current);
Check(missing.Ok && missing.UpdateAvailable && missing.Installer == null && missing.Checksums == null, "missing installer handled without crash");
var bad = UpdateService.ParseReleaseJson("not json", current);
Check(!bad.Ok && bad.Message.Length > 0, "malformed json returns friendly error");

if (!args.Contains("--offline"))
{
    var live = await UpdateService.CheckAsync();
    Console.WriteLine("LIVE " + live.Ok + " | " + live.Message + " | " + live.ReleaseUrl);
    Check(live.Ok && live.LatestVersion != null, "live GitHub latest release request succeeded");
    if (live.UpdateAvailable && live.Installer != null)
    {
        try
        {
            string path = await UpdateService.DownloadInstallerAsync(live, new Progress<double>(p => { }));
            Check(File.Exists(path) && new FileInfo(path).Length == live.Installer.Size, "installer downloaded and SHA-256 verified");
            Console.WriteLine("DOWNLOADED " + path + " " + new FileInfo(path).Length);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("SHA-256"))
        {
            Check(false, "installer checksum: " + ex.Message);
        }
        catch (Exception ex)
        {
            // The live release may predate the asset or lack SHA256SUMS.txt while we are preparing 2.4.0.
            Console.WriteLine("LIVE-DOWNLOAD skipped: " + ex.Message);
        }
    }
}
