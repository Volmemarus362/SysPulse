using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace SysPulse.Services;

/// <summary>Состояние тихого запуска для интерфейса.</summary>
public enum HelperTaskState
{
    /// <summary>Ещё не проверено: проверка идёт в фоне.</summary>
    Unknown,
    NotInstalled,
    /// <summary>Задача создана для этого exe — помощник запустится без окна UAC.</summary>
    Ready,
    /// <summary>Задача есть, но указывает на другую копию SysPulse или изменена.</summary>
    OtherCopy,
}

/// <summary>
/// Опциональный запуск повышенного помощника датчиков без окна UAC: задача SysPulseSensorHelper в Планировщике
/// заданий с наивысшими правами, которую SysPulse запускает по требованию.
/// Задача с такими правами опасна, если её exe может подменить обычная программа, поэтому она создаётся
/// и используется только для копии в Program Files, где менять файлы вправе лишь администраторы.
/// </summary>
public static class ScheduledTaskHelper
{
    public const string TaskName = "SysPulseSensorHelper";

    /// <summary>Ключи повышенного запуска SysPulse.exe, который создаёт или удаляет задачу. Второй аргумент — SID пользователя.</summary>
    public const string InstallArgument = "--install-helper-task";
    public const string RemoveArgument = "--remove-helper-task";
    private const int ExitOk = 0, ExitFailed = 1, ExitOtherAccount = 2, ExitNotProtected = 3;

    /// <summary>Полный путь: одноимённый файл рядом с программой или в PATH не должен получить права администратора.</summary>
    private static readonly string SchtasksPath = Path.Combine(Environment.SystemDirectory, "schtasks.exe");

    private static readonly object CacheSync = new();
    private static HelperTaskState _cachedState;
    private static DateTime _cachedAtUtc = DateTime.MinValue;
    private static bool _refreshing;
    private static int _cacheGeneration;

    /// <summary>Проверка состояния задачи; в тестах подменяется, чтобы не трогать Планировщик.</summary>
    internal static Func<HelperTaskState> StateProbe { get; set; } = QueryState;

    /// <summary>
    /// Проверяет, лежит ли исполняемый файл в защищённом админском каталоге (Program Files),
    /// чтобы обычный неадминский процесс не мог подменить exe и получить повышение привилегий.
    /// Права на сами файлы проверяет <see cref="TrustedPath.IsProgramTamperProof"/>.
    /// </summary>
    public static bool IsPathProtectedForElevatedTask(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return false;
        try
        {
            string full = Path.GetFullPath(exePath);
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            return (!string.IsNullOrEmpty(pf) && IsUnderDirectory(full, pf))
                || (!string.IsNullOrEmpty(pf86) && IsUnderDirectory(full, pf86));
        }
        catch
        {
            return false;
        }
    }

