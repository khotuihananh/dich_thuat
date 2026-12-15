using System.Diagnostics;
using System.Runtime.InteropServices;
using LumiTrans.Models;

namespace LumiTrans.Services;

public sealed class InputHookService : IDisposable
{
    private static readonly UIntPtr InjectedTag = new(0x4C554D49); // "LUMI"

    private readonly SettingsService _settingsService;
    private readonly NativeMethods.LowLevelProc _keyboardProc;
    private readonly NativeMethods.LowLevelProc _mouseProc;

    private IntPtr _keyboardHookId = IntPtr.Zero;
    private IntPtr _mouseHookId = IntPtr.Zero;
    private Thread? _hookThread;
    private System.Windows.Forms.ApplicationContext? _hookAppContext;

    private NativeMethods.POINT _mouseDownPt;
    private DateTime _lastMouseUpTime = DateTime.MinValue;
    private NativeMethods.POINT _lastMouseUpPt;
    private DateTime _lastSelectionHintTime = DateTime.MinValue;
    private DateTime _lastBacktickTapTime = DateTime.MinValue;
    private bool _isDragging;

    public bool IsPaused { get; set; }

    public event Action<NativeMethods.POINT>? QuickTranslateRequested;
    public event Action? LensSnipRequested;

    public InputHookService(SettingsService settingsService)
    {
        _settingsService = settingsService;
        _keyboardProc = KeyboardHookCallback;
        _mouseProc = MouseHookCallback;
    }

