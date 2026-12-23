namespace SysPulse.Services;

/// <summary>Состояние сенсора NVIDIA NVML.</summary>
public enum GpuHealth
{
    /// <summary>NVML ещё не инициализирована или недоступна (нет DLL, драйвера или видеокарты).</summary>
    Unavailable = 0,
    /// <summary>Сенсор ранее работал, но потерял устройство или библиотеку и переинициализируется с задержкой.</summary>
    Recovering = 1,
    /// <summary>Сенсор исправен и читает данные.</summary>
    Ok = 2,
}

/// <summary>Текущая политика управления вентиляторами GPU (nvmlFanControlPolicy_t).</summary>
public enum FanPolicy
{
    Unknown = -1,
    /// <summary>Автоматическое температурное управление (NVML_FAN_POLICY_TEMPERATURE_CONTINOUS_SW = 0).</summary>
    TemperatureControlled = 0,
    /// <summary>Ручное управление (NVML_FAN_POLICY_MANUAL = 1).</summary>
    Manual = 1,
}

/// <summary>
/// Возможности управления вентиляторами. Запрос только читает состояние и никогда не меняет скорость вентиляторов.
/// </summary>
public sealed class FanControlCapability
{
    /// <summary>Доступно полное управление: ручная установка скорости и возврат в автоматический режим.</summary>
    public bool Supported { get; init; }

    /// <summary>Доступен возврат в автоматический режим (nvmlDeviceSetDefaultFanSpeed_v2 / nvmlDeviceSetFanControlPolicy).</summary>
    public bool AutoRestoreSupported { get; init; }

    public int FanCount { get; init; }

    /// <summary>Минимальная допустимая скорость в процентах (по данным NVML, в пределах 0..100).</summary>
    public int MinPercent { get; init; }

    /// <summary>Максимальная допустимая скорость в процентах (по данным NVML, в пределах 0..100).</summary>
    public int MaxPercent { get; init; }

    public int? CurrentPercent { get; init; }

    public FanPolicy CurrentPolicy { get; init; } = FanPolicy.Unknown;

    /// <summary>Пояснение для пользователя; переводится в момент показа.</summary>
    public LocText Message { get; init; }
}

/// <summary>Команды видеокарте, которым нужны права администратора: реализует <see cref="NvmlSensor"/>, в тестах — подделка.</summary>
public interface IGpuFanDevice : IDisposable
{
    FanCommandResult SetFanManual(int percent);
    FanCommandResult SetFanAuto();
    /// <summary>Управляет ли всеми вентиляторами прошивка (только чтение); null — видеокарта не сообщает.</summary>
    bool? IsFanAuto();
    FanCommandResult SetPowerLimitWatts(double watts);
    FanCommandResult ResetPowerLimitDefault();
}

/// <summary>Результат явной команды управления вентиляторами (<see cref="NvmlSensor.SetFanManual"/>, <see cref="NvmlSensor.SetFanAuto"/>).</summary>
public sealed record FanCommandResult(bool Ok, LocText Message, int? AppliedPercent)
{
    /// <summary>Код возврата NVML (0 — успех).</summary>
    public int ErrorCode { get; init; }

    /// <summary>Команда относилась к автоматическому режиму.</summary>
    public bool Auto { get; init; }
}
