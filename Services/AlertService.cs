using System.Media;

namespace SysPulse.Services;

public enum AlertSeverity { Info, Warning, Critical }

public sealed record AlertEvent(
    DateTime Timestamp,
    string Key,
    AlertSeverity Severity,
    LocText Title,
    LocText Message);

/// <summary>
/// Умный движок уведомлений безопасности и периферии:
///  * низкий заряд беспроводных мышей/наушников/клавиатур/геймпадов;
///  * перегрев GPU, GPU Hotspot, CPU, SSD;
///  * защита от заклинившего вентилятора GPU (0 RPM под высокой нагрузкой и температурой).
/// Имеет строгий анти-спам cooldown по каждому ключу и историю последних событий.
/// </summary>
public sealed class AlertService
{
    private const int MaxRecentAlerts = 50;
    private readonly object _sync = new();
    private readonly Func<DateTime> _clock;
    private readonly TimeSpan _cooldown;
    private readonly Dictionary<string, DateTime> _lastFiredUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<AlertEvent> _recent = new();
    /// <summary>Устройства, о низком заряде которых уже предупредили. Повтор — только после подзарядки.</summary>
    private readonly HashSet<string> _lowBattery = new(StringComparer.OrdinalIgnoreCase);
    private const int BatteryHysteresis = 5;
    private static readonly TimeSpan ZeroRpmDelay = TimeSpan.FromSeconds(10);
    private DateTime? _zeroRpmSince;

    public event Action<AlertEvent>? AlertRaised;

