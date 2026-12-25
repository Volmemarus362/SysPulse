using System.IO;
using System.Runtime.InteropServices;

namespace PulseEye.Services;

public interface IPowerPlanSwitcher
{
    Guid? GetActiveScheme();
    bool SetActiveScheme(Guid scheme);
}

/// <summary>Переключатель схем электропитания Windows через powrprof.dll (без прав администратора).</summary>
public sealed class WindowsPowerPlanSwitcher : IPowerPlanSwitcher
{
    public static readonly Guid Balanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    public static readonly Guid HighPerformance = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    public static readonly Guid UltimatePerformance = new("e9a42b02-d5df-448d-aa00-03f14749eb61");

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public Guid? GetActiveScheme()
    {
        try
        {
            if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr ptr) == 0 && ptr != IntPtr.Zero)
            {
                try { return Marshal.PtrToStructure<Guid>(ptr); }
                finally { LocalFree(ptr); }
            }
        }
        catch { }
        return null;
    }

    public bool SetActiveScheme(Guid scheme)
    {
        try
        {
            Guid g = scheme;
            return PowerSetActiveScheme(IntPtr.Zero, ref g) == 0;
        }
        catch { return false; }
    }

    public static Guid? ParsePlanKey(string? key) => (key ?? "").Trim().ToLowerInvariant() switch
    {
        "balanced" => Balanced,
        "high_performance" => HighPerformance,
        "ultimate" => UltimatePerformance,
        _ => null,
    };
}

/// <summary>
/// Помнит на диске, какую схему питания и какой лимит мощности GPU вернуть, если PulseEye закрылся посреди игры не по-хорошему.
/// Без этого Windows осталась бы на «Максимальной производительности» навсегда, а видеокарта — на игровом лимите до перезагрузки.
/// </summary>
public sealed class PowerPlanJournal
{
    private readonly string? _path;
    private readonly string? _limitPath;

    public PowerPlanJournal(string? directory)
    {
        if (directory == null) return;
        _path = Path.Combine(directory, "power-plan.restore");
        _limitPath = Path.Combine(directory, "gpu-power-limit.restore");
    }

