using SysPulse.Services.Fans;

namespace SysPulse.Services;

/// <summary>Желаемый режим кулера GPU: режим, проценты, пороги и кривая одним неизменяемым значением.</summary>
public sealed record GpuFanPolicy(string Mode, int ManualPercent = 50, double MaxTempC = 80, double HysteresisC = 3,
    IReadOnlyList<FanCurvePointDto>? Curve = null, string TempSource = "gpu")
{
    public static readonly GpuFanPolicy Auto = new("auto");

    /// <summary>Режим из настроек; <paramref name="mode"/> подставляется вместо сохранённого (профиль игры).</summary>
    public static GpuFanPolicy From(AppSettings s, string? mode = null) => new(
        string.IsNullOrWhiteSpace(mode) ? s.FanMode : mode.Trim().ToLowerInvariant(),
        s.FanManualPercent, s.FanMaxTempC, s.FanHysteresisC,
        s.CustomFanCurve.Select(p => new FanCurvePointDto { TempC = p.TempC, Percent = p.Percent }).ToArray(), s.FanTempSource);

    public bool IsAuto => Mode == "auto";

    /// <summary>Одинаковые политики дают одинаковую подпись — по ней видно, менялись ли настройки кулера.</summary>
    public string Signature => string.Join('|', Mode, ManualPercent, MaxTempC, HysteresisC, TempSource,
        string.Join(',', (Curve ?? Array.Empty<FanCurvePointDto>()).Select(p => p.TempC + ":" + p.Percent)));
}

/// <summary>Температуры, по которым работают кривая и защита. NvmlOk — удалось ли прочитать видеокарту в этом замере.</summary>
public readonly record struct GpuFanInputs(bool NvmlOk, double GpuTempC, double? HotspotC, double? CpuTempC)
{
    public static GpuFanInputs From(SensorSnapshot s, bool nvmlOk) =>
        new(nvmlOk, s.GpuTemp, s.GpuHotspotC, s.CpuTempC);
}

/// <summary>Ответ помощника на команду GPU. Reached=false — канал не открылся, команда точно не выполнялась.</summary>
public readonly record struct GpuHelperReply(bool Reached, FanCommandResponse? Response, LocText Error)
{
    public bool Ok => Response is { Ok: true };
}

/// <summary>
/// Единственный владелец кулера и лимита мощности NVIDIA в основном процессе.
/// Сверяет желаемый режим с применённым: управляет через помощника (там есть сторож на случай сбоя SysPulse)
/// или напрямую через NVML, если SysPulse сам запущен с правами администратора и помощника нет.
/// Возврат прошивке, который не удался, повторяется, пока не получится. Все методы потокобезопасны,
/// но могут ждать ответа помощника до пары секунд — вызывать их с потока интерфейса нельзя.
/// </summary>
public sealed class GpuFanSupervisor
{
    private enum Owner { None, Direct, Helper }

    /// <summary>Помощник возвращает Auto, если команд нет 10 секунд; шлём признак жизни с большим запасом.</summary>
    internal static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(3.5);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(3);

    private const string RetryKey = "Авто: не удалось вернуть управление прошивке, повторяю ({0})";
    private static readonly LocText FirmwareStatus = "Автоуправление прошивки";
    private static readonly LocText ReturnedStatus = "Авто: управление возвращено прошивке";

    private readonly IGpuFanDevice _device;
    private readonly Func<bool> _helperConnected;
    private readonly Func<FanCommandRequest, GpuHelperReply> _send;
    private readonly Func<DateTime> _clock;
    private readonly object _sync = new();

    private GpuFanPolicy _policy = GpuFanPolicy.Auto;
    private FanCurve? _curve;
    private Owner _owner;
    private bool _restorePending;      // кулер ещё не вернулся прошивке — повторяем
    private (int? Percent, GpuReading Reading)? _powerRetry; // лимит из профиля игры, который ждёт помощника
    private DateTime _nextPowerUtc = DateTime.MinValue;
    private bool _waitingForHelper;    // режим выбран, но применить его сейчас некому
    private int _applied = -1;
    private double _curveTempC;
    private DateTime _lastHeartbeatUtc = DateTime.MinValue;
    private DateTime _nextAttemptUtc = DateTime.MinValue;
    private bool _closed;

