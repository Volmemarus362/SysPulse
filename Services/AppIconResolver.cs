using System.Diagnostics;
using System.IO;
using System.Management;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SysPulse.Services;

/// <summary>
/// Достаёт значок исполняемого файла активного приложения по имени процесса из PresentMon.
/// Результат заморожен и безопасен для передачи из фонового потока мониторинга в UI.
/// </summary>
internal static class AppIconResolver
{
    private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource? Resolve(string? processName, string? exeHint = null)
    {
        if (string.IsNullOrWhiteSpace(processName)) return null;
        string key = processName.Trim();
        if (Cache.TryGetValue(key, out var cached)) return cached;

        ImageSource? found = null;
        try
        {
            // Помощник уже знает PID активного приложения и передаёт точный путь к exe.
            if (!string.IsNullOrWhiteSpace(exeHint) && File.Exists(exeHint))
                found = Extract(exeHint);
            foreach (var process in Process.GetProcessesByName(key))
            {
                if (found != null) break;
                using (process)
                {
                    try
                    {
                        string exe = process.MainModule?.FileName ?? "";
                        if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe))
                        {
                            found = Extract(exe);
                            if (found != null) break;
                        }
                    }
                    catch
                    {
                        // Процесс завершился или его путь недоступен — пробуем следующий с тем же именем.
                    }
                }
            }

            // В некоторых окружениях (ограниченный токен/песочница) список процессов .NET
            // не содержит чужих приложений. WMI в таком случае всё равно отдаёт путь к exe.
            if (found == null)
            {
                string safe = key.Replace("\\", "\\\\").Replace("'", "\\'");
                using var searcher = new ManagementObjectSearcher(
                    $"SELECT ExecutablePath FROM Win32_Process WHERE Name = '{safe}.exe'");
                foreach (ManagementObject item in searcher.Get())
                {
                    try
                    {
                        string exe = item["ExecutablePath"] as string ?? "";
                        if (exe.Length > 0 && File.Exists(exe))
                        {
                            found = Extract(exe);
                            if (found != null) break;
                        }
                    }
                    finally
                    {
                        item.Dispose();
                    }
                }
            }
        }
        catch
        {
            // Нет прав/процесс уже завершился — виджет просто покажет имя без иконки.
        }

        if (Cache.Count >= 32) Cache.Clear();
        Cache[key] = found;
        return found;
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
