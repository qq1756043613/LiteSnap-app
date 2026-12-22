using System.Drawing;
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
using WpfPoint = System.Windows.Point;
using WpfCursors = System.Windows.Input.Cursors;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfButton = System.Windows.Controls.Button;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace LiteSnap.Views;

public enum CaptureFinishAction
{
    Cancelled,
    CopiedToClipboard,
    SavedToFile,
    PinOnTop,
    StartLongCapture
}

public sealed record CaptureSessionResult(
    CaptureFinishAction Action,
    BitmapSource? FinalImage,
    Win32.RECT PhysicalSelectionRect);

public partial class CaptureOverlayWindow : Window
{
    private enum InteractionMode
    {
        HoverDetect,
        DrawingSelection,
        SelectedIdle,
        MovingSelection,
        ResizingSelection,
        DrawingAnnotation
    }

    private enum ResizeHandle
    {
        None, NW, N, NE, E, SE, S, SW, W
    }

    private readonly ScreenSnapshot _snapshot;
    private readonly WindowDetectorService _windowDetector;
    private readonly MosaicCache _mosaicCache;
    private readonly AppSettings _settings;

    private readonly List<AnnotationItem> _annotations = new();
    private readonly Stack<AnnotationItem> _redoStack = new();
    private AnnotationItem? _inProgressAnnotation;

    private InteractionMode _mode = InteractionMode.HoverDetect;
    private ResizeHandle _activeHandle = ResizeHandle.None;
    private AnnotationTool _activeTool = AnnotationTool.None;

    private WpfColor _currentColor = WpfColor.FromRgb(0xFA, 0x51, 0x51);
    private int _currentSizeIndex = 1; // 0=Small, 1=Medium, 2=Large
    private bool _mosaicIsBlur = false;
    private bool _showHexColor = true;

    // Selection in physical pixels relative to virtual desktop origin (0..vw, 0..vh)
    private Rect _selection = Rect.Empty;
    private Rect _hoverRect = Rect.Empty;
    private WpfPoint _dragOrigin;
    private Rect _dragStartSelection;
    private bool _movedEnoughForDrag;

    private BitmapSource? _backgroundSource;
    private double _windowDpiScaleX = 1.0;
    private double _windowDpiScaleY = 1.0;
    private readonly DispatcherTimer _toastTimer;

    public CaptureSessionResult Result { get; private set; } = new(CaptureFinishAction.Cancelled, null, default);

    public CaptureOverlayWindow(ScreenSnapshot snapshot, WindowDetectorService windowDetector, AppSettings settings)
    {
        InitializeComponent();

        _snapshot = snapshot;
        _windowDetector = windowDetector;
        _settings = settings;
        _mosaicCache = new MosaicCache(snapshot.Bitmap);

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBadge.Visibility = Visibility.Collapsed;
        };

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closed += OnClosed;

        MouseDown += OnCanvasMouseDown;
        MouseMove += OnCanvasMouseMove;
        MouseUp += OnCanvasMouseUp;
        KeyDown += OnOverlayKeyDown;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var source = HwndSource.FromHwnd(hwnd);
        source?.AddHook(WndProc);

        // Position window across the entire physical virtual desktop 1:1 across all monitors
        var vb = _snapshot.VirtualBounds;
        Win32.SetWindowPos(
            hwnd,
            Win32.HWND_TOPMOST,
            vb.Left,
            vb.Top,
            vb.Width,
            vb.Height,
            Win32.SWP_SHOWWINDOW);

