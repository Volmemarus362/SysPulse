using System.Windows;
using System.Windows.Threading;
using System.IO;
using SysPulse.Services;

namespace SysPulse;

public partial class App : Application
{
    private static readonly string InstanceSuffix = Environment.GetEnvironmentVariable("SYSPULSE_INSTANCE_SUFFIX") ?? "";
    private static readonly string MutexName = @"Local\SysPulse.SingleInstance" + InstanceSuffix;
    private static readonly string OpenEventName = @"Local\SysPulse.ShowSettings" + InstanceSuffix;

    private readonly SettingsService _store = new();
    private Mutex? _mutex;
    private EventWaitHandle? _openEvent;
    private MonitorService? _monitor;
    private MainWindow? _main;
    private SettingsWindow? _settingsWindow;
    private ControlCenterWindow? _controlCenter;
    private TrayService? _tray;
    private HistoryJournal? _journal;
    private SessionAnalyzer? _sessions;
    private DateTime _lastJournalAt = DateTime.MinValue;
    private AppSettings _settings = new();
    private bool _exiting;
    private bool _helperAutoStarted;
    private WirelessBatteryService? _hidBatteries;
    private DispatcherTimer? _hidTimer;
    private IReadOnlyList<WirelessBatteryInfo> _hidSnapshot = Array.Empty<WirelessBatteryInfo>();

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
        DispatcherUnhandledException += OnDispatcherUnhandledException;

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
        if (e.Args.Any(a => string.Equals(a, EnableAutoStartFlag, StringComparison.OrdinalIgnoreCase)))
        {
            // Выбор соответствующего пункта в установщике. Дальше состояние живёт в settings.json
            // и в штатном переключателе автозапуска, поэтому выключить его можно как обычно.
            _settings.AutoStart = true;
            _store.Save(_settings);
        }
        // Не просто читаем реестр: если автозапуск был включён, но запись не сохранилась,
        // восстанавливаем её (реестр или ярлык в папке автозагрузки).
        _settings.AutoStart = AutoStartService.Reconcile(_settings.AutoStart);
        Loc.SetLanguage(_settings.Language);

        _openEvent = new EventWaitHandle(false, EventResetMode.AutoReset, OpenEventName);
        StartOpenListener();

        try
        {
            _monitor = new MonitorService();
            _monitor.SetInterval(_settings.PollIntervalMs);
            _monitor.TopProcessCount = _settings.TopProcessCount;
            _monitor.Helper.StateChanged += OnHelperStateChanged;
            _journal = new HistoryJournal(TimeSpan.FromMinutes(Math.Clamp(_settings.HistoryMinutes, 1, 720)), TimeSpan.FromSeconds(1));
            _sessions = new SessionAnalyzer(20, TimeSpan.FromSeconds(3), _store.DirectoryPath, Math.Max(0.25, _settings.PollIntervalMs / 1000.0));
            _monitor.Updated += OnMonitorUpdated;
            _monitor.Start();
            if (_settings.FanApplyOnStart && _settings.FanMode != "auto")
                _monitor.SetGpuFanPolicy(_settings.FanMode, _settings.FanManualPercent, _settings.FanMaxTempC, _settings.FanHysteresisC);
            _hidBatteries = new WirelessBatteryService();
            _hidBatteries.Updated += OnHidBatteriesUpdated;
            _hidTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            _hidTimer.Tick += async (_, _) => await RefreshHidBatteriesAsync();
            _hidTimer.Start();
            _ = RefreshHidBatteriesAsync();
        }
        catch
        {
            _monitor = new MonitorService();
        }

        _main = new MainWindow(_monitor, _settings, _store);
        _tray = new TrayService();
        // Самопочинка: пропавший или ведущий на старую копию ярлык пересоздаётся при запуске.
        try { ShortcutService.EnsureDesktopShortcut(out _, out _); } catch { }

        _main.SettingsRequested += ShowSettings;
        _main.ToggleClickThroughRequested += ToggleClickThrough;
        _main.ToggleCompactRequested += ToggleCompact;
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
        _tray.CreateShortcutRequested += CreateDesktopShortcutFromTray;
        _tray.ControlCenterRequested += ShowControlCenter;
        _tray.ExitRequested += ExitApplication;

        _tray.Install(_settings, firstRun);
        _main.Show();

