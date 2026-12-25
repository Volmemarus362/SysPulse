using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.IO;
using Microsoft.Win32;

namespace PulseEye.Services;

/// <summary>
/// Автозапуск при входе в Windows. Основной способ — HKCU\...\Run. Если запись в реестр
/// недоступна (политика, изолированный процесс), создаётся ярлык в папке автозагрузки.
/// При создании ярлыка также перепроверяем результат, а не только отсутствие исключения.
/// </summary>
public static class AutoStartService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string AutostartArgument = "--autostart";
    // Здесь Диспетчер задач и «Параметры → Автозагрузка» хранят выбор пользователя, не трогая саму запись.
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";

    // Изолированные копии (диагностика/тесты) не должны менять автозапуск основной копии.
    private static readonly string InstanceSuffix = SanitizeSuffix(Environment.GetEnvironmentVariable("PULSEEYE_INSTANCE_SUFFIX"));
    private static readonly string ValueName = "PulseEye" + InstanceSuffix;

    public static string StartupShortcutPath
    {
        get
        {
            string folder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            string? testFolder = Environment.GetEnvironmentVariable("PULSEEYE_AUTOSTART_DIR");
            if (!string.IsNullOrWhiteSpace(testFolder)) folder = testFolder;
            return Path.Combine(folder, ValueName + ".lnk");
        }
    }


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

    /// <summary>Windows действительно запустит программу: запись есть и не отключена в Диспетчере задач.</summary>
    public static bool IsEnabled() => ActiveMethod is string method && !IsMarkedDisabled(method);

    private static (string Key, string Name) ApprovedEntry(string method) => method == "registry"
        ? (ApprovedKey + "Run", ValueName)
        : (ApprovedKey + "StartupFolder", ValueName + ".lnk");

    /// <summary>Чётный первый байт отметки StartupApproved — автозапуск разрешён, нечётный — отключён пользователем.</summary>
    public static bool IsDisabledMark(byte[]? mark) => mark is { Length: > 0 } && (mark[0] & 1) == 1;

    private static bool IsMarkedDisabled(string method)
    {
        try
        {
            var (path, name) = ApprovedEntry(method);
            using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
            return IsDisabledMark(key?.GetValue(name) as byte[]);
        }
        catch { return false; }
    }

    private static void ClearDisabledMark(string method)
    {
        try
        {
            var (path, name) = ApprovedEntry(method);
            using var key = Registry.CurrentUser.OpenSubKey(path, writable: true);
            if (IsDisabledMark(key?.GetValue(name) as byte[])) key!.DeleteValue(name, false);
        }
        catch { }
    }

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

    /// <summary>Явный выбор пользователя в PulseEye. Включение снимает и отметку «отключено» из Диспетчера задач.</summary>
    public static bool SetEnabled(bool enabled, out LocText error)
    {
        if (!enabled) return Disable(out error);
        if (!Enable(out error)) return false;
        if (ActiveMethod is string method) ClearDisabledMark(method);
        return true;
    }

    private static bool Enable(out LocText error)
    {
        error = LocText.Empty;
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
        {
            error = "Не удалось определить путь к PulseEye.exe.";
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

        error = new LocText("Не удалось изменить автозапуск.\nРеестр: {0}\nПапка автозагрузки: {1}", registryError ?? "—", shortcutError ?? "—");
        TryLog("enable failed: " + (registryError ?? "?") + " | " + (shortcutError ?? "?"));
        return false;
    }

    private static bool Disable(out LocText error)
    {
        error = LocText.Empty;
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

        if (ActiveMethod != null)
        {
            error = new LocText("Не удалось изменить автозапуск.\nРеестр: {0}\nПапка автозагрузки: {1}", registryError ?? "—", shortcutError ?? "—");
            TryLog("disable failed: " + (registryError ?? "?") + " | " + (shortcutError ?? "?"));
            return false;
        }
        return true;
    }

    /// <summary>
    /// Приводит автозапуск к сохранённому желанию пользователя. Вызывается при старте:
    /// если раньше запись не удалась или ярлык/ключ исчез, автозапуск восстанавливается.
    /// Отключение в Диспетчере задач — тоже желание пользователя: его не отменяем.
    /// </summary>
    public static bool Reconcile(bool desired)
    {
        // Ребрендинг: убираем автозапуск прежнего имени (SysPulse), иначе после входа в Windows
        // запускались бы две копии монитора. Изолированные экземпляры (с суффиксом) системные
        // имена прежнего бренда не трогают.
        if (InstanceSuffix.Length == 0) RemoveLegacyEntry("SysPulse",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "SysPulse.lnk"));
        TryLog("reconcile desired=" + desired + " method=" + (ActiveMethod ?? "none") + " shortcut=" + StartupShortcutPath);
        if (!desired)
        {
            if (ActiveMethod != null) Disable(out _);
            return IsEnabled();
        }
        string expected = "\"" + (Environment.ProcessPath ?? "") + "\" " + AutostartArgument;
        bool healthy = ActiveMethod is string method && (method != "registry" || RegistryHasExpected(expected));
        if (!healthy) Enable(out _);
        return IsEnabled();
    }

    /// <summary>
    /// Удаляет запись автозапуска и ярлык из папки автозагрузки с указанным именем. Запись в Run
    /// удаляется, только если она запускает SysPulse.exe: чужое значение с тем же именем остаётся.
    /// </summary>
    internal static void RemoveLegacyEntry(string valueName, string shortcutPath)
    {
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (run?.GetValue(valueName) is string command && command.Contains("syspulse.exe", StringComparison.OrdinalIgnoreCase))
                run.DeleteValue(valueName, throwOnMissingValue: false);
        }
        catch { }
        try
        {
            string shortcutName = Path.GetFileName(shortcutPath);
            using var runApproved = Registry.CurrentUser.OpenSubKey(ApprovedKey + "Run", writable: true);
            if (runApproved?.GetValue(valueName) != null) runApproved.DeleteValue(valueName, throwOnMissingValue: false);
            using var folderApproved = Registry.CurrentUser.OpenSubKey(ApprovedKey + "StartupFolder", writable: true);
            if (folderApproved?.GetValue(shortcutName) != null) folderApproved.DeleteValue(shortcutName, throwOnMissingValue: false);
        }
        catch { }
        try { if (File.Exists(shortcutPath)) File.Delete(shortcutPath); } catch { }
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
                new object[] { Loc.T("PulseEye — системный монитор") });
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
            string? custom = Environment.GetEnvironmentVariable("PULSEEYE_DATA_DIR");
            string dir = string.IsNullOrWhiteSpace(custom)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PulseEye")
                : custom;
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "autostart.log");
            if (File.Exists(path) && new FileInfo(path).Length > 64 * 1024) File.Delete(path);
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
