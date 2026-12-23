using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.IO;
using Microsoft.Win32;

namespace SysPulse.Services;

/// <summary>
/// Автозапуск при входе в Windows. Основной способ — HKCU\...\Run. Если запись в реестр
/// недоступна (политика, изолированный процесс), создаётся ярлык в папке автозагрузки.
/// При создании ярлыка также перепроверяем результат, а не только отсутствие исключения.
/// </summary>
public static class AutoStartService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AutostartArgument = "--autostart";

    // Изолированные копии (диагностика/тесты) не должны менять автозапуск основной копии.
    private static readonly string InstanceSuffix = SanitizeSuffix(Environment.GetEnvironmentVariable("SYSPULSE_INSTANCE_SUFFIX"));
    private static readonly string ValueName = "SysPulse" + InstanceSuffix;

    public static string StartupShortcutPath
    {
        get
        {
            string folder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            string? testFolder = Environment.GetEnvironmentVariable("SYSPULSE_AUTOSTART_DIR");
            if (!string.IsNullOrWhiteSpace(testFolder)) folder = testFolder;
            return Path.Combine(folder, ValueName + ".lnk");
        }
    }

    /// <summary>Последняя причина, по которой автозапуск не удалось включить или выключить.</summary>
    public static string? LastError { get; private set; }

    /// <summary>Рабочий способ автозапуска: registry, startup-folder или null.</summary>
    public static string? ActiveMethod
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(ReadRunValue())) return "registry";
            try { if (File.Exists(StartupShortcutPath)) return "startup-folder"; } catch { }
            return null;
        }
    }

    public static bool IsEnabled() => ActiveMethod != null;

    private static string SanitizeSuffix(string? suffix)
    {
        if (string.IsNullOrEmpty(suffix)) return "";
        var sb = new StringBuilder();
        foreach (char c in suffix)
            if (char.IsLetterOrDigit(c) || c == '.' || c == '_' || c == '-') sb.Append(c);
        return sb.ToString();
    }

    private static string? ReadRunValue()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
            return key?.GetValue(ValueName) as string;
        }
        catch { return null; }
    }

    private static bool RegistryHasExpected(string expected)
    {
        string? actual = ReadRunValue();
        return string.Equals(actual?.Trim(), expected.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Совместимая обёртка для мест, где не нужен текст ошибки.</summary>
    public static void SetEnabled(bool enabled) => SetEnabled(enabled, out _);

    public static bool SetEnabled(bool enabled, out string? error)
    {
        LastError = null;
        error = null;
        return enabled ? Enable(out error) : Disable(out error);
    }

    private static bool Enable(out string? error)
    {
        error = null;
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
        {
            error = Loc.T("Не удалось определить путь к SysPulse.exe.");
            LastError = error;
            return false;
        }

        string command = "\"" + exe + "\" " + AutostartArgument;
        string? registryError = null;
        bool registryOk = false;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (key == null) registryError = "Cannot open HKCU Run key";
            else
            {
                key.SetValue(ValueName, command, RegistryValueKind.String);
                registryOk = RegistryHasExpected(command);
                if (!registryOk) registryError = "Registry value did not persist";
            }
        }
        catch (Exception ex)
        {
            registryError = ex.Message;
        }

        if (registryOk)
        {
            // Убираем ярлык от предыдущего fallback-режима, чтобы не было двух запусков.
            TryDeleteShortcut();
            return true;
        }

        string? shortcutError = null;
        try
        {
            TryDeleteShortcut();
            CreateStartupShortcut(exe);
            if (!File.Exists(StartupShortcutPath))
                throw new IOException("Startup shortcut was not created");
            TryLog("enabled via startup-folder; registry: " + (registryError ?? "unverified"));
            return true;
        }
        catch (Exception ex)
        {
            shortcutError = Describe(ex);
            TryDeleteShortcut();
        }

        error = Loc.T("Не удалось изменить автозапуск:\n")
              + "Registry: " + (registryError ?? "unknown error") + "\n"
              + "Startup: " + (shortcutError ?? "unknown error");
        LastError = error;
        TryLog("enable failed: " + (registryError ?? "?") + " | " + (shortcutError ?? "?"));
        return false;
    }

    private static bool Disable(out string? error)
    {
        error = null;
        string? registryError = null;
        string? shortcutError = null;

        try
        {
            string? existing = ReadRunValue();
            if (existing != null)
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
                if (key == null) registryError = "Cannot open HKCU Run key";
                else
                {
                    key.DeleteValue(ValueName, throwOnMissingValue: false);
                    if (!string.IsNullOrEmpty(ReadRunValue())) registryError = "Registry value is still present";
                }
            }
        }
        catch (Exception ex) { registryError = ex.Message; }

        try
        {
            if (File.Exists(StartupShortcutPath)) File.Delete(StartupShortcutPath);
            if (File.Exists(StartupShortcutPath)) shortcutError = "Startup shortcut is still present";
        }
        catch (Exception ex) { shortcutError = ex.Message; }

        if (IsEnabled())
        {
            error = Loc.T("Не удалось изменить автозапуск:\n")
                  + "Registry: " + (registryError ?? "entry is still present") + "\n"
                  + "Startup: " + (shortcutError ?? "entry is still present");
            LastError = error;
            TryLog("disable failed: " + (registryError ?? "?") + " | " + (shortcutError ?? "?"));
            return false;
        }
        return true;
    }

    /// <summary>
    /// Приводит автозапуск к сохранённому желанию пользователя. Вызывается при старте:
    /// если раньше запись не удалась или ярлык/ключ исчез, автозапуск восстанавливается.
    /// </summary>
    public static bool Reconcile(bool desired)
    {
        TryLog("reconcile desired=" + desired + " method=" + (ActiveMethod ?? "none") + " shortcut=" + StartupShortcutPath);
        if (!desired)
        {
            if (IsEnabled()) Disable(out _);
            return IsEnabled();
        }
        string expected = "\"" + (Environment.ProcessPath ?? "") + "\" " + AutostartArgument;
        bool healthy = IsEnabled() && (ActiveMethod != "registry" || RegistryHasExpected(expected));
        if (!healthy) Enable(out _);
        if (IsEnabled())
        {
            // Если пользователь ранее отключал автозапуск в Диспетчере задач, Windows хранит
            // отметку Disabled в StartupApproved. Явное включение в SysPulse снимает её.
            try
            {
                using var approved = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", writable: true);
                if (approved?.GetValue(ValueName) is byte[] b && b.Length > 0 && (b[0] == 2 || b[0] == 6)) approved.DeleteValue(ValueName, false);
            }
            catch { }
        }
        return IsEnabled();
    }

    private static void CreateStartupShortcut(string exe)
    {
        string folder = Path.GetDirectoryName(StartupShortcutPath)!;
        Directory.CreateDirectory(folder);
        Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType == null) throw new InvalidOperationException("WScript.Shell is not available");

        object? shell = null;
        object? shortcut = null;
        try
        {
            shell = Activator.CreateInstance(shellType);
            if (shell == null) throw new InvalidOperationException("Cannot create WScript.Shell");
            shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell,
                new object[] { StartupShortcutPath });
            if (shortcut == null) throw new InvalidOperationException("Cannot create shortcut object");
            Type shortcutType = shortcut.GetType();
            shortcutType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { exe });
            shortcutType.InvokeMember("Arguments", BindingFlags.SetProperty, null, shortcut, new object[] { AutostartArgument });
            shortcutType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut,
                new object[] { Path.GetDirectoryName(exe) ?? "" });
            shortcutType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut,
                new object[] { "SysPulse — системный монитор" });
            shortcutType.InvokeMember("WindowStyle", BindingFlags.SetProperty, null, shortcut, new object[] { 1 });
            shortcutType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut,
                new object[] { exe + ",0" });
            shortcutType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
        }
        finally
        {
            if (shortcut != null) try { Marshal.FinalReleaseComObject(shortcut); } catch { }
            if (shell != null) try { Marshal.FinalReleaseComObject(shell); } catch { }
        }
    }

    private static void TryDeleteShortcut()
    {
        try { if (File.Exists(StartupShortcutPath)) File.Delete(StartupShortcutPath); } catch { }
    }

    private static void TryLog(string message)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SysPulse");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "autostart.log");
            File.AppendAllText(path, "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + message + Environment.NewLine);
        }
        catch { }
    }

    private static string Describe(Exception ex)
    {
        var parts = new List<string>();
        for (Exception? cur = ex; cur != null; cur = cur.InnerException)
            parts.Add(cur.Message);
        return string.Join(" -> ", parts);
    }
}
