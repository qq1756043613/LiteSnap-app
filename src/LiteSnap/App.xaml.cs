using System.Threading;
using System.Windows;
using System.Windows.Media.Imaging;
using LiteSnap.Models;
using LiteSnap.Native;
using LiteSnap.Services;
using LiteSnap.Views;

namespace LiteSnap;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private AppSettings _settings = null!;
    private WeChatDetector _weChatDetector = null!;
    private GlobalHotkeyService _hotkeyService = null!;
    private TrayIconService _trayService = null!;
    private readonly UpdateService _updateService = new();

    private readonly List<PinWindow> _pinWindows = new();
    private SettingsWindow? _settingsWindow;
    private UpdateWindow? _updateWindow;
    private bool _isCapturing;
    private bool _isCheckingUpdate;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, @"Local\LiteSnap_SingleInstance_Mutex", out bool createdNew);
        if (!createdNew)
        {
            Shutdown();
            return;
        }

        _settings = AppSettings.Load();
        _settings.EnsureSaveDirectoryExists();

        _weChatDetector = new WeChatDetector();
        _hotkeyService = new GlobalHotkeyService(_settings, _weChatDetector, Dispatcher);
        _hotkeyService.CaptureRequested += StartCaptureSession;

        _trayService = new TrayIconService(
            _settings,
            () => _pinWindows.Count,
            StartCaptureSession,
            CloseAllPins,
            OpenSettings,
            () => _ = CheckForUpdatesAsync(silentIfUpToDate: false),
            ToggleYieldToWeChat,
            ToggleStartup,
            ExitApplication);

        _hotkeyService.Start();

        // Keep startup state synchronized with registry
        _settings.StartWithWindows = StartupService.IsStartupEnabled();

        // Trim startup working set once tray initialization settles so idle Task Manager memory stays minimal
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(2.5));
            TrimIdleMemory();
        });

        // Optional silent background update check shortly after launch
        if (_settings.AutoCheckUpdates)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(8));
                await Dispatcher.InvokeAsync(() => _ = CheckForUpdatesAsync(silentIfUpToDate: true));
            });
        }
    }

    private void StartCaptureSession()
    {
        if (_isCapturing) return;
        _isCapturing = true;
        _hotkeyService.IsPaused = true;

        try
        {
            // 1. Capture window Z-order layout and full virtual desktop immediately before showing overlay
            using var snapshot = ScreenCaptureService.CaptureVirtualScreen();
            var windowDetector = new WindowDetectorService();
            windowDetector.CaptureWindowLayout(snapshot.VirtualBounds);

            // 2. Show borderless multi-monitor overlay
            var overlay = new CaptureOverlayWindow(snapshot, windowDetector, _settings);
            overlay.ShowDialog();

            var result = overlay.Result;
            switch (result.Action)
            {
                case CaptureFinishAction.CopiedToClipboard when result.FinalImage is not null:
                    ScreenCaptureService.CopyToClipboard(result.FinalImage);
                    break;

                case CaptureFinishAction.SavedToFile when result.FinalImage is not null:
                    ScreenCaptureService.SaveImageWithDialog(result.FinalImage, _settings);
                    break;

                case CaptureFinishAction.PinOnTop when result.FinalImage is not null:
                    ShowPinWindow(result.FinalImage, result.PhysicalSelectionRect);
                    break;

                case CaptureFinishAction.StartLongCapture:
                    RunLongCaptureSession(result.PhysicalSelectionRect);
                    break;
            }
        }
        finally
        {
            _isCapturing = false;
            _hotkeyService.IsPaused = false;

            // Release large multi-monitor capture buffers and trim working set promptly
            if (_pinWindows.Count == 0)
            {
                TrimIdleMemory();
            }
            else
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
            }
        }
    }

    private void RunLongCaptureSession(Win32.RECT captureRect)
    {
        var panel = new LongCapturePanelWindow(captureRect, _hotkeyService);
        panel.ShowDialog();

        var result = panel.Result;
        if (result.FinalImage is null) return;

        switch (result.Action)
        {
            case LongCaptureAction.Copy:
                ScreenCaptureService.CopyToClipboard(result.FinalImage);
                break;

            case LongCaptureAction.Save:
                ScreenCaptureService.SaveImageWithDialog(result.FinalImage, _settings);
                break;

            case LongCaptureAction.Pin:
                ShowPinWindow(result.FinalImage, result.CaptureRect);
                break;
        }
    }

    private void ShowPinWindow(BitmapSource image, Win32.RECT physicalRect)
    {
        var pin = new PinWindow(image, physicalRect, _settings, CloseAllPins);
        _pinWindows.Add(pin);
        pin.Closed += (_, _) =>
        {
            _pinWindows.Remove(pin);
            _trayService.RefreshMenuState();
            if (_pinWindows.Count == 0 && !_isCapturing)
            {
                TrimIdleMemory();
            }
        };
        pin.Show();
        _trayService.RefreshMenuState();
    }

    private void CloseAllPins()
    {
        foreach (var pin in _pinWindows.ToArray())
        {
            pin.Close();
        }
        _pinWindows.Clear();
        _trayService.RefreshMenuState();
    }

    private void OpenSettings()
    {
        if (_settingsWindow is not null)
        {
            _settingsWindow.Activate();
            return;
        }

        _hotkeyService.IsPaused = true;
        _settingsWindow = new SettingsWindow(
            _settings,
            _weChatDetector,
            () =>
            {
                _hotkeyService.UpdateSettings(_settings);
                _trayService.RefreshMenuState();
            },
            () => _ = CheckForUpdatesAsync(silentIfUpToDate: false));
        _settingsWindow.Closed += (_, _) =>
        {
            _settingsWindow = null;
            _hotkeyService.IsPaused = _isCapturing;
        };
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private void ToggleYieldToWeChat()
    {
        _settings.YieldToWeChat = !_settings.YieldToWeChat;
        _settings.Save();
        _hotkeyService.UpdateSettings(_settings);
        _trayService.RefreshMenuState();
    }

    private void ToggleStartup()
    {
        bool next = !StartupService.IsStartupEnabled();
        StartupService.SetStartupEnabled(next);
        _settings.StartWithWindows = StartupService.IsStartupEnabled();
        _settings.Save();
        _trayService.RefreshMenuState();
    }

    private async Task CheckForUpdatesAsync(bool silentIfUpToDate)
    {
        if (_isCheckingUpdate) return;
        _isCheckingUpdate = true;

        try
        {
            var result = await _updateService.CheckForUpdateAsync(_settings);
            if (!result.Success)
            {
                if (!silentIfUpToDate)
                {
                    System.Windows.MessageBox.Show(
                        result.ErrorMessage ?? "检查更新失败，请稍后重试。",
                        "LiteSnap 检查更新",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
                return;
            }

            if (!result.HasUpdate)
            {
                if (!silentIfUpToDate)
                {
                    string extra = string.IsNullOrWhiteSpace(result.ErrorMessage)
                        ? $"当前已是最新版本 v{UpdateService.GetCurrentVersionString()}。"
                        : $"当前版本 v{UpdateService.GetCurrentVersionString()}（{result.ErrorMessage}）。";
                    System.Windows.MessageBox.Show(
                        extra,
                        "LiteSnap 检查更新",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
                return;
            }

            if (silentIfUpToDate)
            {
                _trayService.ShowBalloon(
                    "LiteSnap 发现新版本",
                    $"最新版本 {result.TagName} 已发布，右键托盘图标点击「检查更新」即可一键升级。");
                return;
            }

            ShowUpdateWindow(result);
        }
        finally
        {
            _isCheckingUpdate = false;
        }
    }

    private void ShowUpdateWindow(UpdateCheckResult info)
    {
        if (_updateWindow is not null)
        {
            _updateWindow.Activate();
            return;
        }

        _updateWindow = new UpdateWindow(info, _settings, _updateService, ExitApplication);
        _updateWindow.Closed += (_, _) => _updateWindow = null;
        _updateWindow.Show();
        _updateWindow.Activate();
    }

    private static void TrimIdleMemory()
    {
        try
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            Win32.TrimWorkingSet();
        }
        catch
        {
            // Ignore transient GC/trim errors
        }
    }

    private void ExitApplication()
    {
        CloseAllPins();
        _hotkeyService.Dispose();
        _trayService.Dispose();
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _hotkeyService?.Dispose();
        _trayService?.Dispose();
        base.OnExit(e);
    }
}
