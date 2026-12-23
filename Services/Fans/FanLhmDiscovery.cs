using System.Collections.Generic;
using System.Linq;
using LibreHardwareMonitor.Hardware;

namespace SysPulse.Services.Fans;

/// <summary>Найденный канал LHM: публичное описание + живые ссылки на датчик/управление.</summary>
internal sealed class FanChannelBinding
{
    public FanDeviceInfo Info { get; init; } = new();
    public ISensor? Sensor { get; init; }
    public IControl? Control { get; init; }
    public ISensor? RpmSensor { get; init; }
}

/// <summary>
/// Честный discovery каналов вентиляторов по уже открытому Computer LHM.
/// Каналом управления считается только сенсор, у которого LHM отдаёт IControl (ISensor.Control).
/// Fan-датчики без IControl показываются как Available=false (только чтение оборотов).
/// </summary>
public static class FanLocalDiscovery
{
    /// <summary>
    /// Прочитать описания каналов без запуска повышенного помощника (то, что видит текущий процесс).
    /// Значения датчиков берутся из последнего Update оборудования.
    /// </summary>
    public static IReadOnlyList<FanDeviceInfo> Discover(IEnumerable<IHardware>? hardware)
    {
        if (hardware == null) return Array.Empty<FanDeviceInfo>();
        var bindings = FanLhmDiscovery.Scan(hardware);
        return bindings.Select(b => b.Info).ToList();
    }
}

