using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace SysPulse.Services;

/// <summary>
/// Создание ярлыка текущего пользователя на рабочем столе. Для изолированных тестов
/// каталог можно подменить переменной SYSPULSE_DESKTOP_DIR.
/// </summary>
public static class ShortcutService
{
    // Нативный COM-интерфейс оболочки Windows. В отличие от WScript.Shell он не требует
    // запуска внешнего скриптового узла и работает даже там, где создание WshShortcut запрещено политикой.
    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, int fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(IntPtr hwnd, int fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig]
        int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink
    {
    }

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
            try
            {
                SaveNativeLink(path, exe);
            }
            catch (Exception directError) when (directError is UnauthorizedAccessException ||
                                                 (directError is COMException com && (uint)com.ErrorCode == 0x80070005))
            {
                // Если политика не разрешает COM-сохранение прямо в Desktop, собираем стандартный
                // Shell Link рядом с программой и копируем готовый файл обычной файловой операцией.
                string temp = Path.Combine(Path.GetDirectoryName(exe) ?? Path.GetTempPath(),
                    $"SysPulse-{Guid.NewGuid():N}.lnk.tmp");
                try
                {
                    SaveNativeLink(temp, exe);
                    File.Copy(temp, path, true);
                }
                finally
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                }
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

    private static void SaveNativeLink(string path, string exe)
    {
        IShellLinkW? link = null;
        try
        {
            link = (IShellLinkW)new ShellLink();
            link.SetPath(exe);
            link.SetArguments("");
            link.SetWorkingDirectory(Path.GetDirectoryName(exe) ?? "");
            link.SetDescription(Loc.T("SysPulse — системный монитор"));
            link.SetIconLocation(exe, 0);
            link.SetShowCmd(1); // SW_SHOWNORMAL
            ((IPersistFile)link).Save(path, true);
        }
        finally
        {
            if (link != null) try { Marshal.FinalReleaseComObject(link); } catch { }
        }
    }

}
