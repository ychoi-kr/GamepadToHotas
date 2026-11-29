using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace GamepadToHotas
{
    /// <summary>
    /// Lightweight, anti-cheat-safe screen HUD detector for Wardogs helicopter piloting.
    /// Uses standard Windows screen capture on a tiny bottom-center ROI (~1% of screen)
    /// to detect the helicopter-exclusive SPD + ALT/AGL/ASL instrument HUD layout.
    /// </summary>
    public class HelicopterHudDetector : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        // Reference coordinates in 1080p units relative to bottom-center (cx = W/2, bottom = H).
        // Derived from 2560x1440 (scale = 4/3) Wardogs MH-6 / AH-6M 1st- and 3rd-person captures.
        private const double RefRoiHalfW = 176.0;
        private const double RefRoiTopFromBottom = 190.0;
        private const double RefRoiBotFromBottom = 118.0;

        // SPD box: x=[-168.0..-96.75], yFromBottom=[183.0..162.75]
        private const double SpdDx0 = -168.0;
        private const double SpdDx1 = -96.75;

        // ALT box: x=[+96.0..+167.25], yFromBottom=[183.0..162.75]
        private const double AltDx0 = 96.0;
        private const double AltDx1 = 167.25;

        private const double BoxTopFromBottom = 183.0;
        private const double BoxBotFromBottom = 162.75;

        // Helicopter-only AGL & ASL labels directly below the ALT box
        private const double LabelDx0 = 99.0;
        private const double LabelDx1 = 133.5;
        private const double AglTopFromBottom = 158.25;
        private const double AglBotFromBottom = 143.25;
        private const double AslTopFromBottom = 139.50;
        private const double AslBotFromBottom = 124.50;

        private const int ShowThresholdHits = 2;  // ~0.5s at 250ms polling
        private const int HideThresholdMisses = 4; // ~1.0s at 250ms polling

        private readonly uint _ownPid;
        private Bitmap _roiBuffer;
        private byte[] _pixelBytes;
        private int _consecutiveHits = 0;
        private int _consecutiveMisses = 0;
        private volatile bool _isHelicopterDetected = false;

        public bool IsHelicopterDetected
        {
            get { return _isHelicopterDetected; }
        }

        public HelicopterHudDetector()
        {
            _ownPid = (uint)Process.GetCurrentProcess().Id;
        }

        public void ResetState()
        {
            _consecutiveHits = 0;
            _consecutiveMisses = 0;
            _isHelicopterDetected = false;
        }

        /// <summary>
        /// Samples the tiny bottom-center ROI from the active game window (or primary display)
        /// and updates IsHelicopterDetected with hysteresis/debounce.
        /// </summary>
        public bool PollOnce()
        {
            try
            {
                Rectangle targetBounds = ResolveTargetBounds();
                if (targetBounds.Width < 800 || targetBounds.Height < 450)
                {
                    ApplySample(false);
                    return _isHelicopterDetected;
                }

                double scale = targetBounds.Height / 1080.0;
                double cx = targetBounds.Left + targetBounds.Width * 0.5;
                double bottom = targetBounds.Top + targetBounds.Height;

                int roiX = (int)Math.Floor(cx - RefRoiHalfW * scale);
                int roiY = (int)Math.Floor(bottom - RefRoiTopFromBottom * scale);
                int roiW = (int)Math.Ceiling(RefRoiHalfW * 2.0 * scale);
                int roiH = (int)Math.Ceiling((RefRoiTopFromBottom - RefRoiBotFromBottom) * scale);

                // Clamp ROI inside virtual screen
                Rectangle vs = SystemInformation.VirtualScreen;
                if (roiX < vs.Left || roiY < vs.Top || roiX + roiW > vs.Right || roiY + roiH > vs.Bottom || roiW < 40 || roiH < 20)
                {
                    ApplySample(false);
                    return _isHelicopterDetected;
                }

                EnsureBuffer(roiW, roiH);
                using (Graphics g = Graphics.FromImage(_roiBuffer))
                {
                    g.CopyFromScreen(roiX, roiY, 0, 0, new Size(roiW, roiH), CopyPixelOperation.SourceCopy);
                }

                bool matched = AnalyzeRoi(_roiBuffer, roiX, roiY, cx, bottom, scale);
                ApplySample(matched);
            }
            catch
            {
                // Ignore transient desktop switch / UAC secure desktop errors
                ApplySample(false);
            }
            return _isHelicopterDetected;
        }

        /// <summary>
        /// Offline analysis helper for verifying detection directly on full-resolution screenshots.
        /// </summary>
        public bool AnalyzeFullFrame(Bitmap fullFrame)
        {
            if (fullFrame == null || fullFrame.Width < 800 || fullFrame.Height < 450) return false;

            double scale = fullFrame.Height / 1080.0;
            double cx = fullFrame.Width * 0.5;
            double bottom = fullFrame.Height;

            int roiX = Math.Max(0, (int)Math.Floor(cx - RefRoiHalfW * scale));
            int roiY = Math.Max(0, (int)Math.Floor(bottom - RefRoiTopFromBottom * scale));
            int roiW = Math.Min(fullFrame.Width - roiX, (int)Math.Ceiling(RefRoiHalfW * 2.0 * scale));
            int roiH = Math.Min(fullFrame.Height - roiY, (int)Math.Ceiling((RefRoiTopFromBottom - RefRoiBotFromBottom) * scale));
            if (roiW < 40 || roiH < 20) return false;

            using (Bitmap roi = new Bitmap(roiW, roiH, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(roi))
                {
                    g.DrawImage(fullFrame, new Rectangle(0, 0, roiW, roiH), new Rectangle(roiX, roiY, roiW, roiH), GraphicsUnit.Pixel);
                }
                return AnalyzeRoi(roi, roiX, roiY, cx, bottom, scale);
            }
        }

        private void ApplySample(bool matched)
        {
            if (matched)
            {
                _consecutiveHits++;
                _consecutiveMisses = 0;
                if (!_isHelicopterDetected && _consecutiveHits >= ShowThresholdHits)
                {
                    _isHelicopterDetected = true;
                }
            }
            else
            {
                _consecutiveMisses++;
                _consecutiveHits = 0;
                if (_isHelicopterDetected && _consecutiveMisses >= HideThresholdMisses)
                {
                    _isHelicopterDetected = false;
                }
            }
        }

        private Rectangle ResolveTargetBounds()
        {
            IntPtr fg = GetForegroundWindow();
            if (fg != IntPtr.Zero && !IsIconic(fg))
            {
                uint pid;
                GetWindowThreadProcessId(fg, out pid);
                if (pid != _ownPid)
                {
                    RECT cr;
                    if (GetClientRect(fg, out cr))
                    {
                        int cw = cr.Right - cr.Left;
                        int ch = cr.Bottom - cr.Top;
                        if (cw >= 960 && ch >= 540)
                        {
                            POINT pt = new POINT { X = 0, Y = 0 };
                            if (ClientToScreen(fg, ref pt))
                            {
                                return new Rectangle(pt.X, pt.Y, cw, ch);
                            }
                        }
                    }
                }
            }
            return Screen.PrimaryScreen.Bounds;
        }

        private void EnsureBuffer(int width, int height)
        {
            if (_roiBuffer == null || _roiBuffer.Width != width || _roiBuffer.Height != height)
            {
                if (_roiBuffer != null) _roiBuffer.Dispose();
                _roiBuffer = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            }
        }

        private bool AnalyzeRoi(Bitmap roi, int roiOriginX, int roiOriginY, double screenCx, double screenBottom, double scale)
        {
            int w = roi.Width;
            int h = roi.Height;

            BitmapData bd = roi.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            int stride = bd.Stride;
            int needed = stride * h;
            if (_pixelBytes == null || _pixelBytes.Length < needed)
            {
                _pixelBytes = new byte[needed];
            }
            try
            {
                Marshal.Copy(bd.Scan0, _pixelBytes, 0, needed);
            }
            finally
            {
                roi.UnlockBits(bd);
            }

            // Compute local ROI coordinates for SPD box and ALT box
            int boxY0 = (int)Math.Round((screenBottom - BoxTopFromBottom * scale) - roiOriginY);
            int boxY1 = (int)Math.Round((screenBottom - BoxBotFromBottom * scale) - roiOriginY);

            int spdX0 = (int)Math.Round((screenCx + SpdDx0 * scale) - roiOriginX);
            int spdX1 = (int)Math.Round((screenCx + SpdDx1 * scale) - roiOriginX);

            int altX0 = (int)Math.Round((screenCx + AltDx0 * scale) - roiOriginX);
            int altX1 = (int)Math.Round((screenCx + AltDx1 * scale) - roiOriginX);

            int innerOffset = Math.Max(2, (int)Math.Round(2.5 * scale));

            // 1. Both symmetric crisp white SPD & ALT rectangular outlines must be present with interior contrast
            if (!CheckWhiteBorderRect(_pixelBytes, w, h, stride, spdX0, boxY0, spdX1, boxY1, innerOffset))
            {
                return false;
            }
            if (!CheckWhiteBorderRect(_pixelBytes, w, h, stride, altX0, boxY0, altX1, boxY1, innerOffset))
            {
                return false;
            }

            // 2. Verify helicopter-exclusive two-row altitude labels (AGL and ASL) underneath ALT box
            int lblX0 = (int)Math.Round((screenCx + LabelDx0 * scale) - roiOriginX);
            int lblX1 = (int)Math.Round((screenCx + LabelDx1 * scale) - roiOriginX);
            int aglY0 = (int)Math.Round((screenBottom - AglTopFromBottom * scale) - roiOriginY);
            int aglY1 = (int)Math.Round((screenBottom - AglBotFromBottom * scale) - roiOriginY);
            int aslY0 = (int)Math.Round((screenBottom - AslTopFromBottom * scale) - roiOriginY);
            int aslY1 = (int)Math.Round((screenBottom - AslBotFromBottom * scale) - roiOriginY);

            if (!CheckSparseWhiteText(_pixelBytes, w, h, stride, lblX0, aglY0, lblX1, aglY1))
            {
                return false;
            }
            if (!CheckSparseWhiteText(_pixelBytes, w, h, stride, lblX0, aslY0, lblX1, aslY1))
            {
                return false;
            }

            return true;
        }

        private static bool CheckWhiteBorderRect(
            byte[] buf, int w, int h, int stride,
            int x0, int y0, int x1, int y1, int innerOffset)
        {
            if (x0 < 2 || y0 < 2 || x1 >= w - 2 || y1 >= h - 2 || x1 - x0 < 12 || y1 - y0 < 8)
            {
                return false;
            }

            int whiteHits = 0;
            int contrastHits = 0;
            int total = 0;

            int stepX = Math.Max(1, (x1 - x0) / 24);
            for (int x = x0; x <= x1; x += stepX)
            {
                // Top edge (allow +-1px vertical rounding tolerance)
                EvalBorderSample(buf, w, h, stride, x, y0, 0, 1, innerOffset, ref whiteHits, ref contrastHits, ref total);
                // Bottom edge
                EvalBorderSample(buf, w, h, stride, x, y1, 0, -1, innerOffset, ref whiteHits, ref contrastHits, ref total);
            }

            int stepY = Math.Max(1, (y1 - y0) / 10);
            for (int y = y0; y <= y1; y += stepY)
            {
                // Left edge (allow +-1px horizontal rounding tolerance)
                EvalBorderSample(buf, w, h, stride, x0, y, 1, 0, innerOffset, ref whiteHits, ref contrastHits, ref total);
                // Right edge
                EvalBorderSample(buf, w, h, stride, x1, y, -1, 0, innerOffset, ref whiteHits, ref contrastHits, ref total);
            }

            if (total == 0) return false;
            double whiteRatio = (double)whiteHits / total;
            double contrastRatio = (double)contrastHits / total;

            return whiteRatio >= 0.72 && contrastRatio >= 0.45;
        }

        private static void EvalBorderSample(
            byte[] buf, int w, int h, int stride,
            int x, int y, int inDirX, int inDirY, int innerOffset,
            ref int whiteHits, ref int contrastHits, ref int total)
        {
            // Find the brightest neutral pixel within +-1px perpendicular to the edge
            int bestL = -1;
            int bestSat = 255;
            int bestX = x;
            int bestY = y;

            for (int d = -1; d <= 1; d++)
            {
                int sx = x + d * inDirX;
                int sy = y + d * inDirY;
                if (sx < 0 || sy < 0 || sx >= w || sy >= h) continue;
                int l, sat;
                ReadLumaSat(buf, stride, sx, sy, out l, out sat);
                if (sat <= 32 && l > bestL)
                {
                    bestL = l;
                    bestSat = sat;
                    bestX = sx;
                    bestY = sy;
                }
            }

            total++;
            if (bestL >= 170 && bestSat <= 32)
            {
                whiteHits++;
                int ix = Math.Max(0, Math.Min(w - 1, bestX + inDirX * innerOffset));
                int iy = Math.Max(0, Math.Min(h - 1, bestY + inDirY * innerOffset));
                int inL, inSat;
                ReadLumaSat(buf, stride, ix, iy, out inL, out inSat);
                if ((bestL - inL) >= 16)
                {
                    contrastHits++;
                }
            }
        }

        private static bool CheckSparseWhiteText(byte[] buf, int w, int h, int stride, int x0, int y0, int x1, int y1)
        {
            if (x0 < 1 || y0 < 1 || x1 >= w - 1 || y1 >= h - 1 || x1 <= x0 || y1 <= y0)
            {
                return false;
            }

            int brightCount = 0;
            int edgeCount = 0;
            int total = 0;

            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    int l, sat;
                    ReadLumaSat(buf, stride, x, y, out l, out sat);
                    total++;
                    if (l >= 175 && sat <= 32)
                    {
                        brightCount++;
                        int lRight, satRight;
                        ReadLumaSat(buf, stride, x + 1, y, out lRight, out satRight);
                        if (Math.Abs(l - lRight) >= 22)
                        {
                            edgeCount++;
                        }
                    }
                }
            }

            if (total == 0) return false;
            double brightRatio = (double)brightCount / total;
            double edgeRatio = (double)edgeCount / total;

            // AGL / ASL crisp white text occupies ~7-12% of the label box with sharp edges (~3-7%)
            return brightRatio >= 0.03 && brightRatio <= 0.48 && edgeRatio >= 0.015;
        }

        private static void ReadLumaSat(byte[] buf, int stride, int x, int y, out int luma, out int sat)
        {
            int idx = y * stride + x * 4;
            int b = buf[idx];
            int g = buf[idx + 1];
            int r = buf[idx + 2];
            luma = (r + g + b) / 3;
            int max = r > g ? (r > b ? r : b) : (g > b ? g : b);
            int min = r < g ? (r < b ? r : b) : (g < b ? g : b);
            sat = max - min;
        }

        public void Dispose()
        {
            if (_roiBuffer != null)
            {
                _roiBuffer.Dispose();
                _roiBuffer = null;
            }
        }
    }
}
