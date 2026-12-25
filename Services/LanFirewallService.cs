using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace PulseEye.Services;

/// <summary>
/// Разрешает входящие подключения к веб-панели только для процесса PulseEye и только на выбранный TCP-порт.
/// Без правила брандмауэра Windows (особенно в профиле «Общедоступная сеть») телефон бесконечно ждёт ответа.
/// Чтение правила работает без прав администратора; добавление — одноразовый запрос UAC.
/// </summary>
public static class LanFirewallService
{
    public static string RuleName(int port) => "PulseEye Web Panel TCP " + port;

    private static string NetshPath
    {
        get
        {
            // Never resolve netsh.exe through PATH: the rule is added with elevation.
            string system = Environment.GetFolderPath(Environment.SpecialFolder.System);
            string path = Path.Combine(system, "netsh.exe");
            if (!File.Exists(path)) throw new FileNotFoundException("System netsh.exe is missing", path);
            return path;
        }
    }

    private static string RuleArguments(int port, string? exe = null)
    {
        if (exe == null)
            return $"advfirewall firewall show rule name=\"{RuleName(port)}\" verbose";
        // Only trusted local networks. The panel is unencrypted HTTP, so it must never be
        // reachable from public Wi-Fi networks or routed subnets.
        return $"advfirewall firewall add rule name=\"{RuleName(port)}\" dir=in action=allow " +
               $"program=\"{exe}\" protocol=TCP localport={port} profile=private,domain " +
               "remoteip=localsubnet enable=yes";
    }

    public static bool HasRule(int port)
    {
        try
        {
            var psi = new ProcessStartInfo(NetshPath)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (string a in new[] { "advfirewall", "firewall", "show", "rule", "name=" + RuleName(port), "verbose" }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return false;
            string output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(3000)) { try { p.Kill(); } catch { } return false; }
            if (p.ExitCode != 0) return false;
            string? exe = Environment.ProcessPath;
            // Do not trust a rule merely by its display name. A legacy broad rule or a rule
            // for another program must not be silently accepted.
            if (string.IsNullOrWhiteSpace(exe) || output.IndexOf(exe, StringComparison.OrdinalIgnoreCase) < 0) return false;
            if (!output.Contains("localsubnet", StringComparison.OrdinalIgnoreCase)) return false;
            if (output.Contains("Public", StringComparison.OrdinalIgnoreCase)) return false;
            return output.Contains($"Private", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>Создаёт правило (при необходимости показывает UAC). true — правило есть; false — пользователь не разрешил или ошибка.</summary>
    public static bool EnsureRule(int port, string? executable = null)
    {
        if (HasRule(port)) return true;
        string exe = executable ?? Environment.ProcessPath ?? "";
        if (exe.Length == 0) return false;
        try
        {
            var psi = new ProcessStartInfo(NetshPath)
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
                Arguments = RuleArguments(port, exe),
            };
            using var p = Process.Start(psi);
            if (p == null) return false;
            p.WaitForExit(30000);
            return p.HasExited && p.ExitCode == 0 && HasRule(port);
        }
        catch (Win32Exception) { return false; } // 1223 — UAC отменён пользователем
        catch { return false; }
    }
}
