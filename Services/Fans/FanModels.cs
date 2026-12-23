using System;
using System.Collections.Generic;

namespace SysPulse.Services.Fans;

/// <summary>Режим работы управления вентиляторами, выбранный пользователем.</summary>
public enum FanMode
{
    /// <summary>Управление отдано прошивке (LHM ControlMode.Default / SetDefault).</summary>
    Auto = 0,
    /// <summary>Ручные значения по каналам (ApplyManualAsync).</summary>
    Manual = 1,
    /// <summary>Тихий пресет: целевой % считается из температуры по кривой.</summary>
    Quiet = 2,
    /// <summary>Игровой пресет.</summary>
    Game = 3,
    /// <summary>Максимальные обороты (100%).</summary>
    Max = 4,
}

/// <summary>Пресеты, вычисляемые из температуры.</summary>
public enum FanPreset
{
    Quiet = 0,
    Game = 1,
    Max = 2,
}

public static class FanModeExtensions
{
    public static bool TryGetPreset(this FanMode mode, out FanPreset preset)
    {
        switch (mode)
        {
            case FanMode.Quiet: preset = FanPreset.Quiet; return true;
            case FanMode.Game: preset = FanPreset.Game; return true;
            case FanMode.Max: preset = FanPreset.Max; return true;
            default: preset = default; return false;
        }
    }

    public static FanMode ToMode(this FanPreset preset) => preset switch
    {
        FanPreset.Quiet => FanMode.Quiet,
        FanPreset.Game => FanMode.Game,
        FanPreset.Max => FanMode.Max,
        _ => throw new ArgumentOutOfRangeException(nameof(preset)),
    };

    public static string ToDisplayName(this FanMode mode) => mode switch
    {
        FanMode.Auto => "Авто",
        FanMode.Manual => "Вручную",
        FanMode.Quiet => "Тихо",
        FanMode.Game => "Игра",
        FanMode.Max => "Максимум",
        _ => mode.ToString(),
    };
}

/// <summary>
/// Описание одного канала вентилятора, как его видит LibreHardwareMonitor.
/// Канал без IControl (только чтение оборотов/скорости) отдаётся с Available=false,
/// SupportsSoftwareControl=false и причиной в UnavailableReason — ничего не выдумывается.
/// </summary>
public sealed class FanDeviceInfo
{
    /// <summary>Стабильный идентификатор канала (Identifier сенсора LHM, например "/gpu-nvidia/0/control/1").</summary>
    public string Id { get; set; } = "";
    /// <summary>Человекочитаемое имя, например "NVIDIA GeForce RTX 3070 — GPU Fan 1".</summary>
    public string Name { get; set; } = "";
    public string HardwareName { get; set; } = "";
    /// <summary>HardwareType LHM (GpuNvidia, Motherboard, ...).</summary>
    public string HardwareType { get; set; } = "";
    public string SensorName { get; set; } = "";
    /// <summary>Идентификатор IControl (обычно Id + "/control").</summary>
    public string ControlId { get; set; } = "";

    /// <summary>true — канал реально доступен и поддерживает программное управление (есть IControl).</summary>
    public bool Available { get; set; }
    public bool SupportsSoftwareControl { get; set; }
    public string UnavailableReason { get; set; } = "";

    public double MinPercent { get; set; }
    public double MaxPercent { get; set; }
    /// <summary>Текущее показание канала (скорость в %), если датчик отдаёт значение.</summary>
    public double? CurrentPercent { get; set; }
    /// <summary>Обороты (RPM) с парного Fan-датчика, если он есть.</summary>
    public double? Rpm { get; set; }

    /// <summary>Канал сейчас под программным управлением (LHM ControlMode.Software).</summary>
    public bool IsSoftwareControlled { get; set; }
    /// <summary>Значение, которое задано через IControl.SoftwareValue (только при IsSoftwareControlled).</summary>
    public double? AppliedPercent { get; set; }

    /// <summary>
    /// Состояние канала: "auto" (ControlMode.Default — прошивка), "software" (программное управление),
    /// "undefined" (LHM ещё не управлял каналом, прошивка), "unavailable" (управление не поддерживается).
    /// </summary>
    public string Mode { get; set; } = "unavailable";

    public string LastError { get; set; } = "";
}

/// <summary>Снимок состояния подсистемы вентиляторов для UI. Неизменяемый после публикации.</summary>
public sealed class FanStateSnapshot
{
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.Now;
    /// <summary>Есть ли рабочий канал управления до повышенного помощника.</summary>
    public bool Connected { get; init; }
    /// <summary>Запущен ли повышенный помощник (по данным HelperClient).</summary>
    public bool HelperRunning { get; init; }
    /// <summary>"available" | "partial" | "unavailable".</summary>
    public string Availability { get; init; } = FanAvailability.Unavailable;
    public string StatusText { get; init; } = "";
    public FanMode Mode { get; init; } = FanMode.Auto;
    public IReadOnlyList<FanDeviceInfo> Devices { get; init; } = Array.Empty<FanDeviceInfo>();
    public double? CpuTempC { get; init; }
    public double? GpuTempC { get; init; }
    public double? MaxTempC { get; init; }
    public double OverheatLimitC { get; init; } = FanProtocol.OverheatLimitC;
    public bool Overheat { get; init; }
    /// <summary>Причина последнего аварийного возврата в Auto (пусто — не было).</summary>
    public string LastSafetyReason { get; init; } = "";
    public DateTimeOffset? LastSafetyAt { get; init; }
    public string Error { get; init; } = "";
}

public static class FanAvailability
{
    public const string Available = "available";
    public const string Partial = "partial";
    public const string Unavailable = "unavailable";
}

/// <summary>Результат операции управления вентиляторами.</summary>
public sealed record FanOperationResult(bool Ok, string Message, FanStateSnapshot Snapshot)
{
    /// <summary>Фактически применённый процент (после ограничения диапазоном канала), если применимо.</summary>
    public double? AppliedPercent { get; init; }
}
