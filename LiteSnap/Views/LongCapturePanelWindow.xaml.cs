using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LiteSnap.Models;
using LiteSnap.Native;
using LiteSnap.Services;
using WpfColor = System.Windows.Media.Color;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace LiteSnap.Views;

public enum LongCaptureAction
{
    Cancelled,
    Copy,
    Save,
    Pin
}

public sealed record LongCaptureResult(LongCaptureAction Action, BitmapSource? FinalImage, Win32.RECT CaptureRect);

public partial class LongCapturePanelWindow : Window
{
    private readonly Win32.RECT _captureRect;
    private readonly ImageStitcher _stitcher = new();
    private readonly LongCaptureBorderWindow _borderWindow;
    private readonly GlobalHotkeyService _hotkeyService;
    private readonly DispatcherTimer _captureTimer;
    private bool _isFinishing;
    private bool _isTickBusy;

    public LongCaptureResult Result { get; private set; } = new(LongCaptureAction.Cancelled, null, default);

    public LongCapturePanelWindow(Win32.RECT captureRect, GlobalHotkeyService hotkeyService)
    {
        InitializeComponent();
        _captureRect = captureRect;
        _hotkeyService = hotkeyService;
        _borderWindow = new LongCaptureBorderWindow(captureRect);

        _captureTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(95)
        };
        _captureTimer.Tick += OnCaptureTick;

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closed += OnClosed;
        KeyDown += OnPanelKeyDown;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        long exStyle = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE).ToInt64();
        exStyle |= Win32.WS_EX_TOOLWINDOW;
        Win32.SetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, new IntPtr(exStyle));

        PositionPanelOutsideCaptureRect(hwnd);
    }

    private void PositionPanelOutsideCaptureRect(IntPtr hwnd)
    {
        var mon = Win32.GetMonitorBoundsAtPhysicalPoint(
            _captureRect.Left + _captureRect.Width / 2,
            _captureRect.Top + _captureRect.Height / 2);
        double scale = Win32.GetMonitorScaleAtPhysicalPoint(
            _captureRect.Left + _captureRect.Width / 2,
            _captureRect.Top + _captureRect.Height / 2);

        int physW = (int)Math.Round(Width * scale);
        int physH = (int)Math.Round(Height * scale);
        int gap = (int)Math.Round(12 * scale);

        int x, y;
        // Prefer right side of capture rect; fallback to left side; fallback to inside monitor edge
        if (_captureRect.Right + gap + physW <= mon.Right - 4)
        {
            x = _captureRect.Right + gap;
            y = Math.Clamp(_captureRect.Top, mon.Top + 8, Math.Max(mon.Top + 8, mon.Bottom - physH - 8));
        }
        else if (_captureRect.Left - gap - physW >= mon.Left + 4)
        {
            x = _captureRect.Left - gap - physW;
            y = Math.Clamp(_captureRect.Top, mon.Top + 8, Math.Max(mon.Top + 8, mon.Bottom - physH - 8));
        }
        else
        {
            x = Math.Clamp(mon.Right - physW - 12, mon.Left + 4, mon.Right - physW);
            y = Math.Clamp(mon.Top + 40, mon.Top + 4, Math.Max(mon.Top + 4, mon.Bottom - physH - 8));
        }

        Win32.SetWindowPos(hwnd, Win32.HWND_TOPMOST, x, y, physW, physH, Win32.SWP_SHOWWINDOW | Win32.SWP_NOACTIVATE);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _borderWindow.Show();
        _hotkeyService.EscapePressed += OnGlobalEscapePressed;
        _hotkeyService.IsEscapeInterceptEnabled = true;

        // Capture initial frame immediately
        CaptureAndStitchOnce();
        _captureTimer.Start();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _captureTimer.Stop();
        _hotkeyService.IsEscapeInterceptEnabled = false;
        _hotkeyService.EscapePressed -= OnGlobalEscapePressed;
        _borderWindow.Close();
        _stitcher.Dispose();
    }

    private void OnGlobalEscapePressed()
    {
        if (!_isFinishing)
            Finish(LongCaptureAction.Cancelled);
    }

    private void OnPanelKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Finish(LongCaptureAction.Cancelled);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            Finish(LongCaptureAction.Copy);
            e.Handled = true;
        }
    }

    private void OnCaptureTick(object? sender, EventArgs e)
    {
        if (_isFinishing || _isTickBusy) return;
        CaptureAndStitchOnce();
    }

    private void CaptureAndStitchOnce()
    {
        _isTickBusy = true;
        try
        {
            using var frame = ScreenCaptureService.CapturePhysicalRect(
                _captureRect.Left,
                _captureRect.Top,
                _captureRect.Width,
                _captureRect.Height);

            var res = _stitcher.AddFrame(frame);
            switch (res.Status)
            {
                case StitchStatus.Initialized:
                    DimensionText.Text = $"{_stitcher.Width} × {_stitcher.TotalHeight}";
                    SetStatus("请用鼠标滚轮缓慢向下滚动目标窗口", isWarning: false);
                    RefreshPreview();
                    break;

                case StitchStatus.Stitched:
                    DimensionText.Text = $"{_stitcher.Width} × {_stitcher.TotalHeight}";
                    SetStatus($"已拼接 +{res.DeltaY}px · 当前总高 {_stitcher.TotalHeight}px", isWarning: false);
                    RefreshPreview();
                    break;

                case StitchStatus.MovedTooFast:
                    SetStatus("滚动过快未找到重叠区域，请稍微向上回滚一点", isWarning: true);
                    break;
            }
        }
        catch
        {
            // Ignore transient GDI frame errors
        }
        finally
        {
            _isTickBusy = false;
        }
    }

    private void RefreshPreview()
    {
        using var previewBmp = _stitcher.BuildScaledPreview(230);
        if (previewBmp is null) return;
        PreviewImage.Source = ScreenCaptureService.ToBitmapSource(previewBmp);
        PreviewScrollViewer.ScrollToEnd();
    }

    private void SetStatus(string text, bool isWarning)
    {
        StatusText.Text = text;
        StatusBanner.Background = new SolidColorBrush(isWarning
            ? WpfColor.FromRgb(0xFF, 0xF4, 0xE5)
            : WpfColor.FromRgb(0xEE, 0xFB, 0xF3));
        StatusText.Foreground = new SolidColorBrush(isWarning
            ? WpfColor.FromRgb(0xD4, 0x6B, 0x08)
            : WpfColor.FromRgb(0x06, 0x9B, 0x4D));
    }

    private void Finish(LongCaptureAction action)
    {
        if (_isFinishing) return;
        _isFinishing = true;
        _captureTimer.Stop();

        BitmapSource? finalImage = null;
        if (action != LongCaptureAction.Cancelled)
        {
            using var full = _stitcher.BuildCompositeBitmap();
            if (full is not null)
            {
                finalImage = ScreenCaptureService.ToBitmapSource(full);
            }
        }

        Result = new LongCaptureResult(action, finalImage, _captureRect);
        Close();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void BtnCopy_Click(object sender, RoutedEventArgs e) => Finish(LongCaptureAction.Copy);
    private void BtnSave_Click(object sender, RoutedEventArgs e) => Finish(LongCaptureAction.Save);
    private void BtnPin_Click(object sender, RoutedEventArgs e) => Finish(LongCaptureAction.Pin);
    private void BtnCancel_Click(object sender, RoutedEventArgs e) => Finish(LongCaptureAction.Cancelled);

    private void BtnReset_Click(object sender, RoutedEventArgs e)
    {
        _stitcher.Reset();
        PreviewImage.Source = null;
        CaptureAndStitchOnce();
    }
}
