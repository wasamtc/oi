using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace OiApp
{
    public class IslandManager : IDisposable
    {
        private const string AutoStartRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AutoStartValueName = "oi";

        public AppSettings Settings { get; private set; }
        public OrcaService Service { get; private set; }

        private readonly List<IslandWindow> _windows = new List<IslandWindow>();
        private PanelWindow _panelWindow;
        private TransitionShieldWindow _activeShield;
        private GlobalHotkeyMonitor _hotkeyMonitor;
        private readonly DispatcherTimer _pollTimer;
        private readonly DispatcherTimer _uiRefreshTimer;
        private readonly DispatcherTimer _displayDebounceTimer;
        private WinForms.NotifyIcon _trayIcon;
        private Icon _trayDrawingIcon;
        private SnapshotState _latestSnapshot = new SnapshotState();

        private WinForms.ToolStripMenuItem _miSizeS;
        private WinForms.ToolStripMenuItem _miSizeM;
        private WinForms.ToolStripMenuItem _miSizeL;
        private WinForms.ToolStripMenuItem _miSizeXL;
        private WinForms.ToolStripMenuItem _miMute;
        private WinForms.ToolStripMenuItem _miAutoStart;

        public IslandManager()
        {
            Settings = AppSettings.Load();
            Settings.AutoStart = IsAutoStartEnabled();
            Service = new OrcaService(Settings);
            Service.SnapshotUpdated += OnSnapshotUpdated;
            Service.AlertTriggered += OnAlertTriggered;

            Win32Native.UiThreadInvoke = action =>
            {
                if (Application.Current != null && !Application.Current.Dispatcher.CheckAccess())
                    Application.Current.Dispatcher.Invoke(action);
                else
                    action();
            };

            _panelWindow = new PanelWindow(this);
            Service.EngageShieldFrameHandler = EngageOrcaTransitionShieldFrame;
            Service.ReleaseShieldHandler = ReleaseOrcaTransitionShield;
            _hotkeyMonitor = new GlobalHotkeyMonitor();
            _hotkeyMonitor.IsPanelOpenCheck = () => _panelWindow != null && _panelWindow.IsPanelOpen;
            _hotkeyMonitor.ExpandChordPressed += OnExpandChordPressed;
            _hotkeyMonitor.CloseKeyPressed += () =>
            {
                if (Application.Current == null) return;
                Application.Current.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_panelWindow != null && _panelWindow.IsPanelOpen) _panelWindow.CloseAnimated();
                }));
            };

            SetupTrayIcon();
            RebuildMonitorWindows();

            _displayDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            _displayDebounceTimer.Tick += (s, e) =>
            {
                _displayDebounceTimer.Stop();
                RebuildMonitorWindows();
            };

            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.SessionSwitch += OnSessionSwitch;

            _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(4000) };
            _pollTimer.Tick += (s, e) => Service.TriggerPollNow(false);
            _pollTimer.Start();

            _uiRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _uiRefreshTimer.Tick += (s, e) =>
            {
                Service.CheckAlertExpiry();
            };
            _uiRefreshTimer.Start();

            Service.TriggerPollNow(true);
        }

        private void SetupTrayIcon()
        {
            _trayDrawingIcon = CreateTrayIcon();
            _trayIcon = new WinForms.NotifyIcon
            {
                Icon = _trayDrawingIcon,
                Text = "oi · Orca 状态栏",
                Visible = true
            };

            var menu = new WinForms.ContextMenuStrip();

            var sizeMenu = new WinForms.ToolStripMenuItem("尺寸大小");
            _miSizeS = new WinForms.ToolStripMenuItem("小", null, (s, e) => SetSizePreset(SizePreset.Small));
            _miSizeM = new WinForms.ToolStripMenuItem("中（默认）", null, (s, e) => SetSizePreset(SizePreset.Medium));
            _miSizeL = new WinForms.ToolStripMenuItem("大", null, (s, e) => SetSizePreset(SizePreset.Large));
            _miSizeXL = new WinForms.ToolStripMenuItem("特大", null, (s, e) => SetSizePreset(SizePreset.XLarge));
            sizeMenu.DropDownItems.AddRange(new WinForms.ToolStripItem[] { _miSizeS, _miSizeM, _miSizeL, _miSizeXL });
            menu.Items.Add(sizeMenu);

            var snapMenu = new WinForms.ToolStripMenuItem("全部屏幕快速贴边");
            snapMenu.DropDownItems.Add(new WinForms.ToolStripMenuItem("顶部居中", null, (s, e) => SnapAllMonitors(SnapAnchor.TopEdge)));
            snapMenu.DropDownItems.Add(new WinForms.ToolStripMenuItem("任务栏上方居中", null, (s, e) => SnapAllMonitors(SnapAnchor.BottomEdge)));
            snapMenu.DropDownItems.Add(new WinForms.ToolStripMenuItem("左侧边居中", null, (s, e) => SnapAllMonitors(SnapAnchor.LeftEdge)));
            snapMenu.DropDownItems.Add(new WinForms.ToolStripMenuItem("右侧边居中", null, (s, e) => SnapAllMonitors(SnapAnchor.RightEdge)));
            menu.Items.Add(snapMenu);

            menu.Items.Add(new WinForms.ToolStripSeparator());
            menu.Items.Add(new WinForms.ToolStripMenuItem("测试完成提醒", null, (s, e) => Service.TriggerTestAlert(AlertKind.Done)));
            menu.Items.Add(new WinForms.ToolStripMenuItem("测试待确认提醒", null, (s, e) => Service.TriggerTestAlert(AlertKind.Attention)));
            menu.Items.Add(new WinForms.ToolStripSeparator());

            _miMute = new WinForms.ToolStripMenuItem("静音提示音", null, (s, e) => ToggleMute());
            _miAutoStart = new WinForms.ToolStripMenuItem("开机自动启动", null, (s, e) => ToggleAutoStart());
            menu.Items.Add(_miMute);
            menu.Items.Add(_miAutoStart);
            menu.Items.Add(new WinForms.ToolStripMenuItem("清空已完成列表", null, (s, e) => Service.ClearAllDoneItems(_latestSnapshot.Items)));
            menu.Items.Add(new WinForms.ToolStripMenuItem("立即刷新", null, (s, e) => Service.TriggerPollNow(true)));
            menu.Items.Add(new WinForms.ToolStripSeparator());
            menu.Items.Add(new WinForms.ToolStripMenuItem("退出 oi", null, (s, e) => ExitApp()));

            _trayIcon.ContextMenuStrip = menu;
            _trayIcon.MouseClick += (s, e) =>
            {
                if (e.Button == WinForms.MouseButtons.Left && _windows.Count > 0)
                {
                    TogglePanelFor(_windows[0]);
                }
            };

            SyncTrayMenuChecks();
        }

        public void SyncTrayMenuChecks()
        {
            SizePreset sz = Settings.GetSizePreset();
            if (_miSizeS != null) _miSizeS.Checked = (sz == SizePreset.Small);
            if (_miSizeM != null) _miSizeM.Checked = (sz == SizePreset.Medium);
            if (_miSizeL != null) _miSizeL.Checked = (sz == SizePreset.Large);
            if (_miSizeXL != null) _miSizeXL.Checked = (sz == SizePreset.XLarge);
            if (_miMute != null) _miMute.Checked = Settings.SoundMuted;
            if (_miAutoStart != null) _miAutoStart.Checked = Settings.AutoStart;
        }

        private void RebuildMonitorWindows()
        {
            if (_panelWindow != null) _panelWindow.CloseImmediate();
            foreach (var w in _windows)
            {
                try { w.Close(); } catch { }
            }
            _windows.Clear();

            var screens = new List<WinForms.Screen>(WinForms.Screen.AllScreens);
            screens.Sort((a, b) => b.Primary.CompareTo(a.Primary));

            foreach (var screen in screens)
            {
                var win = new IslandWindow(screen, this);
                win.Show();
                win.ApplySnapshot(_latestSnapshot, true);
                _windows.Add(win);
            }
        }

        private void OnDisplaySettingsChanged(object sender, EventArgs e)
        {
            if (Application.Current == null) return;
            Application.Current.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_displayDebounceTimer != null)
                {
                    _displayDebounceTimer.Stop();
                    _displayDebounceTimer.Start();
                }
            }));
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode != PowerModes.Resume || Application.Current == null) return;
            Application.Current.Dispatcher.BeginInvoke(new Action(() => RecoverAfterWakeOrUnlock()));
        }

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (Application.Current == null) return;
            if (e.Reason == SessionSwitchReason.SessionUnlock ||
                e.Reason == SessionSwitchReason.SessionLogon ||
                e.Reason == SessionSwitchReason.ConsoleConnect ||
                e.Reason == SessionSwitchReason.RemoteConnect)
            {
                Application.Current.Dispatcher.BeginInvoke(new Action(() => RecoverAfterWakeOrUnlock()));
            }
            else if (e.Reason == SessionSwitchReason.SessionLock)
            {
                if (_hotkeyMonitor != null) _hotkeyMonitor.ResetState();
            }
        }

        private void RecoverAfterWakeOrUnlock()
        {
            if (_hotkeyMonitor != null) _hotkeyMonitor.ResetState();
            foreach (var w in _windows)
            {
                try
                {
                    IntPtr h = new WindowInteropHelper(w).Handle;
                    if (h != IntPtr.Zero) Win32Native.PromoteTopmostNoActivate(h);
                    w.RepositionWindow();
                }
                catch { }
            }
            Service.TriggerPollNow(true);
        }

        private void OnExpandChordPressed()
        {
            if (Application.Current == null) return;
            Application.Current.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_windows.Count == 0) return;
                IslandWindow target = FindWindowUnderCursor() ?? _windows[0];
                if (_panelWindow != null && _panelWindow.IsPanelOpen && ReferenceEquals(_panelWindow.AnchorIsland, target))
                {
                    _panelWindow.CloseAnimated();
                }
                else
                {
                    _panelWindow.OpenFor(target, _latestSnapshot);
                }
            }));
        }

        private IslandWindow FindWindowUnderCursor()
        {
            try
            {
                var pt = WinForms.Cursor.Position;
                var screen = WinForms.Screen.FromPoint(pt);
                if (screen != null)
                {
                    foreach (var w in _windows)
                    {
                        if (string.Equals(w.ScreenDeviceName, screen.DeviceName, StringComparison.OrdinalIgnoreCase))
                            return w;
                    }
                }
            }
            catch { }
            return null;
        }

        public bool EngageOrcaTransitionShieldFrame(CapturedWindowFrame frame)
        {
            if (frame == null || Application.Current == null) return false;
            try
            {
                bool result = false;
                Action work = () =>
                {
                    if (_activeShield != null)
                    {
                        _activeShield.CloseImmediate();
                        _activeShield = null;
                    }
                    var keepAbove = new List<IntPtr>();
                    foreach (var w in _windows)
                    {
                        try
                        {
                            IntPtr h = new WindowInteropHelper(w).Handle;
                            if (h != IntPtr.Zero) keepAbove.Add(h);
                        }
                        catch { }
                    }
                    if (_panelWindow != null && _panelWindow.IsVisible)
                    {
                        try
                        {
                            IntPtr ph = new WindowInteropHelper(_panelWindow).Handle;
                            if (ph != IntPtr.Zero) keepAbove.Add(ph);
                        }
                        catch { }
                    }
                    var shield = new TransitionShieldWindow();
                    shield.Closed += (s, e) =>
                    {
                        if (ReferenceEquals(_activeShield, shield)) _activeShield = null;
                    };
                    if (shield.ShowCapturedFrame(frame, keepAbove))
                    {
                        _activeShield = shield;
                        result = true;
                    }
                    else
                    {
                        shield.CloseImmediate();
                    }
                };

                if (Application.Current.Dispatcher.CheckAccess())
                    work();
                else
                    Application.Current.Dispatcher.Invoke(work);

                return result;
            }
            catch
            {
                return false;
            }
        }

        public void ReleaseOrcaTransitionShield()
        {
            if (Application.Current == null) return;
            try
            {
                Application.Current.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_activeShield != null) _activeShield.ReleaseCrossfade();
                }));
            }
            catch { }
        }

        public void TogglePanelFor(IslandWindow island)
        {
            if (_panelWindow == null || island == null) return;
            if (_panelWindow.IsPanelOpen && ReferenceEquals(_panelWindow.AnchorIsland, island))
            {
                _panelWindow.CloseAnimated();
                return;
            }
            if (_panelWindow.WasJustClosed && ReferenceEquals(_panelWindow.AnchorIsland, island))
            {
                return;
            }
            _panelWindow.OpenFor(island, _latestSnapshot);
        }

        public void ClosePanelImmediate()
        {
            if (_panelWindow != null) _panelWindow.CloseImmediate();
        }

        public void SnapAllMonitors(SnapAnchor anchor)
        {
            if (_panelWindow != null) _panelWindow.CloseImmediate();
            foreach (var w in _windows)
            {
                w.SnapToEdge(anchor);
            }
        }

        public void SetSizePreset(SizePreset preset)
        {
            Settings.SetSizePreset(preset);
            Settings.Save();
            SyncTrayMenuChecks();
            foreach (var w in _windows)
            {
                w.ApplySnapshot(_latestSnapshot, true);
            }
            if (_panelWindow != null) _panelWindow.UpdateSnapshot(_latestSnapshot, true);
        }

        public void ToggleMute()
        {
            Settings.SoundMuted = !Settings.SoundMuted;
            Settings.Save();
            SyncTrayMenuChecks();
            PushSnapshotToWindows(_latestSnapshot);
            if (_panelWindow != null) _panelWindow.UpdateSnapshot(_latestSnapshot, true);
        }

        public void ToggleAutoStart()
        {
            bool next = !Settings.AutoStart;
            SetAutoStartEnabled(next);
            Settings.AutoStart = IsAutoStartEnabled();
            Settings.Save();
            SyncTrayMenuChecks();
        }

        private static bool IsAutoStartEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(AutoStartRegPath, false))
                {
                    if (key == null) return false;
                    object val = key.GetValue(AutoStartValueName);
                    return val != null && !string.IsNullOrEmpty(val.ToString());
                }
            }
            catch { return false; }
        }

        private static void SetAutoStartEnabled(bool enable)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(AutoStartRegPath, true))
                {
                    if (key == null) return;
                    if (enable)
                    {
                        string exePath = System.Reflection.Assembly.GetExecutingAssembly().Location;
                        key.SetValue(AutoStartValueName, "\"" + exePath + "\"");
                    }
                    else
                    {
                        key.DeleteValue(AutoStartValueName, false);
                    }
                }
            }
            catch { }
        }

        private void OnSnapshotUpdated(SnapshotState snap)
        {
            _latestSnapshot = snap;
            if (Application.Current == null) return;
            Application.Current.Dispatcher.BeginInvoke(new Action(() =>
            {
                PushSnapshotToWindows(snap);
                if (_panelWindow != null) _panelWindow.UpdateSnapshot(snap, false);
                if (_trayIcon != null)
                {
                    string tip = string.Format("oi · 运行 {0} / 待确认 {1} / 完成 {2}",
                        snap.WorkingCount, snap.AttentionCount, snap.DoneCount);
                    if (tip.Length > 63) tip = tip.Substring(0, 63);
                    _trayIcon.Text = tip;
                }
            }));
        }

        private void OnAlertTriggered(AlertKind kind, string summary, AgentItem target)
        {
            if (kind == AlertKind.Attention)
            {
                SoundChime.PlayAttention(Settings.SoundMuted);
            }
            else if (kind == AlertKind.Done)
            {
                SoundChime.PlayDone(Settings.SoundMuted);
            }
        }

        private void PushSnapshotToWindows(SnapshotState snap)
        {
            foreach (var w in _windows)
            {
                w.ApplySnapshot(snap, false);
            }
        }

        public void ExitApp()
        {
            Dispose();
            if (Application.Current != null)
            {
                Application.Current.Shutdown();
            }
        }

        public void Dispose()
        {
            Win32Native.UiThreadInvoke = null;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            if (_displayDebounceTimer != null) _displayDebounceTimer.Stop();
            if (_pollTimer != null) _pollTimer.Stop();
            if (_uiRefreshTimer != null) _uiRefreshTimer.Stop();
            if (_hotkeyMonitor != null)
            {
                _hotkeyMonitor.Dispose();
                _hotkeyMonitor = null;
            }
            if (_panelWindow != null)
            {
                try { _panelWindow.Close(); } catch { }
                _panelWindow = null;
            }
            if (_activeShield != null)
            {
                try { _activeShield.CloseImmediate(); } catch { }
                _activeShield = null;
            }
            foreach (var w in _windows)
            {
                try { w.Close(); } catch { }
            }
            _windows.Clear();
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                try { if (_trayIcon.ContextMenuStrip != null) _trayIcon.ContextMenuStrip.Dispose(); } catch { }
                _trayIcon.Dispose();
                _trayIcon = null;
            }
            if (_trayDrawingIcon != null)
            {
                _trayDrawingIcon.Dispose();
                _trayDrawingIcon = null;
            }
        }

        private static Icon CreateTrayIcon()
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);

                using (var bgBrush = new SolidBrush(Color.FromArgb(245, 20, 24, 34)))
                using (var borderPen = new Pen(Color.FromArgb(140, 255, 255, 255), 1.5f))
                using (var path = RoundedRect(new Rectangle(2, 6, 28, 20), 10))
                {
                    g.FillPath(bgBrush, path);
                    g.DrawPath(borderPen, path);
                }

                using (var green = new SolidBrush(Color.FromArgb(255, 34, 197, 94)))
                using (var cyan = new SolidBrush(Color.FromArgb(255, 56, 189, 248)))
                {
                    g.FillEllipse(green, 8, 12, 7, 7);
                    g.FillEllipse(cyan, 18, 12, 7, 7);
                }

                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    using (var raw = Icon.FromHandle(hIcon))
                    {
                        return (Icon)raw.Clone();
                    }
                }
                finally
                {
                    Win32Native.DestroyIcon(hIcon);
                }
            }
        }

        private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
        {
            int d = radius * 2;
            var path = new GraphicsPath();
            path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    public static class Program
    {
        private static Mutex _mutex;

        [STAThread]
        public static void Main(string[] args)
        {
            bool createdNew;
            _mutex = new Mutex(true, "Local\\OiOrcaIslandSingleInstance", out createdNew);
            if (!createdNew)
            {
                return;
            }

            Win32Native.EnablePerMonitorDpiAwareness();

            var app = new Application
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown
            };

            IslandManager manager = null;
            app.DispatcherUnhandledException += (s, e) =>
            {
                try { OrcaService.Log("UI unhandled exception: " + e.Exception); } catch { }
                try { if (manager != null) manager.Dispose(); } catch { }
            };
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                try { OrcaService.Log("Domain unhandled exception: " + e.ExceptionObject); } catch { }
                try { if (manager != null) manager.Dispose(); } catch { }
            };
            app.Startup += (s, e) =>
            {
                manager = new IslandManager();
            };
            app.Exit += (s, e) =>
            {
                if (manager != null) manager.Dispose();
                if (_mutex != null)
                {
                    try { _mutex.ReleaseMutex(); } catch { }
                    _mutex.Dispose();
                }
            };

            app.Run();
        }
    }
}
