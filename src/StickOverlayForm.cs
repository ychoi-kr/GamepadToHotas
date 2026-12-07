using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace GamepadToHotas
{
    /// <summary>
    /// Liftoff-style minimal transparent stick overlay rendered via Win32 UpdateLayeredWindow
    /// with crisp anti-aliased white vector lines and zero focus stealing.
    /// </summary>
    public class StickOverlayForm : Form
    {
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        private const int SW_HIDE = 0;
        private const int SW_SHOWNOACTIVATE = 4;

        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_FRAMECHANGED = 0x0020;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        private const byte AC_SRC_OVER = 0x00;
        private const byte AC_SRC_ALPHA = 0x01;
        private const int ULW_ALPHA = 0x00000002;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int x;
            public int y;
            public POINT(int x, int y) { this.x = x; this.y = y; }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE
        {
            public int cx;
            public int cy;
            public SIZE(int cx, int cy) { this.cx = cx; this.cy = cy; }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UpdateLayeredWindow(
            IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
            IntPtr hdcSrc, ref POINT pprSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateCompatibleDC(IntPtr hDC);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(
            IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        private const int PaddingPx = 16;
        private const int MaxTrailPoints = 12;

        private readonly OverlaySettings _settings;
        private readonly Queue<PointF> _leftTrail = new Queue<PointF>();
        private readonly Queue<PointF> _rightTrail = new Queue<PointF>();

        private Bitmap _surface;
        private bool _isLocked = true;
        private bool _isShown = false;
        private bool _needsRedraw = true;

        private float _leftX = 0f;
        private float _leftY = 0f;
        private float _rightX = 0f;
        private float _rightY = 0f;

        private bool _isDragging = false;
        private Point _dragStartCursor;
        private Point _dragStartLocation;
        private int _topmostTickCounter = 0;
        private string _statusBadge = null;

        public event Action SettingsChanged;
        public event Action<string> WindowOperationPerformed;

        public bool IsLocked
        {
            get { return _isLocked; }
        }

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                if (_isLocked)
                {
                    cp.ExStyle |= WS_EX_TRANSPARENT;
                }
                return cp;
            }
        }

        public StickOverlayForm(OverlaySettings settings)
        {
            _settings = settings ?? new OverlaySettings();
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = false;

            ApplyGeometryFromSettings(true);
            CreateHandle();
        }

        private Size ComputeOverlaySize(int boxSize)
        {
            int gap = Math.Max(16, (int)Math.Round(boxSize * 0.22));
            int totalW = PaddingPx * 2 + boxSize * 2 + gap;
            int totalH = PaddingPx * 2 + boxSize + (_isLocked ? 0 : 22);
            return new Size(totalW, totalH);
        }

        public void ApplyGeometryFromSettings(bool resetIfUnset)
        {
            Size targetSize = ComputeOverlaySize(_settings.boxSize);
            Size = targetSize;

            if (resetIfUnset && (_settings.x < 0 || _settings.y < 0))
            {
                ResetToDefaultPosition(false);
            }
            else
            {
                Point clamped = ClampToVirtualScreen(new Point(_settings.x, _settings.y), targetSize);
                Location = clamped;
                _settings.x = clamped.X;
                _settings.y = clamped.Y;
            }

            RecreateSurface();
            _needsRedraw = true;
        }

        public void ResetToDefaultPosition(bool notifySave)
        {
            Rectangle bounds = Screen.PrimaryScreen.Bounds;
            Size sz = ComputeOverlaySize(_settings.boxSize);
            Size = sz;
            // Place centered around ~2/3 across the screen width at the bottom,
            // avoiding Wardogs' bottom-center HUD display.
            int x = bounds.Left + (int)Math.Round(bounds.Width * (2.0 / 3.0)) - (sz.Width / 2);
            int y = bounds.Bottom - sz.Height - 40;
            Point clamped = ClampToVirtualScreen(new Point(x, y), sz);
            Location = clamped;
            _settings.x = clamped.X;
            _settings.y = clamped.Y;
            RecreateSurface();
            _needsRedraw = true;

            if (_isShown)
            {
                RenderLayeredFrame();
            }
            if (notifySave && SettingsChanged != null)
            {
                SettingsChanged();
            }
        }

        private static Point ClampToVirtualScreen(Point pt, Size sz)
        {
            Rectangle vs = SystemInformation.VirtualScreen;
            int minX = vs.Left;
            int minY = vs.Top;
            int maxX = Math.Max(minX, vs.Right - sz.Width);
            int maxY = Math.Max(minY, vs.Bottom - sz.Height);
            int cx = Math.Max(minX, Math.Min(maxX, pt.X));
            int cy = Math.Max(minY, Math.Min(maxY, pt.Y));
            return new Point(cx, cy);
        }

        private void RecreateSurface()
        {
            if (_surface != null)
            {
                _surface.Dispose();
                _surface = null;
            }
            if (Width > 0 && Height > 0)
            {
                _surface = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb);
            }
        }

        public void SetLocked(bool locked)
        {
            if (_isLocked == locked) return;
            _isLocked = locked;
            _isDragging = false;

            if (IsHandleCreated)
            {
                int ex = GetWindowLong(Handle, GWL_EXSTYLE);
                ex |= WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_TOOLWINDOW;
                if (_isLocked)
                {
                    ex |= WS_EX_TRANSPARENT | WS_EX_NOACTIVATE;
                }
                else
                {
                    ex &= ~WS_EX_TRANSPARENT;
                    ex &= ~WS_EX_NOACTIVATE;
                }
                SetWindowLong(Handle, GWL_EXSTYLE, ex);
                SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            }

            // Recompute height (move mode reserves a small footer caption strip)
            Size newSize = ComputeOverlaySize(_settings.boxSize);
            Size = newSize;
            Point clamped = ClampToVirtualScreen(Location, newSize);
            Location = clamped;
            _settings.x = clamped.X;
            _settings.y = clamped.Y;
            RecreateSurface();
            _needsRedraw = true;

            if (_isShown)
            {
                RenderLayeredFrame();
            }
        }

        public void SetOverlayVisible(bool shouldShow)
        {
            if (!IsHandleCreated) CreateHandle();

            if (shouldShow)
            {
                if (!_isShown)
                {
                    _isShown = true;
                    _needsRedraw = true;
                    RenderLayeredFrame();
                    NotifyWindowOp("ShowNoActivate");
                    ShowWindow(Handle, SW_SHOWNOACTIVATE);
                    SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                }
            }
            else
            {
                if (_isShown)
                {
                    _isShown = false;
                    _leftTrail.Clear();
                    _rightTrail.Clear();
                    NotifyWindowOp("Hide");
                    ShowWindow(Handle, SW_HIDE);
                }
            }
        }

        public void SetStatusBadge(string badge)
        {
            if (!string.Equals(_statusBadge, badge, StringComparison.Ordinal))
            {
                _statusBadge = badge;
                _needsRedraw = true;
                if (_isShown)
                {
                    RenderLayeredFrame();
                }
            }
        }

        private void NotifyWindowOp(string op)
        {
            var handler = WindowOperationPerformed;
            if (handler != null)
            {
                try { handler(op); } catch { }
            }
        }

        public void ForceRedraw()
        {
            _needsRedraw = true;
            if (_isShown)
            {
                RenderLayeredFrame();
            }
        }

        public void UpdateStickState(double leftX, double leftY, double rightX, double rightY)
        {
            if (!_isShown) return;

            float lx = ClampStick((float)leftX);
            float ly = ClampStick((float)leftY);
            float rx = ClampStick((float)rightX);
            float ry = ClampStick((float)rightY);

            bool moved =
                Math.Abs(lx - _leftX) > 0.0015f ||
                Math.Abs(ly - _leftY) > 0.0015f ||
                Math.Abs(rx - _rightX) > 0.0015f ||
                Math.Abs(ry - _rightY) > 0.0015f;

            _leftX = lx;
            _leftY = ly;
            _rightX = rx;
            _rightY = ry;

            bool trailActive = false;
            if (_settings.showTrail)
            {
                trailActive = UpdateTrail(_leftTrail, new PointF(lx, ly)) |
                              UpdateTrail(_rightTrail, new PointF(rx, ry));
            }
            else if (_leftTrail.Count > 0 || _rightTrail.Count > 0)
            {
                _leftTrail.Clear();
                _rightTrail.Clear();
                _needsRedraw = true;
            }

            if (moved || trailActive || _needsRedraw)
            {
                RenderLayeredFrame();
            }

            // Periodically re-assert HWND_TOPMOST without activating so borderless games don't bury the overlay
            _topmostTickCounter++;
            if (_topmostTickCounter >= 120) // ~every 2s at 60Hz
            {
                _topmostTickCounter = 0;
                if (IsHandleCreated)
                {
                    NotifyWindowOp("ReassertTopMost");
                    SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                }
            }
        }

        private static bool UpdateTrail(Queue<PointF> trail, PointF pt)
        {
            bool changed = false;
            if (trail.Count == 0)
            {
                trail.Enqueue(pt);
                return true;
            }

            // Check if all existing points are already identical to the newest point
            bool allSame = true;
            foreach (PointF p in trail)
            {
                if (Math.Abs(p.X - pt.X) > 0.002f || Math.Abs(p.Y - pt.Y) > 0.002f)
                {
                    allSame = false;
                    break;
                }
            }

            if (!allSame)
            {
                trail.Enqueue(pt);
                while (trail.Count > MaxTrailPoints)
                {
                    trail.Dequeue();
                }
                changed = true;
            }
            else if (trail.Count > 1)
            {
                trail.Clear();
                trail.Enqueue(pt);
                changed = true;
            }
            return changed;
        }

        private static float ClampStick(float v)
        {
            if (v < -1f) return -1f;
            if (v > 1f) return 1f;
            return v;
        }

        private void RenderLayeredFrame()
        {
            if (!IsHandleCreated) return;
            if (_surface == null || _surface.Width != Width || _surface.Height != Height)
            {
                RecreateSurface();
            }
            if (_surface == null) return;

            _needsRedraw = false;

            using (Graphics g = Graphics.FromImage(_surface))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

                int boxSize = _settings.boxSize;
                int gap = Math.Max(16, (int)Math.Round(boxSize * 0.22));
                double op = Math.Max(0.20, Math.Min(1.0, _settings.opacity));

                // When unlocked for positioning, paint a faint translucent backdrop so the whole frame is draggable
                if (!_isLocked)
                {
                    using (var dragBg = new SolidBrush(Color.FromArgb(95, 16, 20, 28)))
                    using (var dragBorder = new Pen(Color.FromArgb(200, 255, 195, 75), 1.5f))
                    {
                        dragBorder.DashStyle = DashStyle.Dash;
                        g.FillRectangle(dragBg, 1, 1, Width - 2, Height - 2);
                        g.DrawRectangle(dragBorder, 1, 1, Width - 3, Height - 3);
                    }

                    using (var hintFont = new Font("Segoe UI", 8.5f, FontStyle.Bold))
                    using (var hintBrush = new SolidBrush(Color.FromArgb(245, 255, 215, 110)))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    {
                        g.DrawString("DRAG TO MOVE  •  SCROLL TO RESIZE", hintFont, hintBrush,
                            new RectangleF(4, Height - 24, Width - 8, 20), sf);
                    }
                }

                RectangleF leftBox = new RectangleF(PaddingPx, PaddingPx, boxSize, boxSize);
                RectangleF rightBox = new RectangleF(PaddingPx + boxSize + gap, PaddingPx, boxSize, boxSize);

                DrawGimbal(g, leftBox, _leftX, _leftY, _leftTrail, op);
                DrawGimbal(g, rightBox, _rightX, _rightY, _rightTrail, op);

                // Zero-overhead during normal flight: only draws when bridge is paused, disconnected, or vJoy faulted
                if (!string.IsNullOrEmpty(_statusBadge))
                {
                    using (var badgeBg = new SolidBrush(Color.FromArgb(210, 175, 35, 35)))
                    using (var badgeBorder = new Pen(Color.FromArgb(235, 255, 195, 110), 1.2f))
                    using (var badgeFont = new Font("Segoe UI", 8.5f, FontStyle.Bold))
                    using (var badgeText = new SolidBrush(Color.White))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    {
                        float pillW = Math.Min(Width - 12, 210f);
                        float pillH = 20f;
                        float pillX = (Width - pillW) * 0.5f;
                        float pillY = 2f;
                        g.FillRectangle(badgeBg, pillX, pillY, pillW, pillH);
                        g.DrawRectangle(badgeBorder, pillX, pillY, pillW, pillH);
                        g.DrawString(_statusBadge, badgeFont, badgeText, new RectangleF(pillX, pillY, pillW, pillH), sf);
                    }
                }
            }

            CommitLayeredBitmap(_surface);
        }

        private void DrawGimbal(Graphics g, RectangleF box, float stickX, float stickY, Queue<PointF> trail, double op)
        {
            float cx = box.Left + box.Width * 0.5f;
            float cy = box.Top + box.Height * 0.5f;
            float radius = box.Width * 0.5f;

            // Clamp stick vector to circular gimbal boundary so the dot glides smoothly along the rim
            float mag = (float)Math.Sqrt(stickX * stickX + stickY * stickY);
            if (mag > 1f)
            {
                stickX /= mag;
                stickY /= mag;
            }

            // 1. Subtle center crosshairs inside the circle (dark shadow + thin translucent white line)
            int crossShadowAlpha = ScaleAlpha(48, op);
            int crossWhiteAlpha = ScaleAlpha(85, op);
            using (var shadowPen = new Pen(Color.FromArgb(crossShadowAlpha, 0, 0, 0), 2.2f))
            using (var whitePen = new Pen(Color.FromArgb(crossWhiteAlpha, 255, 255, 255), 1.0f))
            {
                g.DrawLine(shadowPen, box.Left + 2, cy, box.Right - 2, cy);
                g.DrawLine(shadowPen, cx, box.Top + 2, cx, box.Bottom - 2);
                g.DrawLine(whitePen, box.Left + 2, cy, box.Right - 2, cy);
                g.DrawLine(whitePen, cx, box.Top + 2, cx, box.Bottom - 2);
            }

            // 2. Crisp Liftoff-style outer circular frame (soft dark shadow + crisp white stroke)
            int frameShadowAlpha = ScaleAlpha(115, op);
            int frameWhiteAlpha = ScaleAlpha(235, op);
            using (var frameShadow = new Pen(Color.FromArgb(frameShadowAlpha, 0, 0, 0), 3.4f))
            using (var frameWhite = new Pen(Color.FromArgb(frameWhiteAlpha, 255, 255, 255), 1.6f))
            {
                g.DrawEllipse(frameShadow, box.Left, box.Top, box.Width, box.Height);
                g.DrawEllipse(frameWhite, box.Left, box.Top, box.Width, box.Height);
            }

            // 3. Optional subtle fading trail
            if (_settings.showTrail && trail != null && trail.Count >= 2)
            {
                PointF[] pts = trail.ToArray();
                int count = pts.Length;
                for (int i = 1; i < count; i++)
                {
                    float t = (float)i / (count - 1); // 0..1 oldest -> newest
                    PointF a = ClampUnitCircle(pts[i - 1]);
                    PointF b = ClampUnitCircle(pts[i]);
                    PointF p0 = new PointF(cx + a.X * radius, cy - a.Y * radius);
                    PointF p1 = new PointF(cx + b.X * radius, cy - b.Y * radius);

                    int segAlpha = ScaleAlpha((int)(t * t * 145), op);
                    if (segAlpha <= 2) continue;

                    float width = 1.0f + t * 1.8f;
                    using (var trailPen = new Pen(Color.FromArgb(segAlpha, 255, 255, 255), width))
                    {
                        trailPen.StartCap = LineCap.Round;
                        trailPen.EndCap = LineCap.Round;
                        g.DrawLine(trailPen, p0, p1);
                    }
                }
            }

            // 4. Crisp white stick dot (with soft dark halo for visibility against bright sky)
            float dotX = cx + stickX * radius;
            float dotY = cy - stickY * radius;
            float dotR = Math.Max(4.2f, box.Width * 0.048f);

            int haloAlpha = ScaleAlpha(140, op);
            int dotAlpha = ScaleAlpha(255, op);
            using (var haloBrush = new SolidBrush(Color.FromArgb(haloAlpha, 0, 0, 0)))
            using (var dotBrush = new SolidBrush(Color.FromArgb(dotAlpha, 255, 255, 255)))
            {
                float haloR = dotR + 1.6f;
                g.FillEllipse(haloBrush, dotX - haloR, dotY - haloR, haloR * 2f, haloR * 2f);
                g.FillEllipse(dotBrush, dotX - dotR, dotY - dotR, dotR * 2f, dotR * 2f);
            }
        }

        private static PointF ClampUnitCircle(PointF pt)
        {
            float m = (float)Math.Sqrt(pt.X * pt.X + pt.Y * pt.Y);
            if (m > 1f) return new PointF(pt.X / m, pt.Y / m);
            return pt;
        }

        private static int ScaleAlpha(int baseAlpha, double opacity)
        {
            int val = (int)Math.Round(baseAlpha * opacity);
            if (val < 0) return 0;
            if (val > 255) return 255;
            return val;
        }

        private void CommitLayeredBitmap(Bitmap bmp)
        {
            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = CreateCompatibleDC(screenDc);
            IntPtr hBitmap = IntPtr.Zero;
            IntPtr oldBitmap = IntPtr.Zero;

            try
            {
                hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
                oldBitmap = SelectObject(memDc, hBitmap);

                SIZE size = new SIZE(bmp.Width, bmp.Height);
                POINT pointSource = new POINT(0, 0);
                POINT topPos = new POINT(Left, Top);
                BLENDFUNCTION blend = new BLENDFUNCTION
                {
                    BlendOp = AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = 255,
                    AlphaFormat = AC_SRC_ALPHA
                };

                UpdateLayeredWindow(Handle, screenDc, ref topPos, ref size, memDc, ref pointSource, 0, ref blend, ULW_ALPHA);
            }
            finally
            {
                if (oldBitmap != IntPtr.Zero) SelectObject(memDc, oldBitmap);
                if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
                if (memDc != IntPtr.Zero) DeleteDC(memDc);
                if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (!_isLocked && e.Button == MouseButtons.Left)
            {
                _isDragging = true;
                _dragStartCursor = Cursor.Position;
                _dragStartLocation = Location;
                Capture = true;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_isLocked && _isDragging)
            {
                Point cur = Cursor.Position;
                int nx = _dragStartLocation.X + (cur.X - _dragStartCursor.X);
                int ny = _dragStartLocation.Y + (cur.Y - _dragStartCursor.Y);
                Point clamped = ClampToVirtualScreen(new Point(nx, ny), Size);
                if (Location != clamped)
                {
                    Location = clamped;
                    _settings.x = clamped.X;
                    _settings.y = clamped.Y;
                    RenderLayeredFrame();
                }
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_isDragging)
            {
                _isDragging = false;
                Capture = false;
                _settings.x = Location.X;
                _settings.y = Location.Y;
                if (SettingsChanged != null) SettingsChanged();
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (_isLocked) return;

            int delta = (e.Delta > 0) ? 10 : -10;
            int nextSize = Math.Max(80, Math.Min(240, _settings.boxSize + delta));
            if (nextSize == _settings.boxSize) return;

            Point oldCenter = new Point(Left + Width / 2, Top + Height / 2);
            _settings.boxSize = nextSize;
            Size newSz = ComputeOverlaySize(nextSize);
            Size = newSz;
            Point newLoc = ClampToVirtualScreen(new Point(oldCenter.X - newSz.Width / 2, oldCenter.Y - newSz.Height / 2), newSz);
            Location = newLoc;
            _settings.x = newLoc.X;
            _settings.y = newLoc.Y;
            RecreateSurface();
            RenderLayeredFrame();

            if (SettingsChanged != null) SettingsChanged();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _surface != null)
            {
                _surface.Dispose();
                _surface = null;
            }
            base.Dispose(disposing);
        }
    }
}
