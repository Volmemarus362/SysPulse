using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SysPulse.Services.Fans;

/// <summary>Настройки сервиса управления вентиляторами (задаются из кода/UI, без правки UI-файлов).</summary>
public sealed class FanControlOptions
{
    /// <summary>Порог перегрева для пресетов/ручного режима. Помощник дополнительно жёстко блокирует при 90 °C.</summary>
    public double OverheatLimitC { get; init; } = FanProtocol.OverheatLimitC;
    /// <summary>Гистерезис пресетов по проценту: канал не трогается, пока цель не отклонилась на эту величину.</summary>
    public double HysteresisPercent { get; init; } = FanProtocol.DefaultHysteresisPercent;
    /// <summary>Минимальный ручной процент (защита от остановки вентилятора); ниже — ограничивается.</summary>
    public double MinimumManualPercent { get; init; } = 20.0;
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>Сколько ждать запуск повышенного помощника после StartAsync (один UAC-запрос).</summary>
    public TimeSpan HelperStartTimeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>Минимальный интервал между повторными применениями пресета по температуре.</summary>
    public TimeSpan MinPresetApplyInterval { get; init; } = TimeSpan.FromSeconds(2);
    public IReadOnlyDictionary<FanPreset, FanCurve> Curves { get; init; } = FanCurves.Default;
    public string ClientVersion { get; init; } = "1.0";
}

/// <summary>
/// Высокоуровневый сервис безопасного управления вентиляторами (основной процесс, medium).
/// Отправляет команды повышенному помощнику по отдельному защищённому каналу FanProtocol.ControlPipeName;
/// хранит снимок состояния FanStateSnapshot; при пресетах считает целевой % по кривой с гистерезисом.
/// Аварийный возврат в Auto выполняет помощник (обрыв канала, тишина > HeartbeatTimeoutMs, перегрев,
/// исключение, выход) и дополнительно сервис (перегрев/нет температуры/потеря связи).
/// События могут приходить из фоновых потоков — UI должен маршалить их в свой Dispatcher.
/// </summary>
public sealed class FanControlService : IDisposable
{
    private readonly HelperClient? _helper;
    private readonly FanControlOptions _options;
    private readonly FanControlClient _client = new();
    private readonly object _sync = new();
    private readonly Dictionary<string, double> _manual = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _presetApplied = new(StringComparer.Ordinal);

    private FanDeviceInfo[] _devices = Array.Empty<FanDeviceInfo>();
    private FanStateSnapshot _snapshot;
    private FanMode _mode = FanMode.Auto;
    private bool _connected;
    private double? _cpuC;
    private double? _gpuC;
    private double? _maxC;
    private bool _overheat;
    private string _statusText;
    private string _error = "";
    private string _lastSafetyReason = "";
    private DateTimeOffset? _lastSafetyAt;
    private DateTime _lastPresetApplyUtc = DateTime.MinValue;
    private int _polling;
    private int _disposed;

    /// <summary>Снимок обновлён (фоновый поток!).</summary>
    public event Action<FanStateSnapshot>? StateChanged;
    /// <summary>Произошёл аварийный/защитный возврат в Auto; аргумент — причина (heartbeat-timeout, overheat, ...).</summary>
    public event Action<string>? SafetyTripped;

    /// <param name="helper">Клиент повышенного помощника приложения (для проверки/одноразового запуска). null — прямое подключение к каналу (тесты).</param>
    public FanControlService(HelperClient? helper, FanControlOptions? options = null)
    {
        _helper = helper;
        _options = options ?? new FanControlOptions();
        _statusText = _helper == null ? "Прямое подключение к каналу управления" : "Помощник не запущен";
        _snapshot = new FanStateSnapshot
        {
            Connected = false,
            HelperRunning = _helper?.IsConnected ?? false,
            Availability = FanAvailability.Unavailable,
            StatusText = _statusText,
            Mode = FanMode.Auto,
            OverheatLimitC = _options.OverheatLimitC,
        };
        if (_helper != null) _helper.StateChanged += OnHelperStateChanged;
    }

    public FanControlOptions Options => _options;

    public FanStateSnapshot Snapshot
    {
        get { lock (_sync) return _snapshot; }
    }

