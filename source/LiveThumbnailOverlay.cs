using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace TVKKApp
{
    public sealed class LiveThumbnailRect
    {
        public string hWnd { get; set; }
        public int x { get; set; }
        public int y { get; set; }
        public int width { get; set; }
        public int height { get; set; }
    }

    /// <summary>
    /// Renders true live, GPU-composited window previews (60fps, identical to Windows Alt+Tab)
    /// using the DWM Thumbnail API inside a clipped, non-activating, click-through overlay window.
    /// Everything outside the thumbnail card bodies is excluded via Win32 Region so WebView2 UI
    /// (headers, titles, close buttons, selection borders) remains crisp and interactive.
    /// </summary>
    internal sealed class LiveThumbnailOverlay : Form
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PSIZE
        {
            public int x, y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DWM_THUMBNAIL_PROPERTIES
        {
            public uint dwFlags;
            public RECT rcDestination;
            public RECT rcSource;
            public byte opacity;
            [MarshalAs(UnmanagedType.Bool)]
            public bool fVisible;
            [MarshalAs(UnmanagedType.Bool)]
            public bool fSourceClientAreaOnly;
        }

        private const uint DWM_TNP_RECTDESTINATION       = 0x00000001;
        private const uint DWM_TNP_OPACITY               = 0x00000004;
        private const uint DWM_TNP_VISIBLE               = 0x00000008;
        private const uint DWM_TNP_SOURCECLIENTAREAONLY  = 0x00000010;

        private const int WS_EX_TOOLWINDOW  = 0x00000080;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_NOACTIVATE  = 0x08000000;
        private const int WM_NCHITTEST      = 0x0084;
        private const int HTTRANSPARENT     = -1;

        [DllImport("dwmapi.dll")]
        private static extern int DwmRegisterThumbnail(IntPtr hwndDestination, IntPtr hwndSource, out IntPtr phThumbnailId);

        [DllImport("dwmapi.dll")]
        private static extern int DwmUnregisterThumbnail(IntPtr hThumbnailId);

        [DllImport("dwmapi.dll")]
        private static extern int DwmQueryThumbnailSourceSize(IntPtr hThumbnailId, out PSIZE pSize);

        [DllImport("dwmapi.dll")]
        private static extern int DwmUpdateThumbnailProperties(IntPtr hThumbnailId, ref DWM_THUMBNAIL_PROPERTIES ptnProperties);

        [DllImport("dwmapi.dll")]
        private static extern int DwmIsCompositionEnabled(out bool pfEnabled);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;

        private readonly Dictionary<IntPtr, IntPtr> _thumbnails = new Dictionary<IntPtr, IntPtr>();

        public LiveThumbnailOverlay()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(15, 18, 24);
            DoubleBuffered = false;
            Enabled = false;
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT;
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_NCHITTEST)
            {
                m.Result = (IntPtr)HTTRANSPARENT;
                return;
            }
            base.WndProc(ref m);
        }

        public static bool IsDwmAvailable()
        {
            try
            {
                return DwmIsCompositionEnabled(out bool enabled) == 0 && enabled;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Updates live DWM thumbnails to match the given screen-space card body rectangles.
        /// Returns the set of source HWNDs that successfully registered with DWM.
        /// </summary>
        public HashSet<IntPtr> UpdateThumbnails(Rectangle hostScreenBounds, List<LiveThumbnailRect> rects)
        {
            var registeredSources = new HashSet<IntPtr>();
            if (IsDisposed || !IsDwmAvailable() || rects == null || rects.Count == 0)
            {
                HideOverlay();
                return registeredSources;
            }

            if (Bounds != hostScreenBounds)
            {
                Bounds = hostScreenBounds;
            }

            // Ensure handle exists before calling DwmRegisterThumbnail
            if (!IsHandleCreated)
            {
                CreateControl();
                _ = Handle;
            }

            var activeSources = new HashSet<IntPtr>();
            using (var region = new Region())
            {
                region.MakeEmpty();

                foreach (var item in rects)
                {
                    if (item == null || item.width <= 4 || item.height <= 4) continue;
                    if (!long.TryParse(item.hWnd, out long rawHwnd)) continue;
                    IntPtr srcHwnd = (IntPtr)rawHwnd;
                    if (srcHwnd == IntPtr.Zero || srcHwnd == Handle || !IsWindow(srcHwnd)) continue;

                    // Coordinates relative to this overlay window's client area
                    int lx = item.x - hostScreenBounds.X;
                    int ly = item.y - hostScreenBounds.Y;
                    var destRect = new Rectangle(lx, ly, item.width, item.height);
                    var clippedDest = Rectangle.Intersect(destRect, new Rectangle(0, 0, hostScreenBounds.Width, hostScreenBounds.Height));
                    if (clippedDest.Width <= 4 || clippedDest.Height <= 4) continue;

                    if (!_thumbnails.TryGetValue(srcHwnd, out IntPtr thumbId))
                    {
                        if (DwmRegisterThumbnail(Handle, srcHwnd, out thumbId) != 0 || thumbId == IntPtr.Zero)
                            continue;
                        _thumbnails[srcHwnd] = thumbId;
                    }

                    // Compute aspect-fit destination inside the card body
                    RECT rcDest = new RECT
                    {
                        Left = destRect.Left,
                        Top = destRect.Top,
                        Right = destRect.Right,
                        Bottom = destRect.Bottom
                    };

                    if (DwmQueryThumbnailSourceSize(thumbId, out PSIZE srcSize) == 0 && srcSize.x > 0 && srcSize.y > 0)
                    {
                        float srcAspect = (float)srcSize.x / srcSize.y;
                        float dstAspect = (float)destRect.Width / destRect.Height;
                        if (srcAspect > dstAspect)
                        {
                            int fitH = Math.Max(1, (int)Math.Round(destRect.Width / srcAspect));
                            int padY = (destRect.Height - fitH) / 2;
                            rcDest.Top = destRect.Top + padY;
                            rcDest.Bottom = rcDest.Top + fitH;
                        }
                        else
                        {
                            int fitW = Math.Max(1, (int)Math.Round(destRect.Height * srcAspect));
                            int padX = (destRect.Width - fitW) / 2;
                            rcDest.Left = destRect.Left + padX;
                            rcDest.Right = rcDest.Left + fitW;
                        }
                    }

                    var props = new DWM_THUMBNAIL_PROPERTIES
                    {
                        dwFlags = DWM_TNP_RECTDESTINATION | DWM_TNP_OPACITY | DWM_TNP_VISIBLE | DWM_TNP_SOURCECLIENTAREAONLY,
                        rcDestination = rcDest,
                        opacity = 255,
                        fVisible = true,
                        fSourceClientAreaOnly = true
                    };

                    if (DwmUpdateThumbnailProperties(thumbId, ref props) == 0)
                    {
                        activeSources.Add(srcHwnd);
                        registeredSources.Add(srcHwnd);
                        region.Union(clippedDest);
                    }
                }

                // Unregister thumbnails for windows no longer visible
                var stale = new List<IntPtr>();
                foreach (var kv in _thumbnails)
                {
                    if (!activeSources.Contains(kv.Key))
                        stale.Add(kv.Key);
                }
                foreach (var src in stale)
                {
                    try { DwmUnregisterThumbnail(_thumbnails[src]); } catch { }
                    _thumbnails.Remove(src);
                }

                if (activeSources.Count == 0)
                {
                    HideOverlay();
                    return registeredSources;
                }

                // Replace Region so only the exact thumbnail boxes are rendered
                var oldRegion = Region;
                Region = region.Clone();
                oldRegion?.Dispose();
            }

            if (!Visible)
            {
                Show();
            }
            SetWindowPos(Handle, HWND_TOPMOST, hostScreenBounds.X, hostScreenBounds.Y, hostScreenBounds.Width, hostScreenBounds.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            return registeredSources;
        }

        public void HideOverlay()
        {
            ClearThumbnails();
            if (!IsDisposed && Visible)
            {
                Hide();
            }
        }

        private void ClearThumbnails()
        {
            foreach (var kv in _thumbnails)
            {
                try { DwmUnregisterThumbnail(kv.Value); } catch { }
            }
            _thumbnails.Clear();
        }

        protected override void Dispose(bool disposing)
        {
            ClearThumbnails();
            base.Dispose(disposing);
        }
    }
}
