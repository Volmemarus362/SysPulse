using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace SysPulse.Services;

/// <summary>
/// Показания одного GPU, полученные через NVML. Недоступные поля равны 0 (проценты вентиляторов по умолчанию 0..100).
/// </summary>
public sealed class GpuReading
{
    // --- Базовые поля (используются существующим UI) ---
    public string Name = "";
    public double Load, TempC, MemUsedMb, MemTotalMb, PowerW, FanPercent, ClockMhz;

    // --- Температуры и пороги (°C) ---
    public double ThermalSlowdownTempC, ShutdownTempC, GpuMaxTempC, MemMaxTempC;

    // --- Частоты (МГц): текущие и максимальные ---
    public double ClockGraphicsMhz, ClockMemMhz;
    public double ClockMaxGraphicsMhz, ClockMaxSmMhz, ClockMaxMemMhz;

    // --- Вентиляторы ---
    public int FanCount;
    public double FanRpm;
    public bool FanRpmKnown;
    public double FanMinPercent = NvmlSensor.FanPercentMin, FanMaxPercent = NvmlSensor.FanPercentMax;
    /// <summary>Проценты каждого вентилятора (если NVML их вернул); пустой массив, если данные недоступны.</summary>
    public double[] FanPercents = Array.Empty<double>();

    // --- Питание (Вт) ---
    public double PowerLimitW, PowerMinW, PowerMaxW, PowerDefaultW, EnforcedPowerLimitW;

    // --- Причины троттлинга (NVML clocks event / throttle reasons) ---
    public ulong ThrottleReasons, SupportedThrottleReasons;
    public bool GpuIdle;                    // 0x1   NVML_CLOCKS_EVENT_REASON_GPU_IDLE
    public bool ApplicationsClocksSetting;  // 0x2   Clocks are set to application-specific values
    public bool SwPowerCap;                 // 0x4   Software power cap
    public bool HwSlowdown;                 // 0x8   Hardware slowdown
    public bool SyncBoost;                  // 0x10  Sync boost
    public bool SwThermalSlowdown;          // 0x20  Software thermal slowdown
    public bool HwThermalSlowdown;          // 0x40  Hardware thermal slowdown
    public bool HwPowerBrakeSlowdown;       // 0x80  Hardware power brake slowdown
    public bool DisplayClockSetting;        // 0x100 Display clock setting
    public bool BoardLimit;                 // 0x200 Board limit policy
    public bool Reliability;                // 0x400 Reliability policy

    // Короткие алиасы под имена, запрошенные интегратором.
    public bool Thermal => HwThermalSlowdown;
    public bool Power => SwPowerCap;
    public bool HardwareSlowdown => HwSlowdown;
    public bool SwThermal => SwThermalSlowdown;
}

/// <summary>
/// Прямое чтение телеметрии NVIDIA через NVML (nvml.dll из драйвера). Без прав администратора (только чтение).
/// <para>
/// nvml.dll загружается динамически через <see cref="NativeLibrary"/> (System32\nvml.dll, затем обычный поиск по имени),
/// а не через статический DllImport: после обновления/переустановки драйвера старую библиотеку можно выгрузить и загрузить новую.
/// При ошибке чтения (UNINITIALIZED, NOT_SUPPORTED, GPU_IS_LOST, RESET_REQUIRED, NO_PERMISSION и т.п.) сенсор
/// помечается нездоровым, вызывает nvmlShutdown, освобождает дескриптор, выгружает библиотеку и переинициализируется
/// с экспоненциальной задержкой (1, 2, 4, 8, 16, 30, 30... с). Инициализация ленивая: <see cref="TryRead"/> и
/// <see cref="EnsureReadable"/> сами пытаются переподключиться, когда подошло время. Все методы потокобезопасны.
/// </para>
/// <para>Методы чтения телеметрии никогда не меняют скорость вентиляторов — для этого есть только явные SetFanManual/SetFanAuto.</para>
/// </summary>
public sealed class NvmlSensor : IGpuFanDevice
{
    public const int FanPercentMin = 0;
    public const int FanPercentMax = 100;

    // NVML error codes (nvmlReturn_t)
    private const int NvmlSuccess = 0;
    // Коды, после которых сессия NVML больше не оживёт сама: её нужно открыть заново.
    private const int NvmlUninitialized = 1, NvmlInvalidArgument = 2, NvmlDriverNotLoaded = 9, NvmlGpuIsLost = 15,
        NvmlLibRmVersionMismatch = 18, NvmlUnknown = 999;
    public const int NoPermission = 4;
    private const int NvmlErrorFunctionNotFound = 13;

    // nvmlTemperatureSensors_t
    private const int NvmlTemperatureGpu = 0;
    // nvmlClockType_t
    private const int NvmlClockGraphics = 0, NvmlClockSm = 1, NvmlClockMem = 2;
    // nvmlTemperatureThresholds_t (проверено по nvml.h 13.5: SHUTDOWN=0, SLOWDOWN=1, MEM_MAX=2, GPU_MAX=3)
    private const int NvmlTempThresholdShutdown = 0, NvmlTempThresholdSlowdown = 1, NvmlTempThresholdMemMax = 2, NvmlTempThresholdGpuMax = 3;
    // nvmlFanControlPolicy_t
    private const uint NvmlFanPolicyTemperatureControlled = 0, NvmlFanPolicyManual = 1;

    // nvmlClocksEventReason* (те же биты у устаревших nvmlClocksThrottleReason*)
    private const ulong ReasonGpuIdle = 0x1UL;
    private const ulong ReasonApplicationsClocksSetting = 0x2UL;
    private const ulong ReasonSwPowerCap = 0x4UL;
    private const ulong ReasonHwSlowdown = 0x8UL;
    private const ulong ReasonSyncBoost = 0x10UL;
    private const ulong ReasonSwThermalSlowdown = 0x20UL;
    private const ulong ReasonHwThermalSlowdown = 0x40UL;
    private const ulong ReasonHwPowerBrakeSlowdown = 0x80UL;
    private const ulong ReasonDisplayClockSetting = 0x100UL;
    private const ulong ReasonBoardLimit = 0x200UL;
    private const ulong ReasonReliability = 0x400UL;

    private const uint MaxFanCountSanity = 32;
    private const int MaxBackoffSeconds = 30;

    private static readonly string[] LibraryCandidates = BuildLibraryCandidates();
    private static readonly uint FanSpeedInfoVersion = (uint)(Marshal.SizeOf<FanSpeedInfo>() | (1 << 24));

    private readonly object _sync = new();

