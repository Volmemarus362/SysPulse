using System.Diagnostics;
using System.Globalization;
using System.Management;
using Microsoft.Win32;

namespace SysPulse.Services;

public sealed class DiskMeta
{
    public int Index { get; init; }
    public string Model { get; init; } = "";
    public string Letters { get; init; } = "";
    public string Letter { get; init; } = "";
}

/// <summary>Разовые сведения о железе: частота ОЗУ, модели накопителей, имя процессора.</summary>
public sealed class HardwareInfo
{
    public string RamSpeedText { get; private set; } = "—";
    public LocText RamConfigText { get; private set; }
    /// <summary>Пусто, если Windows не сообщила модель: тогда интерфейс пишет просто «Процессор».</summary>
    public string CpuName { get; private set; } = "";
    public List<DiskMeta> Disks { get; private set; } = new();

    public static HardwareInfo Load()
    {
        var info = new HardwareInfo();
        try { info.ReadCpuName(); } catch { }
        try { info.ReadMemory(); } catch { }
        try { info.ReadDisks(); } catch { }
        return info;
    }

    private void ReadCpuName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            var raw = (key?.GetValue("ProcessorNameString") as string ?? "").Trim();
            raw = raw.Replace("AMD ", "", StringComparison.OrdinalIgnoreCase);
            int idx = raw.IndexOf(" with ", StringComparison.OrdinalIgnoreCase);
            if (idx > 0) raw = raw[..idx];
            if (!string.IsNullOrWhiteSpace(raw)) CpuName = raw;
        }
        catch { }
    }

    private void ReadMemory()
    {
        int sticks = 0;
        int speed = 0;
        var capacities = new List<double>();
        using var searcher = new ManagementObjectSearcher("SELECT Capacity, ConfiguredClockSpeed, Speed FROM Win32_PhysicalMemory");
        foreach (ManagementObject mo in searcher.Get())
        {
            sticks++;
            try
            {
                int configured = Convert.ToInt32(mo["ConfiguredClockSpeed"] ?? 0);
                int rated = Convert.ToInt32(mo["Speed"] ?? 0);
                int s = configured > 0 ? configured : rated;
                if (s > 0) speed = speed == 0 ? s : Math.Min(speed, s);
                capacities.Add(Convert.ToDouble(mo["Capacity"] ?? 0) / (1024.0 * 1024.0 * 1024.0));
            }
            catch { }
            mo.Dispose();
        }
        if (speed > 0) RamSpeedText = $"{speed} MT/s";
        if (sticks > 0)
        {
            capacities.Sort();
            double perStick = capacities.Count > 0 ? Math.Round(capacities[0]) : 0;
            var capacity = capacities.Distinct().Count() == 1
                ? new LocText("{0} ГБ", $"{sticks}×{perStick.ToString("0", CultureInfo.InvariantCulture)}")
                : new LocText("{0} ГБ", (int)Math.Round(capacities.Sum()));
            LocText channels = sticks == 1 ? "1 канал" : sticks % 2 == 0 ? "2 канала" : "";
            RamConfigText = LocText.Join(" · ", new[] { capacity, channels });
        }
    }

    private void ReadDisks()
    {
        var list = new List<DiskMeta>();
        // DeviceID обязателен: без ключевого свойства связь GetRelated с разделами не разрешается.
        using var searcher = new ManagementObjectSearcher("SELECT DeviceID, Index, Model FROM Win32_DiskDrive");
        foreach (ManagementObject disk in searcher.Get())
        {
            int index = -1;
            try { index = Convert.ToInt32(disk["Index"]); } catch { }
            string model = (disk["Model"] as string ?? "").Trim();
            var letters = new List<string>();
            try
            {
                foreach (ManagementObject part in disk.GetRelated("Win32_DiskPartition"))
                {
                    foreach (ManagementObject logical in part.GetRelated("Win32_LogicalDisk"))
                    {
                        var id = (logical["DeviceID"] as string ?? "").Trim();
                        if (id.Length >= 1) letters.Add(id[..1]);
                        logical.Dispose();
                    }
                    part.Dispose();
                }
            }
            catch { }
            disk.Dispose();
            if (index < 0) continue;
            letters = letters.Distinct().OrderBy(x => x).ToList();
            list.Add(new DiskMeta
            {
                Index = index,
                Model = model,
                Letters = string.Join("/", letters),
                Letter = letters.FirstOrDefault() ?? "",
            });
        }
        // Сначала диски с буквами (C, D, E), затем остальные.
        Disks = list.OrderBy(d => string.IsNullOrEmpty(d.Letter) ? 1 : 0).ThenBy(d => d.Letter).ThenBy(d => d.Index).ToList();
    }
}

/// <summary>Активность физических накопителей (100% − Idle Time), как в диспетчере задач.</summary>
public sealed class DiskActivitySensor : IDisposable
{
    private readonly Dictionary<int, PerformanceCounter> _counters = new();

    public DiskActivitySensor(IEnumerable<int> diskIndexes)
    {
        try
        {
            var category = new PerformanceCounterCategory("PhysicalDisk");
            var instances = category.GetInstanceNames();
            foreach (int index in diskIndexes)
            {
                string? instance = instances.FirstOrDefault(i => i == index.ToString() || i.StartsWith(index + " ", StringComparison.Ordinal));
                if (instance == null) continue;
                var counter = new PerformanceCounter("PhysicalDisk", "% Idle Time", instance, readOnly: true);
                try { _ = counter.NextValue(); } catch { }
                _counters[index] = counter;
            }
        }
        catch { }
    }

    public double? Read(int diskIndex)
    {
        if (!_counters.TryGetValue(diskIndex, out var counter)) return null;
        try
        {
            float idle = counter.NextValue();
            return Fmt.Clamp(100.0 - idle, 0, 100);
        }
        catch { return null; }
    }

    public void Dispose()
    {
        foreach (var c in _counters.Values)
        {
            try { c.Dispose(); } catch { }
        }
        _counters.Clear();
    }
}