    private volatile string _mode = "auto";
    private volatile object _status = FirmwareStatus;
    private volatile object _powerStatus = LocText.Empty;

    public GpuFanSupervisor(IGpuFanDevice device, Func<bool> helperConnected,
        Func<FanCommandRequest, GpuHelperReply> send, Func<DateTime>? clock = null)
    {
        _device = device;
        _helperConnected = helperConnected;
        _send = send;
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    /// <summary>Выбранный режим; "auto" — кулером управляет прошивка.</summary>
    public string Mode => _mode;
    public LocText Status => (LocText)_status;
    public LocText PowerLimitStatus => (LocText)_powerStatus;

    /// <summary>
    /// Включает режим. <paramref name="waitForHelper"/> — не считать ошибкой, что помощник ещё не запущен:
    /// режим применится, как только он подключится (запуск вместе с Windows).
    /// </summary>
    public FanCommandResult SetPolicy(GpuFanPolicy policy, GpuFanInputs inputs, bool waitForHelper = false)
    {
        lock (_sync)
        {
            if (_closed) return new FanCommandResult(false, "сенсор остановлен", null);
            _waitingForHelper = false;
            _curve = TryBuildCurve(policy.Curve);
            if (policy.IsAuto)
            {
                _policy = policy;
                var auto = ReleaseLocked();
                SetState("auto", auto.Ok ? ReturnedStatus : new LocText(_restorePending ? RetryKey : "Авто: {0}", auto.Message));
                return auto;
            }

            _policy = policy;
            var res = ApplyLocked(inputs, force: true, out _);
            if (res.Ok) return res;
            if (waitForHelper && res.ErrorCode == NvmlSensor.NoPermission)
            {
                _waitingForHelper = true;
                SetState(policy.Mode, new LocText("Режим «{0}» включится, когда подключится помощник датчиков", ModeLabel(policy.Mode)));
                return res;
            }
            FallBackToAutoLocked(new LocText("Не удалось применить: {0}", res.Message));
            return res;
        }
    }

    /// <summary>Один шаг сверки: защита, признак жизни, кривая, повторы. Вызывается после каждого замера датчиков.</summary>
    public void Step(GpuFanInputs inputs)
    {
        lock (_sync)
        {
            if (_closed) return;
            var now = _clock();
            if (_powerRetry is { } power && now >= _nextPowerUtc && _helperConnected())
            {
                _nextPowerUtc = now + RetryInterval;
                SetPowerLimitPercent(power.Percent, power.Reading, waitForHelper: true);
            }
            // Пока режим ждёт помощника, возвращать кулер незачем: после подключения он сразу получит этот режим.
            if (_restorePending && !_waitingForHelper && now >= _nextAttemptUtc)
            {
                _nextAttemptUtc = now + RetryInterval;
                if (ReleaseLocked().Ok && _policy.IsAuto) SetState("auto", ReturnedStatus);
            }
            if (_policy.IsAuto) return;

            if (!inputs.NvmlOk)
            {
                if (_waitingForHelper) return;
                FallBackToAutoLocked("Авто: датчик GPU переподключается — ручной режим снят для безопасности");
                return;
            }
            if (inputs.GpuTempC >= _policy.MaxTempC)
            {
                FallBackToAutoLocked(new LocText("Авто: перегрев {0:0}°C ≥ {1:0}°C — управление возвращено прошивке", Math.Round(inputs.GpuTempC), _policy.MaxTempC));
                return;
            }

            if (_waitingForHelper)
            {
                if (now < _nextAttemptUtc || !_helperConnected()) return;
                _nextAttemptUtc = now + RetryInterval;
                var res = ApplyLocked(inputs, force: true, out bool reached);
                if (res.Ok) { _waitingForHelper = false; return; }
                // Помощник ответил отказом — ждать больше нечего; канал ещё не открыт — попробуем снова.
                if (reached) FallBackToAutoLocked(new LocText("Не удалось применить: {0}", res.Message));
                return;
            }

            if (_owner == Owner.Helper && !KeepHelperLeaseLocked(inputs, now)) return;
            if (_policy.Mode is "manual" or "max") return;

            var (temp, _) = CurveTemp(inputs);
            if (Math.Abs(temp - _curveTempC) < _policy.HysteresisC) return;
            var next = ApplyLocked(inputs, force: false, out _);
            if (!next.Ok) FallBackToAutoLocked(new LocText("Кривая сброшена в авто: {0}", next.Message));
        }
    }

    /// <summary>Возвращает кулер прошивке при выходе из программы. После вызова команды не принимаются.</summary>
    public void Close()
    {
        lock (_sync)
        {
            if (_closed) return;
            if (_owner != Owner.None || _restorePending) ReleaseLocked();
            _closed = true;
            _policy = GpuFanPolicy.Auto;
            _mode = "auto";
        }
    }

    /// <summary>
    /// Лимит мощности в процентах от штатного; null — вернуть штатный.
    /// <paramref name="waitForHelper"/> — если сейчас нет прав, повторить, когда подключится помощник (профиль игры и откат после неё).
    /// </summary>
    public FanCommandResult SetPowerLimitPercent(int? percent, GpuReading? reading, bool waitForHelper = false)
    {
        lock (_sync)
        {
            var res = _closed ? new FanCommandResult(false, "сенсор остановлен", null) : SetPowerLimitLocked(percent, reading);
            _powerRetry = waitForHelper && !_closed && !res.Ok && res.ErrorCode == NvmlSensor.NoPermission && reading != null ? (percent, reading) : null;
            _powerStatus = res.Message;
            return res;
        }
    }

    private FanCommandResult SetPowerLimitLocked(int? percent, GpuReading? reading)
    {
        if (reading == null) return new FanCommandResult(false, "NVML недоступна", null);
        double stock = reading.PowerDefaultW > 0 ? reading.PowerDefaultW : reading.PowerLimitW;
        if (stock <= 0) return new FanCommandResult(false, "Видеокарта не сообщает лимит мощности", null);

        double? watts = null;
        if (percent.HasValue)
        {
            double wanted = stock * Math.Clamp(percent.Value, 40, 130) / 100.0;
            double min = reading.PowerMinW > 0 ? reading.PowerMinW : stock * 0.4;
            double max = reading.PowerMaxW > 0 ? reading.PowerMaxW : stock;
            watts = Math.Clamp(wanted, Math.Min(min, max), Math.Max(min, max));
        }

        var res = watts.HasValue ? _device.SetPowerLimitWatts(watts.Value) : _device.ResetPowerLimitDefault();
        if (!res.Ok && res.ErrorCode == NvmlSensor.NoPermission && _helperConnected())
        {
            var reply = _send(new FanCommandRequest { Cmd = "gpu_power_limit", Watts = watts });
            res = reply.Ok
                ? new FanCommandResult(true, LocText.Empty, null)
                : new FanCommandResult(false, reply.Error, null) { ErrorCode = reply.Reached ? 0 : NvmlSensor.NoPermission };
        }
        if (!res.Ok) return res;
        int applied = (int)Math.Round(watts ?? stock);
        // Видеокарта не всегда допускает запрошенное значение, поэтому показываем то, что вышло на деле.
        return new FanCommandResult(true, watts.HasValue
            ? new LocText("Лимит мощности: {0} Вт ({1}%)", applied, (int)Math.Round(applied * 100.0 / stock))
            : new LocText("Лимит мощности сброшен ({0} Вт)", applied), applied);
    }

    // ---------------------------------------------------------------- под _sync

    private void SetState(string mode, LocText status)
    {
        _mode = mode;
        _status = status;
    }


    private void FallBackToAutoLocked(LocText status)
    {
        _policy = GpuFanPolicy.Auto;
        _waitingForHelper = false;
        var res = _owner == Owner.None && !_restorePending ? new FanCommandResult(true, LocText.Empty, null) : ReleaseLocked();
        SetState("auto", res.Ok ? status : new LocText(RetryKey, res.Message));
    }

    /// <summary>true — помощник по-прежнему держит наш режим.</summary>
    private bool KeepHelperLeaseLocked(GpuFanInputs inputs, DateTime now)
    {
        if (!_helperConnected())
        {
            SuspendLocked();
            return false;
        }
        if (now - _lastHeartbeatUtc < HeartbeatInterval) return true;
        var reply = _send(new FanCommandRequest { Cmd = "heartbeat" });
        if (!reply.Ok)
        {
            // Пока ответа нет меньше 10 секунд, режим ещё действует; дальше помощник сам вернул Auto.
            if (now - _lastHeartbeatUtc < TimeSpan.FromMilliseconds(FanProtocol.HeartbeatTimeoutMs)) return true;
            SuspendLocked();
            return false;
        }
        _lastHeartbeatUtc = now;
        var state = reply.Response!;
        if (state.GpuFanOwned) return true;

        // Помощник вернул кулер прошивке сам: перегрев — остаёмся в Auto, иначе (сон, перезапуск) применяем режим заново.
        _owner = Owner.None;
        if (state.Overheat || state.SafetyResetReason == FanSafety.Overheat)
        {
            FallBackToAutoLocked("Авто: помощник зафиксировал перегрев и вернул управление прошивке");
            return false;
        }
        var res = ApplyLocked(inputs, force: true, out _);
        if (!res.Ok) FallBackToAutoLocked(new LocText("Не удалось применить: {0}", res.Message));
        return false;
    }

    /// <summary>
    /// Помощник пропал. При обычном выходе он возвращает кулер прошивке, но принудительно завершённый не успевает,
    /// поэтому возврат считается неподтверждённым. Режим включим снова, когда помощник подключится.
    /// </summary>
    private void SuspendLocked()
    {
        _owner = Owner.None;
        _restorePending = true;
        _applied = -1;
        _waitingForHelper = true;
        SetState(_policy.Mode, new LocText("Помощник отключён. Режим «{0}» вернётся после подключения", ModeLabel(_policy.Mode)));
    }

    private FanCommandResult ApplyLocked(GpuFanInputs inputs, bool force, out bool reached)
    {
        reached = false;
        if (!inputs.NvmlOk) return new FanCommandResult(false, "NVML недоступна", null);
        var (temp, source) = CurveTemp(inputs);
        int target = TargetPercent(temp);
        if (!force && target == _applied) { _curveTempC = temp; return new FanCommandResult(true, Status, target); }

        var reply = _helperConnected() ? _send(new FanCommandRequest { Cmd = "gpu_fan", Percent = target }) : default;
        reached = reply.Reached;
        FanCommandResult res;
        if (reply.Reached)
        {
            // Команда могла дойти, даже если ответ не пришёл: считаем кулер своим, чтобы вернуть его прошивке.
            _owner = Owner.Helper;
            _lastHeartbeatUtc = _clock();
            res = reply.Ok
                ? new FanCommandResult(true, LocText.Empty, reply.Response!.GpuFanPercent ?? target)
                : new FanCommandResult(false, reply.Error, null);
        }
        else
        {
            res = _device.SetFanManual(target);
            // Ошибка могла случиться на втором вентиляторе, когда первый уже изменён.
            if (res.ErrorCode != NvmlSensor.NoPermission) _owner = Owner.Direct;
            else if (!reply.Error.IsEmpty) res = res with { Message = reply.Error };
        }
        if (!res.Ok) return res;

        _restorePending = false;
        _applied = res.AppliedPercent ?? target;
        _curveTempC = temp;
        var status = _policy.Mode == "manual"
            ? new LocText("Вручную: {0}%", _applied)
            : _policy.Mode == "max"
                ? new LocText("Максимум: {0}%", _applied)
                : new LocText("{0}: {1}% ({2} {3:0}°C)", ModeLabel(_policy.Mode), _applied, source, Math.Round(temp));
        SetState(_policy.Mode, status);
        return new FanCommandResult(true, status, _applied);
    }

    /// <summary>Отдаёт кулер прошивке. Неудача запоминается и повторяется в <see cref="Step"/>.</summary>
    private FanCommandResult ReleaseLocked()
    {
        var owner = _owner;
        FanCommandResult res;
        if (owner != Owner.Direct && _helperConnected())
        {
            var reply = _send(new FanCommandRequest { Cmd = "gpu_fan", Percent = null });
            res = reply.Ok ? new FanCommandResult(true, ReturnedStatus, null) { Auto = true } : new FanCommandResult(false, reply.Error, null) { Auto = true };
        }
        else
        {
            res = _device.SetFanAuto();
            if (!res.Ok && _helperConnected())
            {
                var reply = _send(new FanCommandRequest { Cmd = "gpu_fan", Percent = null });
                if (reply.Ok) res = new FanCommandResult(true, ReturnedStatus, null) { Auto = true };
            }
            else if (!res.Ok && owner == Owner.None && res.ErrorCode == NvmlSensor.NoPermission && (!_restorePending || _device.IsFanAuto() == true))
            {
                // Прав нет, но и возвращать нечего: SysPulse кулером не управлял или видеокарта подтверждает, что он уже у прошивки.
                _restorePending = false;
                res = new FanCommandResult(true, FirmwareStatus, null) { Auto = true };
            }
        }
        _applied = -1;
        _restorePending = !res.Ok && (owner != Owner.None || _restorePending);
        if (res.Ok) _owner = Owner.None;
        return res;
    }

    private static FanCurve? TryBuildCurve(IReadOnlyList<FanCurvePointDto>? points)
    {
        if (points == null || points.Count < 2) return null;
        try { return new FanCurve(points.Select(p => new FanCurvePoint(p.TempC, p.Percent))); }
        catch (ArgumentException) { return null; }
    }

    /// <summary>Температура выбранного источника. Если такого датчика нет, работаем по GPU и честно это показываем.</summary>
    private (double TempC, LocText Source) CurveTemp(GpuFanInputs t)
    {
        double gpu = t.GpuTempC;
        return _policy.TempSource switch
        {
            "gpu_hotspot" => t.HotspotC is double hot ? (hot, "Hotspot") : (gpu, "нет датчика Hotspot, по GPU"),
            "cpu" => t.CpuTempC is double cpu ? (cpu, "CPU") : (gpu, "нет датчика CPU, по GPU"),
            "max_cpu_gpu" => t.CpuTempC is double c ? (Math.Max(gpu, c), c > gpu ? "CPU" : "GPU") : (gpu, "нет датчика CPU, по GPU"),
            _ => (gpu, "GPU"),
        };
    }

    private int TargetPercent(double tempC)
    {
        double p = _policy.Mode switch
        {
            "max" => 100,
            "manual" => _policy.ManualPercent,
            "custom" => _curve?.Evaluate(tempC) ?? FanCurves.Game.Evaluate(tempC),
            "quiet" => tempC < 45 ? 30 : tempC < 55 ? 38 : tempC < 65 ? 50 : tempC < 75 ? 70 : tempC < 85 ? 88 : 100,
            _ => tempC < 40 ? 35 : tempC < 50 ? 48 : tempC < 60 ? 62 : tempC < 70 ? 78 : tempC < 80 ? 92 : 100,
        };
        return (int)Math.Round(Math.Clamp(p, 0, 100));
    }

    /// <summary>Название режима — ключ словаря.</summary>
    public static string ModeLabel(string mode) => mode switch
    {
        "quiet" => "Тихий",
        "game" => "Игровой",
        "max" => "Максимум",
        "manual" => "Вручную",
        "custom" => "Своя кривая",
        _ => "Авто",
    };
}