    private IntPtr _library;
    private NvmlApi? _api;
    private IntPtr _device;
    private bool _nvmlInitialized;
    private bool _disposed;
    private bool _everInitialized;
    private bool _available;
    private GpuHealth _health = GpuHealth.Unavailable;
    private LocText _status;
    private string _name = "";
    private string _driverVersion = "";
    private string _libraryPath = "";
    private int _recoveryAttempts;
    private DateTime _nextAttemptUtc = DateTime.MinValue;
    private DateTime? _lastSuccessLocal;

    /// <summary>Сенсор исправен и данные читаются. Во время восстановления/недоступности — false.</summary>
    public bool Available { get { lock (_sync) return _available; } }

    /// <summary>Диагностический текст (последняя ошибка NVML или "ok"), пригодный для показа в UI.</summary>
    public LocText Status { get { lock (_sync) return _status; } }

    /// <summary>Имя GPU (последнее успешно прочитанное; сохраняется во время восстановления).</summary>
    public string Name { get { lock (_sync) return _name; } }

    /// <summary>Текущее состояние сенсора.</summary>
    public GpuHealth Health { get { lock (_sync) return _health; } }

    /// <summary>true, если сенсор ранее работал и сейчас переинициализируется после сбоя.</summary>
    public bool IsRecovering { get { lock (_sync) return _health == GpuHealth.Recovering; } }

    /// <summary>Число последовательных попыток восстановления с момента последнего успеха (0 при Ok).</summary>
    public int RecoveryAttempts { get { lock (_sync) return _recoveryAttempts; } }

    /// <summary>Локальное время последнего успешного чтения телеметрии.</summary>
    public DateTime? LastSuccess { get { lock (_sync) return _lastSuccessLocal; } }

    /// <summary>Версия драйвера NVIDIA (nvmlSystemGetDriverVersion), если доступна.</summary>
    public string DriverVersion { get { lock (_sync) return _driverVersion; } }

    /// <summary>Путь/имя реально загруженной nvml.dll (для диагностики).</summary>
    public string LoadedLibraryPath { get { lock (_sync) return _libraryPath; } }

    /// <summary>
    /// Создаёт сенсор и делает одну быструю попытку инициализации. Ошибка не приводит к постоянному отказу:
    /// последующие вызовы <see cref="TryRead"/> / <see cref="EnsureReadable"/> повторят подключение по расписанию.
    /// </summary>
    public NvmlSensor()
    {
        lock (_sync)
        {
            try { ReconnectLocked(); }
            catch (Exception ex)
            {
                try { ReleaseSessionLocked(); ScheduleFailureLocked(ExceptionText(ex)); } catch { }
            }
        }
    }

    /// <summary>
    /// Пытается восстановить/инициализировать NVML, если сейчас сенсор нездоров и подошло время следующей попытки.
    /// Возвращает true, если сенсор сейчас готов к чтению. Никогда не бросает исключений.
    /// </summary>
    public bool EnsureReadable()
    {
        lock (_sync)
        {
            if (_disposed) return false;
            try { return EnsureReadableLocked(); }
            catch (Exception ex)
            {
                try { ReleaseSessionLocked(); ScheduleFailureLocked(ExceptionText(ex)); } catch { }
                return false;
            }
        }
    }

    /// <summary>
    /// Читает телеметрию GPU. При необходимости (в том числе при первой инициализации и после сбоя) сам пытается
    /// переподключиться, если подошло время попытки. Никогда не бросает исключений и не меняет скорость вентиляторов.
    /// </summary>
    public bool TryRead(out GpuReading reading)
    {
        lock (_sync)
        {
            reading = new GpuReading { Name = _name };
            if (_disposed) return false;
            try
            {
                if (!EnsureReadableLocked()) return false;
                var api = _api!;
                IntPtr dev = _device;

                // Обязательные поля: температура и загрузка. Их ошибка означает потерю/сбой NVML.
                int rc = api.GetTemperature(dev, NvmlTemperatureGpu, out uint temp);
                if (rc != NvmlSuccess) { FailReadLocked(api, "nvmlDeviceGetTemperature", rc); return false; }
                rc = api.GetUtilization(dev, out Utilization util);
                if (rc != NvmlSuccess) { FailReadLocked(api, "nvmlDeviceGetUtilizationRates", rc); return false; }

                var g = new GpuReading
                {
                    Name = _name,
                    TempC = temp,
                    Load = util.Gpu,
                };

                if (api.GetMemoryInfo(dev, out MemoryInfo mem) == NvmlSuccess)
                {
                    g.MemTotalMb = mem.Total / 1048576.0;
                    g.MemUsedMb = mem.Used / 1048576.0;
                }

                // Питание
                if (api.GetPowerUsage(dev, out uint mw) == NvmlSuccess) g.PowerW = mw / 1000.0;
                if (api.GetPowerLimit != null && api.GetPowerLimit(dev, out uint limit) == NvmlSuccess) g.PowerLimitW = limit / 1000.0;
                if (api.GetPowerDefaultLimit != null && api.GetPowerDefaultLimit(dev, out uint defLimit) == NvmlSuccess) g.PowerDefaultW = defLimit / 1000.0;
                if (api.GetPowerLimitConstraints != null && api.GetPowerLimitConstraints(dev, out uint minLimit, out uint maxLimit) == NvmlSuccess)
                {
                    g.PowerMinW = minLimit / 1000.0;
                    g.PowerMaxW = maxLimit / 1000.0;
                }
                if (api.GetEnforcedPowerLimit != null && api.GetEnforcedPowerLimit(dev, out uint enfLimit) == NvmlSuccess) g.EnforcedPowerLimitW = enfLimit / 1000.0;

                // Частоты
                if (api.GetClockInfo != null)
                {
                    if (api.GetClockInfo(dev, NvmlClockGraphics, out uint cg) == NvmlSuccess) g.ClockGraphicsMhz = cg;
                    if (api.GetClockInfo(dev, NvmlClockSm, out uint cs) == NvmlSuccess) g.ClockMhz = cs;
                    if (api.GetClockInfo(dev, NvmlClockMem, out uint cm) == NvmlSuccess) g.ClockMemMhz = cm;
                }
                if (api.GetMaxClockInfo != null)
                {
                    if (api.GetMaxClockInfo(dev, NvmlClockGraphics, out uint mcg) == NvmlSuccess) g.ClockMaxGraphicsMhz = mcg;
                    if (api.GetMaxClockInfo(dev, NvmlClockSm, out uint mcs) == NvmlSuccess) g.ClockMaxSmMhz = mcs;
                    if (api.GetMaxClockInfo(dev, NvmlClockMem, out uint mcm) == NvmlSuccess) g.ClockMaxMemMhz = mcm;
                }

                // Температурные пороги
                if (api.GetTemperatureThreshold != null)
                {
                    if (api.GetTemperatureThreshold(dev, NvmlTempThresholdShutdown, out uint tShutdown) == NvmlSuccess) g.ShutdownTempC = tShutdown;
                    if (api.GetTemperatureThreshold(dev, NvmlTempThresholdSlowdown, out uint tSlowdown) == NvmlSuccess) g.ThermalSlowdownTempC = tSlowdown;
                    if (api.GetTemperatureThreshold(dev, NvmlTempThresholdMemMax, out uint tMem) == NvmlSuccess) g.MemMaxTempC = tMem;
                    if (api.GetTemperatureThreshold(dev, NvmlTempThresholdGpuMax, out uint tGpu) == NvmlSuccess) g.GpuMaxTempC = tGpu;
                }

                // Причины троттлинга
                if (ReadCurrentThrottle(api, dev, out ulong reasons) == NvmlSuccess)
                {
                    g.ThrottleReasons = reasons;
                    ApplyThrottleFlags(g, reasons);
                }
                if (ReadSupportedThrottle(api, dev, out ulong supportedReasons) == NvmlSuccess)
                    g.SupportedThrottleReasons = supportedReasons;

                // Вентиляторы
                ReadFans(api, dev, g);

                reading = g;
                _available = true;
                _health = GpuHealth.Ok;
                _status = "ok";
                _recoveryAttempts = 0;
                _nextAttemptUtc = DateTime.MinValue;
                _lastSuccessLocal = DateTime.Now;
                return true;
            }
            catch (Exception ex)
            {
                try
                {
                    string msg = ExceptionText(ex);
                    ReleaseSessionLocked();
                    ScheduleFailureLocked(msg);
                }
                catch { }
                reading = new GpuReading { Name = _name };
                return false;
            }
        }
    }

