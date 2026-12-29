using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OiApp
{
    public static class Win32Native
    {
        public const int GWL_EXSTYLE = -20;
        public const int WS_EX_TOOLWINDOW = 0x00000080;
        public const int WS_EX_NOACTIVATE = 0x08000000;
        public const int WS_EX_TOPMOST = 0x00000008;
        public const int WS_EX_TRANSPARENT = 0x00000020;

        public const int SW_RESTORE = 9;
        public const int SW_SHOW = 5;
        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint SWP_SHOWWINDOW = 0x0040;
        public const uint SWP_NOOWNERZORDER = 0x0200;
        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);

        public const uint INPUT_KEYBOARD = 1;
        public const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        public const uint KEYEVENTF_KEYUP = 0x0002;

        // UI-thread marshaling hook registered by Program so AttachThreadInput & SetForegroundWindow
        // always execute on a thread that owns a real Win32 message queue.
        public static Action<Action> UiThreadInvoke;

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public INPUTUNION U;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct INPUTUNION
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);

        [DllImport("shcore.dll")]
        public static extern int SetProcessDpiAwareness(int value);

        [DllImport("shcore.dll")]
        public static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("user32.dll")]
        public static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool AllowSetForegroundWindow(int dwProcessId);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern void SwitchToThisWindow(IntPtr hWnd, bool fAltTab);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);

        public delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("dwmapi.dll")]
        public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

        [DllImport("user32.dll")]
        public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr hObject);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool DestroyIcon(IntPtr hIcon);

        public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        public const uint PW_RENDERFULLCONTENT = 0x00000002;

        public const int WH_KEYBOARD_LL = 13;
        public const int WH_MOUSE_LL = 14;
        public const int WM_KEYDOWN = 0x0100;
        public const int WM_KEYUP = 0x0101;
        public const int WM_SYSKEYDOWN = 0x0104;
        public const int WM_SYSKEYUP = 0x0105;
        public const int WM_LBUTTONDOWN = 0x0201;
        public const int WM_RBUTTONDOWN = 0x0204;
        public const int WM_MBUTTONDOWN = 0x0207;
        public const int WM_XBUTTONDOWN = 0x020B;

        public const int VK_BACK = 0x08;
        public const int VK_SHIFT = 0x10;
        public const int VK_CONTROL = 0x11;
        public const int VK_MENU = 0x12; // Alt key
        public const int VK_ESCAPE = 0x1B;
        public const int VK_BROWSER_BACK = 0xA6;
        public const int VK_I = 0x49;
        public const int VK_O = 0x4F;

        public static bool IsKeyPhysicallyDown(int vKey)
        {
            return (GetAsyncKeyState(vKey) & 0x8000) != 0;
        }

        public static bool IsShiftPressed()
        {
            return IsKeyPhysicallyDown(VK_SHIFT);
        }

        public static bool IsAltPressed()
        {
            return IsKeyPhysicallyDown(VK_MENU);
        }

        public static bool IsCtrlPressed()
        {
            return IsKeyPhysicallyDown(VK_CONTROL);
        }

        public static void EnablePerMonitorDpiAwareness()
        {
            try
            {
                // Prefer Per-Monitor v2 on Windows 10 1703+; fall back to Per-Monitor v1
                if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return;
            }
            catch { }
            try { SetProcessDpiAwareness(2); } catch { }
        }

        public static double GetDpiScaleAtPoint(int px, int py)
        {
            try
            {
                POINT pt = new POINT { X = px, Y = py };
                IntPtr hMon = MonitorFromPoint(pt, 2);
                uint dx = 96, dy = 96;
                if (GetDpiForMonitor(hMon, 0, out dx, out dy) == 0 && dx > 0)
                {
                    return dx / 96.0;
                }
            }
            catch { }
            return 1.0;
        }

        public static void SetToolWindowStyle(IntPtr hwnd, bool noActivate)
        {
            if (hwnd == IntPtr.Zero) return;
            int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            ex |= WS_EX_TOOLWINDOW | WS_EX_TOPMOST;
            if (noActivate) ex |= WS_EX_NOACTIVATE;
            else ex &= ~WS_EX_NOACTIVATE;
            SetWindowLong(hwnd, GWL_EXSTYLE, ex);
        }

        public static void SetClickThroughShieldStyle(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            ex |= WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT;
            SetWindowLong(hwnd, GWL_EXSTYLE, ex);
        }

        public static void PromoteTopmostNoActivate(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        }

        public static bool GetVisibleBounds(IntPtr hwnd, out RECT winRect, out RECT visibleRect)
        {
            winRect = new RECT();
            visibleRect = new RECT();
            if (hwnd == IntPtr.Zero) return false;
            if (!GetWindowRect(hwnd, out winRect)) return false;
            int hr = -1;
            try
            {
                hr = DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out visibleRect, Marshal.SizeOf(typeof(RECT)));
            }
            catch { }
            if (hr != 0 || (visibleRect.Right - visibleRect.Left) <= 0 || (visibleRect.Bottom - visibleRect.Top) <= 0)
            {
                visibleRect = winRect;
            }
            return (visibleRect.Right - visibleRect.Left) > 0 && (visibleRect.Bottom - visibleRect.Top) > 0;
        }

        public static void MoveWindowPixels(IntPtr hwnd, int x, int y, int width, int height, bool noActivate)
        {
            MoveWindowPixels(hwnd, x, y, width, height, noActivate, true);
        }

        public static void MoveWindowPixels(IntPtr hwnd, int x, int y, int width, int height, bool noActivate, bool showWindow)
        {
            if (hwnd == IntPtr.Zero) return;
            uint flags = SWP_NOOWNERZORDER;
            if (showWindow) flags |= SWP_SHOWWINDOW;
            if (noActivate) flags |= SWP_NOACTIVATE;
            SetWindowPos(hwnd, HWND_TOPMOST, x, y, width, height, flags);
        }

        public static IntPtr FindOrcaMainWindow()
        {
            int pid;
            return FindOrcaMainWindow(out pid);
        }

        public static IntPtr FindOrcaMainWindow(out int ownerPid)
        {
            ownerPid = 0;
            IntPtr fallbackHwnd = IntPtr.Zero;
            int fallbackPid = 0;
            Process[] procs = null;
            try
            {
                procs = Process.GetProcessesByName("Orca");
                foreach (Process p in procs)
                {
                    try
                    {
                        IntPtr h = p.MainWindowHandle;
                        if (h != IntPtr.Zero)
                        {
                            if (IsWindowVisible(h))
                            {
                                ownerPid = p.Id;
                                return h;
                            }
                            if (fallbackHwnd == IntPtr.Zero)
                            {
                                fallbackHwnd = h;
                                fallbackPid = p.Id;
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
            finally
            {
                if (procs != null)
                {
                    foreach (Process p in procs)
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
            }
            ownerPid = fallbackPid;
            return fallbackHwnd;
        }

        public static void PreAllowOrcaForeground()
        {
            try
            {
                int pid;
                FindOrcaMainWindow(out pid);
                if (pid != 0) AllowSetForegroundWindow(pid);
            }
            catch { }
        }

        public static bool IsOrcaForegroundAndVisible()
        {
            try
            {
                IntPtr target = FindOrcaMainWindow();
                if (target == IntPtr.Zero) return false;
                if (IsIconic(target) || !IsWindowVisible(target)) return false;
                return GetForegroundWindow() == target;
            }
            catch
            {
                return false;
            }
        }

        public static string GetForegroundProcessName()
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero) return "none";
                uint pid;
                GetWindowThreadProcessId(fg, out pid);
                if (pid == 0) return "pid0";
                using (var p = Process.GetProcessById((int)pid))
                {
                    return p.ProcessName;
                }
            }
            catch
            {
                return "unknown";
            }
        }

        private static void SendAltKeyUpUnlock()
        {
            try
            {
                var inputs = new INPUT[1];
                inputs[0].type = INPUT_KEYBOARD;
                inputs[0].U.ki.wVk = (ushort)VK_MENU;
                inputs[0].U.ki.dwFlags = KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP;
                SendInput(1, inputs, Marshal.SizeOf(typeof(INPUT)));
            }
            catch { }
        }

        public static bool RaiseOrcaWindow()
        {
            bool result = false;
            Action<Action> invoker = UiThreadInvoke;
            if (invoker != null)
            {
                try
                {
                    invoker(() => { result = RaiseOrcaWindowOnCurrentThread(); });
                    return result;
                }
                catch { }
            }
            return RaiseOrcaWindowOnCurrentThread();
        }

        private static bool RaiseOrcaWindowOnCurrentThread()
        {
            try
            {
                int targetPidInt;
                IntPtr target = FindOrcaMainWindow(out targetPidInt);
                if (target == IntPtr.Zero) return false;

                if (IsIconic(target)) ShowWindow(target, SW_RESTORE);
                else if (!IsWindowVisible(target)) ShowWindow(target, SW_SHOW);

                IntPtr fg = GetForegroundWindow();
                if (fg == target) return true;

                if (targetPidInt != 0) AllowSetForegroundWindow(targetPidInt);

                // Step 1: Atomic Z-order promotion above any non-topmost foreground window (e.g., Chrome/Feishu)
                SetWindowPos(target, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                SetWindowPos(target, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                BringWindowToTop(target);
                SetForegroundWindow(target);
                if (GetForegroundWindow() == target) return true;

                // Step 2: Execute AttachThreadInput on the UI thread (guaranteed to have a Win32 message queue),
                // attaching ONLY our UI thread to the current foreground thread (never linking Chrome & Orca together).
                IntPtr curFg = GetForegroundWindow();
                uint fgPid;
                uint fgThread = curFg != IntPtr.Zero ? GetWindowThreadProcessId(curFg, out fgPid) : 0;
                uint curThread = GetCurrentThreadId();
                bool attached = false;
                try
                {
                    if (fgThread != 0 && fgThread != curThread)
                        attached = AttachThreadInput(curThread, fgThread, true);
                    BringWindowToTop(target);
                    SetForegroundWindow(target);
                }
                finally
                {
                    if (attached) AttachThreadInput(curThread, fgThread, false);
                }
                if (GetForegroundWindow() == target) return true;

                // Step 3: Zero-side-effect Alt KEYUP unlock + SwitchToThisWindow fallback for strict Foreground Lock
                SendAltKeyUpUnlock();
                SetForegroundWindow(target);
                if (GetForegroundWindow() != target)
                {
                    SwitchToThisWindow(target, true);
                    SetForegroundWindow(target);
                }

                return GetForegroundWindow() == target;
            }
            catch
            {
                return false;
            }
        }
    }
}
