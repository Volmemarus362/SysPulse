using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using LibreHardwareMonitor.Hardware;

namespace PulseEye.Services.Fans;

/// <summary>Источник LHM для контроллера вентиляторов (реализуется HardwareSensors в Helper, в тестах — своим источником).</summary>
internal interface IFanHardware
{
    /// <summary>Объект синхронизации, под которым безопасно трогать Computer/датчики (общий с чтением телеметрии).</summary>
    object SyncRoot { get; }
    IReadOnlyList<IHardware> Hardware { get; }
    void UpdateAll();
}

internal readonly record struct FanThermals(double? CpuC, double? GpuC, double? MaxC);

internal readonly record struct FanApplyResult(bool Ok, LocText Error)
{
    public static FanApplyResult Success => new(true, LocText.Empty);
    public static FanApplyResult Fail(LocText error) => new(false, error);
}

/// <summary>
/// Вся работа с оборудованием вентиляторов на стороне повышенного помощника.
/// Вызывается только из FanHelperHost (сервер команд + сторож) под общим lock LHM.
/// </summary>
internal sealed class FanHardwareController
{
    private readonly IFanHardware _hardware;
    private readonly Action<string> _log;
    private readonly object _gate;
    private readonly List<FanChannelBinding> _bindings = new();
    private readonly Dictionary<string, FanChannelBinding> _byId = new(StringComparer.Ordinal);
    // Каналы, которые изменил именно этот экземпляр PulseEye. Возврат в Auto касается
    // только их: чужие настройки BIOS/других программ и нетронутые каналы не трогаем.
    private readonly HashSet<string> _owned = new(StringComparer.Ordinal);

    private double? _cpuC;
    private double? _boardC;
    private bool _overheatLatched;
    private string _safetyReason = "";
    private bool _restorePending;
    private string _lastRestoreError = "";
    private string _pendingReason = "";
    private bool _pendingSafety;
    private DateTime _lastRestoreAttemptUtc = DateTime.MinValue;
    private int _refreshes;

    public FanHardwareController(IFanHardware hardware, Action<string>? log = null)
    {
        _hardware = hardware ?? throw new ArgumentNullException(nameof(hardware));
        _log = log ?? (_ => { });
        _gate = hardware.SyncRoot;
        Refresh();
    }

    public double OverheatLimitC { get; set; } = FanProtocol.OverheatLimitC;
    public double OverheatHysteresisC { get; set; } = FanProtocol.OverheatHysteresisC;

    public bool OverheatLatched
    {
        get { lock (_gate) return _overheatLatched; }
    }

    public bool IsRestorePending
    {
        get { lock (_gate) return _restorePending; }
    }

    /// <summary>Пересканировать каналы LHM (вызывается при hello и в конструкторе).</summary>
    public void Refresh()
    {
        lock (_gate)
        {
            try { _hardware.UpdateAll(); }
            catch (Exception ex) { _log("FAN refresh UpdateAll: " + ex.Message); }
            List<FanChannelBinding> scanned;
            try { scanned = FanLhmDiscovery.Scan(_hardware.Hardware); }
            catch (Exception ex)
            {
                _log("FAN discovery error: " + ex.Message);
                scanned = new List<FanChannelBinding>();
            }
            _bindings.Clear();
            _byId.Clear();
            foreach (var b in scanned)
            {
                _bindings.Add(b);
                if (b.Info.Available && b.Control != null) _byId[b.Info.Id] = b;
            }
            _owned.RemoveWhere(id => !_byId.ContainsKey(id));
            _refreshes++;
            if (_refreshes == 1 || _refreshes % 60 == 0)
            {
                int available = 0;
                foreach (var b in _bindings)
                {
                    if (b.Info.Available)
                    {
                        available++;
                        _log($"FAN канал: {b.Info.Id} '{b.Info.Name}' {b.Info.MinPercent:0.#}..{b.Info.MaxPercent:0.#}% mode={b.Info.Mode}");
                    }
                    else
                    {
                        _log($"FAN канал недоступен: {b.Info.Id} '{b.Info.Name}' ({b.Info.UnavailableReason})");
                    }
                }
                _log($"FAN discovery: всего каналов {_bindings.Count}, управляемых {available}");
            }
        }
    }

    public List<FanDeviceInfo> GetDevices()
    {
        lock (_gate)
        {
            foreach (var b in _bindings) FanLhmDiscovery.RefreshDynamic(b);
            var result = new List<FanDeviceInfo>(_bindings.Count);
            foreach (var b in _bindings) result.Add(Copy(b.Info));
            return result;
        }
    }