internal static class FanLhmDiscovery
{
    public static List<FanChannelBinding> Scan(IEnumerable<IHardware> hardware)
    {
        var list = new List<FanChannelBinding>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var hw in hardware)
        {
            try { ScanHardware(hw, list, seen); }
            catch { /* один сбойный узел не должен ломать остальные каналы */ }
        }
        return list;
    }

    private static void ScanHardware(IHardware hw, List<FanChannelBinding> list, HashSet<string> seen)
    {
        // Видеокартой управляет отдельный NVML-канал SysPulse. Не дублируем её здесь:
        // два независимых писателя в один GPU-вентилятор конфликтуют между собой.
        if (hw.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel) return;
        ISensor[] sensors;
        try { sensors = hw.Sensors; }
        catch { sensors = Array.Empty<ISensor>(); }

        // 1) Управляемые каналы: сенсор с IControl.
        var controlNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var controlled = new List<(ISensor Sensor, IControl Control)>();
        foreach (var s in sensors)
        {
            IControl? control;
            try { control = s.Control; }
            catch { control = null; }
            if (control == null) continue;
            string id = SafeIdentifier(s);
            if (id.Length == 0 || !seen.Add(id)) continue;
            controlled.Add((s, control));
            controlNames.Add(SafeName(s));
            list.Add(CreateBinding(hw, s, control, id));
        }

        // 2) Fan-датчики без управления — честно "unavailable" (не путать с парным управляемым каналом).
        foreach (var s in sensors)
        {
            if (s.SensorType != SensorType.Fan) continue;
            string name = SafeName(s);
            if (controlNames.Contains(name)) continue;
            string id = SafeIdentifier(s);
            if (id.Length == 0 || !seen.Add(id)) continue;
            list.Add(new FanChannelBinding
            {
                Sensor = s,
                RpmSensor = s,
                Info = new FanDeviceInfo
                {
                    Id = id,
                    Name = $"{SafeName(hw)} — {name}",
                    HardwareName = SafeName(hw),
                    HardwareType = SafeHardwareType(hw),
                    SensorName = name,
                    Available = false,
                    SupportsSoftwareControl = false,
                    UnavailableReason = "LibreHardwareMonitor не предоставляет управление этим вентилятором (нет IControl)",
                    Mode = "unavailable",
                    CurrentPercent = null,
                    Rpm = TryValue(s),
                },
            });
        }

        IHardware[] subs;
        try { subs = hw.SubHardware; }
        catch { subs = Array.Empty<IHardware>(); }
        foreach (var sub in subs) ScanHardware(sub, list, seen);
    }

    private static FanChannelBinding CreateBinding(IHardware hw, ISensor sensor, IControl control, string id)
    {
        double min = 0, max = 100;
        LocText reason = default;
        try
        {
            min = control.MinSoftwareValue;
            max = control.MaxSoftwareValue;
        }
        catch (Exception ex)
        {
            reason = new LocText("не удалось прочитать диапазон значений: {0}", ex.Message);
        }
        if (!double.IsFinite(min)) min = 0;
        if (!double.IsFinite(max)) max = 100;
        min = Math.Clamp(min, 0, 100);
        max = Math.Clamp(max, 0, 100);
        if (max < min) max = min;
        if (reason.IsEmpty && max <= min)
        {
            reason = new LocText("некорректный диапазон значений LHM: {0:0.##}..{1:0.##}%", min, max);
        }
        bool available = reason.IsEmpty;

        ISensor? rpm = null;
        try
        {
            rpm = hw.Sensors.FirstOrDefault(x => x.SensorType == SensorType.Fan && x.Index == sensor.Index);
            if (rpm == null)
            {
                string name = SafeName(sensor);
                rpm = hw.Sensors.FirstOrDefault(x => x.SensorType == SensorType.Fan
                                                     && string.Equals(SafeName(x), name, StringComparison.OrdinalIgnoreCase));
            }
        }
        catch { }

        var info = new FanDeviceInfo
        {
            Id = id,
            Name = $"{SafeName(hw)} — {SafeName(sensor)}",
            HardwareName = SafeName(hw),
            HardwareType = SafeHardwareType(hw),
            SensorName = SafeName(sensor),
            ControlId = SafeIdentifier(control),
            SupportsSoftwareControl = available,
            Available = available,
            UnavailableReason = reason,
            MinPercent = Math.Round(min, 2),
            MaxPercent = Math.Round(max, 2),
        };
        var binding = new FanChannelBinding { Info = info, Sensor = sensor, Control = control, RpmSensor = rpm };
        RefreshDynamic(binding);
        return binding;
    }

    /// <summary>Обновить текущие значения (скорость, обороты, режим LHM) в описании канала.</summary>
    public static void RefreshDynamic(FanChannelBinding b)
    {
        var info = b.Info;
        info.LastError = "";
        if (b.Sensor != null)
        {
            try { info.CurrentPercent = TryValue(b.Sensor); }
            catch (Exception ex) { info.LastError = new LocText("ошибка чтения датчика: {0}", ex.Message); }
        }
        if (b.RpmSensor != null)
        {
            try { info.Rpm = TryValue(b.RpmSensor); }
            catch { }
        }
        if (b.Control == null)
        {
            info.IsSoftwareControlled = false;
            info.AppliedPercent = null;
            info.Mode = "unavailable";
            return;
        }
        try
        {
            var mode = b.Control.ControlMode;
            info.Mode = mode switch
            {
                ControlMode.Software => "software",
                ControlMode.Default => "auto",
                _ => "undefined",
            };
            info.IsSoftwareControlled = mode == ControlMode.Software;
            info.AppliedPercent = info.IsSoftwareControlled ? Math.Round((double)b.Control.SoftwareValue, 2) : null;
        }
        catch (Exception ex)
        {
            info.LastError = ex.Message;
            info.IsSoftwareControlled = false;
            info.AppliedPercent = null;
            info.Mode = "auto";
        }
    }

    private static double? TryValue(ISensor s)
    {
        try
        {
            float? v = s.Value;
            if (v is float f && float.IsFinite(f)) return Math.Round((double)f, 2);
        }
        catch { }
        return null;
    }

    private static string SafeName(IHardware hw)
    {
        try { return hw.Name ?? ""; }
        catch { return ""; }
    }

    private static string SafeName(ISensor s)
    {
        try { return s.Name ?? ""; }
        catch { return ""; }
    }

    private static string SafeHardwareType(IHardware hw)
    {
        try { return hw.HardwareType.ToString(); }
        catch { return ""; }
    }

    private static string SafeIdentifier(ISensor s)
    {
        try { return s.Identifier.ToString() ?? ""; }
        catch { return ""; }
    }

    private static string SafeIdentifier(IControl c)
    {
        try { return c.Identifier.ToString() ?? ""; }
        catch { return ""; }
    }
}
