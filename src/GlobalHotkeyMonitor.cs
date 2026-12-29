using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OiApp
{
    // Global lightweight WH_KEYBOARD_LL listener for Ctrl+O+I and Ctrl+I+O.
    // Supports simultaneous or quick sequential chord while holding Ctrl.
    // Cross-checks live physical key state via GetAsyncKeyState to prevent stuck keys
    // after UAC elevation / Win+L lock screen, and checks modifiers so Ctrl+Shift+Esc
    // or AltGr chords are never intercepted.
    public class GlobalHotkeyMonitor : IDisposable
    {
        private readonly Win32Native.LowLevelKeyboardProc _proc; // keep rooted against GC
        private IntPtr _hookId = IntPtr.Zero;

        private bool _oDown = false;
        private bool _iDown = false;
        private DateTime _lastCtrlO = DateTime.MinValue;
        private DateTime _lastCtrlI = DateTime.MinValue;
        private DateTime _lastFired = DateTime.MinValue;

        private const double SequentialWindowMs = 480.0;
        private const double FireCooldownMs = 320.0;

        public event Action ExpandChordPressed;
        public event Action CloseKeyPressed;
        public Func<bool> IsPanelOpenCheck { get; set; }

        public GlobalHotkeyMonitor()
        {
            _proc = HookCallback;
            using (var curProc = Process.GetCurrentProcess())
            using (var curMod = curProc.MainModule)
            {
                IntPtr hMod = Win32Native.GetModuleHandle(curMod != null ? curMod.ModuleName : null);
                _hookId = Win32Native.SetWindowsHookEx(Win32Native.WH_KEYBOARD_LL, _proc, hMod, 0);
            }
        }

        public void ResetState()
        {
            _oDown = false;
            _iDown = false;
            _lastCtrlO = DateTime.MinValue;
            _lastCtrlI = DateTime.MinValue;
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();
                int vkCode = Marshal.ReadInt32(lParam);

                bool isDown = (msg == Win32Native.WM_KEYDOWN || msg == Win32Native.WM_SYSKEYDOWN);
                bool isUp = (msg == Win32Native.WM_KEYUP || msg == Win32Native.WM_SYSKEYUP);

                // Only intercept bare Backspace / Esc / BrowserBack (never Ctrl+Shift+Esc, Ctrl+Backspace, Alt+Esc)
                if (isDown &&
                    (vkCode == Win32Native.VK_BACK || vkCode == Win32Native.VK_ESCAPE || vkCode == Win32Native.VK_BROWSER_BACK) &&
                    !Win32Native.IsCtrlPressed() &&
                    !Win32Native.IsAltPressed() &&
                    !Win32Native.IsShiftPressed())
                {
                    var check = IsPanelOpenCheck;
                    if (check != null && check())
                    {
                        var closeHandler = CloseKeyPressed;
                        if (closeHandler != null) closeHandler();
                        return (IntPtr)1;
                    }
                }

                if (vkCode == Win32Native.VK_O)
                {
                    if (isUp)
                    {
                        _oDown = false;
                    }
                    else if (isDown && !_oDown)
                    {
                        _oDown = true;
                        if (Win32Native.IsCtrlPressed() && !Win32Native.IsAltPressed())
                        {
                            DateTime now = DateTime.UtcNow;
                            bool iHeld = _iDown && Win32Native.IsKeyPhysicallyDown(Win32Native.VK_I);
                            if (!iHeld) _iDown = false;
                            bool chordComplete = iHeld || (now - _lastCtrlI).TotalMilliseconds <= SequentialWindowMs;
                            if (chordComplete)
                            {
                                _lastCtrlO = DateTime.MinValue;
                                _lastCtrlI = DateTime.MinValue;
                                if ((now - _lastFired).TotalMilliseconds >= FireCooldownMs)
                                {
                                    _lastFired = now;
                                    FireAsync();
                                }
                                return (IntPtr)1;
                            }
                            _lastCtrlO = now;
                        }
                    }
                }
                else if (vkCode == Win32Native.VK_I)
                {
                    if (isUp)
                    {
                        _iDown = false;
                    }
                    else if (isDown && !_iDown)
                    {
                        _iDown = true;
                        if (Win32Native.IsCtrlPressed() && !Win32Native.IsAltPressed())
                        {
                            DateTime now = DateTime.UtcNow;
                            bool oHeld = _oDown && Win32Native.IsKeyPhysicallyDown(Win32Native.VK_O);
                            if (!oHeld) _oDown = false;
                            bool chordComplete = oHeld || (now - _lastCtrlO).TotalMilliseconds <= SequentialWindowMs;
                            if (chordComplete)
                            {
                                _lastCtrlO = DateTime.MinValue;
                                _lastCtrlI = DateTime.MinValue;
                                if ((now - _lastFired).TotalMilliseconds >= FireCooldownMs)
                                {
                                    _lastFired = now;
                                    FireAsync();
                                }
                                return (IntPtr)1;
                            }
                            _lastCtrlI = now;
                        }
                    }
                }
                else if (isUp && (vkCode == Win32Native.VK_CONTROL || vkCode == 0xA2 || vkCode == 0xA3))
                {
                    _lastCtrlO = DateTime.MinValue;
                    _lastCtrlI = DateTime.MinValue;
                }
            }

            return Win32Native.CallNextHookEx(_hookId, nCode, wParam, lParam);
        }

        private void FireAsync()
        {
            var handler = ExpandChordPressed;
            if (handler != null) handler();
        }

        public void Dispose()
        {
            if (_hookId != IntPtr.Zero)
            {
                Win32Native.UnhookWindowsHookEx(_hookId);
                _hookId = IntPtr.Zero;
            }
        }
    }
}