        ApplyPhysicalPixelTransform();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32.WM_DPICHANGED)
        {
            // Keep our exact physical virtual-desktop bounds; do not let Windows resize us to a single monitor
            var vb = _snapshot.VirtualBounds;
            Win32.SetWindowPos(hwnd, Win32.HWND_TOPMOST, vb.Left, vb.Top, vb.Width, vb.Height, Win32.SWP_NOACTIVATE);
            Dispatcher.BeginInvoke(ApplyPhysicalPixelTransform);
            handled = true;
            return IntPtr.Zero;
        }
        return IntPtr.Zero;
    }

    private void ApplyPhysicalPixelTransform()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        _windowDpiScaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        _windowDpiScaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        int vw = _snapshot.VirtualBounds.Width;
        int vh = _snapshot.VirtualBounds.Height;

        RootCanvas.Width = vw;
        RootCanvas.Height = vh;
        RootCanvas.LayoutTransform = new ScaleTransform(1.0 / _windowDpiScaleX, 1.0 / _windowDpiScaleY);

        BackgroundImage.Width = vw;
        BackgroundImage.Height = vh;
        AnnotationLayerImage.Width = vw;
        AnnotationLayerImage.Height = vh;

        UpdateDimMask();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _backgroundSource = ScreenCaptureService.ToBitmapSource(_snapshot.Bitmap);
        BackgroundImage.Source = _backgroundSource;
        ApplyPhysicalPixelTransform();

        Activate();
        Focus();
        Win32.SetForegroundWindow(new WindowInteropHelper(this).Handle);

        // Initialize hover detection & magnifier immediately at current cursor location
        if (Win32.GetCursorPos(out var pt))
        {
            var local = new WpfPoint(pt.X - _snapshot.VirtualBounds.Left, pt.Y - _snapshot.VirtualBounds.Top);
            UpdateHoverWindow(local);
            UpdateMagnifier(local);
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _toastTimer.Stop();
        _mosaicCache.Dispose();
    }

    private WpfPoint GetPhysicalCursorLocalPoint(MouseEventArgs e)
    {
        // Prefer Win32 physical GetCursorPos so coordinates are 100% immune to any mixed-DPI WPF rounding
        if (Win32.GetCursorPos(out var pt))
        {
            return new WpfPoint(pt.X - _snapshot.VirtualBounds.Left, pt.Y - _snapshot.VirtualBounds.Top);
        }
        return e.GetPosition(RootCanvas);
    }

    private void OnCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Ignore clicks on floating toolbar or active text box
        if (IsInsideInteractiveUi(e.OriginalSource as DependencyObject))
            return;

        if (InlineTextBox.Visibility == Visibility.Visible)
        {
            CommitInlineTextBox();
        }

        if (e.ChangedButton == MouseButton.Right)
        {
            if (_mode == InteractionMode.HoverDetect)
            {
                FinishWithAction(CaptureFinishAction.Cancelled);
            }
            else
            {
                // Right click while selected resets back to hover mode (just like WeChat!)
                ResetToHoverMode();
            }
            e.Handled = true;
            return;
        }

        if (e.ChangedButton != MouseButton.Left)
            return;

        var pos = GetPhysicalCursorLocalPoint(e);

        if (_mode == InteractionMode.HoverDetect)
        {
            _dragOrigin = pos;
            _movedEnoughForDrag = false;
            _mode = InteractionMode.DrawingSelection;
            CaptureMouse();
            return;
        }

        if (_mode == InteractionMode.SelectedIdle)
        {
            // Double-click inside selection finishes & copies directly to clipboard (like WeChat!)
            if (e.ClickCount == 2 && _activeTool == AnnotationTool.None && _selection.Contains(pos))
            {
                FinishWithAction(CaptureFinishAction.CopiedToClipboard);
                return;
            }

            // If an annotation tool is active and click is inside selection, draw annotation
            if (_activeTool != AnnotationTool.None && _selection.Contains(pos))
            {
                if (_activeTool == AnnotationTool.Text)
                {
                    OpenInlineTextBox(pos);
                    return;
                }

                StartDrawingAnnotation(pos);
                CaptureMouse();
                return;
            }

            // Check resize handles first (when no annotation tool active, or even when clicking border handles)
            var handle = HitTestResizeHandle(pos);
            if (handle != ResizeHandle.None)
            {
                _activeHandle = handle;
                _dragOrigin = pos;
                _dragStartSelection = _selection;
                _mode = InteractionMode.ResizingSelection;
                ToolbarContainer.Visibility = Visibility.Collapsed;
                CaptureMouse();
                return;
            }

            // Move selection when dragging inside selection without active annotation tool
            if (_activeTool == AnnotationTool.None && _selection.Contains(pos))
            {
                _dragOrigin = pos;
                _dragStartSelection = _selection;
                _mode = InteractionMode.MovingSelection;
                ToolbarContainer.Visibility = Visibility.Collapsed;
                CaptureMouse();
                return;
            }
        }
    }

    private void OnCanvasMouseMove(object sender, MouseEventArgs e)
    {
        var pos = GetPhysicalCursorLocalPoint(e);

        switch (_mode)
        {
            case InteractionMode.HoverDetect:
                UpdateHoverWindow(pos);
                UpdateMagnifier(pos);
                break;

            case InteractionMode.DrawingSelection:
                if (Math.Abs(pos.X - _dragOrigin.X) > 3 || Math.Abs(pos.Y - _dragOrigin.Y) > 3)
                {
                    _movedEnoughForDrag = true;
                    HoverRectBorder.Visibility = Visibility.Collapsed;
                    _selection = ClampRectToVirtual(MakeRect(_dragOrigin, pos));
                    UpdateSelectionVisuals(showToolbar: false);
                }
                UpdateMagnifier(pos);
                break;

            case InteractionMode.MovingSelection:
                var dx = pos.X - _dragOrigin.X;
                var dy = pos.Y - _dragOrigin.Y;
                double maxW = _snapshot.VirtualBounds.Width;
                double maxH = _snapshot.VirtualBounds.Height;
                double nx = Math.Clamp(_dragStartSelection.X + dx, 0, Math.Max(0, maxW - _dragStartSelection.Width));
                double ny = Math.Clamp(_dragStartSelection.Y + dy, 0, Math.Max(0, maxH - _dragStartSelection.Height));
                _selection = new Rect(Math.Round(nx), Math.Round(ny), _dragStartSelection.Width, _dragStartSelection.Height);
                UpdateSelectionVisuals(showToolbar: false);
                break;

            case InteractionMode.ResizingSelection:
                _selection = ComputeResizedRect(_dragStartSelection, _activeHandle, pos);
                UpdateSelectionVisuals(showToolbar: false);
                UpdateMagnifier(pos);
                break;

            case InteractionMode.DrawingAnnotation:
                UpdateInProgressAnnotation(ClampPointToRect(pos, _selection));
                break;

            case InteractionMode.SelectedIdle:
                UpdateCursorForSelectedIdle(pos);
                break;
        }
    }

    private void OnCanvasMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;

        if (_mode == InteractionMode.DrawingSelection)
        {
            ReleaseMouseCapture();
            if (!_movedEnoughForDrag && !_hoverRect.IsEmpty && _hoverRect.Width >= 8 && _hoverRect.Height >= 8)
            {
                // Single click selected the auto-detected window/control!
                _selection = _hoverRect;
            }

            if (_selection.IsEmpty || _selection.Width < 4 || _selection.Height < 4)
            {
                ResetToHoverMode();
                return;
            }

            HoverRectBorder.Visibility = Visibility.Collapsed;
            MagnifierPanel.Visibility = Visibility.Collapsed;
            _mode = InteractionMode.SelectedIdle;
            UpdateSelectionVisuals(showToolbar: true);
        }
        else if (_mode == InteractionMode.MovingSelection || _mode == InteractionMode.ResizingSelection)
        {
            ReleaseMouseCapture();
            MagnifierPanel.Visibility = Visibility.Collapsed;
            _activeHandle = ResizeHandle.None;
            _mode = InteractionMode.SelectedIdle;
            UpdateSelectionVisuals(showToolbar: true);
        }
        else if (_mode == InteractionMode.DrawingAnnotation)
        {
            ReleaseMouseCapture();
            CommitInProgressAnnotation();
            _mode = InteractionMode.SelectedIdle;
        }
    }

    private void OnOverlayKeyDown(object sender, KeyEventArgs e)
    {
        if (InlineTextBox.Visibility == Visibility.Visible)
            return;

        if (e.Key == Key.Escape)
        {
            FinishWithAction(CaptureFinishAction.Cancelled);
            e.Handled = true;
            return;
        }

        // Shift toggles RGB / HEX in magnifier
        if ((e.Key == Key.LeftShift || e.Key == Key.RightShift) && MagnifierPanel.Visibility == Visibility.Visible)
        {
            _showHexColor = !_showHexColor;
            if (Win32.GetCursorPos(out var pt))
            {
                UpdateMagnifier(new WpfPoint(pt.X - _snapshot.VirtualBounds.Left, pt.Y - _snapshot.VirtualBounds.Top));
            }
            e.Handled = true;
            return;
        }

        // C copies current pixel color when magnifier is visible
        if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.None && MagnifierPanel.Visibility == Visibility.Visible)
        {
            var colorText = MagnifierColorText.Text;
            if (!string.IsNullOrWhiteSpace(colorText))
            {
                try { System.Windows.Clipboard.SetText(colorText); } catch { }
                ShowToast($"已复制色值 {colorText}");
            }
            e.Handled = true;
            return;
        }

        if (_mode != InteractionMode.SelectedIdle)
            return;

        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (e.Key == Key.Z) { Undo(); e.Handled = true; return; }
            if (e.Key == Key.Y) { Redo(); e.Handled = true; return; }
            if (e.Key == Key.S) { FinishWithAction(CaptureFinishAction.SavedToFile); e.Handled = true; return; }
            if (e.Key == Key.C) { FinishWithAction(CaptureFinishAction.CopiedToClipboard); e.Handled = true; return; }
        }

        if (e.Key == Key.Enter)
        {
            FinishWithAction(CaptureFinishAction.CopiedToClipboard);
            e.Handled = true;
            return;
        }

        // 1px arrow-key nudge of selection when no annotation tool is active
        if (_activeTool == AnnotationTool.None)
        {
            double dx = 0, dy = 0;
            if (e.Key == Key.Left) dx = -1;
            else if (e.Key == Key.Right) dx = 1;
            else if (e.Key == Key.Up) dy = -1;
            else if (e.Key == Key.Down) dy = 1;

            if (dx != 0 || dy != 0)
            {
                double nx = Math.Clamp(_selection.X + dx, 0, _snapshot.VirtualBounds.Width - _selection.Width);
                double ny = Math.Clamp(_selection.Y + dy, 0, _snapshot.VirtualBounds.Height - _selection.Height);
                _selection = new Rect(nx, ny, _selection.Width, _selection.Height);
                UpdateSelectionVisuals(showToolbar: true);
                e.Handled = true;
                return;
            }
        }

        // Number shortcuts 1..6 for annotation tools
        switch (e.Key)
        {
            case Key.D1: ToggleTool(AnnotationTool.Rectangle); break;
            case Key.D2: ToggleTool(AnnotationTool.Ellipse); break;
            case Key.D3: ToggleTool(AnnotationTool.Arrow); break;
            case Key.D4: ToggleTool(AnnotationTool.Brush); break;
            case Key.D5: ToggleTool(AnnotationTool.Mosaic); break;
            case Key.D6: ToggleTool(AnnotationTool.Text); break;
        }
    }

    private void UpdateHoverWindow(WpfPoint localPos)
    {
        int physX = (int)Math.Round(localPos.X) + _snapshot.VirtualBounds.Left;
        int physY = (int)Math.Round(localPos.Y) + _snapshot.VirtualBounds.Top;
        var winRect = _windowDetector.HitTest(physX, physY);

        double lx = winRect.Left - _snapshot.VirtualBounds.Left;
        double ly = winRect.Top - _snapshot.VirtualBounds.Top;
        _hoverRect = ClampRectToVirtual(new Rect(lx, ly, winRect.Width, winRect.Height));

        Canvas.SetLeft(HoverRectBorder, _hoverRect.X);
        Canvas.SetTop(HoverRectBorder, _hoverRect.Y);
        HoverRectBorder.Width = _hoverRect.Width;
        HoverRectBorder.Height = _hoverRect.Height;
        HoverRectBorder.Visibility = Visibility.Visible;

        UpdateDimMask(_hoverRect);
        UpdateSizeBadge(_hoverRect);
    }

    private void UpdateMagnifier(WpfPoint localPos)
    {
        int px = Math.Clamp((int)Math.Round(localPos.X), 0, _snapshot.Bitmap.Width - 1);
        int py = Math.Clamp((int)Math.Round(localPos.Y), 0, _snapshot.Bitmap.Height - 1);

        // Extract 15x11 pixels around cursor for crisp magnifier preview
        const int halfW = 7;
        const int halfH = 5;
        int sampleW = halfW * 2 + 1;
        int sampleH = halfH * 2 + 1;

        using var patch = new Bitmap(sampleW, sampleH, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(patch))
        {
            g.Clear(System.Drawing.Color.Black);
            int srcX = Math.Max(0, px - halfW);
            int srcY = Math.Max(0, py - halfH);
            int srcR = Math.Min(_snapshot.Bitmap.Width, px + halfW + 1);
            int srcB = Math.Min(_snapshot.Bitmap.Height, py + halfH + 1);
            int dstX = srcX - (px - halfW);
            int dstY = srcY - (py - halfH);
            g.DrawImage(
                _snapshot.Bitmap,
                new Rectangle(dstX, dstY, srcR - srcX, srcB - srcY),
                new Rectangle(srcX, srcY, srcR - srcX, srcB - srcY),
                GraphicsUnit.Pixel);
        }

        MagnifierImage.Source = ScreenCaptureService.ToBitmapSource(patch);

        var c = _snapshot.Bitmap.GetPixel(px, py);
        MagnifierColorSwatch.Background = new SolidColorBrush(WpfColor.FromRgb(c.R, c.G, c.B));
        MagnifierColorText.Text = _showHexColor
            ? $"#{c.R:X2}{c.G:X2}{c.B:X2}"
            : $"RGB({c.R},{c.G},{c.B})";

        if (_mode == InteractionMode.DrawingSelection || _mode == InteractionMode.ResizingSelection)
        {
            MagnifierPosText.Text = $"{(int)_selection.Width} × {(int)_selection.Height}";
        }
        else
        {
            MagnifierPosText.Text = $"POS: {px + _snapshot.VirtualBounds.Left}, {py + _snapshot.VirtualBounds.Top}";
        }

        // Scale HUD to the DPI of the monitor where the cursor currently is
        int physX = px + _snapshot.VirtualBounds.Left;
        int physY = py + _snapshot.VirtualBounds.Top;
        double monScale = Win32.GetMonitorScaleAtPhysicalPoint(physX, physY);
        MagnifierPanel.LayoutTransform = new ScaleTransform(monScale, monScale);
        MagnifierPanel.Visibility = Visibility.Visible;

        var monBounds = Win32.GetMonitorBoundsAtPhysicalPoint(physX, physY);
        double monL = monBounds.Left - _snapshot.VirtualBounds.Left;
        double monT = monBounds.Top - _snapshot.VirtualBounds.Top;
        double monR = monBounds.Right - _snapshot.VirtualBounds.Left;
        double monB = monBounds.Bottom - _snapshot.VirtualBounds.Top;

        double panelW = 150 * monScale;
        double panelH = 172 * monScale;
        double offset = 22 * monScale;

        double left = localPos.X + offset;
        double top = localPos.Y + offset;
        if (left + panelW > monR - 8) left = localPos.X - panelW - offset;
        if (top + panelH > monB - 8) top = localPos.Y - panelH - offset;
        left = Math.Clamp(left, monL + 4, monR - panelW - 4);
        top = Math.Clamp(top, monT + 4, monB - panelH - 4);

        Canvas.SetLeft(MagnifierPanel, left);
        Canvas.SetTop(MagnifierPanel, top);
    }

    private void UpdateSelectionVisuals(bool showToolbar)
    {
        if (_selection.IsEmpty || _selection.Width < 1 || _selection.Height < 1)
        {
            SelectionVisuals.Visibility = Visibility.Collapsed;
            SizeBadge.Visibility = Visibility.Collapsed;
            ToolbarContainer.Visibility = Visibility.Collapsed;
            UpdateDimMask();
            return;
        }

        SelectionVisuals.Visibility = Visibility.Visible;
        Canvas.SetLeft(SelectionBorder, _selection.X);
        Canvas.SetTop(SelectionBorder, _selection.Y);
        SelectionBorder.Width = _selection.Width;
        SelectionBorder.Height = _selection.Height;

        PositionHandle(HandleNW, _selection.Left, _selection.Top);
        PositionHandle(HandleN, _selection.Left + _selection.Width / 2, _selection.Top);
        PositionHandle(HandleNE, _selection.Right, _selection.Top);
        PositionHandle(HandleE, _selection.Right, _selection.Top + _selection.Height / 2);
        PositionHandle(HandleSE, _selection.Right, _selection.Bottom);
        PositionHandle(HandleS, _selection.Left + _selection.Width / 2, _selection.Bottom);
        PositionHandle(HandleSW, _selection.Left, _selection.Bottom);
        PositionHandle(HandleW, _selection.Left, _selection.Top + _selection.Height / 2);

        UpdateDimMask(_selection);
        UpdateSizeBadge(_selection);
        RedrawAnnotationsLayer();

        if (showToolbar)
        {
            PositionToolbar();
        }
        else
        {
            ToolbarContainer.Visibility = Visibility.Collapsed;
        }
    }

    private static void PositionHandle(FrameworkElement handle, double cx, double cy)
    {
        Canvas.SetLeft(handle, cx - handle.Width / 2.0);
        Canvas.SetTop(handle, cy - handle.Height / 2.0);
    }

    private void UpdateDimMask(Rect? cutout = null)
    {
        var full = new RectangleGeometry(new Rect(0, 0, _snapshot.VirtualBounds.Width, _snapshot.VirtualBounds.Height));
        if (cutout is { IsEmpty: false, Width: >= 1, Height: >= 1 } r)
        {
            var hole = new RectangleGeometry(r);
            DimMaskPath.Data = new CombinedGeometry(GeometryCombineMode.Exclude, full, hole);
        }
        else
        {
            DimMaskPath.Data = full;
        }
    }

    private void UpdateSizeBadge(Rect r)
    {
        int physX = (int)Math.Round(r.X) + _snapshot.VirtualBounds.Left;
        int physY = (int)Math.Round(r.Y) + _snapshot.VirtualBounds.Top;
        double monScale = Win32.GetMonitorScaleAtPhysicalPoint(physX, physY);
        SizeBadge.LayoutTransform = new ScaleTransform(monScale, monScale);

        SizeBadgeText.Text = $"{(int)Math.Round(r.Width)} × {(int)Math.Round(r.Height)}";
        SizeBadge.Visibility = Visibility.Visible;

        var monBounds = Win32.GetMonitorBoundsAtPhysicalPoint(physX, physY);
        double monT = monBounds.Top - _snapshot.VirtualBounds.Top;
        double badgeH = 26 * monScale;

        double top = r.Top - badgeH - 6 * monScale;
        if (top < monT + 4) top = r.Top + 6 * monScale;

        Canvas.SetLeft(SizeBadge, r.Left);
        Canvas.SetTop(SizeBadge, top);
    }

    private void PositionToolbar()
    {
        int anchorPhysX = (int)Math.Round(_selection.Right - 1) + _snapshot.VirtualBounds.Left;
        int anchorPhysY = (int)Math.Round(_selection.Bottom - 1) + _snapshot.VirtualBounds.Top;
        double monScale = Win32.GetMonitorScaleAtPhysicalPoint(anchorPhysX, anchorPhysY);

        ToolbarContainer.LayoutTransform = new ScaleTransform(monScale, monScale);
        ToolbarContainer.Visibility = Visibility.Visible;
        ToolbarContainer.UpdateLayout();

        var monBounds = Win32.GetMonitorBoundsAtPhysicalPoint(anchorPhysX, anchorPhysY);
        double monL = monBounds.Left - _snapshot.VirtualBounds.Left;
        double monT = monBounds.Top - _snapshot.VirtualBounds.Top;
        double monR = monBounds.Right - _snapshot.VirtualBounds.Left;
        double monB = monBounds.Bottom - _snapshot.VirtualBounds.Top;

        double tbW = ToolbarContainer.ActualWidth * monScale;
        double tbH = ToolbarContainer.ActualHeight * monScale;
        if (tbW < 100) tbW = 460 * monScale;
        if (tbH < 30) tbH = 44 * monScale;

        double margin = 8 * monScale;
        double left = _selection.Right - tbW;
        double top = _selection.Bottom + margin;

        // If doesn't fit below selection, try above selection; if still tight, place inside bottom-right
        if (top + tbH > monB - 6)
        {
            double aboveTop = _selection.Top - tbH - margin;
            top = aboveTop >= monT + 6 ? aboveTop : _selection.Bottom - tbH - margin;
        }

        left = Math.Clamp(left, monL + 6, Math.Max(monL + 6, monR - tbW - 6));
        top = Math.Clamp(top, monT + 6, Math.Max(monT + 6, monB - tbH - 6));

        Canvas.SetLeft(ToolbarContainer, left);
        Canvas.SetTop(ToolbarContainer, top);
    }

    private void ShowToast(string message)
    {
        if (Win32.GetCursorPos(out var pt))
        {
            double monScale = Win32.GetMonitorScaleAtPhysicalPoint(pt.X, pt.Y);
            ToastBadge.LayoutTransform = new ScaleTransform(monScale, monScale);
            Canvas.SetLeft(ToastBadge, pt.X - _snapshot.VirtualBounds.Left + 16);
            Canvas.SetTop(ToastBadge, pt.Y - _snapshot.VirtualBounds.Top - 34 * monScale);
        }
        ToastText.Text = message;
        ToastBadge.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void ResetToHoverMode()
    {
        _annotations.Clear();
        _redoStack.Clear();
        _inProgressAnnotation = null;
        _activeTool = AnnotationTool.None;
        UpdateToolButtonVisuals();
        UpdateUndoRedoButtons();
        InlineTextBox.Visibility = Visibility.Collapsed;
        _selection = Rect.Empty;
        AnnotationLayerImage.Source = null;
        SelectionVisuals.Visibility = Visibility.Collapsed;
        ToolbarContainer.Visibility = Visibility.Collapsed;
        SubOptionsBorder.Visibility = Visibility.Collapsed;
        _mode = InteractionMode.HoverDetect;
        Cursor = WpfCursors.Cross;

        if (Win32.GetCursorPos(out var pt))
        {
            var local = new WpfPoint(pt.X - _snapshot.VirtualBounds.Left, pt.Y - _snapshot.VirtualBounds.Top);
            UpdateHoverWindow(local);
            UpdateMagnifier(local);
        }
    }

    // ==================== Annotations ====================

    private double CurrentStrokeThickness => _currentSizeIndex switch { 0 => 2.0, 2 => 6.0, _ => 3.5 };
    private double CurrentTextFontSize => _currentSizeIndex switch { 0 => 15.0, 2 => 28.0, _ => 20.0 };
    private int CurrentMosaicBlockSize => _currentSizeIndex switch { 0 => 8, 2 => 20, _ => 13 };
    private double CurrentMosaicBrushDiameter => _currentSizeIndex switch { 0 => 14.0, 2 => 34.0, _ => 22.0 };

    private void StartDrawingAnnotation(WpfPoint pos)
    {
        _mode = InteractionMode.DrawingAnnotation;
        _inProgressAnnotation = _activeTool switch
        {
            AnnotationTool.Rectangle => new RectangleAnnotation
            {
                Color = _currentColor,
                Thickness = CurrentStrokeThickness,
                Start = pos,
                End = pos
            },
            AnnotationTool.Ellipse => new EllipseAnnotation
            {
                Color = _currentColor,
                Thickness = CurrentStrokeThickness,
                Start = pos,
                End = pos
            },
            AnnotationTool.Arrow => new ArrowAnnotation
            {
                Color = _currentColor,
                Thickness = CurrentStrokeThickness,
                Start = pos,
                End = pos
            },
            AnnotationTool.Brush => CreateBrush(pos),
            AnnotationTool.Mosaic => CreateMosaic(pos),
            _ => null
        };
        RedrawAnnotationsLayer();
    }

    private BrushAnnotation CreateBrush(WpfPoint start)
    {
        var b = new BrushAnnotation { Color = _currentColor, Thickness = CurrentStrokeThickness };
        b.Points.Add(start);
        return b;
    }

    private MosaicAnnotation CreateMosaic(WpfPoint start)
    {
        var m = new MosaicAnnotation
        {
            BlockSize = CurrentMosaicBlockSize,
            BrushDiameter = CurrentMosaicBrushDiameter,
            IsBlur = _mosaicIsBlur
        };
        m.Points.Add(start);
        return m;
    }

    private void UpdateInProgressAnnotation(WpfPoint pos)
    {
        if (_inProgressAnnotation is null) return;

        switch (_inProgressAnnotation)
        {
            case RectangleAnnotation r: r.End = pos; break;
            case EllipseAnnotation e: e.End = pos; break;
            case ArrowAnnotation a: a.End = pos; break;
            case BrushAnnotation b:
                if (b.Points.Count == 0 || (b.Points[^1] - pos).Length >= 2.0)
                    b.Points.Add(pos);
                break;
            case MosaicAnnotation m:
                if (m.Points.Count == 0 || (m.Points[^1] - pos).Length >= 2.5)
                    m.Points.Add(pos);
                break;
        }

        RedrawAnnotationsLayer();
    }

    private void CommitInProgressAnnotation()
    {
        if (_inProgressAnnotation is null) return;

        bool valid = _inProgressAnnotation switch
        {
            RectangleAnnotation r => r.GetRect().Width >= 3 || r.GetRect().Height >= 3,
            EllipseAnnotation e => e.GetRect().Width >= 3 || e.GetRect().Height >= 3,
            ArrowAnnotation a => (a.End - a.Start).Length >= 5,
            BrushAnnotation b => b.Points.Count >= 1,
            MosaicAnnotation m => m.Points.Count >= 1,
            _ => false
        };

        if (valid)
        {
            _annotations.Add(_inProgressAnnotation);
            _redoStack.Clear();
            UpdateUndoRedoButtons();
        }

        _inProgressAnnotation = null;
        RedrawAnnotationsLayer();
    }

    private void OpenInlineTextBox(WpfPoint pos)
    {
        InlineTextBox.Text = string.Empty;
        InlineTextBox.FontSize = CurrentTextFontSize;
        InlineTextBox.Foreground = new SolidColorBrush(_currentColor);
        InlineTextBox.MaxWidth = Math.Max(80, _selection.Right - pos.X - 4);
        Canvas.SetLeft(InlineTextBox, pos.X);
        Canvas.SetTop(InlineTextBox, pos.Y - 4);
        InlineTextBox.Visibility = Visibility.Visible;
        InlineTextBox.Focus();
    }

    private void InlineTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            InlineTextBox.Text = string.Empty;
            InlineTextBox.Visibility = Visibility.Collapsed;
            Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            CommitInlineTextBox();
            e.Handled = true;
        }
    }

    private void InlineTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        CommitInlineTextBox();
    }

    private void CommitInlineTextBox()
    {
        if (InlineTextBox.Visibility != Visibility.Visible) return;
        var text = InlineTextBox.Text;
        double left = Canvas.GetLeft(InlineTextBox) + 4;
        double top = Canvas.GetTop(InlineTextBox) + 2;
        InlineTextBox.Visibility = Visibility.Collapsed;

        if (!string.IsNullOrWhiteSpace(text))
        {
            _annotations.Add(new TextAnnotation
            {
                Text = text,
                Position = new WpfPoint(left, top),
                Color = _currentColor,
                FontSize = InlineTextBox.FontSize
            });
            _redoStack.Clear();
            UpdateUndoRedoButtons();
            RedrawAnnotationsLayer();
        }
        Focus();
    }

    private void RedrawAnnotationsLayer()
    {
        if (_selection.IsEmpty || (_annotations.Count == 0 && _inProgressAnnotation is null))
        {
            AnnotationLayerImage.Source = null;
            return;
        }

        var selInt = GetSelectionInt32Rect();
        if (selInt.Width <= 0 || selInt.Height <= 0) return;

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new TranslateTransform(-selInt.X, -selInt.Y));
            dc.PushClip(new RectangleGeometry(_selection));
            AnnotationRenderer.DrawAll(dc, _annotations, selInt, _mosaicCache);
            if (_inProgressAnnotation is not null)
            {
                AnnotationRenderer.DrawItem(dc, _inProgressAnnotation, selInt, _mosaicCache);
            }
            dc.Pop();
            dc.Pop();
        }

        var rtb = new RenderTargetBitmap(selInt.Width, selInt.Height, 96.0, 96.0, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();

        Canvas.SetLeft(AnnotationLayerImage, selInt.X);
        Canvas.SetTop(AnnotationLayerImage, selInt.Y);
        AnnotationLayerImage.Width = selInt.Width;
        AnnotationLayerImage.Height = selInt.Height;
        AnnotationLayerImage.Source = rtb;
    }

    private BitmapSource RenderFinalCroppedImage()
    {
        CommitInlineTextBox();
        var selInt = GetSelectionInt32Rect();

        using var croppedBmp = ScreenCaptureService.CropBitmap(_snapshot.Bitmap, selInt.X, selInt.Y, selInt.Width, selInt.Height);
        var croppedSrc = ScreenCaptureService.ToBitmapSource(croppedBmp);

        if (_annotations.Count == 0)
            return croppedSrc;

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(croppedSrc, new Rect(0, 0, selInt.Width, selInt.Height));
            dc.PushTransform(new TranslateTransform(-selInt.X, -selInt.Y));
            AnnotationRenderer.DrawAll(dc, _annotations, selInt, _mosaicCache);
            dc.Pop();
        }

        var rtb = new RenderTargetBitmap(selInt.Width, selInt.Height, 96.0, 96.0, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    private Int32Rect GetSelectionInt32Rect()
    {
        int x = Math.Clamp((int)Math.Round(_selection.X), 0, Math.Max(0, _snapshot.Bitmap.Width - 1));
        int y = Math.Clamp((int)Math.Round(_selection.Y), 0, Math.Max(0, _snapshot.Bitmap.Height - 1));
        int w = Math.Clamp((int)Math.Round(_selection.Width), 1, _snapshot.Bitmap.Width - x);
        int h = Math.Clamp((int)Math.Round(_selection.Height), 1, _snapshot.Bitmap.Height - y);
        return new Int32Rect(x, y, w, h);
    }

    private Win32.RECT GetPhysicalSelectionRect()
    {
        var r = GetSelectionInt32Rect();
        return new Win32.RECT
        {
            Left = _snapshot.VirtualBounds.Left + r.X,
            Top = _snapshot.VirtualBounds.Top + r.Y,
            Right = _snapshot.VirtualBounds.Left + r.X + r.Width,
            Bottom = _snapshot.VirtualBounds.Top + r.Y + r.Height
        };
    }

    private void FinishWithAction(CaptureFinishAction action)
    {
        if (action == CaptureFinishAction.Cancelled)
        {
            Result = new CaptureSessionResult(CaptureFinishAction.Cancelled, null, default);
            Close();
            return;
        }

        if (_selection.IsEmpty || _selection.Width < 2 || _selection.Height < 2)
        {
            Result = new CaptureSessionResult(CaptureFinishAction.Cancelled, null, default);
            Close();
            return;
        }

        var physRect = GetPhysicalSelectionRect();
        BitmapSource? finalImage = action == CaptureFinishAction.StartLongCapture
            ? null
            : RenderFinalCroppedImage();

        Result = new CaptureSessionResult(action, finalImage, physRect);
        Close();
    }

    // ==================== Toolbar Event Handlers ====================

    private void ToolButton_Click(object sender, RoutedEventArgs e)
    {
        CommitInlineTextBox();
        if (sender is WpfButton btn && btn.Tag is string tag && Enum.TryParse<AnnotationTool>(tag, out var tool))
        {
            ToggleTool(tool);
        }
    }

    private void ToggleTool(AnnotationTool tool)
    {
        _activeTool = _activeTool == tool ? AnnotationTool.None : tool;
        UpdateToolButtonVisuals();
        PositionToolbar();
    }

    private void UpdateToolButtonVisuals()
    {
        var activeBg = new SolidColorBrush(WpfColor.FromRgb(0xE6, 0xE9, 0xEE));
        var activeFg = new SolidColorBrush(WpfColor.FromRgb(0x1F, 0x23, 0x29));
        var normalFg = new SolidColorBrush(WpfColor.FromRgb(0x4B, 0x55, 0x63));

        void SetState(WpfButton btn, AnnotationTool t)
        {
            bool active = _activeTool == t;
            btn.Background = active ? activeBg : WpfBrushes.Transparent;
            btn.Foreground = active ? activeFg : normalFg;
        }

        SetState(BtnRect, AnnotationTool.Rectangle);
        SetState(BtnEllipse, AnnotationTool.Ellipse);
        SetState(BtnArrow, AnnotationTool.Arrow);
        SetState(BtnBrush, AnnotationTool.Brush);
        SetState(BtnMosaic, AnnotationTool.Mosaic);
        SetState(BtnText, AnnotationTool.Text);

        if (_activeTool == AnnotationTool.None)
        {
            SubOptionsBorder.Visibility = Visibility.Collapsed;
        }
        else
        {
            SubOptionsBorder.Visibility = Visibility.Visible;
            bool isMosaic = _activeTool == AnnotationTool.Mosaic;
            ColorSwatchesPanel.Visibility = isMosaic ? Visibility.Collapsed : Visibility.Visible;
            MosaicModePanel.Visibility = isMosaic ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void SizeDot_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfButton btn || btn.Tag is not string tag) return;
        _currentSizeIndex = tag switch { "Small" => 0, "Large" => 2, _ => 1 };

        var active = new SolidColorBrush(WpfColor.FromRgb(0x1F, 0x23, 0x29));
        var inactive = new SolidColorBrush(WpfColor.FromRgb(0x9C, 0xA3, 0xAF));
        DotSmall.Fill = _currentSizeIndex == 0 ? active : inactive;
        DotMedium.Fill = _currentSizeIndex == 1 ? active : inactive;
        DotLarge.Fill = _currentSizeIndex == 2 ? active : inactive;

        if (InlineTextBox.Visibility == Visibility.Visible)
            InlineTextBox.FontSize = CurrentTextFontSize;
    }

    private void ColorSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfButton clicked || clicked.Background is not SolidColorBrush scb) return;
        _currentColor = scb.Color;

        foreach (var child in ColorSwatchesPanel.Children)
        {
            if (child is WpfButton b)
                b.Tag = ReferenceEquals(b, clicked) ? "Selected" : null;
        }

        if (InlineTextBox.Visibility == Visibility.Visible)
            InlineTextBox.Foreground = new SolidColorBrush(_currentColor);
    }

    private void MosaicMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfButton btn || btn.Tag is not string tag) return;
        _mosaicIsBlur = tag == "Blur";

        var activeBg = new SolidColorBrush(WpfColor.FromRgb(0xEA, 0xED, 0xF1));
        var activeFg = new SolidColorBrush(WpfColor.FromRgb(0x1F, 0x23, 0x29));
        var activeBd = new SolidColorBrush(WpfColor.FromRgb(0x6B, 0x72, 0x80));
        var grayFg = new SolidColorBrush(WpfColor.FromRgb(0x55, 0x55, 0x55));
        var grayBd = new SolidColorBrush(WpfColor.FromRgb(0xCC, 0xCC, 0xCC));

        BtnMosaicPixel.Background = !_mosaicIsBlur ? activeBg : WpfBrushes.Transparent;
        BtnMosaicPixel.Foreground = !_mosaicIsBlur ? activeFg : grayFg;
        BtnMosaicPixel.BorderBrush = !_mosaicIsBlur ? activeBd : grayBd;

        BtnMosaicBlur.Background = _mosaicIsBlur ? activeBg : WpfBrushes.Transparent;
        BtnMosaicBlur.Foreground = _mosaicIsBlur ? activeFg : grayFg;
        BtnMosaicBlur.BorderBrush = _mosaicIsBlur ? activeBd : grayBd;
    }

    private void BtnUndo_Click(object sender, RoutedEventArgs e) => Undo();
    private void BtnRedo_Click(object sender, RoutedEventArgs e) => Redo();

    private void Undo()
    {
        CommitInlineTextBox();
        if (_annotations.Count == 0) return;
        var last = _annotations[^1];
        _annotations.RemoveAt(_annotations.Count - 1);
        _redoStack.Push(last);
        UpdateUndoRedoButtons();
        RedrawAnnotationsLayer();
    }

    private void Redo()
    {
        CommitInlineTextBox();
        if (_redoStack.Count == 0) return;
        _annotations.Add(_redoStack.Pop());
        UpdateUndoRedoButtons();
        RedrawAnnotationsLayer();
    }

    private void UpdateUndoRedoButtons()
    {
        BtnUndo.IsEnabled = _annotations.Count > 0;
        BtnRedo.IsEnabled = _redoStack.Count > 0;
    }

    private void BtnLongCapture_Click(object sender, RoutedEventArgs e) => FinishWithAction(CaptureFinishAction.StartLongCapture);
    private void BtnPin_Click(object sender, RoutedEventArgs e) => FinishWithAction(CaptureFinishAction.PinOnTop);
    private void BtnSave_Click(object sender, RoutedEventArgs e) => FinishWithAction(CaptureFinishAction.SavedToFile);
    private void BtnCancel_Click(object sender, RoutedEventArgs e) => FinishWithAction(CaptureFinishAction.Cancelled);
    private void BtnDone_Click(object sender, RoutedEventArgs e) => FinishWithAction(CaptureFinishAction.CopiedToClipboard);

    // ==================== Geometry / Hit-Testing Helpers ====================

    private ResizeHandle HitTestResizeHandle(WpfPoint pos)
    {
        const double hitRadius = 9.0;
        if (_selection.IsEmpty) return ResizeHandle.None;

        double l = _selection.Left, r = _selection.Right, t = _selection.Top, b = _selection.Bottom;
        double mx = l + _selection.Width / 2, my = t + _selection.Height / 2;

        if (Near(pos, l, t, hitRadius)) return ResizeHandle.NW;
        if (Near(pos, r, t, hitRadius)) return ResizeHandle.NE;
        if (Near(pos, r, b, hitRadius)) return ResizeHandle.SE;
        if (Near(pos, l, b, hitRadius)) return ResizeHandle.SW;
        if (Near(pos, mx, t, hitRadius) || (Math.Abs(pos.Y - t) <= 5 && pos.X > l && pos.X < r)) return ResizeHandle.N;
        if (Near(pos, mx, b, hitRadius) || (Math.Abs(pos.Y - b) <= 5 && pos.X > l && pos.X < r)) return ResizeHandle.S;
        if (Near(pos, l, my, hitRadius) || (Math.Abs(pos.X - l) <= 5 && pos.Y > t && pos.Y < b)) return ResizeHandle.W;
        if (Near(pos, r, my, hitRadius) || (Math.Abs(pos.X - r) <= 5 && pos.Y > t && pos.Y < b)) return ResizeHandle.E;

        return ResizeHandle.None;
    }

    private void UpdateCursorForSelectedIdle(WpfPoint pos)
    {
        var handle = HitTestResizeHandle(pos);
        if (handle != ResizeHandle.None)
        {
            Cursor = handle switch
            {
                ResizeHandle.NW or ResizeHandle.SE => WpfCursors.SizeNWSE,
                ResizeHandle.NE or ResizeHandle.SW => WpfCursors.SizeNESW,
                ResizeHandle.N or ResizeHandle.S => WpfCursors.SizeNS,
                ResizeHandle.E or ResizeHandle.W => WpfCursors.SizeWE,
                _ => WpfCursors.Arrow
            };
            return;
        }

        if (_selection.Contains(pos))
        {
            Cursor = _activeTool switch
            {
                AnnotationTool.None => WpfCursors.SizeAll,
                AnnotationTool.Text => WpfCursors.IBeam,
                _ => WpfCursors.Cross
            };
        }
        else
        {
            Cursor = WpfCursors.Arrow;
        }
    }

    private Rect ComputeResizedRect(Rect start, ResizeHandle handle, WpfPoint pos)
    {
        double l = start.Left, t = start.Top, r = start.Right, b = start.Bottom;
        double maxW = _snapshot.VirtualBounds.Width;
        double maxH = _snapshot.VirtualBounds.Height;
        double px = Math.Clamp(pos.X, 0, maxW);
        double py = Math.Clamp(pos.Y, 0, maxH);

        switch (handle)
        {
            case ResizeHandle.NW: l = px; t = py; break;
            case ResizeHandle.N:  t = py; break;
            case ResizeHandle.NE: r = px; t = py; break;
            case ResizeHandle.E:  r = px; break;
            case ResizeHandle.SE: r = px; b = py; break;
            case ResizeHandle.S:  b = py; break;
            case ResizeHandle.SW: l = px; b = py; break;
            case ResizeHandle.W:  l = px; break;
        }

        double x1 = Math.Min(l, r);
        double y1 = Math.Min(t, b);
        double x2 = Math.Max(l, r);
        double y2 = Math.Max(t, b);
        return new Rect(Math.Round(x1), Math.Round(y1), Math.Max(10, Math.Round(x2 - x1)), Math.Max(10, Math.Round(y2 - y1)));
    }

    private static bool Near(WpfPoint p, double x, double y, double radius)
        => Math.Abs(p.X - x) <= radius && Math.Abs(p.Y - y) <= radius;

    private static Rect MakeRect(WpfPoint a, WpfPoint b) => new(
        Math.Round(Math.Min(a.X, b.X)),
        Math.Round(Math.Min(a.Y, b.Y)),
        Math.Round(Math.Abs(b.X - a.X)),
        Math.Round(Math.Abs(b.Y - a.Y)));

    private Rect ClampRectToVirtual(Rect r)
    {
        double vw = _snapshot.VirtualBounds.Width;
        double vh = _snapshot.VirtualBounds.Height;
        double l = Math.Clamp(r.Left, 0, vw);
        double t = Math.Clamp(r.Top, 0, vh);
        double right = Math.Clamp(r.Right, 0, vw);
        double bottom = Math.Clamp(r.Bottom, 0, vh);
        return new Rect(l, t, Math.Max(0, right - l), Math.Max(0, bottom - t));
    }

    private static WpfPoint ClampPointToRect(WpfPoint p, Rect r) => new(
        Math.Clamp(p.X, r.Left, r.Right),
        Math.Clamp(p.Y, r.Top, r.Bottom));

    private bool IsInsideInteractiveUi(DependencyObject? source)
    {
        while (source is not null)
        {
            if (ReferenceEquals(source, ToolbarContainer) || ReferenceEquals(source, InlineTextBox))
                return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }
}
