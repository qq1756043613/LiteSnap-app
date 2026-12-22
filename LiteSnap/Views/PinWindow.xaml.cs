using System.Windows;
using System.Windows.Controls;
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
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;

namespace LiteSnap.Views;

public partial class PinWindow : Window
{
    private const double ShadowMarginDip = 8.0;
    private const int MinImageSizePx = 72;

    private readonly BitmapSource _image;
    private readonly AppSettings _settings;
    private readonly Action _closeAllPinsAction;
    private readonly Win32.RECT _initialPhysicalRect;
    private readonly DispatcherTimer _hudTimer;

    private double _zoom = 1.0;
    private double _pinOpacity = 1.0;
    private bool _isCustomMaximized;
    private Win32.RECT _restoreRect;

    // Edge/corner drag-resize state
    private string? _resizeDir;
    private Win32.POINT _resizeStartCursor;
    private Win32.RECT _resizeStartWindowRect;
    private int _resizePadPhys;

    public PinWindow(
        BitmapSource image,
        Win32.RECT initialPhysicalRect,
        AppSettings settings,
        Action closeAllPinsAction)
    {
        InitializeComponent();

        _image = image;
        _initialPhysicalRect = initialPhysicalRect;
        _settings = settings;
        _closeAllPinsAction = closeAllPinsAction;

        Title = $"贴图 {_image.PixelWidth}×{_image.PixelHeight} - LiteSnap";
        Icon = IconHelper.GetAppIconSource();
        PinnedImage.Source = _image;

        _hudTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        _hudTimer.Tick += (_, _) =>
        {
            _hudTimer.Stop();
            HudBadge.Visibility = Visibility.Collapsed;
        };

        BuildContextMenu();

        SourceInitialized += OnSourceInitialized;
        MouseEnter += (_, _) => SetHoverChromeVisible(true);
        MouseLeave += (_, _) =>
        {
            if (_resizeDir is null)
                SetHoverChromeVisible(false);
        };
        MouseMove += OnWindowMouseMove;
        MouseLeftButtonUp += OnWindowMouseLeftButtonUp;
        MouseWheel += OnMouseWheel;
        KeyDown += OnKeyDown;
        Closed += (_, _) => _hudTimer.Stop();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;

        var mon = Win32.GetMonitorBoundsAtPhysicalPoint(_initialPhysicalRect.Left, _initialPhysicalRect.Top);
        double monScale = Win32.GetMonitorScaleAtPhysicalPoint(_initialPhysicalRect.Left, _initialPhysicalRect.Top);

        int maxInitH = Math.Max(300, (int)(mon.Height * 0.78));
        int maxInitW = Math.Max(300, (int)(mon.Width * 0.78));
        double initZoom = 1.0;
        if (_image.PixelHeight > maxInitH)
            initZoom = Math.Min(initZoom, (double)maxInitH / _image.PixelHeight);
        if (_image.PixelWidth > maxInitW)
            initZoom = Math.Min(initZoom, (double)maxInitW / _image.PixelWidth);

        _zoom = Math.Clamp(initZoom, 0.15, 1.0);

        int padPhys = (int)Math.Round(ShadowMarginDip * monScale);
        int imgPhysW = Math.Max(MinImageSizePx, (int)Math.Round(_image.PixelWidth * _zoom));
        int imgPhysH = Math.Max(MinImageSizePx, (int)Math.Round(_image.PixelHeight * _zoom));

        int totalW = imgPhysW + padPhys * 2;
        int totalH = imgPhysH + padPhys * 2;
        int x = Math.Clamp(_initialPhysicalRect.Left - padPhys, mon.Left - padPhys, Math.Max(mon.Left - padPhys, mon.Right - totalW + padPhys));
        int y = Math.Clamp(_initialPhysicalRect.Top - padPhys, mon.Top - padPhys, Math.Max(mon.Top - padPhys, mon.Bottom - totalH + padPhys));

        Win32.SetWindowPos(hwnd, Win32.HWND_TOPMOST, x, y, totalW, totalH, Win32.SWP_SHOWWINDOW);
        UpdateTitleInfo();
    }