    /// <summary>Каналы из последнего снимка (управляемые Available=true и честно недоступные Available=false).</summary>
    public IReadOnlyList<FanDeviceInfo> Devices => Snapshot.Devices;

    public FanMode Mode
    {
        get { lock (_sync) return _mode; }
    }

    public bool IsConnected => _client.IsConnected;

    // ---------------------------------------------------------------- подключение

    /// <summary>
    /// Подключиться к каналу команд. startHelperIfNeeded=true — если повышенный помощник не запущен,
    /// запустить его через HelperClient.StartAsync (единственный UAC-запрос; вызывать только по явному
    /// действию пользователя). Повторные вызовы UAC не показывают, если помощник уже работает.
    /// </summary>
    public async Task<FanOperationResult> ConnectAsync(bool startHelperIfNeeded = false, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (!_client.IsConnected)
        {
            string? helperProblem = await EnsureHelperReadyAsync(startHelperIfNeeded, ct).ConfigureAwait(false);
            if (helperProblem != null)
            {
                lock (_sync)
                {
                    _connected = false;
                    _mode = FanMode.Auto;
                    _presetApplied.Clear();
                    _statusText = helperProblem;
                    _error = helperProblem;
                }
                return new FanOperationResult(false, helperProblem, Publish());
            }

            Exception? lastError = null;
            var sw = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    await _client.ConnectAsync(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
                    break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (sw.Elapsed >= _options.ConnectTimeout)
                    {
                        string msg = "Не удалось подключиться к каналу управления вентиляторами: " + (lastError?.Message ?? "таймаут");
                        lock (_sync)
                        {
                            _connected = false;
                            _statusText = msg;
                            _error = msg;
                        }
                        return new FanOperationResult(false, msg, Publish());
                    }
                    try { await Task.Delay(150, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw; }
                }
            }

            FanCommandResponse hello;
            try
            {
                hello = await _client.SendAsync(new FanCommandRequest
                {
                    Cmd = "hello",
                    ClientVersion = _options.ClientVersion,
                    Protocol = FanProtocol.Version,
                }, _options.RequestTimeout, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                try { _client.Disconnect(); } catch { }
                string msg = "Помощник не ответил на приветствие: " + ex.Message;
                lock (_sync)
                {
                    _connected = false;
                    _statusText = msg;
                    _error = msg;
                }
                return new FanOperationResult(false, msg, Publish());
            }

            bool wasPreset;
            lock (_sync)
            {
                wasPreset = _mode != FanMode.Auto;
                // После ручного подключения/переподключения безопасно начинаем с Auto.
                _mode = FanMode.Auto;
                _presetApplied.Clear();
            }
            if (wasPreset) RaiseSafetyTripped("reconnect");
            var snap = ApplyResponse(hello);
            return new FanOperationResult(snap.Connected, snap.StatusText, snap);
        }

        var s = Publish();
        return new FanOperationResult(s.Connected, s.StatusText, s);
    }

    private async Task<string?> EnsureHelperReadyAsync(bool startHelperIfNeeded, CancellationToken ct)
    {
        if (_helper == null) return null;
        if (_helper.IsConnected) return null;
        if (startHelperIfNeeded)
        {
            if (!_helper.IsActive)
            {
                try { await _helper.StartAsync().ConfigureAwait(false); }
                catch (Exception ex)
                {
                    return "Не удалось запустить повышенного помощника: " + ex.Message;
                }
            }
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_options.HelperStartTimeout);
            while (!_helper.IsConnected)
            {
                if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
                try { await Task.Delay(150, timeoutCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    if (ct.IsCancellationRequested) throw;
                    break;
                }
            }
        }
        if (!_helper.IsConnected)
        {
            string status = _helper.StatusText ?? "";
            string msg = "Повышенный помощник не запущен — управление вентиляторами недоступно." +
                         (status.Length > 0 ? " " + status : "");
            return msg;
        }
        return null;
    }

    /// <summary>Повторное сканирование каналов помощником (hello) и получение списка.</summary>
    public async Task<IReadOnlyList<FanDeviceInfo>> DiscoverAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (!_client.IsConnected) return Array.Empty<FanDeviceInfo>();
        try
        {
            var resp = await _client.SendAsync(new FanCommandRequest
            {
                Cmd = "hello",
                ClientVersion = _options.ClientVersion,
                Protocol = FanProtocol.Version,
            }, _options.RequestTimeout, ct).ConfigureAwait(false);
            var snap = ApplyResponse(resp);
            return resp.Ok ? snap.Devices : Array.Empty<FanDeviceInfo>();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            HandleTransportLost("connection-lost: " + ex.Message);
            return Array.Empty<FanDeviceInfo>();
        }
    }

