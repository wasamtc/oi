using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace OiApp
{
    public class CapturedWindowFrame
    {
        public byte[] Bgr24Pixels;
        public int Width;
        public int Height;
        public int Stride;
        public int ScreenLeft;
        public int ScreenTop;
    }

    // On-demand, click-through, non-activating GPU crossfade shield covering Orca's exact visible bounds
    // while a remote `orca terminal switch` executes in Orca Desktop (Electron).
    // - Captures pixels on a background thread (never blocks UI message pump or WH_KEYBOARD_LL)
    // - Uses managed Bgr24 BitmapSource.Create (no InteropBitmap / unmanaged WIC-D3D9 leak)
    // - Closes & destroys its HWND immediately after fade-out (0 MB permanent GPU swapchain)
    public class TransitionShieldWindow : Window
    {
        private readonly System.Windows.Controls.Image _image;
        private readonly DispatcherTimer _failsafeTimer;
        private bool _closing = false;
        private bool _closed = false;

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

            Closed += (s, e) =>
            {
                _closed = true;
                _failsafeTimer.Stop();
                _image.BeginAnimation(UIElement.OpacityProperty, null);
                _image.Source = null;
            };

            _failsafeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
            _failsafeTimer.Tick += (s, e) =>
            {
                _failsafeTimer.Stop();
                ReleaseCrossfade();
            };
        }

        // Runs on a ThreadPool worker — NEVER touches UI thread or WPF objects.
        public static Task<CapturedWindowFrame> CaptureFrameAsync(IntPtr targetHwnd)
        {
            return Task.Run(() => CaptureFrameCore(targetHwnd));
        }

        private static CapturedWindowFrame CaptureFrameCore(IntPtr targetHwnd)
        {
            if (targetHwnd == IntPtr.Zero) return null;
            try
            {
                Win32Native.RECT winRect;
                Win32Native.RECT visRect;
                if (!Win32Native.GetVisibleBounds(targetHwnd, out winRect, out visRect)) return null;

                int winW = winRect.Right - winRect.Left;
                int winH = winRect.Bottom - winRect.Top;
                int visW = visRect.Right - visRect.Left;
                int visH = visRect.Bottom - visRect.Top;
                if (winW <= 0 || winH <= 0 || visW <= 0 || visH <= 0) return null;

                int cropX = Math.Max(0, visRect.Left - winRect.Left);
                int cropY = Math.Max(0, visRect.Top - winRect.Top);
                int cropW = Math.Min(visW, winW - cropX);
                int cropH = Math.Min(visH, winH - cropY);
                if (cropW <= 0 || cropH <= 0) return null;

                using (var bmp = new Bitmap(winW, winH, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
                {
                    bool ok = false;
                    using (var g = Graphics.FromImage(bmp))
                    {
                        IntPtr hdc = g.GetHdc();
                        try
                        {
                            ok = Win32Native.PrintWindow(targetHwnd, hdc, Win32Native.PW_RENDERFULLCONTENT);
                        }
                        finally
                        {
                            g.ReleaseHdc(hdc);
                        }
                    }
                    if (!ok) return null;

                    var lockRect = new Rectangle(cropX, cropY, cropW, cropH);
                    BitmapData data = bmp.LockBits(lockRect, ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                    try
                    {
                        int rowBytes = cropW * 3;
                        int dstStride = (rowBytes + 3) & ~3;
                        byte[] pixels = new byte[dstStride * cropH];
                        for (int y = 0; y < cropH; y++)
                        {
                            IntPtr srcRow = IntPtr.Add(data.Scan0, y * data.Stride);
                            Marshal.Copy(srcRow, pixels, y * dstStride, rowBytes);
                        }
                        return new CapturedWindowFrame
                        {
                            Bgr24Pixels = pixels,
                            Width = cropW,
                            Height = cropH,
                            Stride = dstStride,
                            ScreenLeft = visRect.Left,
                            ScreenTop = visRect.Top
                        };
                    }
                    finally
                    {
                        bmp.UnlockBits(data);
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        public bool ShowCapturedFrame(CapturedWindowFrame frame, IList<IntPtr> keepAboveHwnds)
        {
            if (frame == null || frame.Bgr24Pixels == null || _closed) return false;
            try
            {
                var src = BitmapSource.Create(
                    frame.Width,
                    frame.Height,
                    96.0,
                    96.0,
                    PixelFormats.Bgr24,
                    null,
                    frame.Bgr24Pixels,
                    frame.Stride);
                src.Freeze();

                _closing = false;
                _failsafeTimer.Stop();
                _image.BeginAnimation(UIElement.OpacityProperty, null);
                _image.Opacity = 1.0;
                _image.Source = src;

                double dpi = Win32Native.GetDpiScaleAtPoint(
                    frame.ScreenLeft + frame.Width / 2,
                    frame.ScreenTop + frame.Height / 2);
                if (dpi <= 0) dpi = 1.0;

                Left = frame.ScreenLeft / dpi;
                Top = frame.ScreenTop / dpi;
                Width = frame.Width / dpi;
                Height = frame.Height / dpi;

                Show();

                // Reconcile WPF CompositionTarget DPI (handles mixed-DPI monitors without cropping)
                var ps = PresentationSource.FromVisual(this);
                if (ps != null && ps.CompositionTarget != null)
                {
                    double wpfDpiX = ps.CompositionTarget.TransformToDevice.M11;
                    double wpfDpiY = ps.CompositionTarget.TransformToDevice.M22;
                    if (wpfDpiX > 0 && wpfDpiY > 0)
                    {
                        Left = frame.ScreenLeft / wpfDpiX;
                        Top = frame.ScreenTop / wpfDpiY;
                        Width = frame.Width / wpfDpiX;
                        Height = frame.Height / wpfDpiY;
                    }
                }

                IntPtr myHwnd = new WindowInteropHelper(this).Handle;
                if (myHwnd != IntPtr.Zero)
                {
                    Win32Native.SetClickThroughShieldStyle(myHwnd);
                    Win32Native.MoveWindowPixels(myHwnd, frame.ScreenLeft, frame.ScreenTop, frame.Width, frame.Height, true, true);
                }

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
                CloseImmediate();
                return false;
            }
        }

        public void ReleaseCrossfade()
        {
            _failsafeTimer.Stop();
            if (_closed || _closing) return;
            _closing = true;

            var anim = new DoubleAnimation(_image.Opacity, 0.0, TimeSpan.FromMilliseconds(145))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            anim.Completed += (s, e) => CloseImmediate();
            _image.BeginAnimation(UIElement.OpacityProperty, anim);
        }

        public void CloseImmediate()
        {
            _failsafeTimer.Stop();
            if (_closed) return;
            _closed = true;
            _closing = true;
            try
            {
                _image.BeginAnimation(UIElement.OpacityProperty, null);
                _image.Source = null;
                Close();
            }
            catch { }
        }
    }
}
