using System.Windows;
using System.Windows.Threading;
using System.IO;
using PulseEye.Controls;
using PulseEye.Services;

namespace PulseEye;

public partial class App : Application
{
    private static readonly string InstanceSuffix = Environment.GetEnvironmentVariable("PULSEEYE_INSTANCE_SUFFIX") ?? "";
    private static readonly string MutexName = @"Local\PulseEye.SingleInstance" + InstanceSuffix;
    private static readonly string OpenEventName = @"Local\PulseEye.ShowSettings" + InstanceSuffix;
    private static readonly string ExitEventName = @"Local\PulseEye.Exit" + InstanceSuffix;
    /// <summary>Просит запущенную копию штатно выйти; так её закрывает программа удаления.</summary>
    private const string ExitArgument = "--exit";

    private readonly SettingsService _store = new();
    private Mutex? _mutex;
    private EventWaitHandle? _openEvent;
    private EventWaitHandle? _exitEvent;
    private MonitorService? _monitor;
    private MainWindow? _main;
    private SettingsWindow? _settingsWindow;
    private ControlCenterWindow? _controlCenter;
    private TrayService? _tray;
    private HistoryJournal? _journal;
    private SessionAnalyzer? _sessions;
    private AlertService? _alerts;
    private GameProfileService? _profiles;
    private WebPanelServer? _webPanel;
    private TaskbarStripWindow? _taskbarStrip;
    private SnapshotRecorder? _recorder;
    private AppSettings _settings = new();
    private volatile bool _exiting;
    private int _uiUpdatePending;
    private DispatcherTimer? _saveTimer;
    // Последние значения, о которых профили игр уже знают: по разнице видно ручное переключение из любого окна.
    private bool _knownCompact;
    private bool _knownClickThrough;
    private (double? Left, double? Top)? _preGamePosition;
    private bool _helperAutoStarted;
    private WirelessBatteryService? _hidBatteries;
    private readonly HashSet<int> _firewallAttemptedPorts = new();
    private DispatcherTimer? _hidTimer;
    private IReadOnlyList<WirelessBatteryInfo> _hidSnapshot = Array.Empty<WirelessBatteryInfo>();
    private bool _hidPaused;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Any(a => string.Equals(a, HelperProtocol.HelperArgument, StringComparison.OrdinalIgnoreCase)))
        {
            // Повышенный помощник датчиков: без окна, без трея, только сбор телеметрии в канал.
            int code = SensorsHost.Run();
            Shutdown(code);
            return;
        }
        if (e.Args.Length > 0 && e.Args[0] is ScheduledTaskHelper.InstallArgument or ScheduledTaskHelper.RemoveArgument)
        {
            // Повышенный запуск на долю секунды: создать или удалить задачу Планировщика и сообщить результат кодом выхода.
            Shutdown(ScheduledTaskHelper.RunElevatedCommand(e.Args[0], e.Args.Length > 1 ? e.Args[1] : null));
            return;
        }
        if (e.Args.Any(a => string.Equals(a, ExitArgument, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                using var running = EventWaitHandle.OpenExisting(ExitEventName);
                running.Set();
            }
            catch { /* запущенной копии нет */ }
            Shutdown();
            return;
        }
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) LogAppError("UnhandledException", ex);
            // Без помощника кулером управляет сама программа, и вернуть его после сбоя больше некому.
            try { _monitor?.ReleaseFanOnCrash(); } catch { }
        };

        _mutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            // Уже запущен второй экземпляр — просим первый показать настройки.
            try
            {
                using var ev = EventWaitHandle.OpenExisting(OpenEventName);
                ev.Set();
            }
            catch { }
            Shutdown();
            return;
        }

        bool firstRun = !_store.HasAnySavedSettings;
        // Скачанный архив получает метку зоны Интернета. После первого подтверждения
        // снимаем её со своей папки, иначе Windows спрашивает снова при каждом запуске.
        ZoneUnblocker.TryClearOwnDirectory();
        _settings = _store.Load();
        // Если профиль пришёл из запасного каталога (например, после сбоя записи в Roaming),
        // закрепляем его в основном: иначе сохранения уйдут в запасной файл, а после
        // перезагрузки старый файл в основном каталоге мог бы снова «перебить» свежий.
        _store.TryUsePrimary(_settings);
        // Переезд с прежнего имени приложения (SysPulse): переносим историю сессий и файлы
        // восстановления питания/лимита ГП в действующий каталог PulseEye. Старые файлы остаются.
        _store.MigrateLegacyFiles();
        ApplyPotatoProfile();
        // Первый запуск — на языке Windows, если он есть среди переводов; иначе по-английски.
        if (firstRun) _settings.Language = Loc.FromSystem();
        bool installerAutoStart = e.Args.Any(a => string.Equals(a, EnableAutoStartFlag, StringComparison.OrdinalIgnoreCase));
        // С этим аргументом программу запускает сам Windows через автозапуск.
        bool launchedByWindows = e.Args.Any(a => string.Equals(a, AutoStartService.AutostartArgument, StringComparison.OrdinalIgnoreCase));
        if (installerAutoStart)
        {
            // Выбор соответствующего пункта в установщике. Дальше состояние живёт в settings.json
            // и в штатном переключателе автозапуска, поэтому выключить его можно как обычно.
            _settings.AutoStart = true;
            _store.Save(_settings);
        }
        // Не просто читаем реестр: если автозапуск был включён, но запись не сохранилась,
        // восстанавливаем её (реестр или ярлык в папке автозагрузки).
        // Если файла настроек ещё нет (первый запуск или файл удалили), «выключено» — лишь значение
        // по умолчанию, а не выбор пользователя: берём состояние из системы, иначе запуск из Windows
        // сам удалял бы запись автозапуска. То же, если Windows только что запустил нас с аргументом
        // автозапуска. Если файл не прочитался, автозапуск не трогаем.
        bool savedAutoStart = _settings.AutoStart;
        bool osAutoStart = AutoStartService.IsEnabled();
        bool fromSystem = installerAutoStart || launchedByWindows;
        bool wantAutoStart = StartupAutoStart(savedAutoStart, firstRun, !_store.LoadProblem.IsEmpty,
            osAutoStart, installerAutoStart, launchedByWindows);
        _settings.AutoStart = fromSystem || _store.LoadProblem.IsEmpty
            ? AutoStartService.Reconcile(wantAutoStart) : osAutoStart;
        // Язык и принятое из системы состояние автозапуска запоминаем уже на первом запуске,
        // а также если Windows запустил нас, а в файле почему-то стояло «выключено».
        if (_store.LoadProblem.IsEmpty && (firstRun || (fromSystem && _settings.AutoStart != savedAutoStart)))
            _store.Save(_settings);
        Loc.SetLanguage(_settings.Language);
        _knownCompact = _settings.Compact;
        _knownClickThrough = _settings.ClickThrough;

        _openEvent = new EventWaitHandle(false, EventResetMode.AutoReset, OpenEventName);
        _exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName);
        StartInstanceListener(_openEvent, _exitEvent);

        if (!StartMonitor())
        {
            MessageBox.Show(Loc.T("PulseEye не смог запустить сбор показателей. Подробности — в файле crash.log:") + "\n" + CrashLogPath,
                "PulseEye", MessageBoxButton.OK, MessageBoxImage.Error);
            _exiting = true;
            Shutdown(1);
            return;
        }
        StartServices();

        _main = new MainWindow(_monitor!, _settings, SaveSoon);
        _tray = new TrayService();

        _main.UserMoved += () => _preGamePosition = null;
        _main.HotkeysUnavailable += taken => _tray?.ShowBalloon(Loc.T("Сочетание клавиш занято"),
            Loc.Format("Другая программа уже использует {0}. Выберите другое сочетание: Центр управления → Быстрые.", taken), warning: true);
        _main.SettingsRequested += ShowSettings;
        _main.ControlCenterRequested += ShowControlCenter;
        _main.ToggleClickThroughRequested += ToggleClickThrough;
        _main.ToggleCompactRequested += ToggleCompact;
        _main.BatteryToggleRequested += ToggleHidBattery;
        _main.ZoomStepRequested += ZoomStep;
        _main.GripResizeCompleted += () =>
        {
            _tray?.UpdateState(_settings);
            _settingsWindow?.SyncTogglesFromSettings();
        };
        _main.HiddenStateChanged += () =>
        {
            _tray?.UpdateState(_settings);
            _settingsWindow?.SyncTogglesFromSettings();
        };
        _main.ContextMenuRequested += () => _tray?.ShowMenuAtCursor();
        _main.Closed += (_, _) =>
        {
            if (!_exiting) ExitApplication();
        };

        _tray.SettingsRequested += ShowSettings;
        _tray.ToggleClickThroughRequested += ToggleClickThrough;
        _tray.ToggleAutoStartRequested += ToggleAutoStart;
        _tray.ToggleHideToTongueRequested += ToggleHiddenToTongue;
        _tray.ToggleTaskbarStripRequested += ToggleTaskbarStrip;
        _tray.CreateShortcutRequested += CreateDesktopShortcutFromTray;
        _tray.ControlCenterRequested += ShowControlCenter;
        _tray.ExitRequested += ExitApplication;

        _tray.Install(_settings, firstRun);
        _main.Show();
        SyncTaskbarStrip();
        if (!_store.LoadProblem.IsEmpty) _tray.ShowBalloon(Loc.T("Настройки PulseEye"), _store.LoadProblem, warning: true);
        if (e.Args.Any(a => string.Equals(a, UpdateService.UpdateFailedArgument, StringComparison.OrdinalIgnoreCase)))
            _tray.ShowBalloon(Loc.T("Обновление не установлено"), Loc.T("Установщик завершился с ошибкой, работает прежняя версия. Скачайте обновление вручную со страницы выпуска."), warning: true);

        // Всё медленное и запрос UAC — после первой отрисовки виджета.
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            // Самопочинка: ярлык, который ведёт на старую копию, перенастраивается. Удалённый пользователем не возвращаем.
            _ = Task.Run(() => { try { ShortcutService.RepairDesktopShortcut(); } catch { } });
            // FPS и температуры ЦП/платы/SSD недоступны без прав администратора.
            // Если такие показатели включены, один раз за запуск сами предлагаем UAC,
            // чтобы пользователю не приходилось вручную искать кнопку в настройках.
            TryAutoStartHelper();
        }));
        if (e.Args.Any(a => string.Equals(a, "--control-center", StringComparison.OrdinalIgnoreCase)))
            Dispatcher.BeginInvoke(new Action(ShowControlCenter));
    }

    private const string EnableAutoStartFlag = "--enable-autostart";

    /// <summary>Сбор показателей — единственное, без чего программа не имеет смысла. Одна повторная попытка после сбоя.</summary>
    private bool StartMonitor()
    {
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            MonitorService? monitor = null;
            try
            {
                monitor = new MonitorService();
                monitor.PotatoMode = _settings.PotatoMode;
                monitor.SetInterval(_settings.PotatoMode ? 1000 : _settings.PollIntervalMs);
                monitor.TopProcessCount = _settings.TopProcessCount;
                monitor.Network.Configure(_settings.PingTargetHost, _settings.PingEnabled);
                monitor.Helper.StateChanged += OnHelperStateChanged;
                monitor.Updated += OnMonitorUpdated;
                monitor.Start();
                _monitor = monitor;
                return true;
            }
            catch (Exception ex)
            {
                LogAppError("OnStartup.Monitor #" + attempt, ex);
                try { monitor?.Dispose(); } catch { }
            }
        }
        return false;
    }

    /// <summary>Остальные службы независимы: сбой одной не должен отключать прочие.</summary>
    private void StartServices()
    {
        void Guard(string name, Action start)
        {
            try { start(); } catch (Exception ex) { LogAppError("OnStartup." + name, ex); }
        }
        Guard("History", EnsureHistory);
        Guard("Alerts", () =>
        {
            var alerts = new AlertService();
            alerts.AlertRaised += OnAlertRaised;
            _alerts = alerts;
        });
        Guard("GameProfiles", () => _profiles = new GameProfileService(looksLikeGame: GameWindowProbe.IsFullscreenForeground,
            currentFanMode: () => _monitor?.GpuFanMode ?? "auto", journal: new PowerPlanJournal(_store.DirectoryPath)));
        Guard("WebPanel", () =>
        {
            _webPanel = new WebPanelServer();
            SyncWebPanel();
        });
        Guard("Fan", () =>
        {
            if (_settings.FanApplyOnStart && _settings.FanMode != "auto")
                _ = _monitor!.SetGpuFanPolicyAsync(GpuFanPolicy.From(_settings), waitForHelper: true);
        });
        Guard("Batteries", () =>
        {
            _hidBatteries = new WirelessBatteryService();
            _hidBatteries.Updated += OnHidBatteriesUpdated;
            _hidTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            _hidTimer.Tick += async (_, _) => await RefreshHidBatteriesAsync();
            _hidTimer.Start();
            _ = RefreshHidBatteriesAsync();
        });
    }

    private void EnsureHistory()
    {
        if (_recorder != null) return;
        _journal ??= new HistoryJournal(TimeSpan.FromMinutes(Math.Clamp(_settings.HistoryMinutes, 1, 720)), TimeSpan.FromSeconds(1));
        _sessions ??= new SessionAnalyzer(20, TimeSpan.FromSeconds(15), _store.DirectoryPath, Math.Max(0.25, _settings.PollIntervalMs / 1000.0));
        _sessions.SetIgnoredApps(_settings.IgnoredSessionApps);
        _recorder = new SnapshotRecorder(_journal, _sessions);
    }

    private void SyncWebPanel()
    {
        if (_webPanel == null) return;
        if (!_settings.WebPanelEnabled)
        {
            if (_webPanel.IsRunning) _webPanel.Stop();
            return;
        }
        _webPanel.DefaultTheme = _settings.WebPanelTheme;
        if (!_webPanel.IsRunning || _webPanel.Port != _settings.WebPanelPort || _webPanel.LanAccess != _settings.WebPanelLanAccess
            || _webPanel.AccessToken != _settings.WebPanelToken)
        {
            if (_webPanel.Start(_settings.WebPanelPort, _settings.WebPanelLanAccess, _settings.WebPanelTheme, _settings.WebPanelToken)
                && _settings.WebPanelLanAccess)
                EnsureLanFirewallRuleOnce(_webPanel.Port);
        }
    }

    private void EnsureLanFirewallRuleOnce(int port)
    {
        lock (_firewallAttemptedPorts)
        {
            if (!_firewallAttemptedPorts.Add(port)) return;
        }
        _ = Task.Run(() =>
        {
            bool ok = LanFirewallService.EnsureRule(port);
            if (!ok)
                Dispatcher.BeginInvoke(new Action(() => _tray?.ShowBalloon(
                    Loc.T("Веб-панель недоступна с телефона"),
                    Loc.T("Windows Firewall блокирует входящее подключение. Разрешите PulseEye доступ к сети или запустите приложение от имени администратора и включите веб-панель ещё раз."),
                    warning: true)));
        });
    }

    private void StartInstanceListener(EventWaitHandle open, EventWaitHandle exit)
    {
        var thread = new Thread(() =>
        {
            try
            {
                while (WaitHandle.WaitAny(new WaitHandle[] { open, exit }) == 0)
                    Dispatcher.BeginInvoke(new Action(ShowSettings));
                Dispatcher.BeginInvoke(new Action(ExitApplication));
            }
            catch (ObjectDisposedException) { }
            catch { }
        })
        { IsBackground = true, Name = "PulseEye.OpenListener" };
        thread.Start();
    }

    private async Task RefreshHidBatteriesAsync()
    {
        try
        {
            if (_hidBatteries == null) return;
            // Заряд никто не показывает и не проверяет: устройства не опрашиваем и старые значения не держим.
            _hidPaused = !HidBatteriesNeeded();
            if (_hidPaused) _hidBatteries.Clear();
            else await _hidBatteries.RefreshAsync();
        }
        catch { /* беспроводная мышь спит или отсутствует — это не ошибка приложения */ }
    }

    private bool HidBatteriesNeeded() =>
        _settings.ShowHidBattery || _settings.AlertsEnabled || _webPanel?.IsRunning == true || _controlCenter != null;

    private void ResumeHidBatteries()
    {
        if (_hidPaused && HidBatteriesNeeded()) _ = RefreshHidBatteriesAsync();
    }

    private void OnHidBatteriesUpdated(IReadOnlyList<WirelessBatteryInfo> devices)
    {
        try
        {
            _hidSnapshot = devices;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_monitor?.Latest is { } latest) latest.WirelessBatteries = devices;
                _main?.NotifyWirelessBatteries();
                _controlCenter?.OnSnapshot(_monitor?.Latest ?? new SensorSnapshot { WirelessBatteries = devices });
            }));
        }
        catch { }
    }

    private void OnMonitorUpdated(SensorSnapshot s)
    {
        if (_exiting) return;
        s.WirelessBatteries = _hidSnapshot;
        // Каждая служба — сама по себе: ошибка в одной не должна останавливать остальные.
        try { _recorder?.Record(s); } catch (Exception ex) { LogAppErrorOnce("History", ex); }
        try { _alerts?.Evaluate(s, _settings); } catch (Exception ex) { LogAppErrorOnce("Alerts", ex); }
        try
        {
            var action = _profiles?.Evaluate(s, _settings);
            if (action != null) Dispatcher.BeginInvoke(new Action(() => ApplyGameProfileAction(action)));
        }
        catch (Exception ex) { LogAppErrorOnce("GameProfiles", ex); }
        try { _webPanel?.PublishSnapshot(s); } catch (Exception ex) { LogAppErrorOnce("WebPanel", ex); }

        // Если интерфейс занят, снимки не копятся в очереди: показываем только последний.
        if (Interlocked.Exchange(ref _uiUpdatePending, 1) != 0) return;
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                Interlocked.Exchange(ref _uiUpdatePending, 0);
                if (_exiting || _monitor?.Latest is not { } latest) return;
                _tray?.UpdateMetric(latest, _settings);
                _controlCenter?.OnSnapshot(latest);
                _taskbarStrip?.UpdateSnapshot(latest);
            }));
        }
        catch { Interlocked.Exchange(ref _uiUpdatePending, 0); }
    }

    private void OnAlertRaised(AlertEvent ev)
    {
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _tray?.ShowBalloon(ev.Title, ev.Message, warning: ev.Severity != AlertSeverity.Info);
            }));
        }
        catch { }
    }

    private void ApplyGameProfileAction(ProfileAction act)
    {
        if (_exiting) return;
        bool uiChanged = false;
        if (act.SetCompact is bool compact && _settings.Compact != compact)
        {
            // Полоска и полный виджет стоят в разных местах: до выхода из игры в файл пишется прежняя позиция.
            _preGamePosition = act.IsEnteringGame ? _preGamePosition ?? (_settings.WindowLeft, _settings.WindowTop) : _preGamePosition;
            _knownCompact = _settings.Compact = compact;
            uiChanged = true;
        }
        if (act.SetClickThrough is bool clickThrough && _settings.ClickThrough != clickThrough)
        {
            _knownClickThrough = _settings.ClickThrough = clickThrough;
            uiChanged = true;
        }
        if (!string.IsNullOrWhiteSpace(act.SetFanMode))
            _ = _monitor?.SetGpuFanPolicyAsync(GpuFanPolicy.From(_settings, act.SetFanMode), waitForHelper: true);
        if (act.SetGpuPowerLimitPercent.HasValue || act.RestoreStockPowerLimit)
            _ = _monitor?.SetGpuPowerLimitPercentAsync(act.SetGpuPowerLimitPercent, waitForHelper: true);
        if (!uiChanged) return;
        // Прежнее место возвращается и при переходе из одной игры сразу в другую, если её профилю полоска не нужна.
        bool compactHeld = _profiles != null && _profiles.TryGetPreGameUiState(out bool? held, out _) && held.HasValue;
        if ((!act.IsEnteringGame || act.SetCompact.HasValue && !compactHeld) && _preGamePosition is { } before)
        {
            _settings.WindowLeft = before.Left;
            _settings.WindowTop = before.Top;
            _preGamePosition = null;
            _main?.RefreshFromSettings(restorePosition: true);
        }
        else _main?.RefreshFromSettings();
        _tray?.UpdateState(_settings);
        _settingsWindow?.SyncTogglesFromSettings();
        SaveSoon();
    }

    private void ToggleTaskbarStrip()
    {
        _settings.TaskbarStripEnabled = !_settings.TaskbarStripEnabled;
        ApplySettings();
    }

    private void SyncTaskbarStrip()
    {
        if (_settings.TaskbarStripEnabled)
        {
            if (_taskbarStrip == null)
            {
                _taskbarStrip = new TaskbarStripWindow(_settings);
                _taskbarStrip.Clicked += ShowControlCenter;
            }
            if (!_taskbarStrip.IsVisible) _taskbarStrip.Show();
            _taskbarStrip.ApplySettings();
            if (_monitor?.Latest != null) _taskbarStrip.UpdateSnapshot(_monitor.Latest);
        }
        else if (_taskbarStrip != null)
        {
            try { _taskbarStrip.Close(); } catch { }
            _taskbarStrip = null;
        }
    }

    private void ShowControlCenter() => ShowControlCenter(0);

    private void ShowControlCenter(int tab)
    {
        if (_exiting || _monitor == null) return;
        if (_controlCenter == null)
        {
            EnsureHistory();
            _controlCenter = new ControlCenterWindow(_monitor, _journal!, _sessions!, _settings, ApplySettings, ShowSettings, () => _ = ToggleHelperAsync(), InstallUpdate, _alerts, _webPanel, _profiles);
            _settingsWindow = _controlCenter.SettingsView;
            UpdateHelperUi();
            _controlCenter.Closed += (_, _) =>
            {
                if (ReferenceEquals(_settingsWindow, _controlCenter?.SettingsView)) _settingsWindow = null;
                _controlCenter = null;
            };
            _controlCenter.Show();
            _controlCenter.ShowTab(tab);
            ResumeHidBatteries();
        }
        else
        {
            if (_controlCenter.WindowState == WindowState.Minimized) _controlCenter.WindowState = WindowState.Normal;
            _controlCenter.Activate();
            _controlCenter.Focus();
            _controlCenter.ShowTab(tab);
        }
    }

    private void ShowSettings()
    {
        if (_exiting) return;
        ShowControlCenter(ControlCenterWindow.SettingsTabIndex);
    }

    private void ApplySettings()
    {
        ApplyPotatoProfile();
        _settings.Normalize();
        _sessions?.SetIgnoredApps(_settings.IgnoredSessionApps);
        Loc.SetLanguage(_settings.Language);
        NoticeManualUiChange();
        SaveSoon();
        _tray?.UpdateState(_settings);
        _main?.RefreshFromSettings();
        if (_monitor != null)
        {
            _monitor.PotatoMode = _settings.PotatoMode;
            _monitor.SetInterval(_settings.PotatoMode ? 1000 : _settings.PollIntervalMs);
            _monitor.TopProcessCount = _settings.TopProcessCount;
            _monitor.Network.Configure(_settings.PingTargetHost, _settings.PingEnabled);
        }
        _journal?.Resize(TimeSpan.FromMinutes(Math.Clamp(_settings.HistoryMinutes, 1, 720)));
        SyncWebPanel();
        ResumeHidBatteries();
        SyncTaskbarStrip();
        _tray?.UpdateMetric(_monitor?.Latest ?? new SensorSnapshot(), _settings);
        UpdateHelperUi();
        TryAutoStartHelper();
    }

    private void ApplyPotatoProfile()
    {
        if (_settings.PotatoMode)
        {
            if (_settings.PotatoSavedDisabledMetrics == null)
            {
                _settings.PotatoSavedDisabledMetrics = _settings.DisabledMetrics.ToList();
                _settings.PotatoSavedMetricOrder = _settings.MetricOrder.ToList();
            }
            // В облегчённом режиме оставляем только живой FPS, загрузки и температуры ЦП/ГП.
            var light = new[] { MetricKind.Fps, MetricKind.CpuLoad, MetricKind.CpuTemp, MetricKind.GpuLoad, MetricKind.GpuTemp };
            _settings.DisabledMetrics = Enum.GetNames<MetricKind>().Where(n => !light.Any(k => k.ToString() == n)).ToList();
            // Сохраняем выбранный пользователем порядок этих пяти метрик, остальные временно убираем.
            _settings.MetricOrder = _settings.MetricOrder.Concat(Enum.GetNames<MetricKind>()).Distinct()
                .Where(n => light.Any(k => k.ToString() == n)).ToList();
        }
        else if (_settings.PotatoSavedDisabledMetrics != null)
        {
            _settings.DisabledMetrics = _settings.PotatoSavedDisabledMetrics;
            if (_settings.PotatoSavedMetricOrder != null) _settings.MetricOrder = _settings.PotatoSavedMetricOrder;
            _settings.PotatoSavedDisabledMetrics = null;
            _settings.PotatoSavedMetricOrder = null;
        }
    }

    /// <summary>Пользователь переключил полоску или клик-сквозь сам (трей, клавиши, любое окно) — профиль игры это больше не откатывает.</summary>
    private void NoticeManualUiChange()
    {
        if (_settings.Compact != _knownCompact)
        {
            _knownCompact = _settings.Compact;
            _preGamePosition = null;
            _profiles?.NotifyManualUiChange(compact: _knownCompact);
        }
        if (_settings.ClickThrough != _knownClickThrough)
        {
            _knownClickThrough = _settings.ClickThrough;
            _profiles?.NotifyManualUiChange(clickThrough: _knownClickThrough);
        }
    }

    private void ToggleClickThrough()
    {
        _settings.ClickThrough = !_settings.ClickThrough;
        ApplySettings();
        _settingsWindow?.SyncTogglesFromSettings();
    }

    private void ToggleCompact()
    {
        _settings.Compact = !_settings.Compact;
        ApplySettings();
        _settingsWindow?.SyncTogglesFromSettings();
    }

    /// <summary>Кнопка батареи в компактной полоске: включает и выключает показ заряда HID-устройств.</summary>
    private void ToggleHidBattery()
    {
        _settings.ShowHidBattery = !_settings.ShowHidBattery;
        if (_settings.Compact)
        {
            // Без батареи полоска может быть уже; при включении возвращаем минимальную ширину,
            // при которой заряд гарантированно помещается и не пропадает при сжатии.
            double cw = _settings.CompactWidth ?? 400;
            if (_settings.ShowHidBattery) _settings.CompactWidth = Math.Max(cw, 400);
            else if (cw <= 400) _settings.CompactWidth = 320;
        }
        ApplySettings();
        _settingsWindow?.SyncTogglesFromSettings();
    }

    /// <summary>Шаг масштаба 5% (Ctrl + колесо или уголок окна).</summary>
    private void ZoomStep(int steps)
    {
        AdjustScale(steps * 5);
    }

    private void AdjustScale(double deltaPercent)
    {
        double next = Math.Round((_settings.Scale * 100.0 + deltaPercent) / 5.0) * 5.0 / 100.0;
        next = Math.Clamp(next, 0.60, 2.00);
        if (Math.Abs(next - _settings.Scale) < 1e-9) return;
        _settings.Scale = next;
        ApplySettings();
        _settingsWindow?.SyncTogglesFromSettings();
    }

    private void ToggleAutoStart()
    {
        bool wanted = !_settings.AutoStart;
        bool applied = AutoStartService.SetEnabled(wanted, out LocText error);
        _settings.AutoStart = AutoStartService.IsEnabled();
        if (!applied)
            _tray?.ShowBalloon(Loc.T("Автозапуск не изменён"), error, warning: true);
        ApplySettings();
        _settingsWindow?.SyncTogglesFromSettings();
    }

    private void ToggleHiddenToTongue()
    {
        _main?.ToggleHiddenFromTray();
        _tray?.UpdateState(_settings);
        _settingsWindow?.SyncTogglesFromSettings();
    }

    private void CreateDesktopShortcutFromTray()
    {
        if (ShortcutService.TryCreateDesktopShortcut(out _, out string? error))
            _tray?.ShowBalloon(Loc.T("Ярлык создан"), Loc.T("Ярлык PulseEye создан на рабочем столе."));
        else
            _tray?.ShowBalloon(Loc.T("Не удалось создать ярлык"), error ?? "", warning: true);
    }

    private Task ToggleHelperAsync()
    {
        if (_monitor == null) return Task.CompletedTask;
        _helperAutoStarted = true;
        return ToggleHelperCoreAsync(_monitor.Helper);
    }

    private static bool NeedsHelper(AppSettings s) =>
        s.IsEnabled(MetricKind.Fps) || s.IsEnabled(MetricKind.CpuTemp) ||
        s.IsEnabled(MetricKind.SsdTemp) || s.IsEnabled(MetricKind.MoboTemp);

    private void TryAutoStartHelper()
    {
        if (_helperAutoStarted || _exiting || _monitor == null) return;
        if (!NeedsHelper(_settings)) return;
        _helperAutoStarted = true;
        var helper = _monitor.Helper;
        if (helper.IsActive || helper.IsConnected) return;
        _ = StartHelperQuietlyAsync(helper);
    }

    private async Task StartHelperQuietlyAsync(HelperClient helper)
    {
        try
        {
            await helper.StartAsync();
        }
        catch { }
        UpdateHelperUi();
    }

    private async Task ToggleHelperCoreAsync(HelperClient helper)
    {
        try
        {
            await helper.ToggleAsync();
        }
        catch { }
        UpdateHelperUi();
    }

    private void OnHelperStateChanged()
    {
        if (_exiting) return;
        try { Dispatcher.BeginInvoke(new Action(UpdateHelperUi)); } catch { }
    }

    private void UpdateHelperUi()
    {
        if (_settingsWindow == null || _monitor == null) return;
        var helper = _monitor.Helper;
        _settingsWindow.SetHelperState(helper.StatusText, active: helper.IsConnected, busy: helper.IsBusy);
    }

    /// <summary>Выключение или выход из Windows: успеть сохранить настройки, вернуть схему питания и кулеры.</summary>
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        ExitApplication();
    }

    private void ExitApplication()
    {
        if (_exiting) return;
        _exiting = true;
        // Сначала останавливаем замеры: иначе запоздалый снимок снова включил бы профиль игры после отката.
        try { _monitor?.StopPolling(); } catch { }
        try { _sessions?.EndSession(); } catch { }
        try
        {
            if (_profiles?.ForceRestore(_settings) is { } restore)
            {
                if (restore.SetCompact is bool compact) _settings.Compact = compact;
                if (restore.SetClickThrough is bool clickThrough) _settings.ClickThrough = clickThrough;
                if (_preGamePosition is { } before) (_settings.WindowLeft, _settings.WindowTop) = before;
                // Кулер вернёт прошивке сам монитор при закрытии, а лимит мощности пережил бы выход — возвращаем явно.
                if (restore.SetGpuPowerLimitPercent.HasValue || restore.RestoreStockPowerLimit)
                {
                    var profiles = _profiles;
                    _ = _monitor?.SetGpuPowerLimitPercentAsync(restore.SetGpuPowerLimitPercent)
                        .ContinueWith(t => { if (t.Result.Ok) profiles.ConfirmPowerLimitReturned(); }, TaskContinuationOptions.ExecuteSynchronously);
                }
            }
        }
        catch { }
        try { _profiles?.Dispose(); } catch { }
        try { _saveTimer?.Stop(); } catch { }
        try { _store.Save(_settings); } catch { }
        try { _webPanel?.Dispose(); } catch { }
        try { _taskbarStrip?.Close(); } catch { }
        try { _settingsWindow?.Close(); } catch { }
        try { _controlCenter?.Close(); } catch { }
        try { _main?.Close(); } catch { }
        try { _tray?.Dispose(); } catch { }
        try { _hidTimer?.Stop(); } catch { }
        try { _hidBatteries?.Dispose(); } catch { }
        try { _monitor?.Dispose(); } catch { }
        try { _openEvent?.Dispose(); } catch { }
        try { _exitEvent?.Dispose(); } catch { }
        try { _mutex?.ReleaseMutex(); } catch { }
        try { _mutex?.Dispose(); } catch { }
        Shutdown();
    }

    /// <summary>Записать настройки чуть позже: перетаскивание ползунка — это десятки изменений подряд, а файл нужен один.</summary>
    private void SaveSoon()
    {
        if (_exiting) return;
        if (_saveTimer == null)
        {
            _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); SaveSettingsPreservingPreGameState(); };
        }
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    /// <summary>Временные значения профиля игры в файл не попадают: после сбоя виджет откроется таким, каким был до игры.</summary>
    private void SaveSettingsPreservingPreGameState()
    {
        bool? prevCompact = null, prevClick = null;
        _profiles?.TryGetPreGameUiState(out prevCompact, out prevClick);
        var (compact, click, left, top) = (_settings.Compact, _settings.ClickThrough, _settings.WindowLeft, _settings.WindowTop);
        try
        {
            if (prevClick is bool click0) _settings.ClickThrough = click0;
            if (prevCompact is bool compact0)
            {
                _settings.Compact = compact0;
                if (_preGamePosition is { } before) (_settings.WindowLeft, _settings.WindowTop) = before;
            }
            _store.Save(_settings);
        }
        finally
        {
            (_settings.Compact, _settings.ClickThrough, _settings.WindowLeft, _settings.WindowTop) = (compact, click, left, top);
        }
    }

    /// <summary>true — установщик запущен и программа закрывается; false — показано сообщение об ошибке, можно попробовать снова.</summary>
    private bool InstallUpdate(string installerPath)
    {
        try
        {
            UpdateService.ScheduleInstaller(installerPath);
            Dispatcher.BeginInvoke(new Action(ExitApplication));
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(Loc.T("Не удалось запустить установщик обновления:") + "\n" + ex.Message, "PulseEye", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogAppError("DispatcherUnhandledException", e.Exception);
        // Не даём единичному сбою в обработчике UI молча завершить виджет, но всегда фиксируем стек в crash.log.
        e.Handled = true;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> LoggedOnce = new();

    /// <summary>Повторяющаяся раз в секунду ошибка пишется один раз за запуск, чтобы не забить журнал.</summary>
    private static void LogAppErrorOnce(string context, Exception ex)
    {
        if (LoggedOnce.TryAdd(context + "|" + ex.GetType().FullName, 0)) LogAppError(context, ex);
    }

    /// <summary>
    /// Нужно ли включить автозапуск при старте. install — установщик просит включить;
    /// loadProblem — файл настроек не прочитан, состояние системы не меняем;
    /// launchedByWindows — программа запущена Windows с аргументом автозапуска, значит он включён;
    /// firstRun — файла ещё нет, и «false» по умолчанию не выбор пользователя, берём состояние ОС.
    /// </summary>
    internal static bool StartupAutoStart(bool saved, bool firstRun, bool loadProblem, bool osEnabled, bool install, bool launchedByWindows = false)
    {
        if (install) return true;
        if (loadProblem) return osEnabled;
        if (launchedByWindows) return true;
        return firstRun ? osEnabled : saved;
    }

    private static string CrashLogPath
    {
        get
        {
            string? custom = Environment.GetEnvironmentVariable("PULSEEYE_DATA_DIR");
            string dir = string.IsNullOrWhiteSpace(custom)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PulseEye")
                : Path.GetFullPath(custom);
            return Path.Combine(dir, "crash.log");
        }
    }

    private static void LogAppError(string context, Exception ex)
    {
        try
        {
            string logPath = CrashLogPath;
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            if (File.Exists(logPath) && new FileInfo(logPath).Length > 256 * 1024)
                File.Move(logPath, logPath + ".1", overwrite: true);
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {context}: {ex}\r\n");
        }
        catch { }
    }
}
