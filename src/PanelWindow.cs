using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;

namespace OiApp
{
    public class PanelWindow : Window
    {
        private readonly IslandManager _manager;

        private Border _outerRim;
        private Border _cardBorder;
        private ScrollViewer _scrollViewer;
        private ScaleTransform _scaleTf;
        private TranslateTransform _slideTf;
        private TransformGroup _tfGroup;

        private IslandWindow _anchorIsland;
        private SnapshotState _lastSnapshot = new SnapshotState();
        private string _lastSig = "";
        private bool _isOpen = false;
        private bool _isClosingAnim = false;
        private bool _isSwitching = false;
        private int _animToken = 0;
        private DateTime _lastClosedUtc = DateTime.MinValue;
        private DateTime _lastOpenedUtc = DateTime.MinValue;

        // Low-level mouse hook installed ONLY while PanelWindow is open so clicking
        // anywhere outside reliably collapses the panel even if Windows skips Deactivated.
        private Win32Native.LowLevelKeyboardProc _mouseProc;
        private IntPtr _mouseHookId = IntPtr.Zero;

        // Pre-frozen brushes matching IslandWindow
        private static readonly Brush OuterRimBg = MakeBrush("#52000000");
        private static readonly Brush BgGradientExpanded = MakeVerticalBrush("#F7151923", "#F00E1118");
        private static readonly Brush BorderColor = MakeBrush("#40FFFFFF");
        private static readonly Brush TextPrimary = MakeBrush("#F8FAFC");
        private static readonly Brush TextSecondary = MakeBrush("#A8B4C6");
        private static readonly Brush TextMuted = MakeBrush("#6E7B91");
        private static readonly Brush DotAttention = MakeBrush("#F59E0B");
        private static readonly Brush DotWorking = MakeBrush("#22C55E");
        private static readonly Brush DotDone = MakeBrush("#38BDF8");
        private static readonly Brush DividerBrush = MakeBrush("#24FFFFFF");
        private static readonly Brush SubtlePillBg = MakeBrush("#1AFFFFFF");
        private static readonly Brush BtnActiveBg = MakeBrush("#3238BDF8");
        private static readonly Brush BtnActiveBorder = MakeBrush("#7838BDF8");
        private static readonly Brush BtnIdleBg = MakeBrush("#14FFFFFF");
        private static readonly Brush BtnHoverBg = MakeBrush("#28FFFFFF");
        private static readonly Brush BtnIdleBorder = MakeBrush("#1CFFFFFF");
        private static readonly Brush RowBgNormal = MakeBrush("#0FFFFFFF");
        private static readonly Brush RowBgHover = MakeBrush("#24FFFFFF");
        private static readonly Brush RowBgUnread = MakeBrush("#2238BDF8");
        private static readonly Brush RowBgAttention = MakeBrush("#26F59E0B");
        private static readonly Brush RowBorderNormal = MakeBrush("#16FFFFFF");
        private static readonly Brush RowBorderUnread = MakeBrush("#5538BDF8");
        private static readonly Brush RowBorderAttention = MakeBrush("#66F59E0B");
        private static readonly Brush BadgeAgyBg = MakeBrush("#2A818CF8");
        private static readonly Brush BadgeAgyFg = MakeBrush("#A5B4FC");
        private static readonly Brush BadgeOmpBg = MakeBrush("#2AC084FC");
        private static readonly Brush BadgeOmpFg = MakeBrush("#D8B4FE");
        private static readonly Brush BadgeCcBg = MakeBrush("#2AFB923C");
        private static readonly Brush BadgeCcFg = MakeBrush("#FDBA74");
        private static readonly Brush BadgeCdxBg = MakeBrush("#2A34D399");
        private static readonly Brush BadgeCdxFg = MakeBrush("#6EE7B7");
        private static readonly Brush BadgeGemBg = MakeBrush("#2A60A5FA");
        private static readonly Brush BadgeGemFg = MakeBrush("#93C5FD");
        private static readonly Brush StateDoneBg = MakeBrush("#2838BDF8");
        private static readonly Brush StateDoneFg = MakeBrush("#7DD3FC");
        private static readonly Brush StateAttnBg = MakeBrush("#32F59E0B");
        private static readonly Brush StateAttnFg = MakeBrush("#FCD34D");
        private static readonly Brush StateWorkBg = MakeBrush("#2822C55E");
        private static readonly Brush StateWorkFg = MakeBrush("#86EFAC");

