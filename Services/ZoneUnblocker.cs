using System.IO;
using System.Runtime.InteropServices;

namespace SysPulse.Services;

/// <summary>
/// Снимает метку «скачано из Интернета» (Zone.Identifier) с файлов установленной копии.
/// Windows показывает предупреждение безопасности при каждом запуске помеченного exe;
/// после первого подтверждения SysPulse очищает метки сам, чтобы запуск из автозагрузки работал.
/// </summary>
public static class ZoneUnblocker
{
    private const string ZoneStream = ":Zone.Identifier";

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteFileW(string lpFileName);

    public static int TryClearOwnDirectory()
    {
        int removed = 0;
        try
        {
            string root = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!Directory.Exists(root)) return 0;
            foreach (string path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                try
                {
                    if (!DeleteFileW(path + ZoneStream)) continue;
                    removed++;
                }
                catch { }
            }
        }
        catch { }
        return removed;
    }
}
