using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PulseEye.Services;

/// <summary>
/// Потокобезопасный резолвер значка исполняемого файла активного приложения.
/// Результат заморожен (Frozen) и безопасен для передачи из фонового потока мониторинга в UI.
/// Медленный WMI-фолбэк выполняется асинхронно, чтобы не тормозить тик MonitorService.
/// </summary>
internal static class AppIconResolver
{
    private const int MaxEntries = 64;
    /// <summary>Неудача не навсегда: процесс мог только запускаться. Но и опрашивать его каждый тик незачем.</summary>
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);
    private static readonly ConcurrentDictionary<string, (ImageSource? Icon, long AtMs)> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte> PendingWmi = new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource? Resolve(string? processName, string? exeHint = null)
    {
        if (string.IsNullOrWhiteSpace(processName)) return null;
        // Разные игры часто называются одинаково (game.exe, launcher.exe), поэтому при известном пути ключ — путь.
        bool byPath = !string.IsNullOrWhiteSpace(exeHint);
        string key = byPath ? exeHint!.Trim() : processName.Trim();
        if (Cache.TryGetValue(key, out var cached) && (cached.Icon != null || Environment.TickCount64 - cached.AtMs < RetryAfter.TotalMilliseconds))
            return cached.Icon;
        if (byPath) return Store(key, File.Exists(key) ? Extract(key) : null);

        var found = FromRunningProcess(key);
        if (found != null) return Store(key, found);
        // Путь напрямую не получен — WMI-фолбэк идёт в фоне, не блокируя тик MonitorService.
        if (PendingWmi.TryAdd(key, 1)) _ = Task.Run(() => ResolveViaWmi(key));
        return null;
    }

    private static ImageSource? Store(string key, ImageSource? icon)
    {
        if (Cache.Count >= MaxEntries) Cache.Clear();
        Cache[key] = (icon, Environment.TickCount64);
        return icon;
    }

    private static ImageSource? FromRunningProcess(string name)
    {
        ImageSource? found = null;
        try
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    if (found != null) continue;
                    try
                    {
                        if (process.MainModule?.FileName is { Length: > 0 } exe && File.Exists(exe)) found = Extract(exe);
                    }
                    catch
                    {
                        // Процесс завершился или его путь недоступен — пробуем следующий с тем же именем.
                    }
                }
            }
        }
        catch
        {
            // Список процессов недоступен — виджет просто покажет имя без иконки.
        }
        return found;
    }

    private static void ResolveViaWmi(string key)
    {
        ImageSource? found = null;
        try
        {
            string safe = key.Replace("\\", "\\\\").Replace("'", "\\'");
            using var searcher = new ManagementObjectSearcher($"SELECT ExecutablePath FROM Win32_Process WHERE Name = '{safe}.exe'");
            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                {
                    if (found == null && item["ExecutablePath"] is string { Length: > 0 } exe && File.Exists(exe)) found = Extract(exe);
                }
            }
        }
        catch { }
        finally
        {
            Store(key, found);
            PendingWmi.TryRemove(key, out _);
        }
    }
    private static ImageSource? Extract(string exePath)
    {
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
            if (icon == null) return null;
            var bitmap = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }
}
