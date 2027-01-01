// Adapted from MouseKeyHook / globalmousekeyhook (MIT © 2010-2018 George Mamaladze). See ATTRIBUTION.md.
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace StudyCafe.Companion.Input;

/// <summary>
/// Monitors low-level mouse and keyboard input across Windows to detect active user presence.
/// Adapted from George Mamaladze's MouseKeyHook library under the MIT license.
/// </summary>
public sealed class GlobalInputHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;

    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MBUTTONUP = 0x0208;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_MOUSEHWHEEL = 0x020E;
    private const int WM_XBUTTONDOWN = 0x020B;
    private const int WM_XBUTTONUP = 0x020C;

    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    private delegate nint HookProcedure(int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    /// <summary>
    /// Returns the HWND of the currently active foreground window, used to detect
    /// natural task-switching breakpoints before delivering focus check-ins.
    /// </summary>
    public static nint TryGetForegroundWindowHandle()
    {
        try
        {
            return GetForegroundWindow();
        }
        catch
        {
            return nint.Zero;
        }
    }

    /// <summary>
    /// Queries Windows' OS-level last input timestamp across the current interactive session.
    /// Works even when low-level hooks are silently dropped by Windows or blocked by UIPI
    /// (e.g., when an elevated Administrator window has focus).
    /// </summary>
    public static bool TryGetSystemIdleMilliseconds(out long idleMs)
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info))
        {
            idleMs = 0;
            return false;
        }

        uint elapsed = unchecked((uint)Environment.TickCount - info.dwTime);
        idleMs = elapsed;
        return true;
    }

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern HookProcedureHandle SetWindowsHookEx(
        int idHook,
        HookProcedure lpfn,
        nint hMod,
        int dwThreadId);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern nint CallNextHookEx(
        nint idHook,
        int nCode,
        nint wParam,
        nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint idHook);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint GetModuleHandle(string? lpModuleName);

    private sealed class HookProcedureHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public HookProcedureHandle() : base(true) { }

        protected override bool ReleaseHandle()
        {
            return UnhookWindowsHookEx(handle);
        }
    }

    private readonly object _lock = new();
    private HookProcedure? _mouseProc;
    private HookProcedure? _keyboardProc;
    private HookProcedureHandle? _mouseHook;
    private HookProcedureHandle? _keyboardHook;

    private int _lastMouseX = int.MinValue;
    private int _lastMouseY = int.MinValue;
    private bool _isStarted;
    private bool _disposed;

    /// <summary>
    /// Raised whenever mouse motion, clicking, scrolling, or key input is detected.
    /// </summary>
    public event Action? InputActivityDetected;

    public void Start()
    {
        lock (_lock)
        {
            if (_isStarted || _disposed) return;

            try
            {
                using var currentProcess = Process.GetCurrentProcess();
                using var currentModule = currentProcess.MainModule;
                nint hMod = currentModule != null ? GetModuleHandle(currentModule.ModuleName) : nint.Zero;
                if (hMod == nint.Zero && currentModule != null)
                {
                    hMod = currentModule.BaseAddress;
                }
                if (hMod == nint.Zero)
                {
                    hMod = GetModuleHandle(null);
                }

                _mouseProc = MouseHookCallback;
                _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, hMod, 0);
                if (_mouseHook.IsInvalid)
                {
                    int err = Marshal.GetLastWin32Error();
                    App.Log($"GlobalInputHook: Failed to install low-level mouse hook. Win32 error={err}");
                }

                _keyboardProc = KeyboardHookCallback;
                _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, hMod, 0);
                if (_keyboardHook.IsInvalid)
                {
                    int err = Marshal.GetLastWin32Error();
                    App.Log($"GlobalInputHook: Failed to install low-level keyboard hook. Win32 error={err}");
                }

                _isStarted = true;
                App.Log($"GlobalInputHook: hooks installed successfully (mouseValid={!_mouseHook?.IsInvalid}, keyboardValid={!_keyboardHook?.IsInvalid})");
            }
            catch (Exception ex)
            {
                App.Log($"GlobalInputHook.Start exception: {ex.Message}");
            }
        }
    }

    public void Restart()
    {
        lock (_lock)
        {
            if (_disposed) return;
            Stop();
            Start();
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            if (!_isStarted) return;

            try
            {
                _mouseHook?.Dispose();
                _keyboardHook?.Dispose();
            }
            catch (Exception ex)
            {
                App.Log($"GlobalInputHook.Stop error: {ex.Message}");
            }
            finally
            {
                _mouseHook = null;
                _keyboardHook = null;
                _mouseProc = null;
                _keyboardProc = null;
                _isStarted = false;
                App.Log("GlobalInputHook: hooks uninstalled");
            }
        }
    }

    private nint MouseHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0)
        {
            int msg = (int)wParam;
            if (msg == WM_MOUSEMOVE)
            {
                try
                {
                    var hookStruct = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                    if (hookStruct.pt.x != _lastMouseX || hookStruct.pt.y != _lastMouseY)
                    {
                        _lastMouseX = hookStruct.pt.x;
                        _lastMouseY = hookStruct.pt.y;
                        NotifyActivity();
                    }
                }
                catch { }
            }
            else if (msg is WM_LBUTTONDOWN or WM_LBUTTONUP or
                            WM_RBUTTONDOWN or WM_RBUTTONUP or
                            WM_MBUTTONDOWN or WM_MBUTTONUP or
                            WM_MOUSEWHEEL or WM_MOUSEHWHEEL or
                            WM_XBUTTONDOWN or WM_XBUTTONUP)
            {
                NotifyActivity();
            }
        }

        return CallNextHookEx(nint.Zero, nCode, wParam, lParam);
    }

    private nint KeyboardHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0)
        {
            int msg = (int)wParam;
            if (msg is WM_KEYDOWN or WM_SYSKEYDOWN or WM_KEYUP or WM_SYSKEYUP)
            {
                NotifyActivity();
            }
        }

        return CallNextHookEx(nint.Zero, nCode, wParam, lParam);
    }

    private void NotifyActivity()
    {
        try
        {
            InputActivityDetected?.Invoke();
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
