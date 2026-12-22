using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;
using LiteSnap.Models;

namespace LiteSnap.Services;

public sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly AppSettings _settings;
    private readonly Func<int> _getPinCount;
    private readonly Action _onCapture;
    private readonly Action _onCloseAllPins;
    private readonly Action _onOpenSettings;
    private readonly Action _onCheckUpdate;
    private readonly Action _onToggleYield;
    private readonly Action _onToggleStartup;
    private readonly Action _onExit;

    private readonly ToolStripMenuItem _miCapture;
    private readonly ToolStripMenuItem _miClosePins;
    private readonly ToolStripMenuItem _miYieldWeChat;
    private readonly ToolStripMenuItem _miStartup;
    private readonly ToolStripMenuItem _miCheckUpdate;
    private readonly Icon _trayIcon;

    public TrayIconService(
        AppSettings settings,
        Func<int> getPinCount,
        Action onCapture,
        Action onCloseAllPins,
        Action onOpenSettings,
        Action onCheckUpdate,
        Action onToggleYield,
        Action onToggleStartup,
        Action onExit)
    {
        _settings = settings;
        _getPinCount = getPinCount;
        _onCapture = onCapture;
        _onCloseAllPins = onCloseAllPins;
        _onOpenSettings = onOpenSettings;
        _onCheckUpdate = onCheckUpdate;
        _onToggleYield = onToggleYield;
        _onToggleStartup = onToggleStartup;
        _onExit = onExit;

        _trayIcon = IconHelper.CreateTrayIcon();

        var menu = new ContextMenuStrip();
        menu.Opening += (_, _) => RefreshMenuState();

        _miCapture = new ToolStripMenuItem("立即截屏", null, (_, _) => _onCapture());
        _miClosePins = new ToolStripMenuItem("关闭全部贴图", null, (_, _) => _onCloseAllPins());
        _miYieldWeChat = new ToolStripMenuItem("微信登录时自动让位", null, (_, _) => _onToggleYield()) { CheckOnClick = false };
        _miStartup = new ToolStripMenuItem("开机自动启动", null, (_, _) => _onToggleStartup()) { CheckOnClick = false };
        var miSettings = new ToolStripMenuItem("设置...", null, (_, _) => _onOpenSettings());
        var miOpenFolder = new ToolStripMenuItem("打开截图目录", null, (_, _) => OpenSaveFolder());
        _miCheckUpdate = new ToolStripMenuItem($"检查更新 (v{UpdateService.GetCurrentVersionString()})...", null, (_, _) => _onCheckUpdate());
        var miExit = new ToolStripMenuItem("退出 LiteSnap", null, (_, _) => _onExit());

        menu.Items.Add(_miCapture);
        menu.Items.Add(_miClosePins);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_miYieldWeChat);
        menu.Items.Add(_miStartup);
        menu.Items.Add(miSettings);
        menu.Items.Add(miOpenFolder);
        menu.Items.Add(_miCheckUpdate);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(miExit);

        _notifyIcon = new NotifyIcon
        {
            Icon = _trayIcon,
            Text = "LiteSnap 轻量截图",
            ContextMenuStrip = menu,
            Visible = true
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                _onCapture();
        };

        RefreshMenuState();
    }

    public void RefreshMenuState()
    {
        var primary = _settings.PrimaryHotkey.FormatDisplay();
        var fallback = _settings.FallbackHotkey.FormatDisplay();
        _miCapture.Text = $"立即截屏 ({primary} / {fallback})";

        int pins = _getPinCount();
        _miClosePins.Text = pins > 0 ? $"关闭全部贴图 ({pins})" : "关闭全部贴图";
        _miClosePins.Enabled = pins > 0;

        _miYieldWeChat.Checked = _settings.YieldToWeChat;
        _miStartup.Checked = StartupService.IsStartupEnabled();

        string tip = $"LiteSnap ({primary})";
        _notifyIcon.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    public void ShowBalloon(string title, string message)
    {
        _notifyIcon.BalloonTipTitle = title;
        _notifyIcon.BalloonTipText = message;
        _notifyIcon.ShowBalloonTip(2000);
    }

    private void OpenSaveFolder()
    {
        var dir = _settings.EnsureSaveDirectoryExists();
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell error
        }
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _trayIcon.Dispose();
    }
}
