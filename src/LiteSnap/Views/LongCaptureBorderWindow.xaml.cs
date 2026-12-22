using System.Windows;
using System.Windows.Interop;
using LiteSnap.Native;

namespace LiteSnap.Views;

public partial class LongCaptureBorderWindow : Window
{
    private readonly Win32.RECT _captureRect;
    private const int BorderPad = 4;

    public LongCaptureBorderWindow(Win32.RECT captureRect)
    {
        InitializeComponent();
        _captureRect = captureRect;
        SourceInitialized += OnSourceInitialized;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;

        // Make completely mouse-transparent & non-activating so scrolling goes straight to target window
        long exStyle = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE).ToInt64();
        exStyle |= Win32.WS_EX_TRANSPARENT | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE;
        Win32.SetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, new IntPtr(exStyle));

        // Frame sits strictly OUTSIDE the capture rect so it is never captured into the stitched image
        Win32.SetWindowPos(
            hwnd,
            Win32.HWND_TOPMOST,
            _captureRect.Left - BorderPad,
            _captureRect.Top - BorderPad,
            _captureRect.Width + BorderPad * 2,
            _captureRect.Height + BorderPad * 2,
            Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
    }
}