    private static bool IsUnderDirectory(string filePath, string dirPath)
    {
        string dir = Path.GetFullPath(dirPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return filePath.StartsWith(dir, StringComparison.OrdinalIgnoreCase);
    }

    public static void InvalidateCache()
    {
        lock (CacheSync)
        {
            _cachedState = HelperTaskState.Unknown;
            _cachedAtUtc = DateTime.MinValue;
            _cacheGeneration++;
            _refreshing = false;
        }
    }

    /// <summary>
    /// Последнее известное состояние задачи — для периодического обновления интерфейса. Никогда не ждёт schtasks:
    /// устаревшее значение возвращается сразу, а свежее запрашивается в фоновом потоке.
    /// </summary>
    public static HelperTaskState GetStateCached(TimeSpan? maxAge = null)
    {
        var ttl = maxAge ?? TimeSpan.FromSeconds(15);
        HelperTaskState known;
        int generation;
        lock (CacheSync)
        {
            known = _cachedState;
            if (_refreshing || (known != HelperTaskState.Unknown && DateTime.UtcNow - _cachedAtUtc < ttl)) return known;
            _refreshing = true;
            generation = _cacheGeneration;
        }
        _ = Task.Run(() =>
        {
            var state = HelperTaskState.NotInstalled;
            try { state = StateProbe(); } catch { }
            lock (CacheSync)
            {
                // Пока шла проверка, задачу могли создать или удалить — тогда этот ответ уже не нужен.
                if (generation != _cacheGeneration) return;
                _cachedState = state;
                _cachedAtUtc = DateTime.UtcNow;
                _refreshing = false;
            }
        });
        return known;
    }

    /// <summary>Есть ли задача в Планировщике — по последней фоновой проверке, без ожидания schtasks.</summary>
    public static bool IsInstalledCached(TimeSpan? maxAge = null) =>
        GetStateCached(maxAge) is HelperTaskState.Ready or HelperTaskState.OtherCopy;

    /// <summary>Спрашивает Планировщик. Ждёт schtasks — не для UI-потока.</summary>
    private static HelperTaskState QueryState()
    {
        if (!RunSchtasks(TimeSpan.FromSeconds(3), out string xml, "/Query", "/TN", TaskName, "/XML")) return HelperTaskState.NotInstalled;
        return Environment.ProcessPath is { } exe && ParseAndVerifyTaskXml(xml, exe) && TrustedPath.IsProgramTamperProof(exe)
            ? HelperTaskState.Ready : HelperTaskState.OtherCopy;
    }

    /// <summary>
    /// Проверяет по XML-описанию задачи Планировщика (независимо от языка Windows),
    /// что задача SysPulseSensorHelper существует, указывает точно на expectedExePath
    /// и этот путь находится в защищённой папке Program Files.
    /// </summary>
    public static bool VerifyTaskTargetMatches(string? expectedExePath)
    {
        if (string.IsNullOrWhiteSpace(expectedExePath) || !IsPathProtectedForElevatedTask(expectedExePath)) return false;
        return RunSchtasks(TimeSpan.FromSeconds(3), out string xml, "/Query", "/TN", TaskName, "/XML")
            && ParseAndVerifyTaskXml(xml, expectedExePath)
            && TrustedPath.IsProgramTamperProof(expectedExePath);
    }

    public static bool ParseAndVerifyTaskXml(string xml, string expectedExePath)
    {
        if (string.IsNullOrWhiteSpace(xml) || string.IsNullOrWhiteSpace(expectedExePath)) return false;
        if (!IsPathProtectedForElevatedTask(expectedExePath)) return false;
        try
        {
            var doc = System.Xml.Linq.XDocument.Parse(xml.TrimStart('\uFEFF', ' ', '\r', '\n'));
            // Ровно одно действие — запуск нашего exe с ключом помощника: посторонние действия задачи запускать нельзя.
            var actions = doc.Descendants().Where(e => e.Name.LocalName == "Actions").SelectMany(e => e.Elements()).ToList();
            if (actions.Count != 1 || actions[0].Name.LocalName != "Exec") return false;
            string Value(string name) => actions[0].Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim() ?? "";
            string command = Value("Command").Trim('"');
            if (command.Length == 0 || Value("Arguments") != HelperProtocol.HelperArgument) return false;
            string full = Path.GetFullPath(command);
            return string.Equals(full, Path.GetFullPath(expectedExePath), StringComparison.OrdinalIgnoreCase)
                && IsPathProtectedForElevatedTask(full);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Проверяет без прав администратора, существует ли уже задача в Планировщике заданий. Ждёт schtasks — не для UI-потока.</summary>
    public static bool IsInstalled() => RunSchtasks(TimeSpan.FromSeconds(3), out _, "/Query", "/TN", TaskName);

    /// <summary>Просит Планировщик запустить помощника без окна UAC. true — запрос принят, а не «помощник уже работает».</summary>
    public static bool TryRunSilent() => RunSchtasks(TimeSpan.FromSeconds(4), out _, "/Run", "/I", "/TN", TaskName);

    private static bool RunSchtasks(TimeSpan timeout, out string output, params string[] arguments)
    {
        output = "";
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = SchtasksPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (string a in arguments) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return false;
            // Читаем асинхронно: ReadToEnd ждал бы зависший процесс бесконечно, и до таймаута дело не дошло бы.
            var stdout = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit((int)timeout.TotalMilliseconds) || !stdout.Wait(1000))
            {
                try { p.Kill(); } catch { }
                return false;
            }
            output = stdout.Result;
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Описание задачи. Настройки по умолчанию не подходят: Планировщик останавливал бы помощника через 72 часа
    /// и при отключении ноутбука от сети, а ручные обороты кулера остались бы без присмотра.
    /// </summary>
    internal static string BuildTaskXml(string exePath, string userSid)
    {
        System.Xml.Linq.XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        System.Xml.Linq.XElement E(string name, params object[] content) => new(ns + name, content);
        var task = E("Task", new System.Xml.Linq.XAttribute("version", "1.2"),
            E("RegistrationInfo", E("Description", "SysPulse: sensor helper without a UAC prompt"), E("URI", "\\" + TaskName)),
            E("Principals", E("Principal", new System.Xml.Linq.XAttribute("id", "Author"),
                E("UserId", userSid), E("LogonType", "InteractiveToken"), E("RunLevel", "HighestAvailable"))),
            E("Settings",
                E("MultipleInstancesPolicy", "IgnoreNew"), E("DisallowStartIfOnBatteries", "false"), E("StopIfGoingOnBatteries", "false"),
                E("AllowHardTerminate", "true"), E("StartWhenAvailable", "false"), E("AllowStartOnDemand", "true"),
                E("Enabled", "true"), E("Hidden", "false"), E("ExecutionTimeLimit", "PT0S"), E("Priority", "5")),
            E("Actions", new System.Xml.Linq.XAttribute("Context", "Author"),
                E("Exec", E("Command", exePath), E("Arguments", HelperProtocol.HelperArgument),
                    E("WorkingDirectory", Path.GetDirectoryName(exePath) ?? ""))));
        return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" + task;
    }

    /// <summary>
    /// Выполняется в повышенном процессе (SysPulse.exe --install-helper-task / --remove-helper-task).
    /// Описание задачи пишется в папку, доступную на запись только администраторам: иначе его можно было бы
    /// подменить между записью и чтением.
    /// </summary>
    public static int RunElevatedCommand(string command, string? requestedBySid)
    {
        try
        {
            if (!TrustedPath.IsElevated) return ExitFailed;
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            string sid = identity.User?.Value ?? "";
            // Обычный пользователь подтвердил UAC чужой учётной записью администратора: задача создалась бы для неё.
            if (sid.Length == 0 || !string.Equals(sid, requestedBySid, StringComparison.OrdinalIgnoreCase)) return ExitOtherAccount;

            if (command == RemoveArgument)
                return RunSchtasks(TimeSpan.FromSeconds(10), out _, "/Delete", "/F", "/TN", TaskName) ? ExitOk : ExitFailed;

            string? exe = Environment.ProcessPath;
            if (exe == null || !IsPathProtectedForElevatedTask(exe) || !TrustedPath.IsProgramTamperProof(exe)) return ExitNotProtected;
            string? dir = TrustedPath.EnsureAdminDataDirectory();
            if (dir == null) return ExitFailed;
            string xmlPath = Path.Combine(dir, "helper-task.xml");
            try
            {
                File.WriteAllText(xmlPath, BuildTaskXml(Path.GetFullPath(exe), sid), System.Text.Encoding.Unicode);
                return RunSchtasks(TimeSpan.FromSeconds(10), out _, "/Create", "/F", "/TN", TaskName, "/XML", xmlPath) ? ExitOk : ExitFailed;
            }
            finally
            {
                try { File.Delete(xmlPath); } catch { }
            }
        }
        catch { return ExitFailed; }
    }

    /// <summary>Доступен ли тихий запуск этой копии SysPulse; если нет — почему.</summary>
    public static bool CanInstall(string? exePath, out LocText reason)
    {
        reason = LocText.Empty;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) reason = "Не удалось определить путь к SysPulse.exe.";
        else if (!IsPathProtectedForElevatedTask(exePath))
            reason = "Недоступно для этой копии: она лежит не в Program Files, и её exe может подменить любая программа. Выберите установку для всех пользователей в SysPulse-Setup.";
        else if (!TrustedPath.IsProgramTamperProof(exePath))
            reason = "Недоступно: файлы SysPulse в Program Files может изменить обычная программа (так бывает, если папку перенесли вручную). Переустановите SysPulse через SysPulse-Setup для всех пользователей.";
        return reason.IsEmpty;
    }

    /// <summary>Создаёт задачу в Планировщике заданий Windows (один запрос UAC). Ждёт ответа пользователя — не для UI-потока.</summary>
    public static bool Install(string? exePath, out LocText message)
    {
        exePath ??= Environment.ProcessPath;
        return CanInstall(exePath, out message)
            && RunSelfElevated(exePath!, InstallArgument, "Готово: помощник датчиков будет запускаться без окна UAC.", out message);
    }

    /// <summary>Удаляет задачу из Планировщика заданий Windows (один запрос UAC). Ждёт ответа пользователя — не для UI-потока.</summary>
    public static bool Uninstall(out LocText message)
    {
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
        {
            message = "Не удалось определить путь к SysPulse.exe.";
            return false;
        }
        return RunSelfElevated(exe, RemoveArgument, "Задача тихого запуска удалена.", out message);
    }

    private static bool RunSelfElevated(string exePath, string command, LocText successText, out LocText message)
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var psi = new ProcessStartInfo
            {
                FileName = Path.GetFullPath(exePath),
                Arguments = command + " " + identity.User?.Value,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Environment.SystemDirectory,
            };
            using var p = Process.Start(psi);
            if (p == null || !p.WaitForExit(30000))
            {
                message = "Планировщик заданий не ответил вовремя.";
                return false;
            }
            message = p.ExitCode switch
            {
                ExitOk => successText,
                ExitOtherAccount => "UAC подтверждён другой учётной записью. Тихий запуск работает, только если ваша учётная запись сама входит в группу администраторов.",
                ExitNotProtected => "Недоступно: файлы SysPulse в Program Files может изменить обычная программа (так бывает, если папку перенесли вручную). Переустановите SysPulse через SysPulse-Setup для всех пользователей.",
                _ => new LocText("Планировщик заданий вернул ошибку (код {0}).", p.ExitCode),
            };
            return p.ExitCode == ExitOk;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            message = "Действие отменено в окне UAC.";
            return false;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            return false;
        }
        finally
        {
            InvalidateCache();
        }
    }
}
