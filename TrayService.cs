using System.Drawing;
using System.IO;
using SysPulse.Services;
using WinForms = System.Windows.Forms;

namespace SysPulse;

/// <summary>Значок в системном трее и его контекстное меню.</summary>
public sealed class TrayService : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    private readonly WinForms.ContextMenuStrip _menu;
    private readonly WinForms.ToolStripMenuItem _settingsItem;
    private readonly WinForms.ToolStripMenuItem _clickThroughItem;
    private readonly WinForms.ToolStripMenuItem _hideItem;
    private readonly WinForms.ToolStripMenuItem _autoStartItem;
    private readonly WinForms.ToolStripMenuItem _shortcutItem;
    private readonly WinForms.ToolStripMenuItem _exitItem;
    private readonly Icon _appIcon;

    public event Action? SettingsRequested;
    public event Action? ToggleClickThroughRequested;
    public event Action? ToggleAutoStartRequested;
    public event Action? ToggleHideToTongueRequested;
    public event Action? CreateShortcutRequested;
    public event Action? ExitRequested;

    public TrayService()
    {
        _menu = new WinForms.ContextMenuStrip
        {
            Font = new Font("Segoe UI", 9.5f),
            ShowImageMargin = false,
            ShowCheckMargin = true,
            Padding = new WinForms.Padding(4, 5, 4, 5),
        };

        _settingsItem = new WinForms.ToolStripMenuItem("Настройки…\tCtrl+Alt+S");
        _settingsItem.Click += (_, _) => SettingsRequested?.Invoke();
        _clickThroughItem = new WinForms.ToolStripMenuItem("Клик-сквозь\tCtrl+Alt+L");
        _clickThroughItem.Click += (_, _) => ToggleClickThroughRequested?.Invoke();
        _hideItem = new WinForms.ToolStripMenuItem("Скрыть в язычок");
        _hideItem.Click += (_, _) => ToggleHideToTongueRequested?.Invoke();
        _autoStartItem = new WinForms.ToolStripMenuItem("Автозапуск с Windows");
        _autoStartItem.Click += (_, _) => ToggleAutoStartRequested?.Invoke();
        _shortcutItem = new WinForms.ToolStripMenuItem("Создать ярлык на рабочем столе");
        _shortcutItem.Click += (_, _) => CreateShortcutRequested?.Invoke();
        _exitItem = new WinForms.ToolStripMenuItem("Выход");
        _exitItem.Click += (_, _) => ExitRequested?.Invoke();

        _menu.Items.Add(_settingsItem);
        _menu.Items.Add(_clickThroughItem);
        _menu.Items.Add(_hideItem);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(_autoStartItem);
        _menu.Items.Add(_shortcutItem);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(_exitItem);

        _appIcon = LoadIcon();
        _icon = new WinForms.NotifyIcon
        {
            Icon = _appIcon,
            Text = "SysPulse — системный монитор",
            Visible = false,
            ContextMenuStrip = _menu,
        };
        _icon.DoubleClick += (_, _) => SettingsRequested?.Invoke();
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left) SettingsRequested?.Invoke();
        };
    }

    private static Icon LoadIcon()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Resources", "app.ico");
            if (File.Exists(path)) return new Icon(path);
        }
        catch { }
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe)) return Icon.ExtractAssociatedIcon(exe) ?? SystemIcons.Application;
        }
        catch { }
        return SystemIcons.Application;
    }

    public void Install(AppSettings settings, bool firstRun)
    {
        UpdateState(settings);
        _icon.Visible = true;
        if (firstRun)
        {
            try
            {
                _icon.ShowBalloonTip(3500, Loc.T("SysPulse запущен"),
                    Loc.T("Настройки — Ctrl+Alt+S или правый клик по виджету."),
                    WinForms.ToolTipIcon.Info);
            }
            catch { }
        }
    }

    public void UpdateState(AppSettings settings)
    {
        _settingsItem.Text = Loc.T("Настройки…\tCtrl+Alt+S");
        _clickThroughItem.Text = Loc.T("Клик-сквозь\tCtrl+Alt+L");
        _hideItem.Text = Loc.T(settings.HiddenToTongue ? "Вернуть из язычка" : "Скрыть в язычок");
        _hideItem.Visible = settings.HideTongueEnabled;
        _autoStartItem.Text = Loc.T("Автозапуск с Windows");
        _shortcutItem.Text = Loc.T("Создать ярлык на рабочем столе");
        _exitItem.Text = Loc.T("Выход");
        _icon.Text = Loc.T("SysPulse — системный монитор");
        _clickThroughItem.Checked = settings.ClickThrough;
        _autoStartItem.Checked = settings.AutoStart;
    }

    public void ShowMenuAtCursor()
    {
        try { _menu.Show(WinForms.Cursor.Position); } catch { }
    }

    public void ShowBalloon(string title, string text, bool warning = false)
    {
        try
        {
            _icon.ShowBalloonTip(6000, title, text,
                warning ? WinForms.ToolTipIcon.Warning : WinForms.ToolTipIcon.Info);
        }
        catch { }
    }

    public void Dispose()
    {
        try
        {
            _icon.Visible = false;
            _icon.Dispose();
        }
        catch { }
        try { _menu.Dispose(); } catch { }
        try { _appIcon.Dispose(); } catch { }
    }
}