    public void ReportTemperatures(double? cpuC, double? boardC)
    {
        lock (_gate)
        {
            _cpuC = SanitizeTemp(cpuC);
            _boardC = SanitizeTemp(boardC);
        }
    }

    public FanThermals GetThermals()
    {
        lock (_gate) return GetThermalsLocked();
    }

    /// <summary>Обновить защёлку перегрева по текущим температурам; вернуть true, если канал заблокирован перегревом.</summary>
    public bool UpdateOverheat()
    {
        lock (_gate)
        {
            var t = GetThermalsLocked();
            if (t.MaxC.HasValue)
            {
                if (t.MaxC.Value >= OverheatLimitC) _overheatLatched = true;
                else if (_overheatLatched && t.MaxC.Value <= OverheatLimitC - OverheatHysteresisC) _overheatLatched = false;
            }
            return _overheatLatched;
        }
    }

    public bool HasSoftwareChannels()
    {
        lock (_gate)
        {
            return _owned.Count > 0;
        }
    }

    /// <summary>Применить набор целей (все проверки до первой записи; проценты ограничиваются диапазоном канала).</summary>
    public FanApplyResult ApplyTargets(IReadOnlyList<FanTarget>? targets)
    {
        lock (_gate)
        {
            if (_overheatLatched)
                return FanApplyResult.Fail("перегрев: программное управление заблокировано, вентиляторы в Auto");
            if (targets == null || targets.Count == 0)
                return FanApplyResult.Fail("не заданы целевые значения");
            if (targets.Count > FanProtocol.MaxTargetsPerCommand)
                return FanApplyResult.Fail("слишком много целей за одну команду");

            var resolved = new List<(FanChannelBinding Binding, double Percent)>(targets.Count);
            foreach (var t in targets)
            {
                if (t == null) return FanApplyResult.Fail("пустая цель");
                if (!double.IsFinite(t.Percent) || t.Percent < 0 || t.Percent > 100)
                    return FanApplyResult.Fail("процент должен быть числом 0..100");
                if (!_byId.TryGetValue(t.Channel, out var b) || b.Control == null)
                    return FanApplyResult.Fail(new LocText("неизвестный или недоступный канал: {0}", t.Channel));
                // Нижний предел держит сам помощник: интерфейс — не единственная программа, которая может открыть канал.
                double lo = Math.Min(Math.Max(b.Info.MinPercent, FanProtocol.MinimumManualPercent), b.Info.MaxPercent);
                double clamped = Math.Clamp(t.Percent, lo, b.Info.MaxPercent);
                resolved.Add((b, clamped));
            }

            foreach (var (b, pct) in resolved)
            {
                // Фиксируем владение до записи: если SetSoftware частично применился и бросил
                // исключение, аварийный возврат обязан покрыть и этот канал.
                _owned.Add(b.Info.Id);
                try
                {
                    b.Control!.SetSoftware((float)pct);
                }
                catch (Exception ex)
                {
                    _log("FAN SetSoftware error: " + ex);
                    // Любая ошибка применения — немедленно возвращаем все каналы в Auto.
                    RestoreAllLocked("apply-error", safety: true);
                    return FanApplyResult.Fail(new LocText("ошибка применения: {0}", ex.Message));
                }
            }
            return FanApplyResult.Success;
        }
    }

