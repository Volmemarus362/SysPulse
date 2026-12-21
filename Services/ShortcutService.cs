using System.Reflection;
using System.Runtime.InteropServices;
using System.IO;

namespace SysPulse.Services;

/// <summary>
/// Создание ярлыка текущего пользователя на рабочем столе. Для изолированных тестов
/// каталог можно подменить переменной SYSPULSE_DESKTOP_DIR.
/// </summary>
public static class ShortcutService
{
    public static string DesktopFolder
    {
        get
        {
            string? testFolder = Environment.GetEnvironmentVariable("SYSPULSE_DESKTOP_DIR");
            if (!string.IsNullOrWhiteSpace(testFolder)) return testFolder;
            return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        }
    }

    /// <summary>Создаёт или обновляет ярлык SysPulse.lnk, ведущий на текущий исполняемый файл.</summary>
    public static bool TryCreateDesktopShortcut(out string? shortcutPath, out string? error)
    {
        shortcutPath = null;
        error = null;
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
                throw new InvalidOperationException("Cannot locate SysPulse.exe");

            string folder = DesktopFolder;
            if (string.IsNullOrWhiteSpace(folder))
                throw new InvalidOperationException("Cannot locate the user's Desktop folder");

            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "SysPulse.lnk");
            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null)
                throw new InvalidOperationException("WScript.Shell is not available");

            object? shell = null;
            object? shortcut = null;
            try
            {
                shell = Activator.CreateInstance(shellType);
                if (shell == null)
                    throw new InvalidOperationException("Cannot create WScript.Shell");
                shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell,
                    new object[] { path });
                if (shortcut == null)
                    throw new InvalidOperationException("Cannot create shortcut object");
                Type shortcutType = shortcut.GetType();
                shortcutType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { exe });
                shortcutType.InvokeMember("Arguments", BindingFlags.SetProperty, null, shortcut, new object[] { "" });
                shortcutType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut,
                    new object[] { Path.GetDirectoryName(exe) ?? "" });
                shortcutType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut,
                    new object[] { Loc.T("SysPulse — системный монитор") });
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

            if (!File.Exists(path))
                throw new IOException("Shortcut file was not created");
            shortcutPath = path!;
            return true;
        }
        catch (Exception ex)
        {
            var parts = new List<string>();
            for (Exception? cur = ex; cur != null; cur = cur.InnerException)
                parts.Add(cur.Message);
            error = string.Join(" -> ", parts);
            return false;
        }
    }
}