        // FPS и температуры ЦП/платы/SSD недоступны без прав администратора.
        // Если такие показатели включены, один раз за запуск сами предлагаем UAC,
        // чтобы пользователю не приходилось вручную искать кнопку в настройках.
        TryAutoStartHelper();
        if (e.Args.Any(a => string.Equals(a, "--control-center", StringComparison.OrdinalIgnoreCase)))
            Dispatcher.BeginInvoke(new Action(ShowControlCenter));
    }

    private const string EnableAutoStartFlag = "--enable-autostart";

    private void StartOpenListener()
    {
        var thread = new Thread(() =>
        {
            try
            {
                while (_openEvent != null && _openEvent.WaitOne())
                {
                    Dispatcher.BeginInvoke(new Action(ShowSettings));
                }
            }
            catch (ObjectDisposedException) { }
            catch { }
        })
        { IsBackground = true, Name = "SysPulse.OpenListener" };
        thread.Start();
    }

    private async Task RefreshHidBatteriesAsync()
    {
        try { if (_hidBatteries != null) await _hidBatteries.RefreshAsync(); }
        catch { /* беспроводная мышь спит или отсутствует — это не ошибка приложения */ }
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
        s.WirelessBatteries = _hidSnapshot;
        try
        {
            if (_journal != null && (s.Time - _lastJournalAt).TotalMilliseconds >= 950)
            {
                _lastJournalAt = s.Time;
                _journal.Add(s);
            }
            if (_sessions != null)
            {
                _sessions.AddSnapshot(s);
                if (s.FpsOk && Services.FpsTracker.IsGameActivity(s.FpsLabel)) _sessions.AddFpsSnapshot(s.Time, s.Fps, s.FpsLabel);
                if (s.GpuOk && (s.GpuThrottleThermal || s.GpuThrottlePower || s.GpuThrottleReliability))
                    _sessions.RecordThrottle(s.Time, s.GpuThrottleText);
            }
        }
        catch { }
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _tray?.UpdateMetric(s, _settings);
                _controlCenter?.OnSnapshot(s);
            }));
        }
        catch { }
    }

    private void ShowControlCenter() => ShowControlCenter(0);

    private void ShowControlCenter(int tab)
    {
        if (_exiting || _monitor == null) return;
        if (_controlCenter == null || _journal == null || _sessions == null)
        {
            _journal ??= new HistoryJournal(TimeSpan.FromMinutes(Math.Clamp(_settings.HistoryMinutes, 1, 720)), TimeSpan.FromSeconds(1));
            _sessions ??= new SessionAnalyzer(20, TimeSpan.FromSeconds(3), _store.DirectoryPath, Math.Max(0.25, _settings.PollIntervalMs / 1000.0));
            _controlCenter = new ControlCenterWindow(_monitor, _journal, _sessions, _settings, ApplySettings, ShowSettings, () => _ = ToggleHelperAsync(), InstallUpdate);
            _settingsWindow = _controlCenter.SettingsView;
            _controlCenter.Closed += (_, _) =>
            {
                if (ReferenceEquals(_settingsWindow, _controlCenter?.SettingsView)) _settingsWindow = null;
                _controlCenter = null;
            };
            _controlCenter.Show();
            _controlCenter.ShowTab(tab);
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
        ShowControlCenter(7);
    }

    private void ApplySettings()
    {
        _settings.Normalize();
        Loc.SetLanguage(_settings.Language);
        _store.Save(_settings);
        _tray?.UpdateState(_settings);
        _main?.RefreshFromSettings();
        _monitor?.SetInterval(_settings.PollIntervalMs);
        if (_monitor != null) _monitor.TopProcessCount = _settings.TopProcessCount;
        _journal?.Resize(TimeSpan.FromMinutes(Math.Clamp(_settings.HistoryMinutes, 1, 720)));
        if (_settings.FanApplyOnStart && _settings.FanMode != "auto" && _monitor != null)
            _monitor.SetGpuFanPolicy(_settings.FanMode, _settings.FanManualPercent, _settings.FanMaxTempC, _settings.FanHysteresisC);
        _tray?.UpdateMetric(_monitor?.Latest ?? new SensorSnapshot(), _settings);
        _settingsWindow?.ApplyLanguage();
        UpdateHelperUi();
        TryAutoStartHelper();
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
        bool applied = AutoStartService.SetEnabled(wanted, out string? error);
        _settings.AutoStart = AutoStartService.IsEnabled();
        if (!applied && !string.IsNullOrEmpty(error))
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
            _tray?.ShowBalloon(Loc.T("Ярлык создан"), Loc.T("Ярлык SysPulse создан на рабочем столе."));
        else
            _tray?.ShowBalloon(Loc.T("Не удалось создать ярлык"), error ?? "unknown error", warning: true);
    }

    private Task ToggleHelperAsync()
    {
        if (_monitor == null) return Task.CompletedTask;
        _helperAutoStarted = true;
        var helper = _monitor.Helper;
        _settingsWindow?.SetHelperBusy(Loc.T(helper.IsActive ? "Останавливаю…" : "Запуск…"));
        return ToggleHelperCoreAsync(helper);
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
        if (helper.IsBusy)
        {
            _settingsWindow.SetHelperStatus(Loc.T(helper.StatusText), false);
            _settingsWindow.SetHelperBusy(Loc.T("Запуск…"));
        }
        else
        {
            bool active = helper.IsConnected;
            _settingsWindow.SetHelperStatus(Loc.T(helper.StatusText), active);
            _settingsWindow.SetHelperBusy(Loc.T(active ? "Остановить помощника" : "Запустить с правами администратора"));
        }
    }

    private void ExitApplication()
    {
        if (_exiting) return;
        _exiting = true;
        try { _sessions?.EndSession(); } catch { }
        // Финальное сохранение на случай, если последнее изменение не успело записаться.
        try { _settingsWindow?.SyncTogglesFromSettings(); } catch { }
        try { _store.Save(_settings); } catch { }
        try { _settingsWindow?.Close(); } catch { }
        try { _controlCenter?.Close(); } catch { }
        try { _main?.Close(); } catch { }
        try { _tray?.Dispose(); } catch { }
        try { _hidTimer?.Stop(); } catch { }
        try { _hidBatteries?.Dispose(); } catch { }
        try { _monitor?.Dispose(); } catch { }
        try { _openEvent?.Dispose(); } catch { }
        try { _mutex?.ReleaseMutex(); } catch { }
        try { _mutex?.Dispose(); } catch { }
        Shutdown();
    }

    private void InstallUpdate(string installerPath)
    {
        try
        {
            UpdateService.ScheduleInstaller(installerPath);
            ExitApplication();
        }
        catch (Exception ex)
        {
            MessageBox.Show("Не удалось запустить установщик обновления:\n" + ex.Message, "SysPulse", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Не даём единичному сбою в обработчике UI молча завершить виджет.
        e.Handled = true;
    }
}