    private void BuildContextMenu()
    {
        var menu = new ContextMenu();

        var miCopy = new MenuItem { Header = "复制图片 (Ctrl+C)" };
        miCopy.Click += (_, _) =>
        {
            ScreenCaptureService.CopyToClipboard(_image);
            ShowHud("已复制");
        };

        var miSave = new MenuItem { Header = "另存为... (Ctrl+S)" };
        miSave.Click += (_, _) => ScreenCaptureService.SaveImageWithDialog(_image, _settings, this);

        var miReset = new MenuItem { Header = "还原 100% 大小" };
        miReset.Click += (_, _) => ResetToOriginalSize();

        var miMaxRestore = new MenuItem { Header = "最大化 / 还原" };
        miMaxRestore.Click += (_, _) => ToggleMaximizeRestore();

        var miMin = new MenuItem { Header = "最小化到任务栏" };
        miMin.Click += (_, _) => WindowState = WindowState.Minimized;

        var miTopmost = new MenuItem { Header = "始终固定在最前", IsCheckable = true, IsChecked = true };
        miTopmost.Click += (_, _) =>
        {
            Topmost = miTopmost.IsChecked;
            ShowHud(Topmost ? "已置顶" : "已取消置顶");
        };

        var miClose = new MenuItem { Header = "关闭当前贴图 (Esc)" };
        miClose.Click += (_, _) => Close();

        var miCloseAll = new MenuItem { Header = "关闭全部贴图" };
        miCloseAll.Click += (_, _) => _closeAllPinsAction();

        menu.Items.Add(miCopy);
        menu.Items.Add(miSave);
        menu.Items.Add(new Separator());
        menu.Items.Add(miReset);
        menu.Items.Add(miMaxRestore);
        menu.Items.Add(miMin);
        menu.Items.Add(miTopmost);
        menu.Items.Add(new Separator());
        menu.Items.Add(miClose);
        menu.Items.Add(miCloseAll);

        ContextMenu = menu;
    }

    private void SetHoverChromeVisible(bool hovered)
    {
        bool showBar = hovered || _isCustomMaximized;
        TitleBarOverlay.Opacity = showBar ? 1.0 : 0.0;
        TitleBarOverlay.IsHitTestVisible = showBar;
        CornerGripVisual.Opacity = hovered && !_isCustomMaximized ? 0.9 : 0.0;
        FrameBorder.BorderBrush = hovered
            ? new SolidColorBrush(WpfColor.FromRgb(0x07, 0xC1, 0x60))
            : new SolidColorBrush(WpfColor.FromArgb(0x50, 0x00, 0x00, 0x00));
    }

    private void UpdateTitleInfo()
    {
        string zoomText = _isCustomMaximized ? "最大化" : $"{(int)Math.Round(_zoom * 100)}%";
        TitleInfoText.Text = $"{_image.PixelWidth} × {_image.PixelHeight} · {zoomText}";
    }