        public bool IsPanelOpen { get { return _isOpen && !_isClosingAnim; } }
        public IslandWindow AnchorIsland { get { return _anchorIsland; } }
        public bool WasJustClosed { get { return (DateTime.UtcNow - _lastClosedUtc).TotalMilliseconds < 240; } }

        public PanelWindow(IslandManager manager)
        {
            _manager = manager;

            Title = "oi-panel";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.Manual;
            SnapsToDevicePixels = true;
            UseLayoutRounding = true;
            Focusable = false;
            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");

            _scaleTf = new ScaleTransform(0.94, 0.94);
            _slideTf = new TranslateTransform(0, 0);
            _tfGroup = new TransformGroup();
            _tfGroup.Children.Add(_scaleTf);
            _tfGroup.Children.Add(_slideTf);

            _outerRim = new Border
            {
                Background = OuterRimBg,
                CornerRadius = new CornerRadius(18),
                Padding = new Thickness(2),
                Margin = new Thickness(12), // room for slide offset without clipping
                Opacity = 0.0,
                RenderTransform = _tfGroup,
                RenderTransformOrigin = new Point(0.5, 0.0)
            };

            _cardBorder = new Border
            {
                Background = BgGradientExpanded,
                BorderBrush = BorderColor,
                BorderThickness = new Thickness(1.2),
                CornerRadius = new CornerRadius(16),
                ClipToBounds = true
            };

            _outerRim.Child = _cardBorder;
            Content = _outerRim;

            SourceInitialized += (s, e) =>
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                // Keep WS_EX_NOACTIVATE so opening/closing oi NEVER steals focus from Orca or causes window flicker
                Win32Native.SetToolWindowStyle(hwnd, true);
            };

            Deactivated += (s, e) =>
            {
                if (_isOpen && !_isClosingAnim && (DateTime.UtcNow - _lastOpenedUtc).TotalMilliseconds > 200)
                {
                    CloseAnimated();
                }
            };

            PreviewKeyDown += (s, e) =>
            {
                if (_isOpen && (e.Key == Key.Escape || e.Key == Key.Back || e.Key == Key.BrowserBack))
                {
                    e.Handled = true;
                    CloseAnimated();
                }
            };

            PreviewMouseDown += (s, e) =>
            {
                if (_isOpen && e.ChangedButton == MouseButton.XButton1)
                {
                    e.Handled = true;
                    CloseAnimated();
                }
            };

            Closed += (s, e) => UninstallOutsideClickHook();
        }

        private void InstallOutsideClickHook()
        {
            if (_mouseHookId != IntPtr.Zero) return;
            try
            {
                _mouseProc = OutsideMouseHookCallback;
                using (var curProc = Process.GetCurrentProcess())
                using (var curMod = curProc.MainModule)
                {
                    IntPtr hMod = Win32Native.GetModuleHandle(curMod != null ? curMod.ModuleName : null);
                    _mouseHookId = Win32Native.SetWindowsHookEx(Win32Native.WH_MOUSE_LL, _mouseProc, hMod, 0);
                }
            }
            catch { }
        }

        private void UninstallOutsideClickHook()
        {
            if (_mouseHookId != IntPtr.Zero)
            {
                try { Win32Native.UnhookWindowsHookEx(_mouseHookId); } catch { }
                _mouseHookId = IntPtr.Zero;
            }
        }

