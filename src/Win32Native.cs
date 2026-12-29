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
        public const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        public const uint KEYEVENTF_KEYUP = 0x0002;

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }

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

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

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
        public const int VK_ESCAPE = 0x1B;
        public const int VK_BROWSER_BACK = 0xA6;
        public const int VK_CONTROL = 0x11;
        public const int VK_MENU = 0x12; // Alt key
        public const int VK_I = 0x49;
        public const int VK_O = 0x4F;

        public static bool IsAltPressed()
        {
            return (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
        }

        public static bool IsCtrlPressed()
        {
            return (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
        }

        public static bool ForceForegroundWindow(IntPtr target)
        {
            if (target == IntPtr.Zero) return false;
            try
            {
                if (IsIconic(target)) ShowWindow(target, SW_RESTORE);
                IntPtr fg = GetForegroundWindow();
                uint fgPid;
                uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out fgPid) : 0;
                uint curThread = GetCurrentThreadId();
                uint targetPid;
                uint targetThread = GetWindowThreadProcessId(target, out targetPid);

                bool attachedFg = false;
                bool attachedTarget = false;
                try
                {
                    if (fgThread != 0 && fgThread != curThread)
                        attachedFg = AttachThreadInput(curThread, fgThread, true);
                    if (targetThread != 0 && targetThread != curThread)
                        attachedTarget = AttachThreadInput(curThread, targetThread, true);

                    BringWindowToTop(target);
                    SetForegroundWindow(target);
                }
                finally
                {
                    if (attachedTarget) AttachThreadInput(curThread, targetThread, false);
                    if (attachedFg) AttachThreadInput(curThread, fgThread, false);
                }
                return true;
            }
            catch { return false; }
        }

        public static void EnablePerMonitorDpiAwareness()
        {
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
            if (hwnd == IntPtr.Zero) return;
            uint flags = SWP_NOOWNERZORDER | SWP_SHOWWINDOW;
            if (noActivate) flags |= SWP_NOACTIVATE;
            SetWindowPos(hwnd, HWND_TOPMOST, x, y, width, height, flags);
        }

        public static IntPtr FindOrcaMainWindow()
        {
            try
            {
                Process[] procs = Process.GetProcessesByName("Orca");
                foreach (Process p in procs)
                {
                    try
                    {
                        if (p.MainWindowHandle != IntPtr.Zero)
                        {
                            return p.MainWindowHandle;
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return IntPtr.Zero;
        }

        public static bool IsOrcaForegroundAndVisible()
        {
            try
            {
                IntPtr target = FindOrcaMainWindow();
                if (target == IntPtr.Zero) return false;
                if (IsIconic(target)) return false;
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

        public static bool RaiseOrcaWindow()
        {
            try
            {
                IntPtr target = FindOrcaMainWindow();
                if (target == IntPtr.Zero) return false;

                if (IsIconic(target)) ShowWindow(target, SW_RESTORE);

                IntPtr fg = GetForegroundWindow();
                if (fg == target) return true;

                uint targetPid;
                GetWindowThreadProcessId(target, out targetPid);
                if (targetPid != 0) AllowSetForegroundWindow((int)targetPid);

                // Atomic Z-order promotion above any non-topmost foreground app (e.g., Chrome)
                SetWindowPos(target, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                SetWindowPos(target, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                BringWindowToTop(target);
                SetForegroundWindow(target);

                if (GetForegroundWindow() != target)
                {
                    // Transfer keyboard focus cleanly by attaching ONLY current thread to foreground thread
                    // (never attaching Chrome & Orca threads to each other).
                    IntPtr curFg = GetForegroundWindow();
                    uint fgPid;
                    uint fgThread = curFg != IntPtr.Zero ? GetWindowThreadProcessId(curFg, out fgPid) : 0;
                    uint curThread = GetCurrentThreadId();
                    bool attached = false;
                    try
                    {
                        if (fgThread != 0 && fgThread != curThread)
                            attached = AttachThreadInput(curThread, fgThread, true);
                        SetForegroundWindow(target);
                        if (GetForegroundWindow() != target)
                        {
                            SwitchToThisWindow(target, true);
                            SetForegroundWindow(target);
                        }
                    }
                    finally
                    {
                        if (attached) AttachThreadInput(curThread, fgThread, false);
                    }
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