    /// <summary>
    /// Только чтение: сообщает, поддерживает ли NVML управление вентиляторами, число вентиляторов,
    /// допустимый диапазон и текущее состояние. Никогда не меняет скорость вентиляторов.
    /// </summary>
    public FanControlCapability GetFanControlCapability()
    {
        lock (_sync)
        {
            try
            {
                if (_disposed) return new FanControlCapability { Message = "сенсор остановлен" };
                if (!EnsureReadableLocked()) return new FanControlCapability { Message = _status };
                var api = _api!;
                IntPtr dev = _device;

                int count = ReadFanCount(api, dev);
                (int min, int max) = ReadFanRange(api, dev);
                bool manualApi = api.SetFanSpeedV2 != null;
                bool autoApi = api.SetDefaultFanSpeedV2 != null || api.SetFanControlPolicy != null;
                bool supported = count > 0 && manualApi && autoApi && max > min;

                int? current = null;
                FanPolicy policy = FanPolicy.Unknown;
                if (count > 0)
                {
                    if (api.GetFanSpeedV2 != null && api.GetFanSpeedV2(dev, 0, out uint speed) == NvmlSuccess) current = (int)speed;
                    else if (api.GetFanSpeed != null && api.GetFanSpeed(dev, out uint speed1) == NvmlSuccess) current = (int)speed1;
                    if (api.GetFanControlPolicyV2 != null && api.GetFanControlPolicyV2(dev, 0, out uint p) == NvmlSuccess)
                    {
                        policy = p == NvmlFanPolicyManual ? FanPolicy.Manual
                            : p == NvmlFanPolicyTemperatureControlled ? FanPolicy.TemperatureControlled
                            : FanPolicy.Unknown;
                    }
                }

                LocText message;
                if (count <= 0) message = "вентиляторы не найдены или не поддерживаются";
                else if (!manualApi) message = MissingInNvml("nvmlDeviceSetFanSpeed_v2");
                else if (!autoApi) message = "возврат в автоматический режим (SetDefaultFanSpeed_v2 / SetFanControlPolicy) не поддерживается";
                else if (max <= min) message = "некорректный диапазон скоростей вентиляторов";
                else message = "управление вентиляторами доступно (для изменения нужны права администратора)";

                return new FanControlCapability
                {
                    Supported = supported,
                    AutoRestoreSupported = autoApi,
                    FanCount = count,
                    MinPercent = min,
                    MaxPercent = max,
                    CurrentPercent = current,
                    CurrentPolicy = policy,
                    Message = message,
                };
            }
            catch (Exception ex)
            {
                return new FanControlCapability { Message = ExceptionText(ex) };
            }
        }
    }

    /// <summary>
    /// Явная команда: установить ручную скорость вентиляторов. Процент ограничивается 0..100 (и допустимым
    /// диапазоном NVML). Требует прав администратора на Windows; при NVML_ERROR_NO_PERMISSION вернёт Ok=false
    /// с пояснением. Это единственный (вместе с SetFanAuto) метод, меняющий скорость вентиляторов.
    /// </summary>
    public FanCommandResult SetFanManual(int percent)
    {
        lock (_sync)
        {
            try
            {
                if (_disposed) return new FanCommandResult(false, "сенсор остановлен", null);
                if (!EnsureWritableLocked()) return new FanCommandResult(false, _status, null);
                var api = _api!;
                IntPtr dev = _device;

                int count = ReadFanCount(api, dev);
                if (count <= 0) return new FanCommandResult(false, "управление вентиляторами не поддерживается: вентиляторы не найдены", null);
                var setSpeed = api.SetFanSpeedV2;
                if (setSpeed == null) return new FanCommandResult(false, MissingInNvml("nvmlDeviceSetFanSpeed_v2"), null);

                (int min, int max) = ReadFanRange(api, dev);
                int target = Math.Clamp(percent, FanPercentMin, FanPercentMax);
                if (max > min) target = Math.Clamp(target, min, max);

                for (uint fan = 0; fan < count; fan++)
                {
                    int rc = setSpeed(dev, fan, (uint)target);
                    if (rc != NvmlSuccess)
                    {
                        var msg = WithPermissionHint(new LocText("nvmlDeviceSetFanSpeed_v2 (вентилятор {0}): {1}", fan + 1, Error(api, rc)), rc);
                        if (fan > 0) msg = LocText.Join("; ", new[] { msg, new LocText("уже изменено вентиляторов: {0} из {1}", fan, count) });
                        return new FanCommandResult(false, msg, null) { ErrorCode = rc };
                    }
                }
                return new FanCommandResult(true, new LocText("скорость вентиляторов установлена: {0}% (вентиляторов: {1})", target, count), target);
            }
            catch (Exception ex)
            {
                return new FanCommandResult(false, ExceptionText(ex), null);
            }
        }
    }