        private IntPtr OutsideMouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && _isOpen && !_isClosingAnim)
            {
                int msg = wParam.ToInt32();
                if (msg == Win32Native.WM_XBUTTONDOWN)
                {
                    int xBtn = (Marshal.ReadInt32(lParam, 8) >> 16) & 0xFFFF;
                    if (xBtn == 1)
                    {
                        Dispatcher.BeginInvoke(new Action(() => CloseAnimated()));
                        return (IntPtr)1; // swallow Back so Chrome/Explorer behind does not navigate back
                    }
                }

                if (msg == Win32Native.WM_LBUTTONDOWN ||
                    msg == Win32Native.WM_RBUTTONDOWN ||
                    msg == Win32Native.WM_MBUTTONDOWN ||
                    msg == Win32Native.WM_XBUTTONDOWN)
                {
                    if ((DateTime.UtcNow - _lastOpenedUtc).TotalMilliseconds > 140)
                    {
                        int clickX = Marshal.ReadInt32(lParam);
                        int clickY = Marshal.ReadInt32(lParam, 4);

                        bool insidePanel = false;
                        IntPtr hwnd = new WindowInteropHelper(this).Handle;
                        if (hwnd != IntPtr.Zero)
                        {
                            Win32Native.RECT r;
                            if (Win32Native.GetWindowRect(hwnd, out r))
                            {
                                insidePanel = (clickX >= r.Left && clickX <= r.Right && clickY >= r.Top && clickY <= r.Bottom);
                            }
                        }

                        bool insideAnchorPill = false;
                        if (!insidePanel && _anchorIsland != null)
                        {
                            var pr = _anchorIsland.GetPillPixelRect();
                            insideAnchorPill = (clickX >= pr.Left && clickX <= pr.Right && clickY >= pr.Top && clickY <= pr.Bottom);
                        }

                        // Clicking outside both panel & pill closes smoothly without swallowing the user's click
                        if (!insidePanel && !insideAnchorPill)
                        {
                            Dispatcher.BeginInvoke(new Action(() => CloseAnimated()));
                        }
                    }
                }
            }
            return Win32Native.CallNextHookEx(_mouseHookId, nCode, wParam, lParam);
        }

        public void OpenFor(IslandWindow island, SnapshotState snap)
        {
            _anchorIsland = island;
            _lastSnapshot = snap ?? new SnapshotState();
            _isOpen = true;
            _isClosingAnim = false;
            _isSwitching = false;
            _lastOpenedUtc = DateTime.UtcNow;
            _lastSig = "";

            int token = ++_animToken;

            RebuildContent();
            SnapAnchor dir = island.GetExpandDirection();

            // Pre-position off-opacity BEFORE showing so a 1-frame pop is physically impossible
            StopAnimations();
            double startDx, startDy;
            GetEntranceVector(dir, out startDx, out startDy);
            _outerRim.RenderTransformOrigin = GetOriginForDirection(dir);
            _outerRim.Opacity = 0.0;
            _scaleTf.ScaleX = 0.93;
            _scaleTf.ScaleY = 0.93;
            _slideTf.X = startDx;
            _slideTf.Y = startDy;

            PositionBesideAnchor();

            if (!IsVisible) Show();
            else Visibility = Visibility.Visible;

            island.SetPanelActiveVisual(true);
            InstallOutsideClickHook();
            _manager.Service.TriggerPollNow(true);

            // Run pure GPU 60fps composition entrance animation on next render frame
            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
            {
                if (token != _animToken || !_isOpen || _isClosingAnim) return;

                var ease = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 4.5 };
                var dur = TimeSpan.FromMilliseconds(240);

                _outerRim.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
                _scaleTf.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.93, 1.0, dur) { EasingFunction = ease });
                _scaleTf.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.93, 1.0, dur) { EasingFunction = ease });
                if (startDx != 0) _slideTf.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(startDx, 0.0, dur) { EasingFunction = ease });
                if (startDy != 0) _slideTf.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(startDy, 0.0, dur) { EasingFunction = ease });
            }));
        }

        public void CloseAnimated()
        {
            if (!_isOpen || _isClosingAnim) return;
            _isClosingAnim = true;
            _lastClosedUtc = DateTime.UtcNow;
            int token = ++_animToken;
            UninstallOutsideClickHook();

            if (_anchorIsland != null) _anchorIsland.SetPanelActiveVisual(false);

            SnapAnchor dir = _anchorIsland != null ? _anchorIsland.GetExpandDirection() : SnapAnchor.TopEdge;
            double endDx, endDy;
            GetEntranceVector(dir, out endDx, out endDy);
            endDx *= 0.75;
            endDy *= 0.75;

            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            var dur = TimeSpan.FromMilliseconds(165);

            var fadeOut = new DoubleAnimation(_outerRim.Opacity, 0.0, dur) { EasingFunction = ease };
            var sx = new DoubleAnimation(_scaleTf.ScaleX, 0.94, dur) { EasingFunction = ease };
            var sy = new DoubleAnimation(_scaleTf.ScaleY, 0.94, dur) { EasingFunction = ease };

            fadeOut.Completed += (s, e) =>
            {
                if (token != _animToken) return;
                _isOpen = false;
                _isClosingAnim = false;
                _isSwitching = false;
                StopAnimations();
                Visibility = Visibility.Hidden;
            };

            _outerRim.BeginAnimation(UIElement.OpacityProperty, fadeOut);
            _scaleTf.BeginAnimation(ScaleTransform.ScaleXProperty, sx);
            _scaleTf.BeginAnimation(ScaleTransform.ScaleYProperty, sy);
            if (endDx != 0) _slideTf.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(_slideTf.X, endDx, dur) { EasingFunction = ease });
            if (endDy != 0) _slideTf.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(_slideTf.Y, endDy, dur) { EasingFunction = ease });
        }

        public void CloseImmediate()
        {
            _animToken++;
            _isOpen = false;
            _isClosingAnim = false;
            _isSwitching = false;
            UninstallOutsideClickHook();
            if (_anchorIsland != null) _anchorIsland.SetPanelActiveVisual(false);
            StopAnimations();
            if (IsVisible) Visibility = Visibility.Hidden;
        }

        public void UpdateSnapshot(SnapshotState snap, bool force)
        {
            _lastSnapshot = snap ?? new SnapshotState();
            if (!_isOpen || _isClosingAnim || _isSwitching) return;

            string sig = ComputeSig(_lastSnapshot);
            if (!force && sig == _lastSig) return;
            _lastSig = sig;

            RebuildContent();
            PositionBesideAnchor();
        }

        private void StopAnimations()
        {
            _outerRim.BeginAnimation(UIElement.OpacityProperty, null);
            _scaleTf.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _scaleTf.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            _slideTf.BeginAnimation(TranslateTransform.XProperty, null);
            _slideTf.BeginAnimation(TranslateTransform.YProperty, null);
        }

        private static void GetEntranceVector(SnapAnchor dir, out double dx, out double dy)
        {
            dx = 0; dy = 0;
            if (dir == SnapAnchor.TopEdge) dy = -10.0;
            else if (dir == SnapAnchor.BottomEdge) dy = 10.0;
            else if (dir == SnapAnchor.LeftEdge) dx = -10.0;
            else if (dir == SnapAnchor.RightEdge) dx = 10.0;
        }

        private static Point GetOriginForDirection(SnapAnchor dir)
        {
            if (dir == SnapAnchor.TopEdge) return new Point(0.5, 0.0);
            if (dir == SnapAnchor.BottomEdge) return new Point(0.5, 1.0);
            if (dir == SnapAnchor.LeftEdge) return new Point(0.0, 0.5);
            if (dir == SnapAnchor.RightEdge) return new Point(1.0, 0.5);
            return new Point(0.5, 0.0);
        }

        private string ComputeSig(SnapshotState snap)
        {
            var sb = new StringBuilder(256);
            sb.Append(_manager.Settings.SizePresetName).Append('|')
              .Append(_manager.Settings.SoundMuted ? '1' : '0').Append('|')
              .Append(_anchorIsland != null ? _anchorIsland.GetAnchorName() : "").Append('|')
              .Append(snap.OrcaReachable ? '1' : '0').Append('|')
              .Append(snap.ConnectedRemoteCount).Append('|')
              .Append(snap.AttentionCount).Append(',').Append(snap.WorkingCount).Append(',').Append(snap.DoneCount);
            if (snap.Items != null)
            {
                foreach (var it in snap.Items)
                {
                    sb.Append(';').Append(it.UniqueKey).Append(':')
                      .Append((int)it.StateKind).Append(':')
                      .Append(it.IsUnreadAlert ? '1' : '0').Append(':')
                      .Append(it.DisplayTitle).Append(':')
                      .Append(it.TimeAgoLabel);
                }
            }
            return sb.ToString();
        }

        private void RebuildContent()
        {
            var snap = _lastSnapshot ?? new SnapshotState();
            double panelW = _manager.Settings.GetPanelWidth();
            double maxScrollH = _manager.Settings.GetPanelMaxScrollHeight();
            double k = Clamp(_manager.Settings.GetScaleFactor() * 0.88, 1.15, 2.25);

            var container = new StackPanel
            {
                Orientation = Orientation.Vertical,
                Width = panelW,
                Margin = new Thickness(14, 11, 14, 11)
            };

            // Row 1: Orca badge + Dock buttons + Mute + Close
            var header = new DockPanel { LastChildFill = false, Margin = new Thickness(2, 0, 2, 7 * k) };

            var titleGroup = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            titleGroup.Children.Add(new TextBlock
            {
                Text = "oi",
                Foreground = TextPrimary,
                FontSize = 13.5 * k,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            titleGroup.Children.Add(new Border
            {
                Background = SubtlePillBg,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6 * k, 1.5, 6 * k, 1.5),
                Margin = new Thickness(7, 1, 0, 0),
                Child = new TextBlock
                {
                    Text = snap.ConnectedRemoteCount > 0
                        ? string.Format("Orca · {0} 远端", snap.ConnectedRemoteCount)
                        : "Orca",
                    Foreground = TextSecondary,
                    FontSize = 10 * k
                }
            });
            DockPanel.SetDock(titleGroup, Dock.Left);
            header.Children.Add(titleGroup);

            var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            SnapAnchor curAnchor = _anchorIsland != null ? _anchorIsland.GetCurrentAnchor() : SnapAnchor.TopEdge;
            controls.Children.Add(MakeToolbarBtn("顶", curAnchor == SnapAnchor.TopEdge, "此屏贴顶居中", k, () => SnapAnchorIsland(SnapAnchor.TopEdge)));
            controls.Children.Add(MakeToolbarBtn("底", curAnchor == SnapAnchor.BottomEdge, "此屏贴任务栏", k, () => SnapAnchorIsland(SnapAnchor.BottomEdge)));
            controls.Children.Add(MakeToolbarBtn("左", curAnchor == SnapAnchor.LeftEdge, "此屏贴左侧", k, () => SnapAnchorIsland(SnapAnchor.LeftEdge)));
            controls.Children.Add(MakeToolbarBtn("右", curAnchor == SnapAnchor.RightEdge, "此屏贴右侧", k, () => SnapAnchorIsland(SnapAnchor.RightEdge)));

            controls.Children.Add(new Border { Width = 1, Height = 12 * k, Background = DividerBrush, Margin = new Thickness(4, 0, 4, 0) });

            bool muted = _manager.Settings.SoundMuted;
            controls.Children.Add(MakeToolbarBtn(muted ? "静" : "音", !muted, muted ? "点击取消静音" : "点击静音", k, () => _manager.ToggleMute()));
            controls.Children.Add(MakeToolbarBtn("×", false, "收起", k, () => CloseAnimated()));

            DockPanel.SetDock(controls, Dock.Right);
            header.Children.Add(controls);
            container.Children.Add(header);

            // Row 2: Size preset switcher + hint + clear done
            var subBar = new DockPanel { LastChildFill = false, Margin = new Thickness(2, 0, 2, 8 * k) };

            var sizeGroup = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            sizeGroup.Children.Add(new TextBlock
            {
                Text = "尺寸",
                Foreground = TextMuted,
                FontSize = 10 * k,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 5, 0)
            });
            SizePreset curSize = _manager.Settings.GetSizePreset();
            sizeGroup.Children.Add(MakeToolbarBtn("小", curSize == SizePreset.Small, "小尺寸", k * 0.92, () => _manager.SetSizePreset(SizePreset.Small)));
            sizeGroup.Children.Add(MakeToolbarBtn("中", curSize == SizePreset.Medium, "中等尺寸（默认）", k * 0.92, () => _manager.SetSizePreset(SizePreset.Medium)));
            sizeGroup.Children.Add(MakeToolbarBtn("大", curSize == SizePreset.Large, "大尺寸", k * 0.92, () => _manager.SetSizePreset(SizePreset.Large)));
            sizeGroup.Children.Add(MakeToolbarBtn("特大", curSize == SizePreset.XLarge, "特大尺寸", k * 0.92, () => _manager.SetSizePreset(SizePreset.XLarge)));

            sizeGroup.Children.Add(new TextBlock
            {
                Text = "  Ctrl+O+I 展开 · 返回键收回",
                Foreground = TextMuted,
                FontSize = 9.5 * k,
                VerticalAlignment = VerticalAlignment.Center
            });
            DockPanel.SetDock(sizeGroup, Dock.Left);
            subBar.Children.Add(sizeGroup);

            if (snap.DoneCount > 0)
            {
                var clearBtn = new TextBlock
                {
                    Text = "清空已完成",
                    Foreground = TextSecondary,
                    FontSize = 10.2 * k,
                    Cursor = Cursors.Hand,
                    VerticalAlignment = VerticalAlignment.Center
                };
                clearBtn.MouseEnter += (s, e) => clearBtn.Foreground = TextPrimary;
                clearBtn.MouseLeave += (s, e) => clearBtn.Foreground = TextSecondary;
                clearBtn.MouseLeftButtonUp += (s, e) =>
                {
                    e.Handled = true;
                    _manager.Service.ClearAllDoneItems(snap.Items);
                };
                DockPanel.SetDock(clearBtn, Dock.Right);
                subBar.Children.Add(clearBtn);
            }
            container.Children.Add(subBar);

            container.Children.Add(new Border
            {
                Height = 1,
                Background = DividerBrush,
                Margin = new Thickness(0, 0, 0, 8 * k)
            });

            double prevScrollOffset = 0.0;
            if (_scrollViewer != null)
            {
                try { prevScrollOffset = _scrollViewer.VerticalOffset; } catch { }
            }
            _scrollViewer = null;

            if (snap.Items == null || snap.Items.Count == 0)
            {
                container.Children.Add(new Border
                {
                    Padding = new Thickness(8, 20 * k, 8, 20 * k),
                    Child = new TextBlock
                    {
                        Text = snap.OrcaReachable
                            ? string.Format("当前没有运行中或 {0} 分钟内完成的 Orca 会话", _manager.Settings.DoneRetentionMinutes)
                            : "未能连接到 Orca，请确认 Orca 已启动",
                        Foreground = TextMuted,
                        FontSize = 11.8 * k,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        TextWrapping = TextWrapping.Wrap
                    }
                });
            }
            else
            {
                var scroll = new ScrollViewer
                {
                    MaxHeight = maxScrollH,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
                };
                var listStack = new StackPanel { Orientation = Orientation.Vertical };
                foreach (var item in snap.Items)
                {
                    listStack.Children.Add(MakeAgentRow(item, panelW, k));
                }
                scroll.Content = listStack;
                _scrollViewer = scroll;
                if (prevScrollOffset > 0.0)
                {
                    double restore = prevScrollOffset;
                    scroll.Loaded += (ls, le) => scroll.ScrollToVerticalOffset(restore);
                }
                container.Children.Add(scroll);
            }

            _cardBorder.Child = container;
            _lastSig = ComputeSig(snap);
        }

        private void SnapAnchorIsland(SnapAnchor anchor)
        {
            if (_anchorIsland == null) return;
            _anchorIsland.SnapToEdge(anchor);
            RebuildContent();
            PositionBesideAnchor();
        }

        private UIElement MakeToolbarBtn(string text, bool active, string tooltip, double k, Action onClick)
        {
            var b = new Border
            {
                Background = active ? BtnActiveBg : BtnIdleBg,
                BorderBrush = active ? BtnActiveBorder : BtnIdleBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6 * k, 1.8 * k, 6 * k, 1.8 * k),
                Margin = new Thickness(2, 0, 2, 0),
                Cursor = Cursors.Hand,
                ToolTip = tooltip,
                Child = new TextBlock
                {
                    Text = text,
                    Foreground = active ? TextPrimary : TextSecondary,
                    FontSize = 10.2 * k,
                    FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal
                }
            };
            b.MouseEnter += (s, e) => { if (!active) b.Background = BtnHoverBg; };
            b.MouseLeave += (s, e) => { if (!active) b.Background = BtnIdleBg; };
            b.MouseLeftButtonUp += (s, e) =>
            {
                e.Handled = true;
                onClick();
            };
            return b;
        }

        private UIElement MakeAgentRow(AgentItem item, double panelW, double k)
        {
            Brush baseBg = RowBgNormal;
            Brush borderBrush = RowBorderNormal;
            if (item.StateKind == AgentStateKind.NeedsAttention)
            {
                baseBg = RowBgAttention;
                borderBrush = RowBorderAttention;
            }
            else if (item.IsUnreadAlert)
            {
                baseBg = RowBgUnread;
                borderBrush = RowBorderUnread;
            }

            var card = new Border
            {
                Background = baseBg,
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10 * k, 7.5 * k, 10 * k, 7.5 * k),
                Margin = new Thickness(0, 0, 0, 6 * k),
                Cursor = Cursors.Hand
            };

            var statePill = MakeStatePill(item, k) as Border;

            card.MouseEnter += (s, e) => card.Background = RowBgHover;
            card.MouseLeave += (s, e) => card.Background = baseBg;
            card.MouseLeftButtonUp += (s, e) =>
            {
                if (_isClosingAnim || _isSwitching) return;
                _isSwitching = true;
                e.Handled = true;

                // Pre-authorize Orca foreground from this real user-input event context
                Win32Native.PreAllowOrcaForeground();

                card.Background = BtnActiveBg;
                card.BorderBrush = BtnActiveBorder;
                if (statePill != null && statePill.Child is TextBlock)
                {
                    ((TextBlock)statePill.Child).Text = "切换中…";
                }

                // Trigger focus immediately (bridge ~10ms, or priority CLI fallback)
                var unused = _manager.Service.FocusSessionAsync(item);

                // Keep crisp 70ms click highlight, then smoothly glide panel away (token-guarded)
                int clickToken = _animToken;
                var closeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(70) };
                closeTimer.Tick += (ts, te) =>
                {
                    closeTimer.Stop();
                    if (clickToken == _animToken) CloseAnimated();
                };
                closeTimer.Start();
            };

            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Brush dotColor = item.StateKind == AgentStateKind.NeedsAttention
                ? DotAttention
                : (item.StateKind == AgentStateKind.Working ? DotWorking : DotDone);

            var dot = new Ellipse
            {
                Width = 8 * k,
                Height = 8 * k,
                Fill = dotColor,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8 * k, 0)
            };
            Grid.SetRow(dot, 0);
            Grid.SetColumn(dot, 0);
            grid.Children.Add(dot);

            var titleRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            titleRow.Children.Add(MakeAgentBadge(item.AgentBadge, k));
            titleRow.Children.Add(new TextBlock
            {
                Text = item.DisplayTitle,
                Foreground = TextPrimary,
                FontSize = 12 * k,
                FontWeight = FontWeights.Medium,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = Math.Max(140, panelW - 185 * k),
                VerticalAlignment = VerticalAlignment.Center
            });
            Grid.SetRow(titleRow, 0);
            Grid.SetColumn(titleRow, 1);
            grid.Children.Add(titleRow);

            var rightPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0)
            };
            if (statePill != null) rightPanel.Children.Add(statePill);

            if (item.StateKind == AgentStateKind.DoneRecent)
            {
                var dismiss = new TextBlock
                {
                    Text = "×",
                    Foreground = TextMuted,
                    FontSize = 13 * k,
                    Margin = new Thickness(4, -1, 0, 0),
                    Padding = new Thickness(5, 1, 5, 1),
                    Cursor = Cursors.Hand,
                    ToolTip = "移除此条已完成记录"
                };
                dismiss.MouseEnter += (s, e) => dismiss.Foreground = TextPrimary;
                dismiss.MouseLeave += (s, e) => dismiss.Foreground = TextMuted;
                dismiss.MouseLeftButtonDown += (s, e) => { e.Handled = true; };
                dismiss.MouseLeftButtonUp += (s, e) =>
                {
                    e.Handled = true;
                    _manager.Service.DismissDoneItem(item);
                };
                rightPanel.Children.Add(dismiss);
            }
            Grid.SetRow(rightPanel, 0);
            Grid.SetColumn(rightPanel, 2);
            grid.Children.Add(rightPanel);

            string kindText = item.Kind == "chat" ? "对话" : "终端";
            var meta = new TextBlock
            {
                Text = string.Format("{0}  ·  {1}  ·  {2}", item.HostLabel, item.TimeAgoLabel, kindText),
                Foreground = TextMuted,
                FontSize = 10.5 * k,
                Margin = new Thickness(0, 3 * k, 0, 0)
            };
            Grid.SetRow(meta, 1);
            Grid.SetColumn(meta, 1);
            Grid.SetColumnSpan(meta, 2);
            grid.Children.Add(meta);

            card.Child = grid;
            return card;
        }

        private static UIElement MakeAgentBadge(string badge, double k)
        {
            Brush bg = BadgeAgyBg, fg = BadgeAgyFg;
            if (badge == "OMP") { bg = BadgeOmpBg; fg = BadgeOmpFg; }
            else if (badge == "CC") { bg = BadgeCcBg; fg = BadgeCcFg; }
            else if (badge == "CDX") { bg = BadgeCdxBg; fg = BadgeCdxFg; }
            else if (badge == "GEM") { bg = BadgeGemBg; fg = BadgeGemFg; }

            return new Border
            {
                Background = bg,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(4.5 * k, 1 * k, 4.5 * k, 1 * k),
                Margin = new Thickness(0, 0, 6 * k, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = badge,
                    Foreground = fg,
                    FontSize = 9.5 * k,
                    FontWeight = FontWeights.Bold
                }
            };
        }

        private static UIElement MakeStatePill(AgentItem item, double k)
        {
            Brush bg = StateDoneBg, fg = StateDoneFg;
            if (item.StateKind == AgentStateKind.NeedsAttention) { bg = StateAttnBg; fg = StateAttnFg; }
            else if (item.StateKind == AgentStateKind.Working) { bg = StateWorkBg; fg = StateWorkFg; }

            return new Border
            {
                Background = bg,
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6 * k, 1.5 * k, 6 * k, 1.5 * k),
                Child = new TextBlock
                {
                    Text = item.StateLabel,
                    Foreground = fg,
                    FontSize = 10 * k,
                    FontWeight = FontWeights.Medium
                }
            };
        }

        public void PositionBesideAnchor()
        {
            if (_anchorIsland == null) return;
            try
            {
                _outerRim.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double dipW = Math.Max(320, Math.Ceiling(_outerRim.DesiredSize.Width));
                double dipH = Math.Max(120, Math.Ceiling(_outerRim.DesiredSize.Height));

                var screen = _anchorIsland.TargetScreen;
                var bounds = screen.Bounds;
                var work = screen.WorkingArea;
                double scale = Win32Native.GetDpiScaleAtPoint(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
                if (scale <= 0) scale = 1.0;

                double wpfScale = scale;
                var ps = PresentationSource.FromVisual(this);
                if (ps != null && ps.CompositionTarget != null && ps.CompositionTarget.TransformToDevice.M11 > 0)
                {
                    wpfScale = ps.CompositionTarget.TransformToDevice.M11;
                }

                // Reconcile mixed-DPI monitor scaling so WPF never clips on secondary or hot-plugged screens
                if (Math.Abs(scale - wpfScale) > 0.01)
                {
                    double ratio = scale / wpfScale;
                    _outerRim.LayoutTransform = new ScaleTransform(ratio, ratio);
                }
                else if (_outerRim.LayoutTransform != Transform.Identity)
                {
                    _outerRim.LayoutTransform = Transform.Identity;
                }

                _outerRim.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double desiredW = Math.Max(320 * (scale / wpfScale), Math.Ceiling(_outerRim.DesiredSize.Width));
                double desiredH = Math.Max(120 * (scale / wpfScale), Math.Ceiling(_outerRim.DesiredSize.Height));

                int pxW = (int)Math.Ceiling(desiredW * wpfScale);
                int pxH = (int)Math.Ceiling(desiredH * wpfScale);
                int padPx = (int)Math.Round(12 * scale); // _outerRim Margin
                int gapPx = (int)Math.Round(8 * scale);

                System.Drawing.Rectangle pillRect = _anchorIsland.GetPillPixelRect();
                SnapAnchor dir = _anchorIsland.GetExpandDirection();

                int pxX;
                int pxY;

                if (dir == SnapAnchor.LeftEdge)
                {
                    pxX = pillRect.Right + gapPx - padPx;
                    pxY = (pillRect.Top + pillRect.Height / 2) - pxH / 2;
                }
                else if (dir == SnapAnchor.RightEdge)
                {
                    pxX = pillRect.Left - gapPx - pxW + padPx;
                    pxY = (pillRect.Top + pillRect.Height / 2) - pxH / 2;
                }
                else if (dir == SnapAnchor.BottomEdge)
                {
                    pxX = (pillRect.Left + pillRect.Width / 2) - pxW / 2;
                    pxY = pillRect.Top - gapPx - pxH + padPx;
                }
                else // TopEdge (or Free in upper half)
                {
                    pxX = (pillRect.Left + pillRect.Width / 2) - pxW / 2;
                    pxY = pillRect.Bottom + gapPx - padPx;
                }

                // Keep visible card strictly inside monitor work area (safe when work area < panel size)
                int minX = work.Left + 4 - padPx;
                int maxX = work.Right - pxW - 4 + padPx;
                int minY = bounds.Top + 4 - padPx;
                int maxY = work.Bottom - pxH - 4 + padPx;
                if (maxX < minX) pxX = minX;
                else if (pxX < minX) pxX = minX;
                else if (pxX > maxX) pxX = maxX;
                if (maxY < minY) pxY = minY;
                else if (pxY < minY) pxY = minY;
                else if (pxY > maxY) pxY = maxY;

                Width = desiredW;
                Height = desiredH;
                Left = pxX / wpfScale;
                Top = pxY / wpfScale;
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    // P1-4: Always pass noActivate=true and only showWindow if already visible
                    Win32Native.MoveWindowPixels(hwnd, pxX, pxY, pxW, pxH, true, IsVisible);
                }
            }
            catch { }
        }

        private static double Clamp(double v, double min, double max)
        {
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }

        private static SolidColorBrush MakeBrush(string hex)
        {
            var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex);
            b.Freeze();
            return b;
        }

        private static LinearGradientBrush MakeVerticalBrush(string topHex, string bottomHex)
        {
            var c1 = (Color)ColorConverter.ConvertFromString(topHex);
            var c2 = (Color)ColorConverter.ConvertFromString(bottomHex);
            var b = new LinearGradientBrush(c1, c2, 90.0);
            b.Freeze();
            return b;
        }
    }
}
