using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace OiApp
{
    // Click-through, non-activating GPU crossfade shield covering Orca's exact visible bounds
    // while a remote `orca terminal switch` executes in Orca Desktop (Electron), hiding
    // Electron's brief focus-blink/Z-order dip and smoothly crossfading into the new remote tab.
    public class TransitionShieldWindow : Window
    {
        private readonly System.Windows.Controls.Image _image;
        private readonly DispatcherTimer _failsafeTimer;
        private int _token = 0;
        private bool _engaged = false;

        public TransitionShieldWindow()
        {
            Title = "oi-shield";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = System.Windows.Media.Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            Focusable = false;
            IsHitTestVisible = false;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.Manual;
            SnapsToDevicePixels = true;

            _image = new System.Windows.Controls.Image
            {
                Stretch = Stretch.Fill,
                IsHitTestVisible = false,
                SnapsToDevicePixels = true,
                Opacity = 1.0
            };
            RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.NearestNeighbor);
            Content = _image;

            SourceInitialized += (s, e) =>
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                Win32Native.SetClickThroughShieldStyle(hwnd);
            };

            _failsafeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
            _failsafeTimer.Tick += (s, e) =>
            {
                _failsafeTimer.Stop();
                ReleaseCrossfade();
            };
        }

        public bool EngageForWindow(IntPtr targetHwnd, IList<IntPtr> keepAboveHwnds)
        {
            if (targetHwnd == IntPtr.Zero) return false;
            try
            {
                Win32Native.RECT winRect;
                Win32Native.RECT visRect;
                if (!Win32Native.GetVisibleBounds(targetHwnd, out winRect, out visRect)) return false;

                int winW = winRect.Right - winRect.Left;
                int winH = winRect.Bottom - winRect.Top;
                int visW = visRect.Right - visRect.Left;
                int visH = visRect.Bottom - visRect.Top;
                if (winW <= 0 || winH <= 0 || visW <= 0 || visH <= 0) return false;

                int cropX = Math.Max(0, visRect.Left - winRect.Left);
                int cropY = Math.Max(0, visRect.Top - winRect.Top);
                int cropW = Math.Min(visW, winW - cropX);
                int cropH = Math.Min(visH, winH - cropY);
                if (cropW <= 0 || cropH <= 0) return false;

                BitmapSource snapshot = CaptureWindowOpaque(targetHwnd, winW, winH, cropX, cropY, cropW, cropH);
                if (snapshot == null) return false;

                _token++;
                _engaged = true;
                _failsafeTimer.Stop();
                _image.BeginAnimation(UIElement.OpacityProperty, null);
                _image.Opacity = 1.0;
                _image.Source = snapshot;

                double dpi = Win32Native.GetDpiScaleAtPoint(visRect.Left + visW / 2, visRect.Top + visH / 2);
                if (dpi <= 0) dpi = 1.0;

                Left = visRect.Left / dpi;
                Top = visRect.Top / dpi;
                Width = cropW / dpi;
                Height = cropH / dpi;

                if (!IsVisible) Show();
                else Visibility = Visibility.Visible;

                IntPtr myHwnd = new WindowInteropHelper(this).Handle;
                if (myHwnd != IntPtr.Zero)
                {
                    Win32Native.SetClickThroughShieldStyle(myHwnd);
                    Win32Native.MoveWindowPixels(myHwnd, visRect.Left, visRect.Top, cropW, cropH, true);
                }

                // Keep oi's pill and closing panel cleanly above the shield
                if (keepAboveHwnds != null)
                {
                    foreach (IntPtr h in keepAboveHwnds)
                    {
                        if (h != IntPtr.Zero) Win32Native.PromoteTopmostNoActivate(h);
                    }
                }

                _failsafeTimer.Start();
                return true;
            }
            catch
            {
                return false;
            }
        }

        public void ReleaseCrossfade()
        {
            _failsafeTimer.Stop();
            if (!_engaged && !IsVisible) return;
            _engaged = false;

            int myToken = ++_token;
            var anim = new DoubleAnimation(_image.Opacity, 0.0, TimeSpan.FromMilliseconds(145))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            anim.Completed += (s, e) =>
            {
                if (myToken != _token) return;
                _image.BeginAnimation(UIElement.OpacityProperty, null);
                _image.Source = null;
                _image.Opacity = 1.0;
                if (IsVisible) Visibility = Visibility.Hidden;
            };
            _image.BeginAnimation(UIElement.OpacityProperty, anim);
        }

        public void HideImmediate()
        {
            _failsafeTimer.Stop();
            _engaged = false;
            _token++;
            _image.BeginAnimation(UIElement.OpacityProperty, null);
            _image.Source = null;
            if (IsVisible) Visibility = Visibility.Hidden;
        }

        private static BitmapSource CaptureWindowOpaque(IntPtr hwnd, int winW, int winH, int cropX, int cropY, int cropW, int cropH)
        {
            // Use Format24bppRgb (no alpha channel) so every pixel captured from Electron's D3D surface
            // is guaranteed 100% opaque when rendered inside a layered WPF Window.
            using (var bmp = new Bitmap(winW, winH, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
            {
                bool ok = false;
                using (var g = Graphics.FromImage(bmp))
                {
                    IntPtr hdc = g.GetHdc();
                    try
                    {
                        ok = Win32Native.PrintWindow(hwnd, hdc, Win32Native.PW_RENDERFULLCONTENT);
                    }
                    finally
                    {
                        g.ReleaseHdc(hdc);
                    }
                }
                if (!ok) return null;

                IntPtr hBitmap = bmp.GetHbitmap();
                try
                {
                    var src = Imaging.CreateBitmapSourceFromHBitmap(
                        hBitmap,
                        IntPtr.Zero,
                        new Int32Rect(cropX, cropY, cropW, cropH),
                        BitmapSizeOptions.FromEmptyOptions());
                    src.Freeze();
                    return src;
                }
                finally
                {
                    Win32Native.DeleteObject(hBitmap);
                }
            }
        }
    }
}