    // ---------------------------------------------------------------- публичные команды

    /// <summary>Сменить режим: Auto (SetDefault всем), Manual (сохранённый ручной профиль) или пресет Quiet/Game/Max.</summary>
    public async Task<FanOperationResult> SetModeAsync(FanMode mode, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (!Enum.IsDefined(mode)) return Fail("неизвестный режим вентиляторов");
        if (mode.TryGetPreset(out var preset)) return await ApplyPresetCoreAsync(preset, ct).ConfigureAwait(false);
        if (mode == FanMode.Auto) return await ReleaseAllCoreAsync(ct).ConfigureAwait(false);
        if (!await EnsureConnectedSilentlyAsync(ct).ConfigureAwait(false))
            return NotConnectedResult();
        return await ApplyManualProfileAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Задать ручной процент канала. Значение ограничивается [max(MinPercent канала, MinimumManualPercent), MaxPercent].
    /// Каналы без ручного значения остаются в Auto; пресетная раскладка сбрасывается в Auto.
    /// </summary>
    public async Task<FanOperationResult> ApplyManualAsync(string channelId, double percent, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrEmpty(channelId)) return Fail("не указан канал вентилятора");
        if (!double.IsFinite(percent)) return Fail("некорректный процент вентилятора");
        if (!await EnsureConnectedSilentlyAsync(ct).ConfigureAwait(false)) return NotConnectedResult();

        var dev = FindDevice(channelId);
        if (dev == null) return Fail("неизвестный канал: " + channelId);
        if (!dev.Available || !dev.SupportsSoftwareControl)
        {
            return Fail("канал недоступен для управления: " + dev.Name +
                        (dev.UnavailableReason.Length > 0 ? " (" + dev.UnavailableReason + ")" : ""));
        }
        double lo = Math.Max(dev.MinPercent, Math.Min(_options.MinimumManualPercent, dev.MaxPercent));
        double hi = dev.MaxPercent;
        if (lo > hi) lo = hi;
        double clamped = Math.Clamp(percent, lo, hi);

        lock (_sync) _manual[dev.Id] = clamped;
        var result = await ApplyManualProfileAsync(ct).ConfigureAwait(false);
        return result with { AppliedPercent = result.Ok ? clamped : null };
    }

    /// <summary>Применить пресет Quiet/Game/Max (целевой % считается из текущей температуры по кривой).</summary>
    public async Task<FanOperationResult> ApplyPresetAsync(FanPreset preset, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (!Enum.IsDefined(preset)) return Fail("неизвестный пресет вентиляторов");
        return await ApplyPresetCoreAsync(preset, ct).ConfigureAwait(false);
    }

    /// <summary>Вернуть все каналы в Auto (SetDefault).</summary>
    public async Task<FanOperationResult> ReleaseAllAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (!await EnsureConnectedSilentlyAsync(ct).ConfigureAwait(false)) return NotConnectedResult();
        return await SetAllAutoCoreAsync(null, ct).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- Poll / heartbeat

    /// <summary>
    /// Неблокирующий опрос: шлёт heartbeat помощнику (продлевает lease, обновляет устройства/температуры),
    /// для пресетов — пересчитывает и при необходимости применяет целевые % с гистерезисом.
    /// Вызывать по таймеру (например, раз в 1 с) из UI.
    /// </summary>
    public void Poll()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (Interlocked.CompareExchange(ref _polling, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try { await PollCoreAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { HandleTransportLost("poll-error: " + ex.Message); }
            finally { Interlocked.Exchange(ref _polling, 0); }
        });
    }