    public void Start()
    {
        if (_hookThread != null) return;

        // Run low-level hooks on a dedicated high-priority message-pump thread
        // so UI rendering or audio playback never stalls system mouse movement.
        _hookThread = new Thread(() =>
        {
            using var curProcess = Process.GetCurrentProcess();
            using var curModule = curProcess.MainModule;
            IntPtr hModule = NativeMethods.GetModuleHandle(curModule?.ModuleName);

            _keyboardHookId = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _keyboardProc, hModule, 0);
            _mouseHookId = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _mouseProc, hModule, 0);

            _hookAppContext = new System.Windows.Forms.ApplicationContext();
            System.Windows.Forms.Application.Run(_hookAppContext);

            UnhookHandles();
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "LumiTrans.HookThread"
        };
        _hookThread.SetApartmentState(ApartmentState.STA);
        _hookThread.Start();
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !IsPaused)
        {
            int msg = wParam.ToInt32();
            // Fast-path: immediately pass through WM_MOUSEMOVE without marshaling
            if (msg != NativeMethods.WM_LBUTTONDOWN && msg != NativeMethods.WM_LBUTTONUP)
            {
                return NativeMethods.CallNextHookEx(_mouseHookId, nCode, wParam, lParam);
            }

            var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);

            if (msg == NativeMethods.WM_LBUTTONDOWN)
            {
                _mouseDownPt = info.pt;
                _isDragging = true;
            }
            else if (msg == NativeMethods.WM_LBUTTONUP && _isDragging)
            {
                _isDragging = false;
                int dx = Math.Abs(info.pt.X - _mouseDownPt.X);
                int dy = Math.Abs(info.pt.Y - _mouseDownPt.Y);

                var now = DateTime.UtcNow;
                bool isDragSelection = dx > 5 || dy > 5;
                bool isDoubleClick = (now - _lastMouseUpTime).TotalMilliseconds <= 550 &&
                                     Math.Abs(info.pt.X - _lastMouseUpPt.X) <= 8 &&
                                     Math.Abs(info.pt.Y - _lastMouseUpPt.Y) <= 8;

                if (isDragSelection || isDoubleClick)
                {
                    _lastSelectionHintTime = now;
                }

                _lastMouseUpTime = now;
                _lastMouseUpPt = info.pt;
            }
        }

        return NativeMethods.CallNextHookEx(_mouseHookId, nCode, wParam, lParam);
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !IsPaused)
        {
            int msg = wParam.ToInt32();
            if (msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN)
            {
                var info = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);

                // Ignore events injected by LumiTrans itself (e.g. simulated Ctrl+C)
                if (info.dwExtraInfo == InjectedTag || (info.flags & 0x10) != 0)
                {
                    return NativeMethods.CallNextHookEx(_keyboardHookId, nCode, wParam, lParam);
                }

                int vk = (int)info.vkCode;
                int mods = NativeMethods.GetCurrentModifiers();
                var settings = _settingsService.Current;

                // Track keyboard-based text selection (Shift + Arrows/Home/End or Ctrl+A)
                if ((mods & 4) != 0 && vk is >= 0x21 and <= 0x28)
                {
                    _lastSelectionHintTime = DateTime.UtcNow;
                }
                else if (mods == 2 && vk == 0x41) // Ctrl + A
                {
                    _lastSelectionHintTime = DateTime.UtcNow;
                }

                // 1. Check Lens Hotkey
                if (vk == settings.LensHotkeyVk && mods == settings.LensHotkeyModifiers)
                {
                    Task.Run(() => LensSnipRequested?.Invoke());
                    return (IntPtr)1;
                }

                // 2. Check Quick Translate Hotkey
                if (vk == settings.QuickHotkeyVk)
                {
                    switch (settings.QuickTriggerMode)
                    {
                        case QuickTriggerMode.ModifierHotkey:
                            if (mods == settings.QuickHotkeyModifiers)
                            {
                                TriggerQuickTranslate();
                                return (IntPtr)1;
                            }
                            break;

                        case QuickTriggerMode.DoubleBacktick:
                            if (mods == 0)
                            {
                                var now = DateTime.UtcNow;
                                if ((now - _lastBacktickTapTime).TotalMilliseconds <= 350)
                                {
                                    _lastBacktickTapTime = DateTime.MinValue;
                                    // Erase the first backtick, then capture and translate
                                    Task.Run(async () =>
                                    {
                                        SendBackspace();
                                        await Task.Delay(35);
                                        RaiseQuickTranslate();
                                    });
                                    return (IntPtr)1;
                                }
                                _lastBacktickTapTime = now;
                            }
                            break;

                        case QuickTriggerMode.SmartBacktick:
                            // Alt + ` ALWAYS triggers regardless of selection/exclusion
                            if (mods == 1)
                            {
                                TriggerQuickTranslate();
                                return (IntPtr)1;
                            }

                            // Bare key (e.g., `) triggers if recent text selection occurred and app is not excluded
                            if (mods == 0)
                            {
                                bool recentSelection = (DateTime.UtcNow - _lastSelectionHintTime) <= TimeSpan.FromSeconds(12);
                                if (recentSelection && !IsForegroundProcessExcluded(settings))
                                {
                                    _lastSelectionHintTime = DateTime.MinValue;
                                    TriggerQuickTranslate();
                                    return (IntPtr)1; // Swallow ` so it doesn't overwrite selected text
                                }
                            }
                            break;
                    }
                }
            }
        }

        return NativeMethods.CallNextHookEx(_keyboardHookId, nCode, wParam, lParam);
    }

    private void TriggerQuickTranslate()
    {
        Task.Run(RaiseQuickTranslate);
    }

    private void RaiseQuickTranslate()
    {
        NativeMethods.GetCursorPos(out var pt);
        QuickTranslateRequested?.Invoke(pt);
    }

    private static bool IsForegroundProcessExcluded(AppSettings settings)
    {
        try
        {
            IntPtr hwnd = NativeMethods.GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return false;
            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return false;

            using var proc = Process.GetProcessById((int)pid);
            string name = proc.ProcessName;
            return settings.ExcludedBacktickProcesses.Any(
                p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    private static void SendBackspace()
    {
        var inputs = new NativeMethods.INPUT[2];
        inputs[0] = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_KEYBOARD,
            U = new NativeMethods.InputUnion
            {
                ki = new NativeMethods.KEYBDINPUT
                {
                    wVk = NativeMethods.VK_BACK,
                    dwExtraInfo = InjectedTag
                }
            }
        };
        inputs[1] = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_KEYBOARD,
            U = new NativeMethods.InputUnion
            {
                ki = new NativeMethods.KEYBDINPUT
                {
                    wVk = NativeMethods.VK_BACK,
                    dwFlags = NativeMethods.KEYEVENTF_KEYUP,
                    dwExtraInfo = InjectedTag
                }
            }
        };
        NativeMethods.SendInput(2, inputs, NativeMethods.INPUT.Size);
    }

    public static UIntPtr GetInjectedTag() => InjectedTag;

    private void UnhookHandles()
    {
        if (_keyboardHookId != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_keyboardHookId);
            _keyboardHookId = IntPtr.Zero;
        }
        if (_mouseHookId != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_mouseHookId);
            _mouseHookId = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        _hookAppContext?.ExitThread();
        UnhookHandles();
    }
}
