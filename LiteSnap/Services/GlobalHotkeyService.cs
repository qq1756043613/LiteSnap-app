using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using LiteSnap.Models;
using LiteSnap.Native;

namespace LiteSnap.Services;

public sealed class GlobalHotkeyService : IDisposable
{
    private readonly WeChatDetector _weChatDetector;
    private readonly Dispatcher _dispatcher;
    private readonly Win32.LowLevelKeyboardProc _hookProc;
    private readonly DispatcherTimer _refreshTimer;

    private IntPtr _hookHandle = IntPtr.Zero;
    private AppSettings _settings;
    private volatile bool _isPaused;
    private volatile bool _isEscapeInterceptEnabled;
    private long _lastTriggerTicks;

    public event Action? CaptureRequested;
    public event Action? EscapePressed;

    public GlobalHotkeyService(AppSettings settings, WeChatDetector weChatDetector, Dispatcher dispatcher)
    {
        _settings = settings;
        _weChatDetector = weChatDetector;
        _dispatcher = dispatcher;
        _hookProc = HookCallback;

        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(900)
        };
        _refreshTimer.Tick += (_, _) =>
        {
            if (_settings.YieldToWeChat)
            {
                _weChatDetector.IsWeChatScreenshotActive(_settings.PrimaryHotkey, forceRefresh: true);
            }
        };
    }

    public bool IsPaused
    {
        get => _isPaused;
        set => _isPaused = value;
    }

    public bool IsEscapeInterceptEnabled
    {
        get => _isEscapeInterceptEnabled;
        set => _isEscapeInterceptEnabled = value;
    }

    public void UpdateSettings(AppSettings settings)
    {
        _settings = settings;
        if (_settings.YieldToWeChat)
        {
            _weChatDetector.IsWeChatScreenshotActive(_settings.PrimaryHotkey, forceRefresh: true);
        }
    }

    public void Start()
    {
        if (_hookHandle != IntPtr.Zero) return;

        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        IntPtr hMod = Win32.GetModuleHandle(curModule?.ModuleName);
        _hookHandle = Win32.SetWindowsHookEx(Win32.WH_KEYBOARD_LL, _hookProc, hMod, 0);

        if (_settings.YieldToWeChat)
        {
            _weChatDetector.IsWeChatScreenshotActive(_settings.PrimaryHotkey, forceRefresh: true);
        }
        _refreshTimer.Start();
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            if (msg == Win32.WM_KEYDOWN || msg == Win32.WM_SYSKEYDOWN)
            {
                var kbd = Marshal.PtrToStructure<Win32.KBDLLHOOKSTRUCT>(lParam);
                int vk = (int)kbd.vkCode;

                // Optional Escape interception during mouse-transparent Long Capture mode
                if (_isEscapeInterceptEnabled && vk == Win32.VK_ESCAPE)
                {
                    _dispatcher.BeginInvoke(() => EscapePressed?.Invoke());
                    return new IntPtr(1);
                }

                if (!_isPaused && !IsModifierKey(vk))
                {
                    bool ctrl = Win32.IsKeyDown(Win32.VK_CONTROL);
                    bool alt = Win32.IsKeyDown(Win32.VK_MENU) || (kbd.flags & 0x20) != 0;
                    bool shift = Win32.IsKeyDown(Win32.VK_SHIFT);
                    bool win = Win32.IsKeyDown(Win32.VK_LWIN) || Win32.IsKeyDown(Win32.VK_RWIN);

                    // 1. Check Fallback Hotkey first (always invokes LiteSnap even if WeChat is logged in)
                    if (_settings.FallbackHotkey.Matches(ctrl, alt, shift, win, vk))
                    {
                        TriggerCaptureDebounced();
                        return new IntPtr(1);
                    }

                    // 2. Check Primary Hotkey (default Alt+A, yields cleanly to logged-in WeChat)
                    if (_settings.PrimaryHotkey.Matches(ctrl, alt, shift, win, vk))
                    {
                        bool shouldYield = _settings.YieldToWeChat
                            && _weChatDetector.IsWeChatScreenshotActive(_settings.PrimaryHotkey, forceRefresh: false);

                        if (!shouldYield)
                        {
                            TriggerCaptureDebounced();
                            return new IntPtr(1);
                        }
                    }
                }
            }
        }

        return Win32.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    private void TriggerCaptureDebounced()
    {
        var now = Environment.TickCount64;
        if (now - Volatile.Read(ref _lastTriggerTicks) < 250)
            return;
        Volatile.Write(ref _lastTriggerTicks, now);
        _dispatcher.BeginInvoke(() => CaptureRequested?.Invoke());
    }

    private static bool IsModifierKey(int vk)
    {
        return vk is 0x10 or 0x11 or 0x12 or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5 or 0x5B or 0x5C;
    }

    public void Dispose()
    {
        _refreshTimer.Stop();
        if (_hookHandle != IntPtr.Zero)
        {
            Win32.UnhookWindowsHookEx(_hookHandle);
            _hookHandle = IntPtr.Zero;
        }
    }
}
