using System.Diagnostics;
using System.Text;
using LiteSnap.Native;

namespace LiteSnap.Services;

public sealed record DetectedWindow(IntPtr Handle, Win32.RECT Bounds, List<Win32.RECT> Children);

public sealed class WindowDetectorService
{
    private readonly List<DetectedWindow> _windows = new();
    private Win32.RECT _virtualBounds;

    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow",
        "EdgeUiInputTopWndClass",
        "ForegroundStaging",
        "ApplicationManager_DesktopShellWindow",
        "TaskListThumbnailWnd"
    };

    public void CaptureWindowLayout(Win32.RECT virtualBounds)
    {
        _virtualBounds = virtualBounds;
        _windows.Clear();
        uint currentPid = (uint)Environment.ProcessId;
        var cls = new StringBuilder(128);

        Win32.EnumWindows((hWnd, _) =>
        {
            if (!Win32.IsWindowVisible(hWnd) || Win32.IsIconic(hWnd))
                return true;

            if (Win32.IsWindowCloaked(hWnd))
                return true;

            Win32.GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == currentPid)
                return true;

            cls.Clear();
            Win32.GetClassName(hWnd, cls, cls.Capacity);
            var clsName = cls.ToString();
            if (IgnoredClasses.Contains(clsName))
                return true;

            if (!Win32.TryGetExtendedWindowBounds(hWnd, out var rect))
                return true;

            // Clip to virtual screen
            var clipped = ClipToVirtual(rect, virtualBounds);
            if (clipped.Width < 24 || clipped.Height < 24)
                return true;

            var children = new List<Win32.RECT>();
            // Enumerate child controls for top 25 visible windows only to keep startup instant (<5ms)
            if (_windows.Count < 25)
            {
                Win32.EnumChildWindows(hWnd, (child, _) =>
                {
                    if (!Win32.IsWindowVisible(child))
                        return true;

                    if (Win32.GetWindowRect(child, out var cr))
                    {
                        var cc = ClipToVirtual(cr, clipped);
                        if (cc.Width >= 28 && cc.Height >= 28
                            && (cc.Width < clipped.Width - 6 || cc.Height < clipped.Height - 6))
                        {
                            children.Add(cc);
                        }
                    }
                    return children.Count < 60;
                }, IntPtr.Zero);
            }

            _windows.Add(new DetectedWindow(hWnd, clipped, children));
            return _windows.Count < 80;
        }, IntPtr.Zero);
    }

    public Win32.RECT HitTest(int physicalX, int physicalY)
    {
        foreach (var win in _windows)
        {
            if (!Contains(win.Bounds, physicalX, physicalY))
                continue;

            // Find smallest child control under cursor inside the topmost window
            Win32.RECT? bestChild = null;
            long bestArea = long.MaxValue;
            foreach (var child in win.Children)
            {
                if (Contains(child, physicalX, physicalY))
                {
                    long area = (long)child.Width * child.Height;
                    if (area < bestArea)
                    {
                        bestArea = area;
                        bestChild = child;
                    }
                }
            }

            return bestChild ?? win.Bounds;
        }

        // Fallback to the monitor containing the cursor
        return Win32.GetMonitorBoundsAtPhysicalPoint(physicalX, physicalY);
    }

    private static bool Contains(Win32.RECT r, int x, int y)
        => x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom;

    private static Win32.RECT ClipToVirtual(Win32.RECT r, Win32.RECT clip) => new()
    {
        Left = Math.Max(r.Left, clip.Left),
        Top = Math.Max(r.Top, clip.Top),
        Right = Math.Min(r.Right, clip.Right),
        Bottom = Math.Min(r.Bottom, clip.Bottom)
    };
}