    /// <summary>
    /// Явная команда: вернуть автоматическое управление вентиляторами (nvmlDeviceSetDefaultFanSpeed_v2 для каждого
    /// вентилятора, дополнительно/как fallback — nvmlDeviceSetFanControlPolicy с политикой TEMPERATURE_CONTINOUS_SW).
    /// </summary>
    public FanCommandResult SetFanAuto()
    {
        lock (_sync)
        {
            try
            {
                if (_disposed) return new FanCommandResult(false, "сенсор остановлен", null) { Auto = true };
                if (!EnsureWritableLocked()) return new FanCommandResult(false, _status, null) { Auto = true };
                var api = _api!;
                IntPtr dev = _device;

                int count = ReadFanCount(api, dev);
                if (count <= 0) return new FanCommandResult(false, "управление вентиляторами не поддерживается: вентиляторы не найдены", null) { Auto = true };
                var setDefault = api.SetDefaultFanSpeedV2;
                var setPolicy = api.SetFanControlPolicy;
                if (setDefault == null && setPolicy == null)
                    return new FanCommandResult(false, MissingInNvml("nvmlDeviceSetDefaultFanSpeed_v2, nvmlDeviceSetFanControlPolicy"), null) { Auto = true };

                int restored = 0;
                int lastError = 0;
                for (uint fan = 0; fan < count; fan++)
                {
                    bool ok = false;
                    if (setPolicy != null)
                    {
                        int rc = setPolicy(dev, fan, NvmlFanPolicyTemperatureControlled);
                        if (rc == NvmlSuccess) ok = true;
                        else if (lastError == 0) lastError = rc;
                    }
                    if (setDefault != null)
                    {
                        int rc = setDefault(dev, fan);
                        if (rc == NvmlSuccess) ok = true;
                        else if (lastError == 0) lastError = rc;
                    }
                    if (ok) restored++;
                }

                if (restored == count)
                    return new FanCommandResult(true, "автоматическое управление вентиляторами восстановлено", null) { Auto = true };

                var message = new LocText("не удалось вернуть автоматический режим: {0} из {1} вентиляторов: {2}", count - restored, count, Error(api, lastError));
                return new FanCommandResult(false, WithPermissionHint(message, lastError), null) { ErrorCode = lastError, Auto = true };
            }
            catch (Exception ex)
            {
                return new FanCommandResult(false, ExceptionText(ex), null) { Auto = true };
            }
        }
    }

    public bool? IsFanAuto()
    {
        lock (_sync)
        {
            try
            {
                if (_disposed || _api?.GetFanControlPolicy is not { } getPolicy || _device == IntPtr.Zero) return null;
                int count = ReadFanCount(_api, _device);
                for (uint fan = 0; fan < count; fan++)
                {
                    if (getPolicy(_device, fan, out uint policy) != NvmlSuccess) return null;
                    if (policy != NvmlFanPolicyTemperatureControlled) return false;
                }
                return count > 0 ? true : null;
            }
            catch { return null; }
        }
    }

    /// <summary>Удобная обёртка: auto=true — <see cref="SetFanAuto"/> (percent игнорируется), auto=false — <see cref="SetFanManual"/>.</summary>
    public FanCommandResult TrySetFanPercent(int percent, bool auto) => auto ? SetFanAuto() : SetFanManual(percent);

    /// <summary>
    /// Установить лимит мощности GPU в ваттах (nvmlDeviceSetPowerManagementLimit).
    /// Значение строго ограничивается [PowerMinW, PowerMaxW]. Требует прав администратора.
    /// </summary>
    public FanCommandResult SetPowerLimitWatts(double watts)
    {
        lock (_sync)
        {
            try
            {
                if (_disposed) return new FanCommandResult(false, "сенсор остановлен", null);
                if (!EnsureWritableLocked()) return new FanCommandResult(false, _status, null);
                var api = _api!;
                IntPtr dev = _device;
                if (api.SetPowerLimit == null)
                    return new FanCommandResult(false, MissingInNvml("nvmlDeviceSetPowerManagementLimit"), null);

                double minW = 50, maxW = 1000;
                if (api.GetPowerLimitConstraints != null && api.GetPowerLimitConstraints(dev, out uint minMw, out uint maxMw) == NvmlSuccess && maxMw > minMw)
                {
                    minW = minMw / 1000.0;
                    maxW = maxMw / 1000.0;
                }
                double clampedW = Math.Clamp(watts, minW, maxW);
                uint targetMw = (uint)Math.Round(clampedW * 1000.0);
                int rc = api.SetPowerLimit(dev, targetMw);
                if (rc != NvmlSuccess)
                {
                    var msg = WithPermissionHint(new LocText("nvmlDeviceSetPowerManagementLimit: {0}", Error(api, rc)), rc);
                    return new FanCommandResult(false, msg, null) { ErrorCode = rc };
                }
                return new FanCommandResult(true, new LocText("Лимит мощности GPU установлен: {0} Вт", (int)Math.Round(clampedW)), (int)Math.Round(clampedW));
            }
            catch (Exception ex)
            {
                return new FanCommandResult(false, ExceptionText(ex), null);
            }
        }
    }

