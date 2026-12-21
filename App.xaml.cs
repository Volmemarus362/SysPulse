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
    private TrayService? _tray;
    private AppSettings _settings = new();
    private bool _exiting;
    private bool _helperAutoStarted;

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
            _monitor.Helper.StateChanged += OnHelperStateChanged;
            _monitor.Start();
        }
        catch
        {
            _monitor = new MonitorService();
        }

        _main = new MainWindow(_monitor, _settings, _store);
        _tray = new TrayService();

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
        _tray.ExitRequested += ExitApplication;

        _tray.Install(_settings, firstRun);
        _main.Show();

        // FPS и температуры ЦП/платы/SSD недоступны без прав администратора.
        // Если такие показатели включены, один раз за запуск сами предлагаем UAC,
        // чтобы пользователю не приходилось вручную искать кнопку в настройках.
        TryAutoStartHelper();
    }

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

    private void ShowSettings()
    {
        if (_exiting) return;
        if (_settingsWindow == null)
        {
            _settingsWindow = new SettingsWindow(_settings, ApplySettings,
                () => _ = ToggleHelperAsync(), _monitor?.Hardware.Disks);
            _settingsWindow.Topmost = _settings.Topmost;
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.Show();
            UpdateHelperUi();
        }
        else
        {
            if (_settingsWindow.WindowState == WindowState.Minimized) _settingsWindow.WindowState = WindowState.Normal;
            _settingsWindow.Topmost = _settings.Topmost;
            _settingsWindow.Activate();
            _settingsWindow.Focus();
        }
    }

    private void ApplySettings()
    {
        _settings.Normalize();
        Loc.SetLanguage(_settings.Language);
        _store.Save(_settings);
        _tray?.UpdateState(_settings);
        _main?.RefreshFromSettings();
        _monitor?.SetInterval(_settings.PollIntervalMs);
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
        // Финальное сохранение на случай, если последнее изменение не успело записаться.
        try { _settingsWindow?.SyncTogglesFromSettings(); } catch { }
        try { _store.Save(_settings); } catch { }
        try { _settingsWindow?.Close(); } catch { }
        try { _main?.Close(); } catch { }
        try { _tray?.Dispose(); } catch { }
        try { _monitor?.Dispose(); } catch { }
        try { _openEvent?.Dispose(); } catch { }
        try { _mutex?.ReleaseMutex(); } catch { }
        try { _mutex?.Dispose(); } catch { }
        Shutdown();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Не даём единичному сбою в обработчике UI молча завершить виджет.
        e.Handled = true;
    }
}
