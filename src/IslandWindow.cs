using System;
using System.Collections.Generic;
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
    public class IslandWindow : Window
    {
        private readonly WinForms.Screen _screen;
        private readonly IslandManager _manager;
        private readonly string _deviceName;

        private Grid _layoutHost;
        private Border _outerShadowRim;
        private Border _shellBorder;
        private Border _pulseOverlay;
        private Border _collapsedView;
        private Border _toastBanner;

        private bool _panelOpenHere = false;
        private bool _isHovered = false;
        private bool _pulseActive = false;
        private SnapshotState _lastSnapshot = new SnapshotState();
        private string _lastRenderSig = "";
        private string _lastToastKey = "";
        private SnapAnchor? _lastLayoutDir = null;
        private int _toastAnimToken = 0;

        private ScaleTransform _toastScale = new ScaleTransform(0.95, 0.95);
        private TranslateTransform _toastSlide = new TranslateTransform();
        private TransformGroup _toastTfGroup;

        // Direct Left-drag free move state (drag > 5px = move, click <= 5px = toggle panel)
        private bool _isPressing = false;
        private bool _isMoving = false;
        private bool _didMoveDrag = false;
        private System.Drawing.Point _dragStartCursorPx;
        private int _moveStartWinX;
        private int _moveStartWinY;
        private int _currentPxX;
        private int _currentPxY;
        private int _currentPxW = 140;
        private int _currentPxH = 42;
        private int _pillPxW = 140;
        private int _pillPxH = 42;
        private const double SnapThresholdDip = 28.0;
        private const int DragThresholdPx = 5;

        // Pre-frozen static brushes
        private static readonly Brush OuterRimBg = MakeBrush("#52000000");
        private static readonly Brush BgGradientNormal = MakeVerticalBrush("#F2171B24", "#EB10131B");
        private static readonly Brush BgAlertDone = MakeVerticalBrush("#F70C2738", "#F2091E2D");
        private static readonly Brush BgAlertAttention = MakeVerticalBrush("#F7332006", "#F2241504");

        private static readonly Brush PulseDoneFill = MakeBrush("#4838BDF8");
        private static readonly Brush PulseAttentionFill = MakeBrush("#52F59E0B");

        private static readonly Brush BorderNormal = MakeBrush("#36FFFFFF");
        private static readonly Brush BorderHover = MakeBrush("#66FFFFFF");
        private static readonly Brush BorderActive = MakeBrush("#AA38BDF8");
        private static readonly Brush BorderMoving = MakeBrush("#CC38BDF8");
        private static readonly Brush BorderAlertAttention = MakeBrush("#FFF59E0B");
        private static readonly Brush BorderAttentionSteady = MakeBrush("#B8F59E0B");
        private static readonly Brush BorderAlertDone = MakeBrush("#FF38BDF8");

        private static readonly Brush ToastDoneBg = MakeVerticalBrush("#FA0B2B3F", "#F5071E2E");
        private static readonly Brush ToastDoneBorder = MakeBrush("#E638BDF8");
        private static readonly Brush ToastAttnBg = MakeVerticalBrush("#FA3A2306", "#F5281703");
        private static readonly Brush ToastAttnBorder = MakeBrush("#F0F59E0B");

        private static readonly Brush TextPrimary = MakeBrush("#F8FAFC");
        private static readonly Brush TextSecondary = MakeBrush("#A8B4C6");
        private static readonly Brush TextMuted = MakeBrush("#6E7B91");

        private static readonly Brush DotAttention = MakeBrush("#F59E0B");
        private static readonly Brush DotWorking = MakeBrush("#22C55E");
        private static readonly Brush DotDone = MakeBrush("#38BDF8");
        private static readonly Brush DotIdle = MakeBrush("#64748B");

        private static readonly Brush StateDoneFg = MakeBrush("#7DD3FC");
        private static readonly Brush StateAttnFg = MakeBrush("#FCD34D");
        private static readonly Brush ToastIconDark = MakeBrush("#0B1018");

        public WinForms.Screen TargetScreen { get { return _screen; } }
        public string ScreenDeviceName { get { return _deviceName; } }

        private MonitorPlacement Placement
        {
            get { return _manager.Settings.GetOrCreatePlacement(_deviceName); }
        }

        public SnapAnchor GetCurrentAnchor() { return Placement.GetAnchor(); }
        public string GetAnchorName() { return Placement.Anchor; }

        public SnapAnchor GetExpandDirection()
        {
            var p = Placement;
            SnapAnchor a = p.GetAnchor();
            if (a != SnapAnchor.Free) return a;
            return p.RelY > 0.55 ? SnapAnchor.BottomEdge : SnapAnchor.TopEdge;
        }

        public System.Drawing.Rectangle GetPillPixelRect()
        {
            // Return exact visible pill bounds on screen (excluding toast area if toast is open)
            double scale = GetMonitorDpiScale();
            int winX = _currentPxX;
            int winY = _currentPxY;
            if (_toastBanner.Visibility != Visibility.Visible)
            {
                return new System.Drawing.Rectangle(winX, winY, _pillPxW, _pillPxH);
            }
            SnapAnchor dir = GetExpandDirection();
            int winW = _currentPxW;
            int winH = _currentPxH;
            if (dir == SnapAnchor.TopEdge)
                return new System.Drawing.Rectangle(winX + (winW - _pillPxW) / 2, winY, _pillPxW, _pillPxH);
            if (dir == SnapAnchor.BottomEdge)
                return new System.Drawing.Rectangle(winX + (winW - _pillPxW) / 2, winY + (winH - _pillPxH), _pillPxW, _pillPxH);
            if (dir == SnapAnchor.LeftEdge)
                return new System.Drawing.Rectangle(winX, winY + (winH - _pillPxH) / 2, _pillPxW, _pillPxH);
            return new System.Drawing.Rectangle(winX + (winW - _pillPxW), winY + (winH - _pillPxH) / 2, _pillPxW, _pillPxH);
        }

        public IslandWindow(WinForms.Screen screen, IslandManager manager)
        {
            _screen = screen;
            _manager = manager;
            _deviceName = screen.DeviceName;

            Title = "oi";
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
            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");

            _layoutHost = new Grid { Background = Brushes.Transparent };

            _outerShadowRim = new Border
            {
                Background = OuterRimBg,
                CornerRadius = new CornerRadius(20),
                Padding = new Thickness(2),
                Margin = new Thickness(2),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top
            };

            _shellBorder = new Border
            {
                Background = BgGradientNormal,
                BorderBrush = BorderNormal,
                BorderThickness = new Thickness(1.2),
                CornerRadius = new CornerRadius(18),
                ClipToBounds = true
            };

            _pulseOverlay = new Border
            {
                Background = PulseDoneFill,
                CornerRadius = new CornerRadius(17),
                Opacity = 0,
                IsHitTestVisible = false
            };

            _collapsedView = new Border
            {
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            var innerGrid = new Grid();
            innerGrid.Children.Add(_pulseOverlay);
            innerGrid.Children.Add(_collapsedView);
            _shellBorder.Child = innerGrid;
            _outerShadowRim.Child = _shellBorder;

            _toastTfGroup = new TransformGroup();
            _toastTfGroup.Children.Add(_toastScale);
            _toastTfGroup.Children.Add(_toastSlide);

            _toastBanner = new Border
            {
                Visibility = Visibility.Collapsed,
                CornerRadius = new CornerRadius(13),
                BorderThickness = new Thickness(1.5),
                Cursor = Cursors.Hand,
                Padding = new Thickness(14, 9, 12, 9),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.0,
                RenderTransform = _toastTfGroup,
                RenderTransformOrigin = new Point(0.5, 0.5)
            };
            _toastBanner.MouseLeftButtonUp += OnToastClick;
            _toastBanner.MouseRightButtonUp += OnRightClick;

            _shellBorder.MouseEnter += (s, e) => { _isHovered = true; UpdateVisualAccent(); };
            _shellBorder.MouseLeave += (s, e) =>
            {
                _isHovered = false;
                if (!_isMoving) _shellBorder.Cursor = Cursors.Hand;
                UpdateVisualAccent();
            };
            _shellBorder.PreviewMouseMove += OnShellMouseMove;
            _shellBorder.PreviewMouseLeftButtonDown += OnShellMouseDown;
            _shellBorder.PreviewMouseLeftButtonUp += OnShellMouseUp;
            _shellBorder.LostMouseCapture += (s, e) =>
            {
                if (_isPressing || _isMoving) FinishPressOrMove(false);
            };
            _shellBorder.MouseRightButtonUp += OnRightClick;

            Content = _layoutHost;

            SourceInitialized += OnSourceInitialized;
        }

        private void OnSourceInitialized(object sender, EventArgs e)
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            Win32Native.SetToolWindowStyle(hwnd, true);
            RebuildLayoutHostStructure();
            RepositionWindow();
        }

        public void SetPanelActiveVisual(bool active)
        {
            _panelOpenHere = active;
            if (active && _toastBanner.Visibility == Visibility.Visible)
            {
                _toastAnimToken++;
                _toastBanner.BeginAnimation(UIElement.OpacityProperty, null);
                _toastBanner.Visibility = Visibility.Collapsed;
                _lastToastKey = "";
                RepositionWindow();
            }
            UpdateVisualAccent();
        }

        private void OnToastClick(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            Win32Native.PreAllowOrcaForeground();
            AgentItem target = _lastSnapshot != null ? _lastSnapshot.AlertTarget : null;
            string expectedKey = target != null ? target.UniqueKey : null;
            AnimateToastOut(() => _manager.Service.DismissActiveAlert(expectedKey));
            if (target != null)
            {
                var unused = _manager.Service.FocusSessionAsync(target);
            }
            else
            {
                Win32Native.RaiseOrcaWindow();
                _manager.TogglePanelFor(this);
            }
        }

        private void OnRightClick(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            var menu = BuildQuickContextMenu();
            menu.PlacementTarget = _shellBorder;
            menu.IsOpen = true;
        }

        // ── Direct Left-Drag Positioning + Magnetic Edge Snap ────────────────

        private void OnShellMouseDown(object sender, MouseButtonEventArgs e)
        {
            _isPressing = true;
            _isMoving = false;
            _didMoveDrag = false;
            _dragStartCursorPx = WinForms.Cursor.Position;
            _moveStartWinX = _currentPxX;
            _moveStartWinY = _currentPxY;
            _shellBorder.CaptureMouse();
            e.Handled = true;
        }

        private void OnShellMouseMove(object sender, MouseEventArgs e)
        {
            if (!_isPressing)
            {
                _shellBorder.Cursor = Cursors.Hand;
                return;
            }

            if (e.LeftButton != MouseButtonState.Pressed)
            {
                FinishPressOrMove(false);
                return;
            }

            if (!_isMoving)
            {
                var curPx = WinForms.Cursor.Position;
                if (Math.Abs(curPx.X - _dragStartCursorPx.X) > DragThresholdPx ||
                    Math.Abs(curPx.Y - _dragStartCursorPx.Y) > DragThresholdPx)
                {
                    _isMoving = true;
                    _didMoveDrag = true;
                    _manager.ClosePanelImmediate();
                    _shellBorder.Cursor = Cursors.SizeAll;
                    UpdateVisualAccent();
                }
                else
                {
                    e.Handled = true;
                    return;
                }
            }

            HandleFreeMoveDrag();
            e.Handled = true;
        }

        private void OnShellMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_isPressing)
            {
                bool isClick = !_didMoveDrag;
                FinishPressOrMove(isClick);
                e.Handled = true;
            }
        }

        private void FinishPressOrMove(bool isClick)
        {
            bool wasMoving = _isMoving;
            _isPressing = false;
            _isMoving = false;
            _didMoveDrag = false;
            if (_shellBorder.IsMouseCaptured) _shellBorder.ReleaseMouseCapture();
            _shellBorder.Cursor = Cursors.Hand;

            if (wasMoving)
            {
                UpdateVisualAccent();
                _manager.Settings.Save();
                _manager.SyncTrayMenuChecks();
            }
            else if (isClick)
            {
                _manager.TogglePanelFor(this);
            }
        }

        private void HandleFreeMoveDrag()
        {
            var curPx = WinForms.Cursor.Position;
            int dxPx = curPx.X - _dragStartCursorPx.X;
            int dyPx = curPx.Y - _dragStartCursorPx.Y;

            var bounds = _screen.Bounds;
            var work = _screen.WorkingArea;
            double scale = GetMonitorDpiScale();
            int snapPx = (int)Math.Round(SnapThresholdDip * scale);
            int marginPx = (int)Math.Round(6 * scale);

            int curW = Math.Max(36, _currentPxW);
            int curH = Math.Max(30, _currentPxH);

            int candX = _moveStartWinX + dxPx;
            int candY = _moveStartWinY + dyPx;

            if (candX < bounds.Left + 2) candX = bounds.Left + 2;
            if (candX > bounds.Right - curW - 2) candX = bounds.Right - curW - 2;
            if (candY < bounds.Top + 2) candY = bounds.Top + 2;
            if (candY > bounds.Bottom - curH - 2) candY = bounds.Bottom - curH - 2;

            int distLeft = candX - work.Left;
            int distRight = work.Right - (candX + curW);
            int distTop = candY - bounds.Top;
            int distBottom = work.Bottom - (candY + curH);

            SnapAnchor nextAnchor = SnapAnchor.Free;
            int bestDist = snapPx + 1;

            if (distLeft <= snapPx && distLeft < bestDist) { bestDist = distLeft; nextAnchor = SnapAnchor.LeftEdge; }
            if (distRight <= snapPx && distRight < bestDist) { bestDist = distRight; nextAnchor = SnapAnchor.RightEdge; }
            if (distTop <= snapPx && distTop < bestDist) { bestDist = distTop; nextAnchor = SnapAnchor.TopEdge; }
            if (distBottom <= snapPx && distBottom < bestDist) { bestDist = distBottom; nextAnchor = SnapAnchor.BottomEdge; }

            var p = Placement;
            SnapAnchor oldAnchor = p.GetAnchor();
            p.SetAnchor(nextAnchor);

            double centerX = candX + curW / 2.0;
            double centerY = candY + curH / 2.0;

            int refW = _pillPxW;
            int refH = _pillPxH;

            if (nextAnchor == SnapAnchor.LeftEdge || nextAnchor == SnapAnchor.RightEdge)
            {
                double vSpan = Math.Max(1.0, work.Height - refH - marginPx * 2);
                p.RelY = Clamp((centerY - refH / 2.0 - (work.Top + marginPx)) / vSpan, 0.0, 1.0);
                p.RelX = nextAnchor == SnapAnchor.LeftEdge ? 0.0 : 1.0;
            }
            else if (nextAnchor == SnapAnchor.TopEdge || nextAnchor == SnapAnchor.BottomEdge)
            {
                double hSpan = Math.Max(1.0, work.Width - refW - marginPx * 2);
                p.RelX = Clamp((centerX - refW / 2.0 - (work.Left + marginPx)) / hSpan, 0.0, 1.0);
                p.RelY = nextAnchor == SnapAnchor.TopEdge ? 0.0 : 1.0;
            }
            else
            {
                double fSpanX = Math.Max(1.0, work.Width - refW - marginPx * 2);
                double fSpanY = Math.Max(1.0, work.Height - refH - marginPx * 2);
                bool wasVert = (oldAnchor == SnapAnchor.LeftEdge || oldAnchor == SnapAnchor.RightEdge);
                int targetX = wasVert ? (int)Math.Round(curPx.X - refW / 2.0) : candX;
                int targetY = wasVert ? (int)Math.Round(curPx.Y - refH / 2.0) : candY;
                p.RelX = Clamp((targetX - (work.Left + marginPx)) / fSpanX, 0.0, 1.0);
                p.RelY = Clamp((targetY - (work.Top + marginPx)) / fSpanY, 0.0, 1.0);
            }

            if (oldAnchor != nextAnchor)
            {
                _lastRenderSig = "";
                ApplySnapshot(_lastSnapshot, true);
                _dragStartCursorPx = curPx;
                _moveStartWinX = _currentPxX;
                _moveStartWinY = _currentPxY;
            }
            else
            {
                RepositionWindow();
            }
        }

        public void SnapToEdge(SnapAnchor anchor)
        {
            var p = Placement;
            p.SetAnchor(anchor);
            if (anchor == SnapAnchor.TopEdge) { p.RelX = 0.5; p.RelY = 0.0; }
            else if (anchor == SnapAnchor.BottomEdge) { p.RelX = 0.5; p.RelY = 1.0; }
            else if (anchor == SnapAnchor.LeftEdge) { p.RelX = 0.0; p.RelY = 0.5; }
            else if (anchor == SnapAnchor.RightEdge) { p.RelX = 1.0; p.RelY = 0.5; }
            else { p.RelX = 0.5; p.RelY = 0.15; }

            _manager.Settings.Save();
            _manager.SyncTrayMenuChecks();
            _lastRenderSig = "";
            ApplySnapshot(_lastSnapshot, true);
        }

        private bool IsVerticalDock()
        {
            SnapAnchor a = Placement.GetAnchor();
            return a == SnapAnchor.LeftEdge || a == SnapAnchor.RightEdge;
        }

        public void ApplySnapshot(SnapshotState snap, bool force)
        {
            _lastSnapshot = snap ?? new SnapshotState();
            string sig = ComputeRenderSignature(_lastSnapshot);
            if (!force && sig == _lastRenderSig) return;
            _lastRenderSig = sig;

            RebuildLayoutHostStructure();
            RebuildCollapsedContent();
            RebuildToastBanner();
            UpdateVisualAccent();
            RepositionWindow();
        }

        private void RebuildLayoutHostStructure()
        {
            SnapAnchor dir = GetExpandDirection();
            if (_lastLayoutDir.HasValue && _lastLayoutDir.Value == dir && _layoutHost.Children.Count == 2)
            {
                return;
            }
            _lastLayoutDir = dir;
            _layoutHost.Children.Clear();
            _layoutHost.RowDefinitions.Clear();
            _layoutHost.ColumnDefinitions.Clear();

            if (dir == SnapAnchor.TopEdge)
            {
                _layoutHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                _layoutHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                _outerShadowRim.HorizontalAlignment = HorizontalAlignment.Center;
                _outerShadowRim.VerticalAlignment = VerticalAlignment.Top;
                _toastBanner.HorizontalAlignment = HorizontalAlignment.Center;
                _toastBanner.Margin = new Thickness(2, 6, 2, 2);
                Grid.SetRow(_outerShadowRim, 0); Grid.SetColumn(_outerShadowRim, 0);
                Grid.SetRow(_toastBanner, 1); Grid.SetColumn(_toastBanner, 0);
            }
            else if (dir == SnapAnchor.BottomEdge)
            {
                _layoutHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                _layoutHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                _outerShadowRim.HorizontalAlignment = HorizontalAlignment.Center;
                _outerShadowRim.VerticalAlignment = VerticalAlignment.Bottom;
                _toastBanner.HorizontalAlignment = HorizontalAlignment.Center;
                _toastBanner.Margin = new Thickness(2, 2, 2, 6);
                Grid.SetRow(_toastBanner, 0); Grid.SetColumn(_toastBanner, 0);
                Grid.SetRow(_outerShadowRim, 1); Grid.SetColumn(_outerShadowRim, 0);
            }
            else if (dir == SnapAnchor.LeftEdge)
            {
                _layoutHost.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                _layoutHost.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                _outerShadowRim.HorizontalAlignment = HorizontalAlignment.Left;
                _outerShadowRim.VerticalAlignment = VerticalAlignment.Center;
                _toastBanner.HorizontalAlignment = HorizontalAlignment.Left;
                _toastBanner.VerticalAlignment = VerticalAlignment.Center;
                _toastBanner.Margin = new Thickness(8, 2, 2, 2);
                Grid.SetRow(_outerShadowRim, 0); Grid.SetColumn(_outerShadowRim, 0);
                Grid.SetRow(_toastBanner, 0); Grid.SetColumn(_toastBanner, 1);
            }
            else
            {
                _layoutHost.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                _layoutHost.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                _outerShadowRim.HorizontalAlignment = HorizontalAlignment.Right;
                _outerShadowRim.VerticalAlignment = VerticalAlignment.Center;
                _toastBanner.HorizontalAlignment = HorizontalAlignment.Right;
                _toastBanner.VerticalAlignment = VerticalAlignment.Center;
                _toastBanner.Margin = new Thickness(2, 2, 8, 2);
                Grid.SetRow(_toastBanner, 0); Grid.SetColumn(_toastBanner, 0);
                Grid.SetRow(_outerShadowRim, 0); Grid.SetColumn(_outerShadowRim, 1);
            }

            _layoutHost.Children.Add(_outerShadowRim);
            _layoutHost.Children.Add(_toastBanner);
        }

        private string ComputeRenderSignature(SnapshotState snap)
        {
            var s = _manager.Settings;
            var p = Placement;
            var sb = new StringBuilder(128);
            sb.Append(p.Anchor).Append('|')
              .Append(s.SizePresetName).Append('|')
              .Append(_panelOpenHere ? '1' : '0').Append('|')
              .Append(snap.OrcaReachable ? '1' : '0').Append('|')
              .Append(snap.AttentionCount).Append(',')
              .Append(snap.WorkingCount).Append(',')
              .Append(snap.DoneCount).Append('|')
              .Append((int)snap.ActiveAlert).Append('|')
              .Append(snap.AlertSummary ?? "");
            return sb.ToString();
        }

        private void SetCornerRadii(double innerRadius)
        {
            _shellBorder.CornerRadius = new CornerRadius(innerRadius);
            _pulseOverlay.CornerRadius = new CornerRadius(Math.Max(2, innerRadius - 1));
            _outerShadowRim.CornerRadius = new CornerRadius(innerRadius + 2);
        }

        private void UpdateVisualAccent()
        {
            if (_isMoving)
            {
                StopBreathingPulse();
                _shellBorder.Background = BgGradientNormal;
                _shellBorder.BorderBrush = BorderMoving;
                _shellBorder.BorderThickness = new Thickness(1.8);
                return;
            }

            var snap = _lastSnapshot ?? new SnapshotState();

            if (!_panelOpenHere && snap.ActiveAlert == AlertKind.Attention)
            {
                _shellBorder.Background = BgAlertAttention;
                _shellBorder.BorderBrush = BorderAlertAttention;
                _shellBorder.BorderThickness = new Thickness(2.0);
                StartBreathingPulse(PulseAttentionFill);
                return;
            }
            if (!_panelOpenHere && snap.ActiveAlert == AlertKind.Done)
            {
                _shellBorder.Background = BgAlertDone;
                _shellBorder.BorderBrush = BorderAlertDone;
                _shellBorder.BorderThickness = new Thickness(2.0);
                StartBreathingPulse(PulseDoneFill);
                return;
            }

            StopBreathingPulse();
            _shellBorder.Background = BgGradientNormal;

            if (_panelOpenHere)
            {
                _shellBorder.BorderBrush = BorderActive;
                _shellBorder.BorderThickness = new Thickness(1.5);
                return;
            }

            if (snap.AttentionCount > 0)
            {
                _shellBorder.BorderBrush = BorderAttentionSteady;
                _shellBorder.BorderThickness = new Thickness(1.5);
                return;
            }

            _shellBorder.BorderThickness = new Thickness(1.2);
            _shellBorder.BorderBrush = _isHovered ? BorderHover : BorderNormal;
        }

        private void StartBreathingPulse(Brush fill)
        {
            _pulseOverlay.Background = fill;
            if (_pulseActive) return;
            _pulseActive = true;
            var anim = new DoubleAnimation
            {
                From = 0.08,
                To = 0.52,
                Duration = TimeSpan.FromMilliseconds(900),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            Timeline.SetDesiredFrameRate(anim, 20);
            _pulseOverlay.BeginAnimation(UIElement.OpacityProperty, anim);
        }

        private void StopBreathingPulse()
        {
            if (!_pulseActive) return;
            _pulseActive = false;
            _pulseOverlay.BeginAnimation(UIElement.OpacityProperty, null);
            _pulseOverlay.Opacity = 0;
        }

        // ── Smooth GPU Toast Banner ──────────────────────────────────────────

        private void AnimateToastIn()
        {
            int token = ++_toastAnimToken;
            SnapAnchor dir = GetExpandDirection();
            double dx = 0, dy = 0;
            if (dir == SnapAnchor.TopEdge) dy = -8;
            else if (dir == SnapAnchor.BottomEdge) dy = 8;
            else if (dir == SnapAnchor.LeftEdge) dx = -8;
            else if (dir == SnapAnchor.RightEdge) dx = 8;

            _toastBanner.BeginAnimation(UIElement.OpacityProperty, null);
            _toastScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _toastScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            _toastSlide.BeginAnimation(TranslateTransform.XProperty, null);
            _toastSlide.BeginAnimation(TranslateTransform.YProperty, null);

            _toastBanner.Opacity = 0.0;
            _toastScale.ScaleX = 0.94;
            _toastScale.ScaleY = 0.94;
            _toastSlide.X = dx;
            _toastSlide.Y = dy;

            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
            {
                if (token != _toastAnimToken) return;
                var ease = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 4.0 };
                var dur = TimeSpan.FromMilliseconds(220);
                _toastBanner.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(170)) { EasingFunction = ease });
                _toastScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.94, 1.0, dur) { EasingFunction = ease });
                _toastScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.94, 1.0, dur) { EasingFunction = ease });
                if (dx != 0) _toastSlide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(dx, 0.0, dur) { EasingFunction = ease });
                if (dy != 0) _toastSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(dy, 0.0, dur) { EasingFunction = ease });
            }));
        }

        private void AnimateToastOut(Action afterFade)
        {
            if (_toastBanner.Visibility != Visibility.Visible)
            {
                if (afterFade != null) afterFade();
                return;
            }
            int token = ++_toastAnimToken;
            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            var dur = TimeSpan.FromMilliseconds(150);
            var anim = new DoubleAnimation(_toastBanner.Opacity, 0.0, dur) { EasingFunction = ease };
            anim.Completed += (s, e) =>
            {
                if (token != _toastAnimToken) return;
                _toastBanner.BeginAnimation(UIElement.OpacityProperty, null);
                _toastBanner.Visibility = Visibility.Collapsed;
                _toastBanner.Opacity = 0.0;
                _lastToastKey = "";
                if (afterFade != null) afterFade();
            };
            _toastBanner.BeginAnimation(UIElement.OpacityProperty, anim);
            _toastScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(_toastScale.ScaleX, 0.95, dur) { EasingFunction = ease });
            _toastScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(_toastScale.ScaleY, 0.95, dur) { EasingFunction = ease });
        }

        private void RebuildToastBanner()
        {
            var snap = _lastSnapshot ?? new SnapshotState();
            if (_panelOpenHere || snap.ActiveAlert == AlertKind.None || string.IsNullOrEmpty(snap.AlertSummary))
            {
                if (_toastBanner.Visibility == Visibility.Visible)
                {
                    AnimateToastOut(() => RepositionWindow());
                }
                else
                {
                    _lastToastKey = "";
                }
                return;
            }

            string toastKey = ((int)snap.ActiveAlert) + "|" + snap.AlertSummary;
            bool isNewToast = (_toastBanner.Visibility != Visibility.Visible || toastKey != _lastToastKey);
            _lastToastKey = toastKey;

            bool isAttn = snap.ActiveAlert == AlertKind.Attention;
            double k = Clamp(_manager.Settings.GetScaleFactor() * 0.85, 1.15, 2.10);

            _toastBanner.Background = isAttn ? ToastAttnBg : ToastDoneBg;
            _toastBanner.BorderBrush = isAttn ? ToastAttnBorder : ToastDoneBorder;
            _toastBanner.CornerRadius = new CornerRadius(12 * k);
            _toastBanner.Padding = new Thickness(12 * k, 8 * k, 10 * k, 8 * k);

            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            var badge = new Border
            {
                Background = isAttn ? DotAttention : DotDone,
                CornerRadius = new CornerRadius(10 * k),
                Width = 20 * k,
                Height = 20 * k,
                Margin = new Thickness(0, 0, 9 * k, 0),
                Child = new TextBlock
                {
                    Text = isAttn ? "!" : "✓",
                    Foreground = ToastIconDark,
                    FontSize = 12.5 * k,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            row.Children.Add(badge);

            var textCol = new StackPanel { Orientation = Orientation.Vertical, VerticalAlignment = VerticalAlignment.Center };
            textCol.Children.Add(new TextBlock
            {
                Text = Truncate(snap.AlertSummary, 46),
                Foreground = TextPrimary,
                FontSize = 12.5 * k,
                FontWeight = FontWeights.SemiBold
            });
            textCol.Children.Add(new TextBlock
            {
                Text = snap.AlertTarget != null ? "点击直接跳转到对应 Orca 标签页" : "点击打开 Orca",
                Foreground = isAttn ? StateAttnFg : StateDoneFg,
                FontSize = 10.5 * k,
                Margin = new Thickness(0, 1.5, 0, 0)
            });
            row.Children.Add(textCol);

            var close = new TextBlock
            {
                Text = "×",
                Foreground = TextSecondary,
                FontSize = 15 * k,
                Margin = new Thickness(12 * k, -2, 0, 0),
                Padding = new Thickness(4, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
                ToolTip = "关闭提醒"
            };
            close.MouseEnter += (s, e) => close.Foreground = TextPrimary;
            close.MouseLeave += (s, e) => close.Foreground = TextSecondary;
            string alertTargetKey = snap.AlertTarget != null ? snap.AlertTarget.UniqueKey : null;
            close.MouseLeftButtonUp += (s, e) =>
            {
                e.Handled = true;
                AnimateToastOut(() => _manager.Service.DismissActiveAlert(alertTargetKey));
            };
            row.Children.Add(close);

            _toastBanner.Child = row;
            if (isNewToast)
            {
                _toastBanner.Opacity = 0.0;
                _toastBanner.Visibility = Visibility.Visible;
                AnimateToastIn();
            }
            else
            {
                _toastBanner.Visibility = Visibility.Visible;
            }
        }

        // ── Collapsed Pill / Side Rail ───────────────────────────────────────

        private void RebuildCollapsedContent()
        {
            var snap = _lastSnapshot ?? new SnapshotState();
            bool vertical = IsVerticalDock();
            double k = _manager.Settings.GetScaleFactor();

            _collapsedView.Width = double.NaN;
            _collapsedView.Height = double.NaN;

            if (vertical)
            {
                double minW = Math.Round(34 * k);
                _collapsedView.MinWidth = minW;
                _collapsedView.MinHeight = Math.Round(46 * k);
                SetCornerRadii(Math.Min(minW / 2.0, 32));

                var stack = new StackPanel
                {
                    Orientation = Orientation.Vertical,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(7 * k, 9 * k, 7 * k, 9 * k)
                };

                var items = new List<UIElement>();
                if (snap.AttentionCount > 0) items.Add(MakeVerticalCounter(DotAttention, snap.AttentionCount, "待确认", k));
                if (snap.WorkingCount > 0) items.Add(MakeVerticalCounter(DotWorking, snap.WorkingCount, "运行", k));
                if (snap.DoneCount > 0) items.Add(MakeVerticalCounter(DotDone, snap.DoneCount, "完成", k));

                if (items.Count == 0)
                {
                    var idleStack = new StackPanel
                    {
                        Orientation = Orientation.Vertical,
                        HorizontalAlignment = HorizontalAlignment.Center
                    };
                    idleStack.Children.Add(new Ellipse
                    {
                        Width = 8 * k,
                        Height = 8 * k,
                        Fill = snap.OrcaReachable ? DotIdle : DotAttention,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(0, 0, 0, 3 * k)
                    });
                    idleStack.Children.Add(new TextBlock
                    {
                        Text = snap.OrcaReachable ? "空闲" : "离线",
                        Foreground = TextMuted,
                        FontSize = 9.5 * k,
                        HorizontalAlignment = HorizontalAlignment.Center
                    });
                    stack.Children.Add(idleStack);
                }
                else
                {
                    for (int i = 0; i < items.Count; i++)
                    {
                        var el = items[i] as FrameworkElement;
                        if (el != null && i < items.Count - 1)
                            el.Margin = new Thickness(0, 0, 0, 8 * k);
                        stack.Children.Add(items[i]);
                    }
                }

                _collapsedView.Child = stack;
            }
            else
            {
                double pillH = Math.Round(32 * k);
                _collapsedView.MinWidth = Math.Round(80 * k);
                _collapsedView.MinHeight = pillH;
                SnapAnchor a = Placement.GetAnchor();
                double rad = a == SnapAnchor.BottomEdge ? Math.Min(pillH / 2.2, 28) : Math.Min(pillH / 2.0, 36);
                SetCornerRadii(rad);

                var row = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(13 * k, 5.5 * k, 13 * k, 5.5 * k)
                };

                var items = new List<UIElement>();
                if (snap.AttentionCount > 0) items.Add(MakeHorizontalCounter(DotAttention, snap.AttentionCount, "待确认", k));
                if (snap.WorkingCount > 0) items.Add(MakeHorizontalCounter(DotWorking, snap.WorkingCount, "运行", k));
                if (snap.DoneCount > 0) items.Add(MakeHorizontalCounter(DotDone, snap.DoneCount, "完成", k));

                if (items.Count == 0)
                {
                    row.Children.Add(new Ellipse
                    {
                        Width = 7.5 * k,
                        Height = 7.5 * k,
                        Fill = snap.OrcaReachable ? DotIdle : DotAttention,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 6 * k, 0)
                    });
                    row.Children.Add(new TextBlock
                    {
                        Text = snap.OrcaReachable ? "空闲" : "未连 Orca",
                        Foreground = TextMuted,
                        FontSize = 11.2 * k,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }
                else
                {
                    for (int i = 0; i < items.Count; i++)
                    {
                        var el = items[i] as FrameworkElement;
                        if (el != null && i < items.Count - 1)
                            el.Margin = new Thickness(0, 0, 11 * k, 0);
                        row.Children.Add(items[i]);
                    }
                }

                _collapsedView.Child = row;
            }
        }

        private UIElement MakeHorizontalCounter(Brush dotBrush, int count, string label, double k)
        {
            var sp = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            sp.Children.Add(new Ellipse
            {
                Width = 7.5 * k,
                Height = 7.5 * k,
                Fill = dotBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 1, 5 * k, 0)
            });
            sp.Children.Add(new TextBlock
            {
                Text = count.ToString(),
                Foreground = TextPrimary,
                FontSize = 12 * k,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 3 * k, 0)
            });
            sp.Children.Add(new TextBlock
            {
                Text = label,
                Foreground = TextSecondary,
                FontSize = 11 * k,
                VerticalAlignment = VerticalAlignment.Center
            });
            return sp;
        }

        private UIElement MakeVerticalCounter(Brush dotBrush, int count, string label, double k)
        {
            var sp = new StackPanel
            {
                Orientation = Orientation.Vertical,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var topRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 2 * k)
            };
            topRow.Children.Add(new Ellipse
            {
                Width = 7.5 * k,
                Height = 7.5 * k,
                Fill = dotBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 1, 4 * k, 0)
            });
            topRow.Children.Add(new TextBlock
            {
                Text = count.ToString(),
                Foreground = TextPrimary,
                FontSize = 11.8 * k,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            sp.Children.Add(topRow);
            sp.Children.Add(new TextBlock
            {
                Text = label,
                Foreground = TextSecondary,
                FontSize = 9.5 * k,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            return sp;
        }

        private ContextMenu BuildQuickContextMenu()
        {
            var menu = new ContextMenu();
            SnapAnchor cur = Placement.GetAnchor();
            SizePreset sz = _manager.Settings.GetSizePreset();

            var sizeSub = new MenuItem { Header = "尺寸大小" };
            sizeSub.Items.Add(MakeMenuItem("小", sz == SizePreset.Small, () => _manager.SetSizePreset(SizePreset.Small)));
            sizeSub.Items.Add(MakeMenuItem("中（默认）", sz == SizePreset.Medium, () => _manager.SetSizePreset(SizePreset.Medium)));
            sizeSub.Items.Add(MakeMenuItem("大", sz == SizePreset.Large, () => _manager.SetSizePreset(SizePreset.Large)));
            sizeSub.Items.Add(MakeMenuItem("特大", sz == SizePreset.XLarge, () => _manager.SetSizePreset(SizePreset.XLarge)));
            menu.Items.Add(sizeSub);

            var snapSub = new MenuItem { Header = "此屏快速贴边" };
            snapSub.Items.Add(MakeMenuItem("顶部居中", cur == SnapAnchor.TopEdge, () => SnapToEdge(SnapAnchor.TopEdge)));
            snapSub.Items.Add(MakeMenuItem("任务栏上方居中", cur == SnapAnchor.BottomEdge, () => SnapToEdge(SnapAnchor.BottomEdge)));
            snapSub.Items.Add(MakeMenuItem("左侧边居中", cur == SnapAnchor.LeftEdge, () => SnapToEdge(SnapAnchor.LeftEdge)));
            snapSub.Items.Add(MakeMenuItem("右侧边居中", cur == SnapAnchor.RightEdge, () => SnapToEdge(SnapAnchor.RightEdge)));
            menu.Items.Add(snapSub);

            menu.Items.Add(new Separator());
            menu.Items.Add(MakeMenuItem("测试完成提醒", false, () => _manager.Service.TriggerTestAlert(AlertKind.Done)));
            menu.Items.Add(MakeMenuItem("测试待确认提醒", false, () => _manager.Service.TriggerTestAlert(AlertKind.Attention)));
            menu.Items.Add(new Separator());
            menu.Items.Add(MakeMenuItem(_manager.Settings.SoundMuted ? "取消静音提示音" : "静音提示音", false, () => _manager.ToggleMute()));
            menu.Items.Add(MakeMenuItem("清空已完成列表", false, () => _manager.Service.ClearAllDoneItems(_lastSnapshot.Items)));
            menu.Items.Add(MakeMenuItem("立即刷新", false, () => _manager.Service.TriggerPollNow(true)));
            menu.Items.Add(new Separator());
            menu.Items.Add(MakeMenuItem("退出 oi", false, () => _manager.ExitApp()));
            return menu;
        }

        private static MenuItem MakeMenuItem(string header, bool isChecked, Action onClick)
        {
            var mi = new MenuItem { Header = header, IsCheckable = isChecked, IsChecked = isChecked };
            mi.Click += (s, e) => onClick();
            return mi;
        }

        private double GetMonitorDpiScale()
        {
            var bounds = _screen.Bounds;
            return Win32Native.GetDpiScaleAtPoint(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
        }

        public void RepositionWindow()
        {
            try
            {
                var bounds = _screen.Bounds;
                var work = _screen.WorkingArea;
                double scale = GetMonitorDpiScale();
                if (scale <= 0) scale = 1.0;

                double wpfScale = scale;
                var ps = PresentationSource.FromVisual(this);
                if (ps != null && ps.CompositionTarget != null && ps.CompositionTarget.TransformToDevice.M11 > 0)
                {
                    wpfScale = ps.CompositionTarget.TransformToDevice.M11;
                }

                if (Math.Abs(scale - wpfScale) > 0.01)
                {
                    double ratio = scale / wpfScale;
                    _layoutHost.LayoutTransform = new ScaleTransform(ratio, ratio);
                }
                else if (_layoutHost.LayoutTransform != Transform.Identity)
                {
                    _layoutHost.LayoutTransform = Transform.Identity;
                }

                _outerShadowRim.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                _layoutHost.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Size desired = _layoutHost.DesiredSize;
                double dipW = Math.Max(36, Math.Ceiling(desired.Width));
                double dipH = Math.Max(30, Math.Ceiling(desired.Height));

                int pxW = (int)Math.Ceiling(dipW * wpfScale);
                int pxH = (int)Math.Ceiling(dipH * wpfScale);
                int marginPx = (int)Math.Round(6 * scale);

                _pillPxW = Math.Max(36, (int)Math.Ceiling(_outerShadowRim.DesiredSize.Width * scale));
                _pillPxH = Math.Max(30, (int)Math.Ceiling(_outerShadowRim.DesiredSize.Height * scale));

                var p = Placement;
                SnapAnchor anchor = p.GetAnchor();
                int refW = _pillPxW;
                int refH = _pillPxH;

                int pxX;
                int pxY;

                switch (anchor)
                {
                    case SnapAnchor.TopEdge:
                    {
                        double hSpan = Math.Max(0, work.Width - refW - marginPx * 2);
                        int barLeft = work.Left + marginPx + (int)Math.Round(p.RelX * hSpan);
                        pxX = (barLeft + refW / 2) - pxW / 2;
                        pxY = bounds.Top + marginPx;
                        break;
                    }
                    case SnapAnchor.BottomEdge:
                    {
                        double hSpan = Math.Max(0, work.Width - refW - marginPx * 2);
                        int barLeft = work.Left + marginPx + (int)Math.Round(p.RelX * hSpan);
                        pxX = (barLeft + refW / 2) - pxW / 2;
                        pxY = work.Bottom - pxH - marginPx;
                        break;
                    }
                    case SnapAnchor.LeftEdge:
                    {
                        double vSpan = Math.Max(0, work.Height - refH - marginPx * 2);
                        int sideTop = work.Top + marginPx + (int)Math.Round(p.RelY * vSpan);
                        pxX = work.Left + marginPx;
                        pxY = (sideTop + refH / 2) - pxH / 2;
                        break;
                    }
                    case SnapAnchor.RightEdge:
                    {
                        double vSpan = Math.Max(0, work.Height - refH - marginPx * 2);
                        int sideTop = work.Top + marginPx + (int)Math.Round(p.RelY * vSpan);
                        pxX = work.Right - pxW - marginPx;
                        pxY = (sideTop + refH / 2) - pxH / 2;
                        break;
                    }
                    default:
                    {
                        double fSpanX = Math.Max(0, work.Width - refW - marginPx * 2);
                        double fSpanY = Math.Max(0, work.Height - refH - marginPx * 2);
                        int barLeft = work.Left + marginPx + (int)Math.Round(p.RelX * fSpanX);
                        int barTop = work.Top + marginPx + (int)Math.Round(p.RelY * fSpanY);
                        pxX = (barLeft + refW / 2) - pxW / 2;
                        pxY = p.RelY > 0.55 ? (barTop + refH) - pxH : barTop;
                        break;
                    }
                }

                int minX = bounds.Left + 2;
                int maxX = bounds.Right - pxW - 2;
                int minY = bounds.Top + 2;
                int maxY = bounds.Bottom - pxH - 2;
                if (maxX < minX) pxX = minX;
                else if (pxX < minX) pxX = minX;
                else if (pxX > maxX) pxX = maxX;
                if (maxY < minY) pxY = minY;
                else if (pxY < minY) pxY = minY;
                else if (pxY > maxY) pxY = maxY;

                _currentPxX = pxX;
                _currentPxY = pxY;
                _currentPxW = pxW;
                _currentPxH = pxH;

                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                Width = dipW;
                Height = dipH;
                Left = pxX / wpfScale;
                Top = pxY / wpfScale;
                if (hwnd != IntPtr.Zero)
                {
                    Win32Native.MoveWindowPixels(hwnd, pxX, pxY, pxW, pxH, true, true);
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

        private static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= max) return s ?? "";
            return s.Substring(0, max - 1) + "…";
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