    /// <summary>Асинхронный опрос (то же, что Poll, но с ожиданием; если опрос уже идёт — возврат сразу).</summary>
    public async Task PollAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (Interlocked.CompareExchange(ref _polling, 1, 0) != 0) return;
        try { await PollCoreAsync(ct).ConfigureAwait(false); }
        finally { Interlocked.Exchange(ref _polling, 0); }
    }

    private async Task PollCoreAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        if (!_client.IsConnected)
        {
            if (_helper != null && !_helper.IsConnected)
            {
                // Помощник не запущен: без UAC сами его не поднимаем, состояние — недоступно.
                bool hadState;
                lock (_sync)
                {
                    hadState = _connected || _mode != FanMode.Auto;
                    _connected = false;
                    _mode = FanMode.Auto;
                    _presetApplied.Clear();
                    _statusText = "Повышенный помощник не запущен";
                }
                if (hadState)
                {
                    Publish();
                    RaiseSafetyTripped("helper-disconnected");
                }
                return;
            }

            if (!await EnsureConnectedSilentlyAsync(ct).ConfigureAwait(false))
            {
                bool hadState;
                lock (_sync)
                {
                    hadState = _connected || _mode != FanMode.Auto;
                    _connected = false;
                    _mode = FanMode.Auto;
                    _presetApplied.Clear();
                    _statusText = "Канал управления вентиляторами недоступен";
                }
                if (hadState)
                {
                    Publish();
                    RaiseSafetyTripped("connection-lost");
                }
                else if (_connected)
                {
                    Publish();
                }
                return;
            }
        }

        var resp = await TrySendAsync(new FanCommandRequest
        {
            Cmd = "heartbeat",
            ClientVersion = _options.ClientVersion,
            Protocol = FanProtocol.Version,
        }, ct).ConfigureAwait(false);
        if (resp == null) return; // HandleTransportLost уже опубликовал состояние

        if (!resp.Ok)
        {
            lock (_sync) _error = resp.Error;
            Publish();
            return;
        }

        FanMode mode;
        lock (_sync) mode = _mode;
        if (!mode.TryGetPreset(out var preset)) return;

        double? temp = CurrentTemp(resp);
        if (resp.Overheat || (temp.HasValue && temp.Value >= _options.OverheatLimitC))
        {
            await SetAllAutoCoreAsync("overheat", ct).ConfigureAwait(false);
            return;
        }
        if (!temp.HasValue)
        {
            // Пресет не может работать без температуры — безопасный откат в Auto.
            await SetAllAutoCoreAsync("no-temperature", ct).ConfigureAwait(false);
            return;
        }

        bool due;
        lock (_sync) due = DateTime.UtcNow - _lastPresetApplyUtc >= _options.MinPresetApplyInterval;
        if (due) await ApplyPresetTargetsIfNeededAsync(preset, temp.Value, ct).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- внутренняя реализация

    private async Task<FanOperationResult> ApplyPresetCoreAsync(FanPreset preset, CancellationToken ct)
    {
        if (!await EnsureConnectedSilentlyAsync(ct).ConfigureAwait(false)) return NotConnectedResult();
        FanCurve curve = ResolveCurve(preset);

        var status = await TrySendAsync(new FanCommandRequest
        {
            Cmd = "status",
            ClientVersion = _options.ClientVersion,
            Protocol = FanProtocol.Version,
        }, ct).ConfigureAwait(false);
        if (status == null) return new FanOperationResult(false, "Связь с помощником потеряна при запросе состояния.", Publish());
        if (!status.Ok) return new FanOperationResult(false, status.Error, Publish());

        double? temp = CurrentTemp(status);
        if (!temp.HasValue)
        {
            await SetAllAutoCoreAsync("no-temperature", ct).ConfigureAwait(false);
            return new FanOperationResult(false, "Нет данных о температуре — пресет не применён, вентиляторы переведены в Auto.", Publish());
        }
        if (status.Overheat || temp.Value >= _options.OverheatLimitC)
        {
            await SetAllAutoCoreAsync("overheat", ct).ConfigureAwait(false);
            return new FanOperationResult(false, $"Температура {temp.Value:0.#} °C достигла предела {_options.OverheatLimitC:0.#} °C — вентиляторы переведены в Auto.", Publish());
        }

        double raw = curve.Evaluate(temp.Value);
        FanDeviceInfo[] devices;
        lock (_sync) devices = _devices;
        var targets = new List<FanTarget>();
        var expected = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var d in devices)
        {
            if (!d.Available || !d.SupportsSoftwareControl) continue;
            double p = Math.Round(Math.Clamp(raw, d.MinPercent, d.MaxPercent), 1);
            targets.Add(new FanTarget { Channel = d.Id, Percent = p });
            expected[d.Id] = p;
        }
        if (targets.Count == 0)
            return new FanOperationResult(false, "Нет доступных управляемых каналов вентиляторов.", Publish());

        var resp = await TrySendAsync(new FanCommandRequest
        {
            Cmd = "apply",
            Targets = targets,
            ClientVersion = _options.ClientVersion,
            Protocol = FanProtocol.Version,
        }, ct).ConfigureAwait(false);
        if (resp == null) return new FanOperationResult(false, "Связь с помощником потеряна при применении пресета.", Publish());

        lock (_sync)
        {
            if (resp.Ok && !resp.Overheat)
            {
                _mode = preset.ToMode();
                _presetApplied.Clear();
                foreach (var kv in expected) _presetApplied[kv.Key] = kv.Value;
                _lastPresetApplyUtc = DateTime.UtcNow;
                _error = "";
            }
            else
            {
                _mode = FanMode.Auto;
                _presetApplied.Clear();
            }
        }
        var snap = Publish();
        string okText = $"Пресет «{preset.ToMode().ToDisplayName()}» применён: температура {temp.Value:0.#} °C, цель {Math.Round(raw)}%";
        return new FanOperationResult(resp.Ok, resp.Ok ? okText : "Пресет не применён: " + resp.Error, snap);
    }

    private async Task<FanOperationResult> ApplyManualProfileAsync(CancellationToken ct)
    {
        Dictionary<string, double> manual;
        lock (_sync) manual = new Dictionary<string, double>(_manual, StringComparer.Ordinal);
        if (manual.Count == 0)
            return new FanOperationResult(false, "Ручные значения не заданы — сначала вызовите ApplyManualAsync.", Publish());

        FanDeviceInfo[] devices;
        lock (_sync) devices = _devices;
        var targets = new List<FanTarget>();
        foreach (var kv in manual)
        {
            var dev = devices.FirstOrDefault(d => d.Id == kv.Key);
            if (dev == null || !dev.Available || !dev.SupportsSoftwareControl) continue;
            double p = Math.Round(Math.Clamp(kv.Value, dev.MinPercent, dev.MaxPercent), 1);
            targets.Add(new FanTarget { Channel = kv.Key, Percent = p });
        }
        if (targets.Count == 0)
            return new FanOperationResult(false, "Ни один сохранённый ручной канал больше не доступен.", Publish());

        // Сначала всё в Auto (каналы без ручного значения остаются под прошивкой), затем применяем ручные цели.
        var auto = await TrySendAsync(new FanCommandRequest
        {
            Cmd = "set_auto",
            Channel = "*",
            ClientVersion = _options.ClientVersion,
            Protocol = FanProtocol.Version,
        }, ct).ConfigureAwait(false);
        if (auto == null)
            return new FanOperationResult(false, "Связь с помощником потеряна при переводе в Auto.", Publish());
        if (!auto.Ok)
        {
            lock (_sync) { _mode = FanMode.Auto; _presetApplied.Clear(); }
            return new FanOperationResult(false, auto.Error, Publish());
        }

        var resp = await TrySendAsync(new FanCommandRequest
        {
            Cmd = "apply",
            Targets = targets,
            ClientVersion = _options.ClientVersion,
            Protocol = FanProtocol.Version,
        }, ct).ConfigureAwait(false);
        if (resp == null)
            return new FanOperationResult(false, "Связь с помощником потеряна при применении ручного режима.", Publish());

        lock (_sync)
        {
            _mode = resp.Ok && !resp.Overheat ? FanMode.Manual : FanMode.Auto;
            _presetApplied.Clear();
            if (!resp.Ok) _error = resp.Error;
        }
        var snap = Publish();
        return new FanOperationResult(resp.Ok, resp.Ok ? "Ручной режим применён" : "Ручной режим не применён: " + resp.Error, snap);
    }

    private async Task<FanOperationResult> ReleaseAllCoreAsync(CancellationToken ct)
    {
        if (!await EnsureConnectedSilentlyAsync(ct).ConfigureAwait(false)) return NotConnectedResult();
        return await SetAllAutoCoreAsync(null, ct).ConfigureAwait(false);
    }

    private async Task<FanOperationResult> SetAllAutoCoreAsync(string? safetyReason, CancellationToken ct)
    {
        lock (_sync)
        {
            _mode = FanMode.Auto;
            _presetApplied.Clear();
            if (!string.IsNullOrEmpty(safetyReason))
            {
                _lastSafetyReason = safetyReason;
                _lastSafetyAt = DateTimeOffset.Now;
            }
        }
        var resp = await TrySendAsync(new FanCommandRequest
        {
            Cmd = "set_auto",
            Channel = "*",
            ClientVersion = _options.ClientVersion,
            Protocol = FanProtocol.Version,
        }, ct).ConfigureAwait(false);
        if (resp == null)
        {
            var lost = Publish();
            if (!string.IsNullOrEmpty(safetyReason)) RaiseSafetyTripped(safetyReason);
            return new FanOperationResult(false, "Связь потеряна; помощник вернёт каналы в Auto самостоятельно.", lost);
        }
        var snap = Publish();
        if (!resp.Ok)
        {
            if (!string.IsNullOrEmpty(safetyReason)) RaiseSafetyTripped(safetyReason);
            return new FanOperationResult(false, resp.Error, snap);
        }
        string msg = safetyReason switch
        {
            "overheat" => "Перегрев: вентиляторы переведены в Auto",
            "no-temperature" => "Нет данных температуры: вентиляторы переведены в Auto",
            "apply-error" => "Ошибка применения: вентиляторы переведены в Auto",
            null or "" => "Все вентиляторы переведены в Auto",
            _ => "Вентиляторы переведены в Auto: " + safetyReason,
        };
        if (!string.IsNullOrEmpty(safetyReason)) RaiseSafetyTripped(safetyReason);
        return new FanOperationResult(true, msg, snap);
    }

    private async Task ApplyPresetTargetsIfNeededAsync(FanPreset preset, double tempC, CancellationToken ct)
    {
        FanCurve curve = ResolveCurve(preset);
        double raw = curve.Evaluate(tempC);
        double h = Math.Max(0, _options.HysteresisPercent);

        FanDeviceInfo[] devices;
        Dictionary<string, double> applied;
        lock (_sync)
        {
            devices = _devices;
            applied = new Dictionary<string, double>(_presetApplied, StringComparer.Ordinal);
        }

        var targets = new List<FanTarget>();
        foreach (var d in devices)
        {
            if (!d.Available || !d.SupportsSoftwareControl) continue;
            double target = Math.Round(Math.Clamp(raw, d.MinPercent, d.MaxPercent), 1);
            if (applied.TryGetValue(d.Id, out double last))
            {
                // Гистерезис: не переприменяем, пока цель не отклонилась от применённой на H процентов;
                // но если канал уже не под software-управлением — применяем принудительно.
                if (d.IsSoftwareControlled && Math.Abs(target - last) < h) continue;
            }
            targets.Add(new FanTarget { Channel = d.Id, Percent = target });
        }
        if (targets.Count == 0)
        {
            lock (_sync) _lastPresetApplyUtc = DateTime.UtcNow;
            return;
        }

        var resp = await TrySendAsync(new FanCommandRequest
        {
            Cmd = "apply",
            Targets = targets,
            ClientVersion = _options.ClientVersion,
            Protocol = FanProtocol.Version,
        }, ct).ConfigureAwait(false);
        if (resp == null) return;

        bool ok;
        lock (_sync)
        {
            _lastPresetApplyUtc = DateTime.UtcNow;
            if (resp.Ok && !resp.Overheat)
            {
                foreach (var t in targets) _presetApplied[t.Channel] = t.Percent;
                _error = "";
                ok = true;
            }
            else
            {
                _mode = FanMode.Auto;
                _presetApplied.Clear();
                _error = resp.Error;
                ok = false;
            }
        }
        if (!ok)
        {
            Publish();
            RaiseSafetyTripped("apply-error");
        }
    }

    /// <summary>Тихое переподключение к каналу без UAC (если помощник работает). После переподключения режим — Auto.</summary>
    private async Task<bool> EnsureConnectedSilentlyAsync(CancellationToken ct)
    {
        if (_client.IsConnected) return true;
        if (_helper != null && !_helper.IsConnected) return false;
        try
        {
            await _client.ConnectAsync(TimeSpan.FromMilliseconds(400), ct).ConfigureAwait(false);
            var hello = await _client.SendAsync(new FanCommandRequest
            {
                Cmd = "hello",
                ClientVersion = _options.ClientVersion,
                Protocol = FanProtocol.Version,
            }, _options.RequestTimeout, ct).ConfigureAwait(false);
            bool wasPreset;
            lock (_sync)
            {
                wasPreset = _mode != FanMode.Auto;
                _mode = FanMode.Auto;
                _presetApplied.Clear();
            }
            if (wasPreset) RaiseSafetyTripped("reconnect");
            ApplyResponse(hello);
            return hello.Ok;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            try { _client.Disconnect(); } catch { }
            lock (_sync) _error = "нет связи с помощником: " + ex.Message;
            return false;
        }
    }

    private async Task<FanCommandResponse?> TrySendAsync(FanCommandRequest req, CancellationToken ct)
    {
        try
        {
            var resp = await _client.SendAsync(req, _options.RequestTimeout, ct).ConfigureAwait(false);
            ApplyResponse(resp);
            return resp;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            HandleTransportLost("connection-lost: " + ex.Message);
            return null;
        }
    }

    private FanStateSnapshot ApplyResponse(FanCommandResponse resp)
    {
        string? safety = null;
        lock (_sync)
        {
            _connected = true;
            _devices = resp.Devices != null ? resp.Devices.ToArray() : Array.Empty<FanDeviceInfo>();
            _cpuC = resp.CpuTempC;
            _gpuC = resp.GpuTempC;
            _maxC = resp.MaxTempC;
            _overheat = resp.Overheat;
            _error = resp.Ok ? "" : resp.Error;
            if (resp.Ok && string.IsNullOrEmpty(_error)) _statusText = "Канал управления вентиляторами активен";

            if (!string.IsNullOrEmpty(resp.SafetyResetReason))
            {
                safety = resp.SafetyResetReason;
                _mode = FanMode.Auto;
                _presetApplied.Clear();
                _lastSafetyReason = safety;
                _lastSafetyAt = DateTimeOffset.Now;
            }
            else if (resp.Overheat && _mode != FanMode.Auto)
            {
                _mode = FanMode.Auto;
                _presetApplied.Clear();
            }
        }
        var snap = Publish();
        if (safety != null) RaiseSafetyTripped(safety);
        return snap;
    }

    private void HandleTransportLost(string reason)
    {
        try { _client.Disconnect(); } catch { }
        bool notify = false;
        lock (_sync)
        {
            bool hadState = _connected || _mode != FanMode.Auto;
            _connected = false;
            _mode = FanMode.Auto;
            _presetApplied.Clear();
            _statusText = _helper == null
                ? "Канал управления вентиляторами потерян — помощник вернёт каналы в Auto сам"
                : (_helper.IsConnected
                    ? "Канал команд потерян; телеметрия помощника активна"
                    : "Помощник не запущен");
            _error = reason;
            if (hadState)
            {
                _lastSafetyReason = reason;
                _lastSafetyAt = DateTimeOffset.Now;
                notify = true;
            }
        }
        Publish();
        if (notify) RaiseSafetyTripped(reason);
    }

    private void OnHelperStateChanged()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (_helper == null || _helper.IsConnected) return;
        // Телеметрия помощника пропала — процесс помощника завершился, канал команд тоже мёртв.
        if (_client.IsConnected)
        {
            try { _client.Disconnect(); } catch { }
            HandleTransportLost("helper-disconnected");
        }
    }

    private FanStateSnapshot Publish()
    {
        FanStateSnapshot snap;
        lock (_sync)
        {
            string availability;
            if (!_connected || _devices.Length == 0 || !_devices.Any(d => d.Available))
                availability = FanAvailability.Unavailable;
            else if (_devices.Any(d => !d.Available))
                availability = FanAvailability.Partial;
            else
                availability = FanAvailability.Available;

            snap = new FanStateSnapshot
            {
                Timestamp = DateTimeOffset.Now,
                Connected = _connected,
                HelperRunning = _helper?.IsConnected ?? _connected,
                Availability = availability,
                StatusText = _statusText,
                Mode = _mode,
                Devices = _devices,
                CpuTempC = _cpuC,
                GpuTempC = _gpuC,
                MaxTempC = _maxC,
                OverheatLimitC = _options.OverheatLimitC,
                Overheat = _overheat,
                LastSafetyReason = _lastSafetyReason,
                LastSafetyAt = _lastSafetyAt,
                Error = _error,
            };
            _snapshot = snap;
        }
        try { StateChanged?.Invoke(snap); } catch { }
        return snap;
    }

    private void RaiseSafetyTripped(string reason)
    {
        try { SafetyTripped?.Invoke(reason); } catch { }
    }

    private FanCurve ResolveCurve(FanPreset preset)
    {
        if (_options.Curves != null && _options.Curves.TryGetValue(preset, out var curve) && curve != null) return curve;
        return FanCurves.Default[preset];
    }

    private static double? CurrentTemp(FanCommandResponse r)
    {
        double? t = null;
        foreach (var v in new[] { r.CpuTempC, r.GpuTempC, r.MaxTempC })
        {
            if (v.HasValue && double.IsFinite(v.Value) && (t == null || v.Value > t.Value)) t = v.Value;
        }
        return t;
    }

    private FanDeviceInfo? FindDevice(string channelId)
    {
        lock (_sync) return _devices.FirstOrDefault(d => string.Equals(d.Id, channelId, StringComparison.Ordinal));
    }

    private FanOperationResult Fail(string message)
    {
        var snap = Publish();
        return new FanOperationResult(false, message, snap);
    }

    private FanOperationResult NotConnectedResult(string? message = null)
    {
        bool notify = false;
        lock (_sync)
        {
            bool hadState = _connected || _mode != FanMode.Auto;
            _mode = FanMode.Auto;
            _presetApplied.Clear();
            _connected = false;
            if (message != null) _error = message;
            if (_statusText.Length == 0) _statusText = "Канал управления вентиляторами не подключён";
            notify = hadState;
        }
        var snap = Publish();
        if (notify) RaiseSafetyTripped("connection-lost");
        return new FanOperationResult(false,
            message ?? "Канал управления вентиляторами не подключён. Помощник не запущен или канал команд недоступен.", snap);
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(FanControlService));
    }

    /// <summary>
    /// Остановка: снять подписки, best-effort отправить set_auto всем (до ~1.5 с), закрыть канал.
    /// Помощник дополнительно вернёт всё в Auto при закрытии канала/потере связи/выходе.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_helper != null)
        {
            try { _helper.StateChanged -= OnHelperStateChanged; } catch { }
        }
        if (_client.IsConnected)
        {
            try
            {
                var task = _client.SendAsync(new FanCommandRequest
                {
                    Cmd = "set_auto",
                    Channel = "*",
                    ClientVersion = _options.ClientVersion,
                    Protocol = FanProtocol.Version,
                }, TimeSpan.FromMilliseconds(1200), CancellationToken.None);
                if (!task.Wait(TimeSpan.FromMilliseconds(1500)))
                {
                    // Не дождались — закрываем канал; помощник вернёт каналы в Auto при обрыве.
                }
            }
            catch { }
        }
        lock (_sync)
        {
            _mode = FanMode.Auto;
            _presetApplied.Clear();
            _connected = false;
        }
        try { _client.Dispose(); } catch { }
    }
}
