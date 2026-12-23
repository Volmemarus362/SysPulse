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
    private readonly WinForms.ToolStripMenuItem _taskbarStripItem;
    private readonly WinForms.ToolStripMenuItem _autoStartItem;
    private readonly WinForms.ToolStripMenuItem _shortcutItem;
    private readonly WinForms.ToolStripMenuItem _centerItem;
    private readonly WinForms.ToolStripMenuItem _exitItem;
    private readonly Icon _appIcon;
    private Icon? _metricIcon;
    private string _lastIconKey = "";

    public event Action? SettingsRequested;
    public event Action? ToggleClickThroughRequested;
    public event Action? ToggleAutoStartRequested;
    public event Action? ToggleHideToTongueRequested;
    public event Action? ToggleTaskbarStripRequested;
    public event Action? CreateShortcutRequested;
    public event Action? ControlCenterRequested;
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

        _settingsItem = new WinForms.ToolStripMenuItem("Настройки…");
        _settingsItem.Click += (_, _) => SettingsRequested?.Invoke();
        _clickThroughItem = new WinForms.ToolStripMenuItem("Клик-сквозь");
        _clickThroughItem.Click += (_, _) => ToggleClickThroughRequested?.Invoke();
        _hideItem = new WinForms.ToolStripMenuItem("Скрыть в язычок");
        _hideItem.Click += (_, _) => ToggleHideToTongueRequested?.Invoke();
        _taskbarStripItem = new WinForms.ToolStripMenuItem("Мини-полоска на панели задач");
        _taskbarStripItem.Click += (_, _) => ToggleTaskbarStripRequested?.Invoke();
        _autoStartItem = new WinForms.ToolStripMenuItem("Автозапуск с Windows");
        _autoStartItem.Click += (_, _) => ToggleAutoStartRequested?.Invoke();
        _shortcutItem = new WinForms.ToolStripMenuItem("Создать ярлык на рабочем столе");
        _shortcutItem.Click += (_, _) => CreateShortcutRequested?.Invoke();
        _centerItem = new WinForms.ToolStripMenuItem("Центр управления…");
        _centerItem.Click += (_, _) => ControlCenterRequested?.Invoke();
        _exitItem = new WinForms.ToolStripMenuItem("Выход");
        _exitItem.Click += (_, _) => ExitRequested?.Invoke();

        _menu.Items.Add(_settingsItem);
        _menu.Items.Add(_centerItem);
        _menu.Items.Add(_clickThroughItem);
        _menu.Items.Add(_hideItem);
        _menu.Items.Add(_taskbarStripItem);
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
                    settings.HotkeysEnabled
                        ? Loc.Format("Настройки — {0} или правый клик по виджету.", settings.HotkeySettings)
                        : Loc.T("Настройки — правый клик по виджету."),
                    WinForms.ToolTipIcon.Info);
            }
            catch { }
        }
    }

    public void UpdateState(AppSettings settings)
    {
        _settingsItem.Text = Loc.T("Настройки…");
        _settingsItem.ShortcutKeyDisplayString = settings.HotkeysEnabled ? settings.HotkeySettings : null;
        _clickThroughItem.Text = Loc.T("Клик-сквозь");
        _clickThroughItem.ShortcutKeyDisplayString = settings.HotkeysEnabled ? settings.HotkeyClickThrough : null;
        _hideItem.Text = Loc.T(settings.HiddenToTongue ? "Вернуть из язычка" : "Скрыть в язычок");
        _hideItem.Visible = settings.HideTongueEnabled;
        _taskbarStripItem.Text = Loc.T("Мини-полоска на панели задач");
        _taskbarStripItem.Checked = settings.TaskbarStripEnabled;
        _autoStartItem.Text = Loc.T("Автозапуск с Windows");
        _shortcutItem.Text = Loc.T("Создать ярлык на рабочем столе");
        _centerItem.Text = Loc.T("Центр управления…");
        _exitItem.Text = Loc.T("Выход");
        SetTooltip(Loc.T("SysPulse — системный монитор"));
        _clickThroughItem.Checked = settings.ClickThrough;
        _autoStartItem.Checked = settings.AutoStart;
    }

    // Windows принимает подсказку значка не длиннее 127 символов, более длинную NotifyIcon отвергает исключением.
    private void SetTooltip(string text) => _icon.Text = text.Length > 127 ? text[..127] : text;

    /// <summary>Для тестов: подсказка значка и пункты меню в виде «текст\tсочетание».</summary>
    internal string Tooltip => _icon.Text;
    internal IReadOnlyList<string> MenuTexts => _menu.Items.OfType<WinForms.ToolStripMenuItem>()
        .Select(i => string.IsNullOrEmpty(i.ShortcutKeyDisplayString) ? i.Text ?? "" : i.Text + "\t" + i.ShortcutKeyDisplayString)
        .ToList();

    public void ShowMenuAtCursor()
    {
        try { _menu.Show(WinForms.Cursor.Position); } catch { }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    /// <summary>Живой значок трея: крупное число температуры/загрузки вместо логотипа.</summary>
    public void UpdateMetric(SensorSnapshot s, AppSettings settings)
    {
        string mode = settings.TrayIconMode;
        string text; Color accent; string tip;
        if (mode == "gpu_temp")
        {
            if (s.GpuOk && s.GpuTemp > 0)
            {
                text = Fmt.N(Math.Round(s.GpuTemp)) + "°";
                accent = s.GpuTemp >= 82 ? Color.FromArgb(248, 113, 113) : s.GpuTemp >= 68 ? Color.FromArgb(245, 158, 11) : Color.FromArgb(45, 212, 191);
            }
            else { text = "—"; accent = Color.FromArgb(100, 116, 139); }
            tip = $"SysPulse · GPU {text}";
        }
        else if (mode == "cpu_temp")
        {
            if (s.CpuTempC is double c)
            {
                text = Fmt.N(Math.Round(c)) + "°";
                accent = c >= 85 ? Color.FromArgb(248, 113, 113) : c >= 72 ? Color.FromArgb(245, 158, 11) : Color.FromArgb(56, 189, 248);
            }
            else { text = "—"; accent = Color.FromArgb(100, 116, 139); }
            tip = $"SysPulse · CPU {text}";
        }
        else if (mode == "ram")
        {
            text = Fmt.N(Math.Round(s.RamLoadPercent)) + "%";
            accent = s.RamLoadPercent >= 90 ? Color.FromArgb(248, 113, 113) : Color.FromArgb(129, 140, 248);
            tip = $"SysPulse · RAM {text}";
        }
        else
        {
            if (_lastIconKey == "default") return;
            _lastIconKey = "default";
            _icon.Icon = _appIcon;
            _metricIcon?.Dispose(); _metricIcon = null;
            SetTooltip(Loc.T("SysPulse — системный монитор"));
            return;
        }
        string key = mode + "|" + text + "|" + accent.ToArgb();
        SetTooltip(tip);
        if (key == _lastIconKey) return;
        try
        {
            using var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);
                using var path = new System.Drawing.Drawing2D.GraphicsPath();
                const int d = 7;
                path.AddArc(1, 1, d, d, 180, 90); path.AddArc(24, 1, d, d, 270, 90);
                path.AddArc(24, 24, d, d, 0, 90); path.AddArc(1, 24, d, d, 90, 90); path.CloseFigure();
                // Светлая акцентная плитка: тёмный значок #0E1722 сливался с панелью задач.
                using var bg = new System.Drawing.Drawing2D.LinearGradientBrush(
                    new Rectangle(1, 1, 30, 30), accent, Color.FromArgb(
                        Math.Min(255, accent.R + 36), Math.Min(255, accent.G + 36), Math.Min(255, accent.B + 36)), 55f);
                using var ring = new Pen(Color.FromArgb(170, 255, 255, 255), 1.1f);
                g.FillPath(bg, path); g.DrawPath(ring, path);
                using var font = new Font("Segoe UI", text.Length >= 3 ? 12.5f : 14f, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
                using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                using var fg = new SolidBrush(Color.FromArgb(7, 18, 28));
                g.DrawString(text, font, fg, new RectangleF(0, 0, 32, 33), sf);
            }
            IntPtr h = bmp.GetHicon();
            try
            {
                using var tmp = Icon.FromHandle(h);
                var fresh = (Icon)tmp.Clone();
                _metricIcon?.Dispose();
                _metricIcon = fresh;
                _icon.Icon = fresh;
            }
            finally { DestroyIcon(h); }
            _lastIconKey = key;
        }
        catch { }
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
        try { _metricIcon?.Dispose(); } catch { }
    }
}