    public AlertService(TimeSpan? cooldown = null, Func<DateTime>? clock = null)
    {
        _cooldown = cooldown ?? TimeSpan.FromMinutes(5);
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    public IReadOnlyList<AlertEvent> RecentAlerts
    {
        get { lock (_sync) return _recent.ToArray(); }
    }

    public void ClearHistory()
    {
        lock (_sync)
        {
            _recent.Clear();
            _lastFiredUtc.Clear();
            _lowBattery.Clear();
            _zeroRpmSince = null;
        }
    }

    /// <summary>Проверяет очередной снимок датчиков и возвращает новые сработавшие алерты.</summary>
    public IReadOnlyList<AlertEvent> Evaluate(SensorSnapshot s, AppSettings cfg)
    {
        if (!cfg.AlertsEnabled) return Array.Empty<AlertEvent>();
        var fired = new List<AlertEvent>();
        DateTime nowUtc = _clock();

        // 1. Низкий заряд беспроводной периферии (только если не заряжается).
        if (s.WirelessBatteries is { Count: > 0 })
        {
            foreach (var dev in s.WirelessBatteries)
            {
                // Пока уровень неизвестен (мышь спит), состояние не меняем: иначе после пробуждения предупреждение повторится.
                if (!dev.ReportsLevel || dev.Percent == null) continue;
                string key = "hid_low:" + dev.DeviceId;
                bool low = dev.IsCharging != true && dev.Percent.Value <= cfg.AlertBatteryPercent;
                bool first;
                lock (_sync)
                {
                    if (dev.IsCharging == true || dev.Percent.Value > cfg.AlertBatteryPercent + BatteryHysteresis) _lowBattery.Remove(key);
                    first = low && _lowBattery.Add(key);
                }
                if (first)
                {
                    TryFire(fired, nowUtc, key, AlertSeverity.Warning,
                        new LocText("Низкий заряд: {0}", dev.Name),
                        new LocText("Осталось {0}% — поставьте устройство на зарядку до следующей игры.", dev.Percent.Value), cfg);
                }
            }
        }

        // 2. Перегрев GPU / Hotspot.
        if (s.GpuOk && s.GpuTempSensorAvailable && s.GpuTemp >= cfg.AlertGpuTempC)
        {
            TryFire(fired, nowUtc, "gpu_temp", AlertSeverity.Critical,
                new LocText("Перегрев GPU: {0:0}°C", s.GpuTemp),
                new LocText("{0}: {1:0}°C при пороге {2}°C. Проверьте охлаждение или кривую кулера.", s.GpuTitle, s.GpuTemp, cfg.AlertGpuTempC), cfg);
        }
        if (s.GpuHotspotC is double hs && hs >= cfg.AlertGpuHotspotC)
        {
            TryFire(fired, nowUtc, "gpu_hotspot", AlertSeverity.Critical,
                new LocText("Горячая точка GPU: {0:0}°C", hs),
                new LocText("GPU Hotspot: {0:0}°C при пороге {1}°C.", hs, cfg.AlertGpuHotspotC), cfg);
        }

        // 3. Перегрев CPU.
        if (s.CpuTempC is double ct && ct >= cfg.AlertCpuTempC)
        {
            TryFire(fired, nowUtc, "cpu_temp", AlertSeverity.Critical,
                new LocText("Перегрев CPU: {0:0}°C", ct),
                new LocText("Процессор нагрелся до {0:0}°C при пороге {1}°C.", ct, cfg.AlertCpuTempC), cfg);
        }

        // 4. Перегрев SSD.
        if (s.Disks is { Count: > 0 })
        {
            foreach (var d in s.Disks)
            {
                if (!cfg.IsDiskVisible(d.Index)) continue;
                if (d.TempC is double dt && dt >= cfg.AlertSsdTempC)
                {
                    string label = string.IsNullOrWhiteSpace(d.Letter) ? d.ShortModel : $"{d.Letter}: {d.ShortModel}";
                    TryFire(fired, nowUtc, $"ssd_temp:{d.Index}", AlertSeverity.Warning,
                        new LocText("Нагрев SSD: {0:0}°C", dt),
                        new LocText("Накопитель {0} нагрелся до {1:0}°C при пороге {2}°C.", label, dt, cfg.AlertSsdTempC), cfg);
                }
            }
        }

        // 5. Остановка вентилятора GPU: карта горячая, обороты заданы, а датчик показывает 0.
        // Без датчика оборотов судить не о чем, а кратковременный 0 бывает при раскрутке, поэтому нужны 10 секунд подряд.
        bool stalled = cfg.AlertFanZeroRpm && s.GpuTempOk && s.GpuFanRpmKnown && s.GpuFanCount > 0
            && s.GpuTemp >= 70 && s.GpuLoad >= 50 && s.GpuFanPercent >= 25 && s.GpuFanRpm <= 1;
        bool confirmed;
        lock (_sync)
        {
            _zeroRpmSince = stalled ? _zeroRpmSince ?? nowUtc : null;
            confirmed = _zeroRpmSince is DateTime since && nowUtc - since >= ZeroRpmDelay;
        }
        if (confirmed)
        {
            TryFire(fired, nowUtc, "gpu_fan_zero_rpm", AlertSeverity.Critical,
                "Остановка вентилятора GPU (0 RPM)!",
                new LocText("{0}: температура {1:0}°C, кулеру задано {2:0}%, но обороты 0 RPM. Проверьте вентилятор!", s.GpuTitle, s.GpuTemp, s.GpuFanPercent), cfg);
        }
        return fired;
    }

    private void TryFire(List<AlertEvent> fired, DateTime nowUtc, string key, AlertSeverity severity, LocText title, LocText message, AppSettings cfg)
    {
        AlertEvent ev;
        lock (_sync)
        {
            if (_lastFiredUtc.TryGetValue(key, out var last) && nowUtc - last < _cooldown)
                return;
            _lastFiredUtc[key] = nowUtc;
            ev = new AlertEvent(DateTime.Now, key, severity, title, message);
            _recent.Insert(0, ev);
            if (_recent.Count > MaxRecentAlerts)
                _recent.RemoveRange(MaxRecentAlerts, _recent.Count - MaxRecentAlerts);
        }
        fired.Add(ev);
        if (cfg.AlertSound && severity == AlertSeverity.Critical)
        {
            try { SystemSounds.Hand.Play(); } catch { }
        }
        try { AlertRaised?.Invoke(ev); } catch { }
    }
}