    /// <summary>Лимит мощности GPU до игры, в процентах от штатного; null — возвращать нечего.</summary>
    public int? GpuPowerLimit
    {
        get
        {
            try { return _limitPath != null && File.Exists(_limitPath) && int.TryParse(File.ReadAllText(_limitPath), out int percent) && percent is > 0 and <= 200 ? percent : null; }
            catch { return null; }
        }
        set
        {
            if (_limitPath == null) return;
            try
            {
                if (value is not int percent) { File.Delete(_limitPath); return; }
                Directory.CreateDirectory(Path.GetDirectoryName(_limitPath)!);
                File.WriteAllText(_limitPath, percent.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            catch { }
        }
    }

    public void Remember(Guid original, Guid applied)
    {
        if (_path == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, original.ToString("D") + "|" + applied.ToString("D"));
        }
        catch { }
    }

    public void Forget()
    {
        if (_path == null) return;
        try { File.Delete(_path); } catch { }
    }

    /// <summary>Возвращает схему, которая была до игры, если сейчас всё ещё включена та, что поставил PulseEye.</summary>
    public bool RecoverAfterCrash(IPowerPlanSwitcher power)
    {
        if (_path == null || !File.Exists(_path)) return false;
        try
        {
            string[] parts = File.ReadAllText(_path).Split('|');
            return parts.Length == 2 && Guid.TryParse(parts[0], out var original) && Guid.TryParse(parts[1].Trim(), out var applied)
                && power.GetActiveScheme() == applied && power.SetActiveScheme(original);
        }
        catch { return false; }
        finally { Forget(); }
    }
}

/// <summary>Отличает игру от прочих программ, которые выводят кадры: игра занимает весь монитор.</summary>
public static class GameWindowProbe
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Native.RECT Monitor; public Native.RECT Work; public uint Flags; }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    /// <summary>true — программа с таким именем сейчас на переднем плане и закрывает монитор целиком (в том числе «окно без рамки»).</summary>
    public static bool IsFullscreenForeground(string processName)
    {
        try
        {
            IntPtr window = GetForegroundWindow();
            if (window == IntPtr.Zero || !Native.GetWindowRect(window, out var r)) return false;
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(MonitorFromWindow(window, 2), ref info)) return false;
            if (r.Left > info.Monitor.Left || r.Top > info.Monitor.Top || r.Right < info.Monitor.Right || r.Bottom < info.Monitor.Bottom) return false;
            GetWindowThreadProcessId(window, out uint pid);
            using var process = System.Diagnostics.Process.GetProcessById((int)pid);
            return string.Equals(process.ProcessName, GameProfileService.CleanName(processName), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}

/// <summary>Что нужно изменить в программе. null — это поле не трогать.</summary>
public sealed record ProfileAction(
    bool IsEnteringGame,
    string GameName,
    LocText ProfileName,
    bool? SetCompact,
    bool? SetClickThrough,
    string? SetFanMode,
    int? SetGpuPowerLimitPercent,
    bool RestoreStockPowerLimit,
    string? SetPowerPlan);

/// <summary>
/// Автоматические профили под игры:
/// при запуске игры (по PresentMon / FpsLabel) применяет выбранный режим виджета, кулеров, Power Limit и схемы питания;
/// после выхода из игры (с паузой защиты от Alt-Tab) возвращает исходное состояние.
/// Каждое поле ведётся отдельно: исходное значение запоминается, когда профиль меняет его впервые, и возвращается,
/// как только ни один действующий профиль его больше не задаёт. Ручной выбор пользователя во время игры не откатывается.
/// </summary>
public sealed class GameProfileService : IDisposable
{
    /// <summary>Имя встроенного профиля, собранного из быстрых настроек «для любой игры», — ключ словаря.</summary>
    public const string QuickProfileName = "Авто-режим игры";
    private const string QuickProfileId = "\0quick";

    /// <summary>Сколько незнакомая программа должна занимать весь экран, чтобы считаться игрой.</summary>
    private static readonly TimeSpan GenericEnterDelay = TimeSpan.FromSeconds(4);

    private readonly IPowerPlanSwitcher _power;
    private readonly PowerPlanJournal _journal;
    private readonly Func<DateTime> _clock;
    private readonly Func<string, bool>? _looksLikeGame;
    private readonly Func<string>? _currentFanMode;
    private readonly TimeSpan _exitGrace;
    private readonly object _sync = new();

    private string? _activeGame;
    private string? _activeProfileId;
    private LocText _activeProfileName;
    private LocText _warning;
    private GameProfileConfig _target = new();
    private DateTime _lastGameSeenUtc = DateTime.MinValue;
    private string? _candidate;
    private DateTime _candidateSinceUtc;
    private bool _closed;

    // Состояние «до игры» по каждому полю; Changed — значение сейчас держит профиль.
    private bool _compactChanged, _prevCompact;
    private bool _clickThroughChanged, _prevClickThrough;
    private bool _fanChanged;
    private string _prevFanMode = "auto";
    private bool _powerLimitChanged;
    private int? _prevPowerLimit;
    private int? _returningLimit;   // лимит уже возвращаем, но видеокарта его ещё не подтвердила
    private bool _recoverLimit;     // прошлый запуск оборвался посреди игры
    private bool _planChanged;
    private Guid _prevPlan, _appliedPlan;

    public string? ActiveGame { get { lock (_sync) return _activeGame; } }
    public LocText ActiveProfileName { get { lock (_sync) return _activeProfileName; } }
    /// <summary>Почему часть профиля не сработала (например, на этом компьютере нет выбранной схемы питания).</summary>
    public LocText Warning { get { lock (_sync) return _warning; } }
    /// <summary>Режим кулера сейчас задаёт профиль игры, а не сохранённые настройки.</summary>
    public bool OverridesFan { get { lock (_sync) return _fanChanged; } }

    /// <param name="looksLikeGame">Проверка для общих профилей («*» и быстрые настройки): похожа ли программа на игру. null — верить любой.</param>
    /// <param name="currentFanMode">Действующий режим кулера GPU. null — брать сохранённый в настройках.</param>
    public GameProfileService(IPowerPlanSwitcher? power = null, TimeSpan? exitGrace = null, Func<DateTime>? clock = null,
        Func<string, bool>? looksLikeGame = null, Func<string>? currentFanMode = null, PowerPlanJournal? journal = null)
    {
        _power = power ?? new WindowsPowerPlanSwitcher();
        _exitGrace = exitGrace ?? TimeSpan.FromSeconds(5);
        _clock = clock ?? (() => DateTime.UtcNow);
        _looksLikeGame = looksLikeGame;
        _currentFanMode = currentFanMode;
        _journal = journal ?? new PowerPlanJournal(null);
        _journal.RecoverAfterCrash(_power);
        _returningLimit = _journal.GpuPowerLimit;
        _recoverLimit = _returningLimit.HasValue;
    }

    /// <summary>
    /// Следит за возвратом лимита мощности. После аварийного завершения отдаёт команду вернуть его; обычный возврат
    /// считает законченным, только когда видеокарта сообщила прежнее значение: без помощника он откладывается.
    /// </summary>
    private ProfileAction? TrackReturningLimitLocked(SensorSnapshot snapshot)
    {
        if (_returningLimit is not int before || MonitorService.CurrentPowerLimitPercent(snapshot) is not int now) return null;
        bool recover = _recoverLimit;
        _recoverLimit = false;
        // После перезагрузки видеокарта сама возвращается к 100% — тогда восстанавливать нечего.
        if (Math.Abs(now - before) <= 1 || recover && now == 100)
        {
            ConfirmPowerLimitReturned();
            return null;
        }
        return recover ? new ProfileAction(false, "", LocText.Empty, null, null, null, before == 100 ? null : before, before == 100, null) : null;
    }

    /// <summary>Лимит мощности вернулся к значению до игры: помнить его больше не нужно.</summary>
    public void ConfirmPowerLimitReturned()
    {
        lock (_sync)
        {
            if (_powerLimitChanged) return;
            _returningLimit = null;
            _journal.GpuPowerLimit = null;
        }
    }

    /// <summary>Оценивает текущий снимок и возвращает действие, если нужно применить, сменить или откатить профиль.</summary>
    public ProfileAction? Evaluate(SensorSnapshot snapshot, AppSettings settings)
    {
        lock (_sync)
        {
            if (_closed) return null;
            if (TrackReturningLimitLocked(snapshot) is { } recovery) return recovery;
            if (!settings.GameProfilesEnabled) return RestoreLocked();

            DateTime now = _clock();
            string game = snapshot.FpsOk && FpsTracker.IsGameActivity(snapshot.FpsLabel) ? CleanName(snapshot.FpsLabel) : "";
            var profile = game.Length > 0 ? MatchProfile(game, settings) : null;
            if (profile != null && !AdmitLocked(game, profile, now)) profile = null;

            if (profile == null)
            {
                if (_activeProfileId == null) return null;
                // Профиль этой игры удалили или выключили — откатываем сразу; иначе это может быть Alt-Tab.
                bool sameGame = game.Length > 0 && string.Equals(game, _activeGame, StringComparison.OrdinalIgnoreCase);
                return sameGame || now - _lastGameSeenUtc >= _exitGrace ? RestoreLocked() : null;
            }

            _lastGameSeenUtc = now;
            _activeGame = game;
            string id = ProfileId(profile);
            bool switched = !string.Equals(id, _activeProfileId, StringComparison.OrdinalIgnoreCase);
            if (!switched && SameTargets(profile, _target)) return null;

            _activeProfileId = id;
            _activeProfileName = string.IsNullOrWhiteSpace(profile.Name) ? new LocText("{0}", profile.MatchProcess.Trim()) : DisplayName(profile);
            return TransitionLocked(profile, switched, snapshot, settings);
        }
    }

    /// <summary>Общий профиль включается, только если программа похожа на игру; действующий продолжает работать без проверки.</summary>
    private bool AdmitLocked(string game, GameProfileConfig profile, DateTime now)
    {
        if (!IsGeneric(profile) || _looksLikeGame == null) return true;
        if (_activeProfileId != null && string.Equals(game, _activeGame, StringComparison.OrdinalIgnoreCase)) return true;
        if (!_looksLikeGame(game)) { _candidate = null; return false; }
        if (!string.Equals(_candidate, game, StringComparison.OrdinalIgnoreCase))
        {
            _candidate = game;
            _candidateSinceUtc = now;
        }
        return now - _candidateSinceUtc >= GenericEnterDelay;
    }

    /// <summary>Возвращает исходные значения Compact / ClickThrough до входа в игру, если профиль их временно переопределил.</summary>
    public bool TryGetPreGameUiState(out bool? prevCompact, out bool? prevClickThrough)
    {
        lock (_sync)
        {
            prevCompact = _compactChanged ? _prevCompact : null;
            prevClickThrough = _clickThroughChanged ? _prevClickThrough : null;
            return _compactChanged || _clickThroughChanged;
        }
    }

    /// <summary>Пользователь сам изменил значение во время игры: уважаем его выбор и после выхода ничего не возвращаем.</summary>
    public void NotifyManualUiChange(bool? compact = null, bool? clickThrough = null, bool fan = false, bool powerLimit = false)
    {
        lock (_sync)
        {
            if (compact.HasValue) _compactChanged = false;
            if (clickThrough.HasValue) _clickThroughChanged = false;
            if (fan) _fanChanged = false;
            if (powerLimit)
            {
                _powerLimitChanged = _recoverLimit = false;
                ConfirmPowerLimitReturned();
            }
        }
    }

    /// <summary>Откат при выходе из программы. После вызова профили больше не включаются.</summary>
    public ProfileAction? ForceRestore(AppSettings settings)
    {
        lock (_sync)
        {
            _closed = true;
            return RestoreLocked();
        }
    }

    /// <summary>Имя процесса без пути-хвоста «.exe» и лишних пробелов.</summary>
    public static string CleanName(string? name)
    {
        string clean = (name ?? "").Trim().Trim('"').Trim();
        return clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? clean[..^4].Trim() : clean;
    }

    /// <summary>В одном профиле можно перечислить несколько программ через запятую или точку с запятой.</summary>
    private static IEnumerable<string> Names(GameProfileConfig p) =>
        (p.MatchProcess ?? "").Split(',', ';').Select(CleanName).Where(n => n.Length > 0);

    private static bool IsGeneric(GameProfileConfig p) => p.MatchProcess == QuickProfileId || Names(p).Contains("*");

    private static string ProfileId(GameProfileConfig p) => string.Join(',', Names(p));

    /// <summary>Название профиля: встроенное переводится, а данное пользователем показывается как есть.</summary>
    private static LocText DisplayName(GameProfileConfig p) =>
        p.MatchProcess == QuickProfileId ? new LocText(QuickProfileName) : new LocText("{0}", p.Name.Trim());

    public static GameProfileConfig? MatchProfile(string gameName, AppSettings settings)
    {
        string clean = CleanName(gameName);
        if (clean.Length == 0) return null;

        // Интерфейс не правит список на месте, а подменяет его новым, поэтому перебор здесь безопасен.
        var profiles = (settings.GameProfiles ?? new()).Where(p => p is { Enabled: true }).ToArray();

        // 1) Профиль под конкретную игру. 2) Свой профиль «*». 3) Быстрые настройки «для любой игры».
        return profiles.FirstOrDefault(p => Names(p).Any(n => n != "*" && string.Equals(n, clean, StringComparison.OrdinalIgnoreCase)))
            ?? profiles.FirstOrDefault(p => Names(p).Contains("*"))
            ?? QuickProfile(settings);
    }

    private static GameProfileConfig? QuickProfile(AppSettings s)
    {
        if (!s.AutoGameCompact && !s.AutoGameClickThrough && string.IsNullOrWhiteSpace(s.AutoGameFanMode) && string.IsNullOrWhiteSpace(s.AutoGamePowerPlan))
            return null;
        return new GameProfileConfig
        {
            Name = QuickProfileName,
            MatchProcess = QuickProfileId,
            SwitchToCompact = s.AutoGameCompact ? true : null,
            ClickThrough = s.AutoGameClickThrough ? true : null,
            FanMode = s.AutoGameFanMode,
            WindowsPowerPlan = s.AutoGamePowerPlan,
        };
    }

    private static string Key(string? value) => (value ?? "").Trim().ToLowerInvariant();

    private static bool SameTargets(GameProfileConfig a, GameProfileConfig b) =>
        a.SwitchToCompact == b.SwitchToCompact && a.ClickThrough == b.ClickThrough && Key(a.FanMode) == Key(b.FanMode)
        && a.GpuPowerLimitPercent == b.GpuPowerLimitPercent && Key(a.WindowsPowerPlan) == Key(b.WindowsPowerPlan);

    private ProfileAction? RestoreLocked()
    {
        _candidate = null;
        if (_activeProfileId == null) return null;
        var action = TransitionLocked(null, switched: true, null, null);
        _activeProfileId = null;
        _activeGame = null;
        _activeProfileName = LocText.Empty;
        _warning = LocText.Empty;
        return action;
    }

    /// <summary>
    /// Переход к профилю <paramref name="p"/> (null — выход из игры). <paramref name="switched"/>=false — тот же профиль отредактировали:
    /// применяются только изменённые поля, чтобы не отменить то, что пользователь уже переключил вручную.
    /// </summary>
    private ProfileAction TransitionLocked(GameProfileConfig? p, bool switched, SensorSnapshot? s, AppSettings? settings)
    {
        var old = _target;
        _target = p == null ? new GameProfileConfig() : new GameProfileConfig
        {
            SwitchToCompact = p.SwitchToCompact, ClickThrough = p.ClickThrough, FanMode = Key(p.FanMode),
            GpuPowerLimitPercent = p.GpuPowerLimitPercent, WindowsPowerPlan = Key(p.WindowsPowerPlan),
        };

        bool? compact = null;
        if (switched || _target.SwitchToCompact != old.SwitchToCompact)
        {
            if (_target.SwitchToCompact is bool wanted)
            {
                if (!_compactChanged) { _prevCompact = settings!.Compact; _compactChanged = true; }
                compact = wanted;
            }
            else if (_compactChanged) { compact = _prevCompact; _compactChanged = false; }
        }

        bool? clickThrough = null;
        if (switched || _target.ClickThrough != old.ClickThrough)
        {
            if (_target.ClickThrough is bool wanted)
            {
                if (!_clickThroughChanged) { _prevClickThrough = settings!.ClickThrough; _clickThroughChanged = true; }
                clickThrough = wanted;
            }
            else if (_clickThroughChanged) { clickThrough = _prevClickThrough; _clickThroughChanged = false; }
        }

        string? fanMode = null;
        if (switched || _target.FanMode != old.FanMode)
        {
            if (_target.FanMode.Length > 0)
            {
                if (!_fanChanged) { _prevFanMode = Key(_currentFanMode?.Invoke() ?? settings!.FanMode); _fanChanged = true; }
                fanMode = _target.FanMode;
            }
            else if (_fanChanged) { fanMode = _prevFanMode.Length > 0 ? _prevFanMode : "auto"; _fanChanged = false; }
        }

        int? powerLimit = null;
        bool stockLimit = false;
        if (switched || _target.GpuPowerLimitPercent != old.GpuPowerLimitPercent)
        {
            if (_target.GpuPowerLimitPercent is int wanted)
            {
                if (!_powerLimitChanged)
                {
                    // Прежний возврат мог ещё не дойти до видеокарты: тогда её текущий лимит — игровой, а не исходный.
                    _prevPowerLimit = _returningLimit ?? MonitorService.CurrentPowerLimitPercent(s!);
                    _returningLimit = null;
                    _powerLimitChanged = true;
                    _journal.GpuPowerLimit = _prevPowerLimit ?? 100;
                }
                powerLimit = wanted;
            }
            else if (_powerLimitChanged)
            {
                _powerLimitChanged = false;
                _returningLimit = _prevPowerLimit ?? 100;
                if (_prevPowerLimit is int before && before != 100) powerLimit = before;
                else stockLimit = true;
            }
        }

        string? plan = null;
        if (switched || _target.WindowsPowerPlan != old.WindowsPowerPlan) plan = SwitchPowerPlanLocked(_target.WindowsPowerPlan);

        return new ProfileAction(p != null, _activeGame ?? "", _activeProfileName, compact, clickThrough, fanMode, powerLimit, stockLimit, plan);
    }

    private string? SwitchPowerPlanLocked(string planKey)
    {
        _warning = LocText.Empty;
        if (WindowsPowerPlanSwitcher.ParsePlanKey(planKey) is not Guid wanted)
        {
            if (!_planChanged) return null;
            _planChanged = false;
            _journal.Forget();
            // Если схему за время игры сменил сам пользователь или другая программа, их выбор важнее.
            return _power.GetActiveScheme() == _appliedPlan && _power.SetActiveScheme(_prevPlan) ? "restored" : null;
        }

        Guid? current = _power.GetActiveScheme();
        if (current is not Guid active)
        {
            _warning = "Windows не сообщила текущую схему питания, поэтому профиль её не меняет.";
            return null;
        }
        Guid original = _planChanged ? _prevPlan : active;
        // Запись на диск — до переключения: сбой между ними не должен оставить игровую схему навсегда.
        bool Apply(Guid scheme)
        {
            _journal.Remember(original, scheme);
            return _power.SetActiveScheme(scheme);
        }
        Guid applied = wanted;
        bool ok = Apply(wanted);
        if (!ok && wanted == WindowsPowerPlanSwitcher.UltimatePerformance)
        {
            applied = WindowsPowerPlanSwitcher.HighPerformance;
            ok = Apply(applied);
        }
        if (!ok)
        {
            _warning = "Выбранной схемы питания нет на этом компьютере — она не изменена.";
            if (_planChanged) _journal.Remember(_prevPlan, _appliedPlan); else _journal.Forget();
            return null;
        }
        _prevPlan = original;
        _appliedPlan = applied;
        _planChanged = true;
        return planKey;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _closed = true;
            if (!_planChanged) return;
            try { SwitchPowerPlanLocked(""); } catch { }
        }
    }
}
