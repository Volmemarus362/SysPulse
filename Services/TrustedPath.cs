using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace SysPulse.Services;

/// <summary>
/// Проверки для кода, который работает с правами администратора: файл или папку, которые может изменить
/// обычная программа пользователя, запускать с повышением или открывать на запись нельзя.
/// </summary>
public static class TrustedPath
{
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private static readonly SecurityIdentifier TrustedInstaller = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    private const FileSystemRights Tampering =
        FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteExtendedAttributes
        | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.WriteAttributes | FileSystemRights.Delete
        | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
    private const int GenericWriteOrAll = 0x40000000 | 0x10000000;

    public static bool IsElevated { get; } = DetectElevation();

    private static bool DetectElevation()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    private static bool IsTrusted(IdentityReference? who) =>
        who is SecurityIdentifier sid && (sid == Administrators || sid == LocalSystem || sid == TrustedInstaller);

    /// <summary>true — владелец и права записи есть только у администраторов и системы. Нечитаемые права — это «нет».</summary>
    public static bool IsAdminOnlyWritable(string path)
    {
        try
        {
            FileSystemSecurity security;
            if (Directory.Exists(path)) security = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            else if (File.Exists(path)) security = new FileInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            else return false;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
            return IsAdminOnlyWritable(security);
        }
        catch { return false; }
    }

    internal static bool IsAdminOnlyWritable(FileSystemSecurity security)
    {
        if (!IsTrusted(security.GetOwner(typeof(SecurityIdentifier)))) return false;
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow || IsTrusted(rule.IdentityReference)) continue;
            // Правило только для будущих вложенных объектов на сам объект не действует.
            if ((rule.PropagationFlags & PropagationFlags.InheritOnly) != 0) continue;
            if ((rule.FileSystemRights & Tampering) != 0 || ((int)rule.FileSystemRights & GenericWriteOrAll) != 0) return false;
        }
        return true;
    }

    /// <summary>
    /// Можно ли запускать exe с повышением без вопроса: сам файл, его папка, вложенные папки и все программы и библиотеки
    /// в них (помощник запускает PresentMon из Resources) недоступны на запись обычному пользователю. Перенос папки в Program Files вручную сохраняет старые права, поэтому одного пути мало.
    /// </summary>
    public static bool IsProgramTamperProof(string exePath)
    {
        try
        {
            string full = Path.GetFullPath(exePath);
            string? dir = Path.GetDirectoryName(full);
            if (dir == null || !IsAdminOnlyWritable(full) || !IsAdminOnlyWritable(dir)) return false;
            return Directory.EnumerateFileSystemEntries(dir, "*", SearchOption.AllDirectories)
                .Where(f => Directory.Exists(f) || Path.GetExtension(f).ToLowerInvariant() is ".dll" or ".exe" or ".json" or ".config")
                .All(IsAdminOnlyWritable);
        }
        catch { return false; }
    }

    /// <summary>
    /// Папка в ProgramData для файлов повышенного помощника: пишут администраторы и система, читают все.
    /// null — папка уже существует с чужими правами (её мог заранее создать обычный процесс), писать туда нельзя.
    /// </summary>
    public static string? EnsureAdminDataDirectory()
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SysPulse");
            if (!Directory.Exists(dir))
            {
                var security = new DirectorySecurity();
                security.SetOwner(Administrators);
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
                foreach (var admin in new[] { Administrators, LocalSystem })
                    security.AddAccessRule(new FileSystemAccessRule(admin, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
                security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
                security.CreateDirectory(dir);
            }
            return IsAdminOnlyWritable(dir) ? dir : null;
        }
        catch { return null; }
    }
}