    /// <summary>Сбросить лимит мощности GPU к заводскому значению (PowerDefaultW).</summary>
    public FanCommandResult ResetPowerLimitDefault()
    {
        lock (_sync)
        {
            try
            {
                if (_disposed) return new FanCommandResult(false, "сенсор остановлен", null) { Auto = true };
                if (!EnsureWritableLocked()) return new FanCommandResult(false, _status, null) { Auto = true };
                var api = _api!;
                IntPtr dev = _device;
                if (api.GetPowerDefaultLimit == null || api.GetPowerDefaultLimit(dev, out uint defMw) != NvmlSuccess || defMw == 0)
                    return new FanCommandResult(false, "не удалось прочитать штатный лимит мощности GPU", null) { Auto = true };
                var res = SetPowerLimitWatts(defMw / 1000.0);
                return res with { Auto = true, Message = res.Ok ? new LocText("Лимит мощности сброшен к штатному: {0} Вт", (int)Math.Round(defMw / 1000.0)) : res.Message };
            }
            catch (Exception ex)
            {
                return new FanCommandResult(false, ExceptionText(ex), null) { Auto = true };
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _available = false;
            _health = GpuHealth.Unavailable;
            _status = "сенсор остановлен";
            ReleaseSessionLocked();
        }
    }

    // ------------------------------------------------------------------ восстановление / инициализация

    /// <summary>
    /// То же перед записью. После обновления или сброса драйвера прежняя сессия мертва, а в помощнике
    /// её никто не читает, поэтому сначала проверяем её дешёвым запросом и при потере сразу открываем новую.
    /// </summary>
    private bool EnsureWritableLocked()
    {
        if (!EnsureReadableLocked()) return false;
        int rc = _api!.GetTemperature(_device, 0, out _);
        if (rc is not (NvmlUninitialized or NvmlInvalidArgument or NvmlDriverNotLoaded or NvmlGpuIsLost or NvmlLibRmVersionMismatch or NvmlUnknown))
            return true;
        ReleaseSessionLocked();
        return ReconnectLocked();
    }

    private bool EnsureReadableLocked()
    {
        if (_disposed) return false;
        if (_available && _api != null && _device != IntPtr.Zero && _nvmlInitialized) return true;
        if (DateTime.UtcNow < _nextAttemptUtc) return false;
        return ReconnectLocked();
    }

    private bool ReconnectLocked()
    {
        if (_disposed) return false;
        try { return ReconnectCoreLocked(); }
        catch (Exception ex)
        {
            try { ReleaseSessionLocked(); ScheduleFailureLocked(ExceptionText(ex)); } catch { }
            return false;
        }
    }

    private bool ReconnectCoreLocked()
    {
        ReleaseSessionLocked();

        IntPtr lib = IntPtr.Zero;
        string libPath = "";
        LocText loadError = default;
        foreach (string candidate in LibraryCandidates)
        {
            try
            {
                bool isPath = candidate.IndexOf(Path.DirectorySeparatorChar) >= 0 || candidate.IndexOf(Path.AltDirectorySeparatorChar) >= 0;
                if (isPath && !File.Exists(candidate))
                {
                    if (loadError.IsEmpty) loadError = new LocText("{0} не найден", candidate);
                    continue;
                }
                IntPtr h = NativeLibrary.Load(candidate);
                if (h != IntPtr.Zero) { lib = h; libPath = candidate; break; }
            }
            catch (Exception ex)
            {
                if (loadError.IsEmpty) loadError = new LocText("{0}: {1}", candidate, ex.Message);
            }
        }
        if (lib == IntPtr.Zero)
            return ScheduleFailureLocked(loadError.IsEmpty ? "nvml.dll не найдена" : new LocText("nvml.dll не загружена: {0}", loadError));

        _library = lib;
        _libraryPath = libPath;

        NvmlApi? api = Bind(lib, out string missing);
        if (api == null)
        {
            ReleaseSessionLocked();
            return ScheduleFailureLocked(MissingInNvml(missing));
        }
        _api = api;

        int rc = api.Init();
        if (rc != NvmlSuccess)
        {
            string msg = "nvmlInit: " + Error(api, rc);
            ReleaseSessionLocked();
            return ScheduleFailureLocked(msg);
        }
        _nvmlInitialized = true;

        rc = api.GetCount(out uint count);
        if (rc != NvmlSuccess)
        {
            string msg = "nvmlDeviceGetCount: " + Error(api, rc);
            ReleaseSessionLocked();
            return ScheduleFailureLocked(msg);
        }
        if (count == 0)
        {
            ReleaseSessionLocked();
            return ScheduleFailureLocked("видеокарты NVIDIA не найдены (nvmlDeviceGetCount = 0)");
        }

        rc = api.GetHandle(0, out IntPtr device);
        if (rc != NvmlSuccess || device == IntPtr.Zero)
        {
            string msg = "nvmlDeviceGetHandleByIndex(0): " + Error(api, rc);
            ReleaseSessionLocked();
            return ScheduleFailureLocked(msg);
        }
        _device = device;

        // Имя GPU и версия драйвера — необязательная диагностика, ошибки игнорируем.
        try
        {
            var nameBuf = new byte[256];
            if (api.GetName(device, nameBuf, (uint)nameBuf.Length) == NvmlSuccess)
            {
                string nm = DecodeNullTerminated(nameBuf);
                if (nm.Length > 0) _name = nm;
            }
            var verBuf = new byte[80];
            if (api.GetDriverVersion != null && api.GetDriverVersion(verBuf, (uint)verBuf.Length) == NvmlSuccess)
            {
                string dv = DecodeNullTerminated(verBuf);
                if (dv.Length > 0) _driverVersion = dv;
            }
        }
        catch { }

        _everInitialized = true;
        _health = GpuHealth.Ok;
        _available = true;
        _recoveryAttempts = 0;
        _nextAttemptUtc = DateTime.MinValue;
        _status = "ok";
        return true;
    }

    /// <summary>Сброс сессии NVML: Shutdown, затем выгрузка библиотеки (если её счётчик ссылок станет нулевым).</summary>
    private void ReleaseSessionLocked()
    {
        IntPtr lib = _library;
        NvmlApi? api = _api;
        bool initialized = _nvmlInitialized;

        _nvmlInitialized = false;
        _device = IntPtr.Zero;
        _api = null;
        _library = IntPtr.Zero;
        _libraryPath = "";

        if (api != null && initialized)
        {
            try { api.Shutdown(); } catch { }
        }
        if (lib != IntPtr.Zero)
        {
            try { NativeLibrary.Free(lib); } catch { }
        }
    }

    /// <summary>Планирует следующую попытку восстановления с экспоненциальной задержкой. Возвращает false.</summary>
    private bool ScheduleFailureLocked(LocText reason)
    {
        _recoveryAttempts = Math.Max(1, _recoveryAttempts + 1);
        int seconds = _recoveryAttempts <= 5 ? 1 << (_recoveryAttempts - 1) : MaxBackoffSeconds;
        if (seconds > MaxBackoffSeconds) seconds = MaxBackoffSeconds;
        _nextAttemptUtc = DateTime.UtcNow.AddSeconds(seconds);
        _available = false;
        _device = IntPtr.Zero;
        _health = _everInitialized ? GpuHealth.Recovering : GpuHealth.Unavailable;

        _status = _health == GpuHealth.Recovering
            ? new LocText("NVML: восстановление (попытка {0}, следующая через {1} с): {2}", _recoveryAttempts, seconds, reason)
            : new LocText("NVML недоступна (попытка {0}, следующая через {1} с): {2}", _recoveryAttempts, seconds, reason);
        return false;
    }

    private static LocText MissingInNvml(string functions) => new("в nvml.dll отсутствуют функции: {0}", functions);

    private static LocText WithPermissionHint(LocText message, int code) =>
        code == NoPermission ? new LocText("{0} — требуются права администратора", message) : message;

    private void FailReadLocked(NvmlApi api, string function, int code)
    {
        string msg = function + ": " + Error(api, code);
        ReleaseSessionLocked();
        ScheduleFailureLocked(msg);
    }

    // ------------------------------------------------------------------ разбор показаний

    private static void ReadFans(NvmlApi api, IntPtr dev, GpuReading g)
    {
        uint fanCount = 0;
        bool countKnown = false;
        if (api.GetNumFans != null)
        {
            int cr = api.GetNumFans(dev, out fanCount);
            if (cr == NvmlSuccess)
            {
                countKnown = true;
                if (fanCount > MaxFanCountSanity) fanCount = MaxFanCountSanity;
            }
            else fanCount = 0;
        }
        else fanCount = 0;

        g.FanMinPercent = FanPercentMin;
        g.FanMaxPercent = FanPercentMax;
        g.FanCount = countKnown ? (int)fanCount : 0;

        var percents = new List<double>();
        if (fanCount > 0)
        {
            if (api.GetFanSpeedV2 != null)
            {
                for (uint i = 0; i < fanCount; i++)
                    if (api.GetFanSpeedV2(dev, i, out uint speed) == NvmlSuccess) percents.Add(speed);
            }

            if (api.GetFanSpeedRpm != null)
            {
                double rpmSum = 0;
                int rpmCount = 0;
                for (uint i = 0; i < fanCount; i++)
                {
                    var info = new FanSpeedInfo { Version = FanSpeedInfoVersion, Fan = i };
                    if (api.GetFanSpeedRpm(dev, ref info) == NvmlSuccess) { rpmSum += info.Speed; rpmCount++; }
                }
                if (rpmCount > 0) { g.FanRpm = rpmSum / rpmCount; g.FanRpmKnown = true; }
            }

            if (api.GetMinMaxFanSpeed != null && api.GetMinMaxFanSpeed(dev, out uint minS, out uint maxS) == NvmlSuccess)
            {
                int lo = (int)Math.Min(minS, (uint)FanPercentMax);
                int hi = (int)Math.Min(maxS, (uint)FanPercentMax);
                if (hi > lo) { g.FanMinPercent = lo; g.FanMaxPercent = hi; }
            }
        }

        // Fallback: общий процент (nvmlDeviceGetFanSpeed, v1).
        if (percents.Count == 0 && api.GetFanSpeed != null && api.GetFanSpeed(dev, out uint speed1) == NvmlSuccess)
            percents.Add(speed1);

        if (percents.Count > 0)
        {
            g.FanPercents = percents.ToArray();
            double sum = 0;
            foreach (double p in percents) sum += p;
            g.FanPercent = sum / percents.Count;
            if (!countKnown && g.FanCount == 0) g.FanCount = 1;
        }
    }

    private static void ApplyThrottleFlags(GpuReading g, ulong m)
    {
        g.GpuIdle = (m & ReasonGpuIdle) != 0;
        g.ApplicationsClocksSetting = (m & ReasonApplicationsClocksSetting) != 0;
        g.SwPowerCap = (m & ReasonSwPowerCap) != 0;
        g.HwSlowdown = (m & ReasonHwSlowdown) != 0;
        g.SyncBoost = (m & ReasonSyncBoost) != 0;
        g.SwThermalSlowdown = (m & ReasonSwThermalSlowdown) != 0;
        g.HwThermalSlowdown = (m & ReasonHwThermalSlowdown) != 0;
        g.HwPowerBrakeSlowdown = (m & ReasonHwPowerBrakeSlowdown) != 0;
        g.DisplayClockSetting = (m & ReasonDisplayClockSetting) != 0;
        g.BoardLimit = (m & ReasonBoardLimit) != 0;
        g.Reliability = (m & ReasonReliability) != 0;
    }

    private static int ReadCurrentThrottle(NvmlApi api, IntPtr dev, out ulong reasons)
    {
        reasons = 0;
        // Предпочитаем не устаревший *EventReasons (NVML 13+), с откатом на *ThrottleReasons.
        if (api.GetCurrentClocksEventReasons != null) return api.GetCurrentClocksEventReasons(dev, out reasons);
        if (api.GetCurrentClocksThrottleReasons != null) return api.GetCurrentClocksThrottleReasons(dev, out reasons);
        return NvmlErrorFunctionNotFound;
    }

    private static int ReadSupportedThrottle(NvmlApi api, IntPtr dev, out ulong reasons)
    {
        reasons = 0;
        if (api.GetSupportedClocksEventReasons != null) return api.GetSupportedClocksEventReasons(dev, out reasons);
        if (api.GetSupportedClocksThrottleReasons != null) return api.GetSupportedClocksThrottleReasons(dev, out reasons);
        return NvmlErrorFunctionNotFound;
    }

    private static int ReadFanCount(NvmlApi api, IntPtr dev)
    {
        if (api.GetNumFans == null) return 0;
        if (api.GetNumFans(dev, out uint n) != NvmlSuccess) return 0;
        if (n > MaxFanCountSanity) n = MaxFanCountSanity;
        return (int)n;
    }

    private static (int Min, int Max) ReadFanRange(NvmlApi api, IntPtr dev)
    {
        int min = FanPercentMin, max = FanPercentMax;
        if (api.GetMinMaxFanSpeed != null && api.GetMinMaxFanSpeed(dev, out uint minS, out uint maxS) == NvmlSuccess)
        {
            int lo = (int)Math.Min(minS, (uint)FanPercentMax);
            int hi = (int)Math.Min(maxS, (uint)FanPercentMax);
            if (hi > lo) { min = lo; max = hi; }
        }
        return (min, max);
    }

    private static string DecodeNullTerminated(byte[] buffer)
    {
        int len = Array.IndexOf(buffer, (byte)0);
        if (len < 0) len = buffer.Length;
        if (len <= 0) return "";
        return Encoding.UTF8.GetString(buffer, 0, len).Trim();
    }

    private static string ExceptionText(Exception ex) => ex.GetType().Name + ": " + ex.Message;

    // ------------------------------------------------------------------ динамическая загрузка NVML

    private static string[] BuildLibraryCandidates()
    {
        var list = new List<string>(2);
        try
        {
            string sys = Environment.SystemDirectory;
            if (!string.IsNullOrWhiteSpace(sys)) list.Add(Path.Combine(sys, "nvml.dll"));
        }
        catch { }
        list.Add("nvml.dll");
        return list.ToArray();
    }

    private static NvmlApi? Bind(IntPtr library, out string missing)
    {
        missing = "";
        static T? Export<T>(IntPtr lib, string name) where T : Delegate
        {
            if (!NativeLibrary.TryGetExport(lib, name, out IntPtr addr) || addr == IntPtr.Zero) return null;
            try { return Marshal.GetDelegateForFunctionPointer<T>(addr); }
            catch { return null; }
        }

        var init = Export<InitFn>(library, "nvmlInit_v2") ?? Export<InitFn>(library, "nvmlInit");
        var shutdown = Export<ShutdownFn>(library, "nvmlShutdown");
        var getCount = Export<DeviceGetCountFn>(library, "nvmlDeviceGetCount_v2") ?? Export<DeviceGetCountFn>(library, "nvmlDeviceGetCount");
        var getHandle = Export<DeviceGetHandleFn>(library, "nvmlDeviceGetHandleByIndex_v2") ?? Export<DeviceGetHandleFn>(library, "nvmlDeviceGetHandleByIndex");
        var getName = Export<DeviceGetNameFn>(library, "nvmlDeviceGetName");
        var getTemperature = Export<DeviceGetTemperatureFn>(library, "nvmlDeviceGetTemperature");
        var getUtilization = Export<DeviceGetUtilizationFn>(library, "nvmlDeviceGetUtilizationRates");
        var getMemoryInfo = Export<DeviceGetMemoryInfoFn>(library, "nvmlDeviceGetMemoryInfo");
        var getPowerUsage = Export<DeviceGetPowerUsageFn>(library, "nvmlDeviceGetPowerUsage");
        var errorString = Export<ErrorStringFn>(library, "nvmlErrorString");

        var missingNames = new List<string>();
        if (init == null) missingNames.Add("nvmlInit_v2");
        if (shutdown == null) missingNames.Add("nvmlShutdown");
        if (getCount == null) missingNames.Add("nvmlDeviceGetCount_v2");
        if (getHandle == null) missingNames.Add("nvmlDeviceGetHandleByIndex_v2");
        if (getName == null) missingNames.Add("nvmlDeviceGetName");
        if (getTemperature == null) missingNames.Add("nvmlDeviceGetTemperature");
        if (getUtilization == null) missingNames.Add("nvmlDeviceGetUtilizationRates");
        if (getMemoryInfo == null) missingNames.Add("nvmlDeviceGetMemoryInfo");
        if (getPowerUsage == null) missingNames.Add("nvmlDeviceGetPowerUsage");
        if (missingNames.Count > 0)
        {
            missing = string.Join(", ", missingNames);
            return null;
        }

        return new NvmlApi
        {
            Init = init!,
            Shutdown = shutdown!,
            GetCount = getCount!,
            GetHandle = getHandle!,
            GetName = getName!,
            GetTemperature = getTemperature!,
            GetUtilization = getUtilization!,
            GetMemoryInfo = getMemoryInfo!,
            GetPowerUsage = getPowerUsage!,
            ErrorString = errorString,

            // Необязательные функции: отсутствие в старой nvml.dll допустимо.
            GetPowerLimit = Export<DevicePowerLimitFn>(library, "nvmlDeviceGetPowerManagementLimit"),
            SetPowerLimit = Export<DeviceSetPowerLimitFn>(library, "nvmlDeviceSetPowerManagementLimit"),
            GetPowerDefaultLimit = Export<DevicePowerLimitFn>(library, "nvmlDeviceGetPowerManagementDefaultLimit"),
            GetPowerLimitConstraints = Export<DevicePowerLimitConstraintsFn>(library, "nvmlDeviceGetPowerManagementLimitConstraints"),
            GetEnforcedPowerLimit = Export<DevicePowerLimitFn>(library, "nvmlDeviceGetEnforcedPowerLimit"),
            GetClockInfo = Export<DeviceGetClockInfoFn>(library, "nvmlDeviceGetClockInfo"),
            GetMaxClockInfo = Export<DeviceGetClockInfoFn>(library, "nvmlDeviceGetMaxClockInfo"),
            GetTemperatureThreshold = Export<DeviceGetTemperatureThresholdFn>(library, "nvmlDeviceGetTemperatureThreshold"),
            GetCurrentClocksEventReasons = Export<DeviceGetThrottleReasonsFn>(library, "nvmlDeviceGetCurrentClocksEventReasons"),
            GetCurrentClocksThrottleReasons = Export<DeviceGetThrottleReasonsFn>(library, "nvmlDeviceGetCurrentClocksThrottleReasons"),
            GetSupportedClocksEventReasons = Export<DeviceGetThrottleReasonsFn>(library, "nvmlDeviceGetSupportedClocksEventReasons"),
            GetSupportedClocksThrottleReasons = Export<DeviceGetThrottleReasonsFn>(library, "nvmlDeviceGetSupportedClocksThrottleReasons"),
            GetFanSpeed = Export<DeviceGetFanSpeedFn>(library, "nvmlDeviceGetFanSpeed"),
            GetFanSpeedV2 = Export<DeviceGetFanSpeedV2Fn>(library, "nvmlDeviceGetFanSpeed_v2"),
            GetNumFans = Export<DeviceGetNumFansFn>(library, "nvmlDeviceGetNumFans"),
            GetFanSpeedRpm = Export<DeviceGetFanSpeedRpmFn>(library, "nvmlDeviceGetFanSpeedRPM"),
            GetMinMaxFanSpeed = Export<DeviceGetMinMaxFanSpeedFn>(library, "nvmlDeviceGetMinMaxFanSpeed"),
            GetFanControlPolicyV2 = Export<DeviceGetFanControlPolicyV2Fn>(library, "nvmlDeviceGetFanControlPolicy_v2"),
            SetFanSpeedV2 = Export<DeviceSetFanSpeedV2Fn>(library, "nvmlDeviceSetFanSpeed_v2"),
            SetDefaultFanSpeedV2 = Export<DeviceSetDefaultFanSpeedV2Fn>(library, "nvmlDeviceSetDefaultFanSpeed_v2"),
            SetFanControlPolicy = Export<DeviceSetFanControlPolicyFn>(library, "nvmlDeviceSetFanControlPolicy"),
            GetFanControlPolicy = Export<DeviceGetFanControlPolicyFn>(library, "nvmlDeviceGetFanControlPolicy_v2"),
            GetDriverVersion = Export<SystemGetDriverVersionFn>(library, "nvmlSystemGetDriverVersion"),
        };
    }

    private static string Error(NvmlApi? api, int code)
    {
        string symbol = ErrorName(code);
        string detail = "";
        try
        {
            if (api?.ErrorString != null)
            {
                IntPtr p = api.ErrorString(code);
                if (p != IntPtr.Zero) detail = (Marshal.PtrToStringAnsi(p) ?? "").Trim();
            }
        }
        catch { }
        if (detail.Length == 0) return symbol;
        return symbol.Length == 0 ? detail : symbol + ": " + detail;
    }

    private static string ErrorName(int code) => code switch
    {
        0 => "NVML_SUCCESS",
        1 => "NVML_ERROR_UNINITIALIZED",
        2 => "NVML_ERROR_INVALID_ARGUMENT",
        3 => "NVML_ERROR_NOT_SUPPORTED",
        4 => "NVML_ERROR_NO_PERMISSION",
        5 => "NVML_ERROR_ALREADY_INITIALIZED",
        6 => "NVML_ERROR_NOT_FOUND",
        7 => "NVML_ERROR_INSUFFICIENT_SIZE",
        8 => "NVML_ERROR_INSUFFICIENT_POWER",
        9 => "NVML_ERROR_DRIVER_NOT_LOADED",
        10 => "NVML_ERROR_TIMEOUT",
        11 => "NVML_ERROR_IRQ_ISSUE",
        12 => "NVML_ERROR_LIBRARY_NOT_FOUND",
        13 => "NVML_ERROR_FUNCTION_NOT_FOUND",
        14 => "NVML_ERROR_CORRUPTED_INFOROM",
        15 => "NVML_ERROR_GPU_IS_LOST",
        16 => "NVML_ERROR_RESET_REQUIRED",
        17 => "NVML_ERROR_OPERATING_SYSTEM",
        18 => "NVML_ERROR_LIB_RM_VERSION_MISMATCH",
        19 => "NVML_ERROR_IN_USE",
        20 => "NVML_ERROR_MEMORY",
        21 => "NVML_ERROR_NO_DATA",
        22 => "NVML_ERROR_VGPU_ECC_NOT_SUPPORTED",
        23 => "NVML_ERROR_INSUFFICIENT_RESOURCES",
        24 => "NVML_ERROR_FREQ_NOT_SUPPORTED",
        25 => "NVML_ERROR_ARGUMENT_VERSION_MISMATCH",
        26 => "NVML_ERROR_DEPRECATED",
        27 => "NVML_ERROR_NOT_READY",
        28 => "NVML_ERROR_GPU_NOT_FOUND",
        29 => "NVML_ERROR_INVALID_STATE",
        999 => "NVML_ERROR_UNKNOWN",
        _ => "NVML_ERROR_" + code,
    };

    // ------------------------------------------------------------------ структуры и делегаты NVML

    [StructLayout(LayoutKind.Sequential)]
    private struct Utilization
    {
        public uint Gpu;
        public uint Memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryInfo
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }

    /// <summary>nvmlFanSpeedInfo_v1_t: version = sizeof(struct) | (1 &lt;&lt; 24), fan — вход, speed (RPM) — выход.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct FanSpeedInfo
    {
        public uint Version;
        public uint Fan;
        public uint Speed;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int InitFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ShutdownFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DeviceGetCountFn(out uint deviceCount);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DeviceGetHandleFn(uint index, out IntPtr device);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DeviceGetNameFn(IntPtr device, [Out] byte[] name, uint length);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DeviceGetTemperatureFn(IntPtr device, int sensorType, out uint temperature);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DeviceGetUtilizationFn(IntPtr device, out Utilization utilization);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DeviceGetMemoryInfoFn(IntPtr device, out MemoryInfo memory);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DeviceGetPowerUsageFn(IntPtr device, out uint power);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DevicePowerLimitFn(IntPtr device, out uint limit);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DeviceSetPowerLimitFn(IntPtr device, uint limit);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DevicePowerLimitConstraintsFn(IntPtr device, out uint minLimit, out uint maxLimit);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DeviceGetClockInfoFn(IntPtr device, int type, out uint clock);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DeviceGetTemperatureThresholdFn(IntPtr device, int thresholdType, out uint temperature);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DeviceGetThrottleReasonsFn(IntPtr device, out ulong reasons);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DeviceGetFanSpeedFn(IntPtr device, out uint speed);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DeviceGetNumFansFn(IntPtr device, out uint numFans);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DeviceGetFanSpeedV2Fn(IntPtr device, uint fan, out uint speed);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DeviceGetFanSpeedRpmFn(IntPtr device, ref FanSpeedInfo fanSpeed);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DeviceGetMinMaxFanSpeedFn(IntPtr device, out uint minSpeed, out uint maxSpeed);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DeviceGetFanControlPolicyV2Fn(IntPtr device, uint fan, out uint policy);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DeviceSetFanSpeedV2Fn(IntPtr device, uint fan, uint speed);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DeviceSetDefaultFanSpeedV2Fn(IntPtr device, uint fan);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DeviceSetFanControlPolicyFn(IntPtr device, uint fan, uint policy);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DeviceGetFanControlPolicyFn(IntPtr device, uint fan, out uint policy);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SystemGetDriverVersionFn([Out] byte[] version, uint length);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr ErrorStringFn(int result);

    private sealed class NvmlApi
    {
        public InitFn Init = null!;
        public ShutdownFn Shutdown = null!;
        public DeviceGetCountFn GetCount = null!;
        public DeviceGetHandleFn GetHandle = null!;
        public DeviceGetNameFn GetName = null!;
        public DeviceGetTemperatureFn GetTemperature = null!;
        public DeviceGetUtilizationFn GetUtilization = null!;
        public DeviceGetMemoryInfoFn GetMemoryInfo = null!;
        public DeviceGetPowerUsageFn GetPowerUsage = null!;
        public ErrorStringFn? ErrorString;

        public DevicePowerLimitFn? GetPowerLimit;
        public DeviceSetPowerLimitFn? SetPowerLimit;
        public DevicePowerLimitFn? GetPowerDefaultLimit;
        public DevicePowerLimitConstraintsFn? GetPowerLimitConstraints;
        public DevicePowerLimitFn? GetEnforcedPowerLimit;

        public DeviceGetClockInfoFn? GetClockInfo;
        public DeviceGetClockInfoFn? GetMaxClockInfo;
        public DeviceGetTemperatureThresholdFn? GetTemperatureThreshold;

        public DeviceGetThrottleReasonsFn? GetCurrentClocksEventReasons;
        public DeviceGetThrottleReasonsFn? GetCurrentClocksThrottleReasons;
        public DeviceGetThrottleReasonsFn? GetSupportedClocksEventReasons;
        public DeviceGetThrottleReasonsFn? GetSupportedClocksThrottleReasons;

        public DeviceGetFanSpeedFn? GetFanSpeed;
        public DeviceGetFanSpeedV2Fn? GetFanSpeedV2;
        public DeviceGetNumFansFn? GetNumFans;
        public DeviceGetFanSpeedRpmFn? GetFanSpeedRpm;
        public DeviceGetMinMaxFanSpeedFn? GetMinMaxFanSpeed;
        public DeviceGetFanControlPolicyV2Fn? GetFanControlPolicyV2;
        public DeviceSetFanSpeedV2Fn? SetFanSpeedV2;
        public DeviceSetDefaultFanSpeedV2Fn? SetDefaultFanSpeedV2;
        public DeviceSetFanControlPolicyFn? SetFanControlPolicy;
        public DeviceGetFanControlPolicyFn? GetFanControlPolicy;

        public SystemGetDriverVersionFn? GetDriverVersion;
    }
}
