using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SysPulse.Services;

/// <summary>
/// Создание ярлыка текущего пользователя на рабочем столе. Для изолированных тестов
/// каталог можно подменить переменной SYSPULSE_DESKTOP_DIR.
/// </summary>
public static class ShortcutService
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = false)]
    private static extern bool GetVolumeInformation(string root, StringBuilder? volumeName, int volumeNameSize,
        out uint serial, out uint maxComponentLength, out uint flags, StringBuilder? fsName, int fsNameSize);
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
    public static bool EnsureDesktopShortcut(out string? shortcutPath, out string? error)
    {
        shortcutPath = null; error = null;
        try
        {
            string exe = Environment.ProcessPath ?? "";
            string path = Path.Combine(DesktopFolder, "SysPulse.lnk");
            shortcutPath = path;
            if (File.Exists(path))
            {
                try
                {
                    Type? t = Type.GetTypeFromProgID("WScript.Shell");
                    if (t != null)
                    {
                        object shell = Activator.CreateInstance(t)!;
                        object link = t.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { path })!;
                        string? target = link.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty, null, link, null) as string;
                        Marshal.FinalReleaseComObject(link); Marshal.FinalReleaseComObject(shell);
                        if (string.Equals(Path.GetFullPath(target ?? ""), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase)) return true;
                    }
                }
                catch { }
            }
            return TryCreateDesktopShortcut(out shortcutPath, out error);
        }
        catch (Exception ex) { error = ex.Message; Log("automatic creation failed: " + ex.Message); return false; }
    }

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
            Log($"attempt exe={exe} desktop={path}");
            try
            {
                SaveNativeLink(path, exe);
                Log("native save to desktop: ok");
            }
            catch (Exception directError)
            {
                // Прямое сохранение может быть запрещено политикой/защитой рабочего стола.
                // Сначала собираем обычный .lnk в TEMP (не рядом с exe: каталог программы
                // может быть только для чтения), затем пробуем два независимых способа доставки.
                Log("native save to desktop failed: " + directError.Message);
                string temp = Path.Combine(Path.GetTempPath(), $"SysPulse-{Guid.NewGuid():N}.lnk");
                bool tempSaved = false;
                try
                {
                    try
                    {
                        SaveNativeLink(temp, exe);
                        Log("native save to temp: ok");
                        tempSaved = true;
                    }
                    catch (Exception tempError)
                    {
                        Log("native save to temp failed: " + tempError.Message);
                    }
                    if (tempSaved) try
                    {
                        File.Copy(temp, path, true);
                        Log("copy temp -> desktop: ok");
                    }
                    catch (Exception copyError)
                    {
                        Log("copy temp -> desktop failed: " + copyError.Message);
                        CopyViaShell(temp, folder, path);
                    }
                }
                finally
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                }
                // WScript.Shell работает в отдельном COM-сервере. Иногда встроенный
                // IShellLink нашего процесса блокируется политикой, а этот путь работает.
                if (!File.Exists(path)) TryCreateViaWScript(path, exe);
            }

            if (!File.Exists(path))
                throw new IOException("Shortcut file was not created");
            Log("success: " + path);
            shortcutPath = path!;
            return true;
        }
        catch (Exception ex)
        {
            var parts = new List<string>();
            for (Exception? cur = ex; cur != null; cur = cur.InnerException)
                parts.Add(cur.Message);
            error = string.Join(" -> ", parts);
            Log("failed: " + error);
            return false;
        }
    }

    private static void CopyViaShell(string sourceLink, string desktopFolder, string targetLink)
    {
        try
        {
            Type? shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType == null) { Log("Shell.Application unavailable"); return; }
            object shell = Activator.CreateInstance(shellType)!;
            try
            {
                object? folder = shellType.InvokeMember("NameSpace", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { desktopFolder });
                if (folder == null) { Log("Shell.Application cannot open desktop namespace"); return; }
                try
                {
                    folder.GetType().InvokeMember("CopyHere", System.Reflection.BindingFlags.InvokeMethod, null, folder,
                        new object[] { sourceLink, 0x14 | 0x200 | 0x400 });
                    // Оболочка копирует асинхронно; ждём появления файла ограниченное время.
                    for (int i = 0; i < 50 && !File.Exists(targetLink); i++) System.Threading.Thread.Sleep(100);
                    Log(File.Exists(targetLink) ? "Shell.Application copy: ok" : "Shell.Application copy: file not visible yet");
                }
                finally { Marshal.FinalReleaseComObject(folder); }
            }
            finally { Marshal.FinalReleaseComObject(shell); }
        }
        catch (Exception ex) { Log("Shell.Application copy failed: " + ex.Message); }
    }

    private static void TryCreateViaWScript(string path, string exe)
    {
        try
        {
            string work = Path.GetDirectoryName(exe) ?? "";
            string Q(string value) => "'" + value.Replace("'", "''") + "'";
            string script =
                "$ErrorActionPreference='Stop';" +
                "$ws=New-Object -ComObject WScript.Shell;" +
                "$sc=$ws.CreateShortcut(" + Q(path) + ");" +
                "$sc.TargetPath=" + Q(exe) + ";" +
                "$sc.WorkingDirectory=" + Q(work) + ";" +
                "$sc.Description='SysPulse - system monitor';" +
                "$sc.IconLocation=" + Q(exe + ",0") + ";" +
                "$sc.WindowStyle=1;$sc.Save();";
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            string ps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                @"WindowsPowerShell\v1.0\powershell.exe");
            if (!File.Exists(ps)) { Log("WScript fallback: powershell.exe not found"); return; }
            var psi = new ProcessStartInfo(ps,
                "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
            };
            using var proc = Process.Start(psi);
            if (proc == null) { Log("WScript fallback: process not started"); return; }
            string err = "";
            var errTask = proc.StandardError.ReadToEndAsync();
            var outTask = proc.StandardOutput.ReadToEndAsync();
            if (!proc.WaitForExit(10000))
            {
                try { proc.Kill(); } catch { }
                Log("WScript fallback: timeout");
                return;
            }
            err = errTask.GetAwaiter().GetResult().Trim();
            outTask.GetAwaiter().GetResult();
            bool ok = File.Exists(path);
            Log(ok ? "WScript fallback: ok" : $"WScript fallback: failed exit={proc.ExitCode} {err}");
        }
        catch (Exception ex) { Log("WScript fallback exception: " + ex.Message); }
    }

    private static void TrySaveManagedLink(string path, string exe)
    {
        string temp = Path.Combine(Path.GetTempPath(), $"SysPulse-managed-{Guid.NewGuid():N}.lnk");
        try
        {
            string work = Path.GetDirectoryName(exe) ?? "";
            byte[] bytes = BuildShellLink(exe, work, "SysPulse");
            try
            {
                File.WriteAllBytes(path, bytes);
                Log(File.Exists(path) ? "managed Shell Link direct: ok" : "managed Shell Link direct: file missing");
            }
            catch (Exception directError)
            {
                Log("managed Shell Link direct failed: " + directError.Message);
                File.WriteAllBytes(temp, bytes);
                Log("managed Shell Link to temp: ok");
                try
                {
                    File.Copy(temp, path, true);
                    Log("managed copy temp -> desktop: ok");
                }
                catch (Exception copyError)
                {
                    Log("managed copy temp -> desktop failed: " + copyError.Message);
                    CopyViaShell(temp, Path.GetDirectoryName(path) ?? "", path);
                }
            }
        }
        catch (Exception ex) { Log("managed Shell Link fallback failed: " + ex.Message); }
        finally { try { if (File.Exists(temp)) File.Delete(temp); } catch { } }
    }

    /// <summary>
    /// Минимальный переносимый Shell Link (.lnk): Unicode LinkInfo на локальный exe,
    /// имя, рабочая папка, значок из exe и завершитель ExtraData. Без IDList и сети.
    /// </summary>
    private static byte[] BuildShellLink(string exe, string workingDir, string name)
    {
        const uint HasIDList = 0x01, HasLinkInfo = 0x02, HasName = 0x04, HasWorkingDir = 0x10, HasIconLocation = 0x40, IsUnicode = 0x80;
        byte[] ansiPath = Encoding.Default.GetBytes(exe);
        string root = Path.GetPathRoot(exe) ?? "C:\\";
        string label = "SYS";
        uint serial = 0;
        try
        {
            var di = new DriveInfo(root);
            if (!string.IsNullOrWhiteSpace(di.VolumeLabel)) label = di.VolumeLabel;
            if (!GetVolumeInformation(root, null, 0, out serial, out _, out _, null, 0)) serial = 0;
        }
        catch { }
        byte[] labelBytes = Encoding.Default.GetBytes(label);
        int volumeSize = 16 + labelBytes.Length + 1;
        int localBaseOffset = 0x1C + volumeSize;
        int suffixOffset = localBaseOffset + ansiPath.Length + 1;
        int linkInfoSize = suffixOffset + 1;

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.Unicode, leaveOpen: true);
        // ShellLinkHeader (76 байт).
        w.Write((uint)0x4C);
        w.Write(new Guid("00021401-0000-0000-C000-000000000046").ToByteArray());
        w.Write(HasIDList | HasLinkInfo | HasName | HasWorkingDir | HasIconLocation | IsUnicode);
        w.Write((uint)0x20);              // FILE_ATTRIBUTE_ARCHIVE
        w.Write(0L); w.Write(0L); w.Write(0L); // creation/access/write time
        w.Write((uint)0); w.Write(0); w.Write(0); // size, icon index, show command (normal)
        w.Write((ushort)0); w.Write((ushort)0); w.Write((uint)0); w.Write((uint)0); // hotkey, reserved1/2/3

        // Пустой IDList (только размер): оболочка возьмёт цель из LinkInfo.
        w.Write((ushort)2);
        // Классический LinkInfo (0x1C) с VolumeID и ANSI-путём: его понимают все версии оболочки.
        w.Write((uint)linkInfoSize); w.Write((uint)0x1C); w.Write((uint)1);
        w.Write((uint)0x1C); w.Write((uint)localBaseOffset); w.Write((uint)0); w.Write((uint)suffixOffset);
        w.Write((uint)volumeSize); w.Write((uint)3); w.Write(serial); w.Write((uint)0x10); w.Write(labelBytes); w.Write((byte)0);
        w.Write(ansiPath); w.Write((byte)0);
        w.Write((byte)0);

        void Text(string value)
        {
            w.Write((ushort)(value.Length + 1));
            w.Write(Encoding.Unicode.GetBytes(value));
            w.Write((ushort)0);
        }
        Text(name);
        Text(workingDir);
        Text(exe); // IconLocation
        w.Write((uint)0); // TerminalBlock
        w.Flush();
        return ms.ToArray();
    }

    private static void Log(string message)
    {
        try
        {
            string? custom = Environment.GetEnvironmentVariable("SYSPULSE_DATA_DIR");
            string dir = string.IsNullOrWhiteSpace(custom)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SysPulse")
                : custom;
            Directory.CreateDirectory(dir);
            string log = Path.Combine(dir, "shortcut.log");
            // Не даём журналу разрастаться при каждом запуске.
            if (File.Exists(log) && new FileInfo(log).Length > 64 * 1024) File.Delete(log);
            File.AppendAllText(log, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}", Encoding.UTF8);
        }
        catch { }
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