    // ==================== Drag Move & Caption Buttons ====================

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && IsButtonAncestor(dep))
            return;

        if (e.ClickCount == 2)
        {
            ToggleMaximizeRestore();
            e.Handled = true;
            return;
        }

        if (e.LeftButton == MouseButtonState.Pressed)
        {
            if (_isCustomMaximized)
            {
                // Restore before dragging from maximized state
                RestoreFromMaximized(recenterAtCursor: true);
            }
            DragMove();
            e.Handled = true;
        }
    }

    private void PinnedImage_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            Close();
            return;
        }

        if (e.LeftButton == MouseButtonState.Pressed && !_isCustomMaximized)
        {
            DragMove();
        }
    }

    private void BtnMinimize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void BtnMaxRestore_Click(object sender, RoutedEventArgs e)
    {
        ToggleMaximizeRestore();
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void ToggleMaximizeRestore()
    {
        if (_isCustomMaximized)
        {
            RestoreFromMaximized(recenterAtCursor: false);
        }
        else
        {
            MaximizeToCurrentMonitor();
        }
    }

    private void MaximizeToCurrentMonitor()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (!Win32.GetWindowRect(hwnd, out _restoreRect))
            return;

        int cx = (_restoreRect.Left + _restoreRect.Right) / 2;
        int cy = (_restoreRect.Top + _restoreRect.Bottom) / 2;
        var mon = Win32.MonitorFromPoint(new Win32.POINT { X = cx, Y = cy }, Win32.MONITOR_DEFAULTTONEAREST);
        var info = new Win32.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32.MONITORINFO>() };
        if (!Win32.GetMonitorInfo(mon, ref info))
            return;

        _isCustomMaximized = true;
        RootGrid.Margin = new Thickness(0);
        FrameShadow.Opacity = 0;
        ContentHost.Background = new SolidColorBrush(WpfColor.FromArgb(0xEC, 0x16, 0x16, 0x16));
        IconMaximize.Visibility = Visibility.Collapsed;
        IconRestore.Visibility = Visibility.Visible;
        SetResizeGripsEnabled(false);

        var work = info.rcWork;
        Win32.SetWindowPos(
            hwnd,
            Topmost ? Win32.HWND_TOPMOST : IntPtr.Zero,
            work.Left,
            work.Top,
            work.Width,
            work.Height,
            Topmost ? Win32.SWP_SHOWWINDOW : Win32.SWP_NOZORDER | Win32.SWP_SHOWWINDOW);

        SetHoverChromeVisible(true);
        UpdateTitleInfo();
    }

    private void RestoreFromMaximized(bool recenterAtCursor)
    {
        if (!_isCustomMaximized) return;

        var hwnd = new WindowInteropHelper(this).Handle;
        _isCustomMaximized = false;

        RootGrid.Margin = new Thickness(ShadowMarginDip);
        FrameShadow.Opacity = 0.32;
        ContentHost.Background = System.Windows.Media.Brushes.Transparent;
        IconMaximize.Visibility = Visibility.Visible;
        IconRestore.Visibility = Visibility.Collapsed;
        SetResizeGripsEnabled(true);

        int x = _restoreRect.Left;
        int y = _restoreRect.Top;
        int w = Math.Max(100, _restoreRect.Width);
        int h = Math.Max(80, _restoreRect.Height);

        if (recenterAtCursor && Win32.GetCursorPos(out var cur))
        {
            x = cur.X - w / 2;
            y = cur.Y - 16;
        }

        Win32.SetWindowPos(
            hwnd,
            Topmost ? Win32.HWND_TOPMOST : IntPtr.Zero,
            x, y, w, h,
            Topmost ? Win32.SWP_SHOWWINDOW : Win32.SWP_NOZORDER | Win32.SWP_SHOWWINDOW);

        UpdateTitleInfo();
    }

    private void SetResizeGripsEnabled(bool enabled)
    {
        var vis = enabled ? Visibility.Visible : Visibility.Collapsed;
        ResizeN.Visibility = vis;
        ResizeS.Visibility = vis;
        ResizeW.Visibility = vis;
        ResizeE.Visibility = vis;
        ResizeNW.Visibility = vis;
        ResizeNE.Visibility = vis;
        ResizeSW.Visibility = vis;
        ResizeSE.Visibility = vis;
    }

    // ==================== 8-Direction Drag Resizing ====================

    private void ResizeGrip_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_isCustomMaximized) return;
        if (sender is not FrameworkElement fe || fe.Tag is not string dir) return;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (!Win32.GetWindowRect(hwnd, out _resizeStartWindowRect)) return;
        if (!Win32.GetCursorPos(out _resizeStartCursor)) return;

        int cx = (_resizeStartWindowRect.Left + _resizeStartWindowRect.Right) / 2;
        int cy = (_resizeStartWindowRect.Top + _resizeStartWindowRect.Bottom) / 2;
        double monScale = Win32.GetMonitorScaleAtPhysicalPoint(cx, cy);
        _resizePadPhys = (int)Math.Round(ShadowMarginDip * monScale);

        _resizeDir = dir;
        CaptureMouse();
        e.Handled = true;
    }

    private void OnWindowMouseMove(object sender, MouseEventArgs e)
    {
        if (_resizeDir is null || _isCustomMaximized) return;
        if (!Win32.GetCursorPos(out var cur)) return;

        int dx = cur.X - _resizeStartCursor.X;
        int dy = cur.Y - _resizeStartCursor.Y;

        int startImgW = Math.Max(MinImageSizePx, _resizeStartWindowRect.Width - _resizePadPhys * 2);
        int startImgH = Math.Max(MinImageSizePx, _resizeStartWindowRect.Height - _resizePadPhys * 2);
        double aspect = (double)_image.PixelWidth / Math.Max(1, _image.PixelHeight);

        int rawW = startImgW;
        int rawH = startImgH;
        bool hasLeft = _resizeDir.Contains('W');
        bool hasRight = _resizeDir.Contains('E');
        bool hasTop = _resizeDir.Contains('N');
        bool hasBottom = _resizeDir.Contains('S');

        if (hasRight) rawW = startImgW + dx;
        if (hasLeft) rawW = startImgW - dx;
        if (hasBottom) rawH = startImgH + dy;
        if (hasTop) rawH = startImgH - dy;

        // Keep exact image aspect ratio so pinned screenshot stays sharp & undistorted
        int targetImgW;
        int targetImgH;
        if ((hasLeft || hasRight) && !(hasTop || hasBottom))
        {
            targetImgW = Math.Max(MinImageSizePx, rawW);
            targetImgH = Math.Max(MinImageSizePx, (int)Math.Round(targetImgW / aspect));
        }
        else if ((hasTop || hasBottom) && !(hasLeft || hasRight))
        {
            targetImgH = Math.Max(MinImageSizePx, rawH);
            targetImgW = Math.Max(MinImageSizePx, (int)Math.Round(targetImgH * aspect));
        }
        else
        {
            // Corner drag: drive from whichever axis changed proportionally more
            double scaleW = (double)Math.Max(MinImageSizePx, rawW) / startImgW;
            double scaleH = (double)Math.Max(MinImageSizePx, rawH) / startImgH;
            double scale = Math.Abs(scaleW - 1.0) >= Math.Abs(scaleH - 1.0) ? scaleW : scaleH;
            targetImgW = Math.Max(MinImageSizePx, (int)Math.Round(startImgW * scale));
            targetImgH = Math.Max(MinImageSizePx, (int)Math.Round(targetImgW / aspect));
        }

        // Clamp zoom range (15% .. 800%)
        double newZoom = Math.Clamp((double)targetImgW / _image.PixelWidth, 0.15, 8.0);
        targetImgW = Math.Max(MinImageSizePx, (int)Math.Round(_image.PixelWidth * newZoom));
        targetImgH = Math.Max(MinImageSizePx, (int)Math.Round(_image.PixelHeight * newZoom));

        int totalW = targetImgW + _resizePadPhys * 2;
        int totalH = targetImgH + _resizePadPhys * 2;

        // Keep opposite edge anchored smoothly
        int newX = hasLeft ? _resizeStartWindowRect.Right - totalW : _resizeStartWindowRect.Left;
        int newY = hasTop ? _resizeStartWindowRect.Bottom - totalH : _resizeStartWindowRect.Top;

        _zoom = newZoom;
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32.SetWindowPos(
            hwnd,
            Topmost ? Win32.HWND_TOPMOST : IntPtr.Zero,
            newX, newY, totalW, totalH,
            Win32.SWP_NOACTIVATE | (Topmost ? 0u : Win32.SWP_NOZORDER));

        UpdateTitleInfo();
        ShowHud($"{(int)Math.Round(_zoom * 100)}%");
    }

    private void OnWindowMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_resizeDir is not null)
        {
            _resizeDir = null;
            ReleaseMouseCapture();
            if (!IsMouseOver)
                SetHoverChromeVisible(false);
        }
    }

    // ==================== Wheel Zoom / Opacity & Keyboard ====================

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            _pinOpacity = Math.Clamp(_pinOpacity + (e.Delta > 0 ? 0.08 : -0.08), 0.2, 1.0);
            Opacity = _pinOpacity;
            ShowHud($"透明度 {(int)Math.Round(_pinOpacity * 100)}%");
            e.Handled = true;
            return;
        }

        if (_isCustomMaximized) return;

        double factor = e.Delta > 0 ? 1.12 : 1.0 / 1.12;
        double newZoom = Math.Clamp(_zoom * factor, 0.15, 8.0);
        ApplyZoomAroundCenter(newZoom);
        UpdateTitleInfo();
        ShowHud($"{(int)Math.Round(_zoom * 100)}%");
        e.Handled = true;
    }

    private void ResetToOriginalSize()
    {
        if (_isCustomMaximized)
            RestoreFromMaximized(recenterAtCursor: false);

        ApplyZoomAroundCenter(1.0);
        _pinOpacity = 1.0;
        Opacity = 1.0;
        UpdateTitleInfo();
        ShowHud("100%");
    }

    private void ApplyZoomAroundCenter(double targetZoom)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (!Win32.GetWindowRect(hwnd, out var curRect))
            return;

        double centerX = (curRect.Left + curRect.Right) / 2.0;
        double centerY = (curRect.Top + curRect.Bottom) / 2.0;
        double monScale = Win32.GetMonitorScaleAtPhysicalPoint((int)centerX, (int)centerY);
        int padPhys = (int)Math.Round(ShadowMarginDip * monScale);

        _zoom = targetZoom;
        int newW = Math.Max(MinImageSizePx, (int)Math.Round(_image.PixelWidth * _zoom)) + padPhys * 2;
        int newH = Math.Max(MinImageSizePx, (int)Math.Round(_image.PixelHeight * _zoom)) + padPhys * 2;
        int newX = (int)Math.Round(centerX - newW / 2.0);
        int newY = (int)Math.Round(centerY - newH / 2.0);

        Win32.SetWindowPos(
            hwnd,
            Topmost ? Win32.HWND_TOPMOST : IntPtr.Zero,
            newX, newY, newW, newH,
            Win32.SWP_NOACTIVATE | (Topmost ? 0u : Win32.SWP_NOZORDER));
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_isCustomMaximized)
                RestoreFromMaximized(recenterAtCursor: false);
            else
                Close();
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.C)
        {
            ScreenCaptureService.CopyToClipboard(_image);
            ShowHud("已复制");
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.S)
        {
            ScreenCaptureService.SaveImageWithDialog(_image, _settings, this);
            e.Handled = true;
        }
    }

    private void ShowHud(string text)
    {
        HudText.Text = text;
        HudBadge.Visibility = Visibility.Visible;
        _hudTimer.Stop();
        _hudTimer.Start();
    }

    private static bool IsButtonAncestor(DependencyObject? dep)
    {
        while (dep is not null)
        {
            if (dep is System.Windows.Controls.Button)
                return true;
            dep = VisualTreeHelper.GetParent(dep);
        }
        return false;
    }
}