    /// <summary>Вернуть в Auto один канал или все ("*" / null / пусто).</summary>
    public FanApplyResult SetAuto(string? channel)
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(channel) || channel == "*")
            {
                RestoreAllLocked("explicit-auto", safety: false);
                return _restorePending
                    ? FanApplyResult.Fail(new LocText("не удалось вернуть часть каналов в Auto: {0}", _lastRestoreError))
                    : FanApplyResult.Success;
            }
            if (!_byId.TryGetValue(channel, out var b) || b.Control == null)
                return FanApplyResult.Fail(new LocText("неизвестный или недоступный канал: {0}", channel));
            try
            {
                b.Control.SetDefault();
                _owned.Remove(channel);
                FanLhmDiscovery.RefreshDynamic(b);
                return FanApplyResult.Success;
            }
            catch (Exception ex)
            {
                _log("FAN SetDefault error (" + channel + "): " + ex);
                return FanApplyResult.Fail(new LocText("ошибка возврата в Auto: {0}", ex.Message));
            }
        }
    }

    public void RestoreAll(string reason, bool safety)
    {
        lock (_gate) RestoreAllLocked(reason ?? "", safety);
    }

    /// <summary>Повторная попытка вернуть каналы в Auto, если прошлая не удалась (не чаще раза в секунду).</summary>
    public void RetryPendingRestore()
    {
        lock (_gate)
        {
            if (!_restorePending) return;
            if (DateTime.UtcNow - _lastRestoreAttemptUtc < TimeSpan.FromSeconds(1)) return;
            _lastRestoreAttemptUtc = DateTime.UtcNow;
            RestoreAllLocked(_pendingReason, _pendingSafety);
        }
    }

    /// <summary>Забрать (и очистить) причину последнего аварийного возврата в Auto для передачи main.</summary>
    public string TakeSafetyReason()
    {
        lock (_gate)
        {
            string r = _safetyReason;
            _safetyReason = "";
            return r;
        }
    }

    private void RestoreAllLocked(string reason, bool safety)
    {
        bool wasSoftware = _owned.Count > 0;
        int failed = 0;
        var errors = new List<string>();
        foreach (var b in _bindings)
        {
            if (b.Control == null || !b.Info.Available || !_owned.Contains(b.Info.Id)) continue;
            try
            {
                b.Control.SetDefault();
                _owned.Remove(b.Info.Id);
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add(b.Info.Id + ": " + ex.Message);
                _log("FAN SetDefault error (" + reason + "): " + ex);
            }
            try { FanLhmDiscovery.RefreshDynamic(b); } catch { }
        }
        _restorePending = failed > 0;
        _lastRestoreError = string.Join("; ", errors);
        _pendingReason = reason;
        _pendingSafety = safety;
        _lastRestoreAttemptUtc = DateTime.UtcNow;
        if (failed > 0)
            _log($"FAN restore '{reason}': не удалось вернуть {failed} канал(ов): {_lastRestoreError}");
        else
            _log($"FAN restore '{reason}': все каналы в Auto");

        bool meaningful = safety && (wasSoftware || failed > 0
            || reason == "overheat" || reason == "apply-error"
            || reason == "watchdog-exception" || reason == "exception");
        if (meaningful && _safetyReason.Length == 0)
        {
            _safetyReason = reason;
            _log("FAN safety reset: " + reason);
        }
    }

    private FanThermals GetThermalsLocked()
    {
        double? gpu = ReadGpuTempLocked();
        double? max = null;
        Consider(_cpuC, ref max);
        Consider(gpu, ref max);
        Consider(_boardC, ref max);
        return new FanThermals(_cpuC, gpu, max);
    }

    private double? ReadGpuTempLocked()
    {
        double? best = null;
        foreach (var hw in _hardware.Hardware)
        {
            if (hw.HardwareType is not (HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel)) continue;
            ISensor[] sensors;
            try { sensors = hw.Sensors; }
            catch { continue; }
            double? core = null, fallback = null;
            foreach (var s in sensors)
            {
                if (s.SensorType != SensorType.Temperature) continue;
                double? v = null;
                try { if (s.Value is float f && f > 0 && f < 130) v = f; } catch { }
                if (v == null) continue;
                string n = (s.Name ?? "").ToLowerInvariant();
                if (n == "gpu core" || n.Contains("core") && !n.Contains("hot") && !n.Contains("junction") && !n.Contains("memory"))
                {
                    if (core == null || v.Value > core.Value) core = v;
                }
                else if (!n.Contains("hot") && !n.Contains("memory") && !n.Contains("junction"))
                {
                    if (fallback == null || v.Value > fallback.Value) fallback = v;
                }
            }
            double? g = core ?? fallback;
            if (g.HasValue && (best == null || g.Value > best.Value)) best = g;
        }
        return best.HasValue ? Math.Round(best.Value, 1) : null;
    }

    private static void Consider(double? t, ref double? max)
    {
        if (t.HasValue && (max == null || t.Value > max.Value)) max = t.Value;
    }

    private static double? SanitizeTemp(double? t)
    {
        if (!t.HasValue) return null;
        double v = t.Value;
        if (!double.IsFinite(v) || v <= 0 || v > 150) return null;
        return Math.Round(v, 1);
    }

    private static FanDeviceInfo Copy(FanDeviceInfo s) => new()
    {
        Id = s.Id,
        Name = s.Name,
        HardwareName = s.HardwareName,
        HardwareType = s.HardwareType,
        SensorName = s.SensorName,
        ControlId = s.ControlId,
        Available = s.Available,
        SupportsSoftwareControl = s.SupportsSoftwareControl,
        UnavailableReason = s.UnavailableReason,
        MinPercent = s.MinPercent,
        MaxPercent = s.MaxPercent,
        CurrentPercent = s.CurrentPercent,
        Rpm = s.Rpm,
        IsSoftwareControlled = s.IsSoftwareControlled,
        AppliedPercent = s.AppliedPercent,
        Mode = s.Mode,
        LastError = s.LastError,
    };
}
