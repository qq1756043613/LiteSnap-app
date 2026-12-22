using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using LiteSnap.Models;
using LiteSnap.Native;

namespace LiteSnap.Services;

public sealed class WeChatDetector
{
    private const int ProbeHotkeyId = 0x5743; // 'WC'
    private volatile bool _lastLoggedInState;
    private long _lastCheckTicks;

    public bool IsWeChatScreenshotActive(HotkeySpec hotkey, bool forceRefresh = false)
    {
        var now = Environment.TickCount64;
        if (!forceRefresh && now - Volatile.Read(ref _lastCheckTicks) < 600)
        {
            return _lastLoggedInState;
        }

        bool active = ComputeState(hotkey);
        _lastLoggedInState = active;
        Volatile.Write(ref _lastCheckTicks, now);
        return active;
    }

    public string GetStatusDescription(HotkeySpec primaryHotkey, bool yieldEnabled)
    {
        if (!yieldEnabled)
            return $"已关闭微信让位（{primaryHotkey.FormatDisplay()} 始终由 LiteSnap 接管）";

        bool wechatActive = IsWeChatScreenshotActive(primaryHotkey, forceRefresh: true);
        if (wechatActive)
            return $"检测到微信已登录（{primaryHotkey.FormatDisplay()} 优先交给微信截图）";

        bool processRunning = GetWeChatProcessIds().Count > 0;
        if (processRunning)
            return $"检测到微信进程但尚未登录或未占用热键（{primaryHotkey.FormatDisplay()} 由 LiteSnap 接管）";

        return $"未检测到运行中的微信（{primaryHotkey.FormatDisplay()} 由 LiteSnap 接管）";
    }

    private static bool ComputeState(HotkeySpec hotkey)
    {
        var pids = GetWeChatProcessIds();
        if (pids.Count == 0)
            return false;

        // Ground-truth check: if WeChat is running AND our target hotkey (default Alt+A)
        // is already registered in Windows by another process (WeChat registers Alt+A upon login,
        // and unregisters it on logout/exit), then WeChat screenshot is definitely active.
        if (hotkey.VirtualKey != 0)
        {
            bool registeredByOther = IsHotkeyClaimedBySystem(hotkey);
            if (registeredByOther)
                return true;

            // If Alt+A is NOT claimed while Weixin/WeChat process exists, the user is either
            // still on the QR login window or disabled WeChat's Alt+A hotkey -> LiteSnap can take over.
            if (hotkey.IsAltA)
                return false;
        }

        // Fallback window heuristic if the user changed PrimaryHotkey away from Alt+A
        return HasLoggedInWeChatWindow(pids);
    }

    private static HashSet<uint> GetWeChatProcessIds()
    {
        var result = new HashSet<uint>();
        try
        {
            foreach (var name in new[] { "Weixin", "WeChat" })
            {
                var procs = Process.GetProcessesByName(name);
                foreach (var p in procs)
                {
                    try
                    {
                        result.Add((uint)p.Id);
                    }
                    finally
                    {
                        p.Dispose();
                    }
                }
            }
        }
        catch
        {
            // Ignore transient process enumeration errors.
        }
        return result;
    }

    private static bool IsHotkeyClaimedBySystem(HotkeySpec hotkey)
    {
        uint mods = hotkey.ToWin32Modifiers();
        uint vk = (uint)hotkey.VirtualKey;
        if (Win32.RegisterHotKey(IntPtr.Zero, ProbeHotkeyId, mods, vk))
        {
            Win32.UnregisterHotKey(IntPtr.Zero, ProbeHotkeyId);
            return false;
        }

        int err = Marshal.GetLastWin32Error();
        return err == Win32.ERROR_HOTKEY_ALREADY_REGISTERED;
    }

    private static bool HasLoggedInWeChatWindow(HashSet<uint> pids)
    {
        bool found = false;
        var cls = new StringBuilder(128);
        var title = new StringBuilder(128);

        Win32.EnumWindows((hWnd, _) =>
        {
            Win32.GetWindowThreadProcessId(hWnd, out uint pid);
            if (!pids.Contains(pid))
                return true;

            cls.Clear();
            title.Clear();
            Win32.GetClassName(hWnd, cls, cls.Capacity);
            Win32.GetWindowText(hWnd, title, title.Capacity);
            var clsStr = cls.ToString();
            var titleStr = title.ToString();

            // Classic WeChat 3.x main window class
            if (clsStr.Equals("WeChatMainWndForPC", StringComparison.OrdinalIgnoreCase))
            {
                found = true;
                return false;
            }

            // WeChat 4.x (Weixin.exe) tray message window or wide main chat window
            if (clsStr.Contains("WxTrayIconMessageWindow", StringComparison.OrdinalIgnoreCase)
                || titleStr.Equals("WxTrayIconMessageWindow", StringComparison.OrdinalIgnoreCase))
            {
                found = true;
                return false;
            }

            if (Win32.IsWindowVisible(hWnd)
                && (titleStr == "微信" || titleStr == "WeChat")
                && Win32.GetWindowRect(hWnd, out var rect)
                && rect.Width >= 520 && rect.Height >= 400)
            {
                found = true;
                return false;
            }

            return true;
        }, IntPtr.Zero);

        return found;
    }
}
