// Video: frames travel along pink wires, pushed by the node that makes them (on its own thread).
//   Screen input     a monitor or a window, captured N times a second
//   Video file       any file Windows can decode (MP4, MKV, WMV, …), video out + its audio out (blue)
//   YouTube          streamed through yt-dlp (only looks up the stream addresses; no ads are fetched)
//   Preview          a window showing what arrives
//   Virtual camera   feeds OBS Studio's "OBS Virtual Camera", so other apps can pick it as a webcam
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace AppToMic
{
    // A picture: 32-bit BGRA, top row first, no padding. Shared between nodes: never change one you received.
    class VideoFrame
    {
        public readonly int W, H;
        public readonly byte[] Px;
        public VideoFrame(int w, int h) { W = w; H = h; Px = new byte[w * h * 4]; }
    }

    static class Frames
    {
        // flip a frame in place, left/right
        public static void FlipH(VideoFrame f)
        {
            var px = f.Px; int w = f.W;
            System.Threading.Tasks.Parallel.For(0, f.H, y =>
            {
                int row = y * w * 4;
                for (int x = 0; x < w / 2; x++)
                {
                    int a = row + x * 4, b = row + (w - 1 - x) * 4;
                    for (int c = 0; c < 4; c++) { byte t = px[a + c]; px[a + c] = px[b + c]; px[b + c] = t; }
                }
            });
        }

        // flip a frame in place, top/bottom
        public static void FlipV(VideoFrame f)
        {
            int rowB = f.W * 4; var tmp = new byte[rowB];
            for (int y = 0; y < f.H / 2; y++)
            {
                int a = y * rowB, b = (f.H - 1 - y) * rowB;
                Buffer.BlockCopy(f.Px, a, tmp, 0, rowB); Buffer.BlockCopy(f.Px, b, f.Px, a, rowB); Buffer.BlockCopy(tmp, 0, f.Px, b, rowB);
            }
        }

        // Scale `src` to fit inside dst keeping its shape (black bars).
        public static void Fit(VideoFrame src, VideoFrame dst) { Place(src, dst, "fit"); }

        // Scale src into dst. how: "fit" keeps the shape with black bars, "fill" keeps the shape and crops the edges,
        // "stretch" fills dst exactly.
        public static void Place(VideoFrame src, VideoFrame dst, string how)
        {
            if (src.W == dst.W && src.H == dst.H) { Buffer.BlockCopy(src.Px, 0, dst.Px, 0, src.Px.Length); return; }
            if (how == "stretch") { Scale(src, 0, 0, src.W, src.H, dst, 0, 0, dst.W, dst.H); return; }
            double s = how == "fill" ? Math.Max(dst.W / (double)src.W, dst.H / (double)src.H) : Math.Min(dst.W / (double)src.W, dst.H / (double)src.H);
            if (how == "fill")
            {
                int sw = Math.Max(1, Math.Min(src.W, (int)Math.Round(dst.W / s))), sh = Math.Max(1, Math.Min(src.H, (int)Math.Round(dst.H / s)));
                Scale(src, (src.W - sw) / 2, (src.H - sh) / 2, sw, sh, dst, 0, 0, dst.W, dst.H);
                return;
            }
            int w = Math.Max(1, Math.Min(dst.W, (int)Math.Round(src.W * s))), h = Math.Max(1, Math.Min(dst.H, (int)Math.Round(src.H * s)));
            if (w < dst.W || h < dst.H) Array.Clear(dst.Px, 0, dst.Px.Length);
            Scale(src, 0, 0, src.W, src.H, dst, (dst.W - w) / 2, (dst.H - h) / 2, w, h);
        }

        // Edge-aware sharpening (after AMD's contrast-adaptive sharpening): each pixel is pushed away from its
        // 4 neighbours, more where the area is soft and less where it already has strong contrast, so edges
        // and text get crisp without the white halos plain sharpening gives. amount 0…1.
        public static void Sharpen(VideoFrame src, VideoFrame dst, double amount)
        {
            int w = src.W, h = src.H;
            var s = src.Px; var d = dst.Px;
            double peak = -1.0 / (8 - 3 * Math.Max(0, Math.Min(1, amount)));   // -1/8 (gentle) … -1/5 (strong)
            System.Threading.Tasks.Parallel.For(0, h, y =>
            {
                int up = Math.Max(0, y - 1) * w * 4, dn = Math.Min(h - 1, y + 1) * w * 4, row = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    int c = row + x * 4, l = row + Math.Max(0, x - 1) * 4, r = row + Math.Min(w - 1, x + 1) * 4, u = up + x * 4, b = dn + x * 4;
                    // how much room there is, judged on green (the channel the eye reads detail from)
                    int g0 = s[c + 1], gl = s[l + 1], gr = s[r + 1], gu = s[u + 1], gb = s[b + 1];
                    int mn = Math.Min(g0, Math.Min(Math.Min(gl, gr), Math.Min(gu, gb)));
                    int mx = Math.Max(g0, Math.Max(Math.Max(gl, gr), Math.Max(gu, gb)));
                    double amp = mx == 0 ? 0 : Math.Sqrt(Math.Max(0, Math.Min(1, Math.Min(mn, 255 - mx) / (double)mx)));
                    double wt = amp * peak, norm = 1 / (1 + 4 * wt);
                    for (int ch = 0; ch < 3; ch++)
                    {
                        double v = (s[c + ch] + wt * (s[l + ch] + s[r + ch] + s[u + ch] + s[b + ch])) * norm;
                        d[c + ch] = (byte)(v < 0 ? 0 : v > 255 ? 255 : v + 0.5);
                    }
                    d[c + 3] = 255;
                }
            });
        }

        // ---- sharp scaling: Lanczos-3, done in two passes (across, then down), on every CPU core.
        // Shrinking widens the filter to cover every source pixel, so nothing shimmers or goes jagged;
        // the Lanczos lobes keep edges crisp instead of the blur of plain averaging or bilinear.
        class Taps { public int[] Start, Count; public short[] W; public int Max; }
        static readonly System.Collections.Concurrent.ConcurrentDictionary<long, Taps> tapCache = new System.Collections.Concurrent.ConcurrentDictionary<long, Taps>();
        [ThreadStatic] static int[] tmpBuf;

        static double Lanczos(double x)
        {
            x = Math.Abs(x);
            if (x < 1e-8) return 1;
            if (x >= 3) return 0;
            double px = Math.PI * x;
            return 3 * Math.Sin(px) * Math.Sin(px / 3) / (px * px);
        }

        // weights for mapping srcLen pixels (starting at srcOff, inside a line of `limit`) onto dstLen pixels
        static Taps GetTaps(int srcOff, int srcLen, int limit, int dstLen)
        {
            long key = ((long)srcOff << 48) ^ ((long)srcLen << 32) ^ ((long)limit << 16) ^ dstLen;
            Taps t;
            if (tapCache.TryGetValue(key, out t)) return t;
            double scale = srcLen / (double)dstLen, fs = Math.Max(1, scale), support = 3 * fs;
            int max = (int)Math.Ceiling(support) * 2 + 1;
            t = new Taps { Start = new int[dstLen], Count = new int[dstLen], W = new short[dstLen * max], Max = max };
            var ws = new double[max];
            for (int i = 0; i < dstLen; i++)
            {
                double center = srcOff + (i + 0.5) * scale - 0.5;
                int left = (int)Math.Ceiling(center - support), right = (int)Math.Floor(center + support);
                left = Math.Max(left, 0); right = Math.Min(right, limit - 1);
                int n = Math.Min(max, right - left + 1);
                double sum = 0;
                for (int k = 0; k < n; k++) { ws[k] = Lanczos((left + k - center) / fs); sum += ws[k]; }
                if (sum == 0) sum = 1;
                int acc = 0, big = 0;
                for (int k = 0; k < n; k++)
                {
                    int q = (int)Math.Round(ws[k] / sum * 16384);
                    t.W[i * max + k] = (short)q; acc += q;
                    if (Math.Abs(ws[k]) > Math.Abs(ws[big])) big = k;
                }
                t.W[i * max + big] += (short)(16384 - acc);   // weights add up to exactly 1
                t.Start[i] = left; t.Count[i] = n;
            }
            if (tapCache.Count > 64) tapCache.Clear();
            tapCache[key] = t;
            return t;
        }

        // scale the (sx, sy, sw, sh) part of src into the (dx, dy, dw, dh) part of dst
        public static void Scale(VideoFrame src, int sx, int sy, int sw, int sh, VideoFrame dst, int dx, int dy, int dw, int dh)
        {
            var hx = GetTaps(sx, sw, src.W, dw);
            var vy = GetTaps(sy, sh, src.H, dh);
            // the rows the vertical pass will read
            int r0 = vy.Start[0], r1 = vy.Start[dh - 1] + vy.Count[dh - 1];
            int rows = r1 - r0;
            int need = rows * dw * 3;
            var tmp = tmpBuf;
            if (tmp == null || tmp.Length < need) tmpBuf = tmp = new int[need];
            var sp = src.Px; var dp = dst.Px;
            int srcW = src.W, dstW = dst.W;
            // across: 3 colour values per pixel, kept with 7 extra bits of precision
            System.Threading.Tasks.Parallel.For(0, rows, r =>
            {
                int srow = (r0 + r) * srcW * 4, trow = r * dw * 3;
                for (int x = 0; x < dw; x++)
                {
                    int st = hx.Start[x], n = hx.Count[x], wi = x * hx.Max;
                    int b = 0, g = 0, rr = 0;
                    for (int k = 0; k < n; k++)
                    {
                        int w = hx.W[wi + k], si = srow + (st + k) * 4;
                        b += w * sp[si]; g += w * sp[si + 1]; rr += w * sp[si + 2];
                    }
                    tmp[trow + x * 3] = (b + 64) >> 7; tmp[trow + x * 3 + 1] = (g + 64) >> 7; tmp[trow + x * 3 + 2] = (rr + 64) >> 7;
                }
            });
            // down
            System.Threading.Tasks.Parallel.For(0, dh, y =>
            {
                int st = vy.Start[y] - r0, n = vy.Count[y], wi = y * vy.Max;
                int drow = ((dy + y) * dstW + dx) * 4;
                for (int x = 0; x < dw; x++)
                {
                    int b = 0, g = 0, rr = 0, ti = st * dw * 3 + x * 3;
                    for (int k = 0; k < n; k++, ti += dw * 3)
                    {
                        int w = vy.W[wi + k];
                        b += w * tmp[ti]; g += w * tmp[ti + 1]; rr += w * tmp[ti + 2];
                    }
                    b = (b + (1 << 20)) >> 21; g = (g + (1 << 20)) >> 21; rr = (rr + (1 << 20)) >> 21;
                    int o = drow + x * 4;
                    dp[o] = (byte)(b < 0 ? 0 : b > 255 ? 255 : b);
                    dp[o + 1] = (byte)(g < 0 ? 0 : g > 255 ? 255 : g);
                    dp[o + 2] = (byte)(rr < 0 ? 0 : rr > 255 ? 255 : rr);
                    dp[o + 3] = 255;
                }
            });
        }

        // BGRA → NV12 (BT.601, limited range), the format OBS's virtual camera takes. w and h must be even.
        public static void ToNv12(VideoFrame f, byte[] nv12)
        {
            int w = f.W, h = f.H, uv = w * h;
            var p = f.Px;
            System.Threading.Tasks.Parallel.For(0, h, y =>
            {
                int row = y * w * 4, yo = y * w;
                for (int x = 0; x < w; x++)
                {
                    int i = row + x * 4, b = p[i], g = p[i + 1], r = p[i + 2];
                    nv12[yo + x] = (byte)(((66 * r + 129 * g + 25 * b + 128) >> 8) + 16);
                }
            });
            System.Threading.Tasks.Parallel.For(0, h / 2, yy =>
            {
                int y = yy * 2;
                for (int x = 0; x < w; x += 2)
                {
                    int r = 0, g = 0, b = 0;
                    for (int dy = 0; dy < 2; dy++)
                        for (int dx = 0; dx < 2; dx++)
                        {
                            int i = ((y + dy) * w + x + dx) * 4;
                            b += p[i]; g += p[i + 1]; r += p[i + 2];
                        }
                    r >>= 2; g >>= 2; b >>= 2;
                    int o = uv + (y / 2) * w + x;
                    nv12[o] = (byte)(((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128);
                    nv12[o + 1] = (byte)(((112 * r - 94 * g - 18 * b + 128) >> 8) + 128);
                }
            });
        }

        // copy a locked BGRA bitmap into a frame
        public static VideoFrame FromBitmap(Bitmap bmp)
        {
            var f = new VideoFrame(bmp.Width, bmp.Height);
            var d = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < bmp.Height; y++)
                    Marshal.Copy(d.Scan0 + y * d.Stride, f.Px, y * bmp.Width * 4, bmp.Width * 4);
            }
            finally { bmp.UnlockBits(d); }
            return f;
        }
    }

    static class AppHome
    {
        public static readonly string Dir = Environment.GetEnvironmentVariable("APPTOMIC_HOME")
            ?? Path.GetDirectoryName(Application.ExecutablePath);
    }

    // ================================================================== screen input
    class ScreenNode : Node
    {
        [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool GetCursorInfo(ref CURSORINFO ci);
        [DllImport("user32.dll")] static extern bool DrawIconEx(IntPtr hdc, int x, int y, IntPtr icon, int w, int h, int step, IntPtr brush, int flags);
        struct RECT { public int L, T, R, B; }
        [StructLayout(LayoutKind.Sequential)] struct CURSORINFO { public int cbSize, flags; public IntPtr hCursor; public Point pos; }

        readonly Param what, fps, maxH, cursor;
        Thread thread; volatile bool stop;

        public ScreenNode()
        {
            HasInput = false; OutKind = PortKind.Video;
            what = Choice("Capture", Targets, "", "(click to pick a screen or window)");
            what.OnChanged = Restart;
            fps = F("Frames per second", 1, 240, 30, "fps");
            maxH = Choice("Max size", () => new List<Option> { new Option("720", "720p"), new Option("1080", "1080p"), new Option("0", "Full size") }, "1080", "1080p");
            cursor = Toggle("Show mouse pointer", true);
        }

        public override string SourceMeta { get { return "Screen: " + what.Label; } }

        static List<Option> Targets()
        {
            var list = new List<Option>();
            int i = 1;
            foreach (var s in Screen.AllScreens)
                list.Add(new Option("screen:" + s.DeviceName, "Screen " + i++ + " (" + s.Bounds.Width + "×" + s.Bounds.Height + (s.Primary ? ", main" : "") + ")"));
            int self = System.Diagnostics.Process.GetCurrentProcess().Id;
            foreach (var p in System.Diagnostics.Process.GetProcesses().OrderBy(x => x.ProcessName))
            {
                try
                {
                    if (p.Id == self || p.MainWindowHandle == IntPtr.Zero || string.IsNullOrEmpty(p.MainWindowTitle)) continue;
                    string t = p.MainWindowTitle.Length > 50 ? p.MainWindowTitle.Substring(0, 50) + "…" : p.MainWindowTitle;
                    list.Add(new Option("win:" + p.ProcessName, "Window: " + p.ProcessName + " — " + t));
                }
                catch { }
            }
            return list;
        }

        public override void Start() { Restart(); }
        public override void Stop() { stop = true; var t = thread; thread = null; if (t != null) t.Join(1000); }

        void Restart()
        {
            Stop();
            if (!Engine.Running) return;
            if (what.Key == "") { Error = "Pick a screen or window"; return; }
            Error = null; stop = false;
            thread = new Thread(Run) { IsBackground = true, Name = "screen" };
            thread.Start();
        }

        [DllImport("winmm.dll")] static extern int timeBeginPeriod(int ms);
        [DllImport("winmm.dll")] static extern int timeEndPeriod(int ms);

        DesktopDup dd;                 // Desktop Duplication for the chosen screen (capture thread only)
        string ddFor; long ddRetryAt;  // which screen it's for; when to try again after it failed
        string method = "";
        readonly Stopwatch ddClock = Stopwatch.StartNew();
        readonly VideoFrame[] outPool = new VideoFrame[4]; int outNext;

        VideoFrame Buf(int w, int h)   // rotating output frames, so frames still being shown elsewhere aren't overwritten
        {
            var f = outPool[outNext];
            if (f == null || f.W != w || f.H != h) outPool[outNext] = f = new VideoFrame(w, h);
            outNext = (outNext + 1) % outPool.Length;
            return f;
        }

        void Run()
        {
            timeBeginPeriod(1);   // 1 ms sleeps, so high frame rates keep their timing
            try
            {
                var sw = Stopwatch.StartNew(); long frames = 0; double shownFps = 0; var fpsClock = Stopwatch.StartNew(); int fpsCount = 0;
                while (!stop)
                {
                    double rate = Math.Max(1, fps.Value);
                    long due = (long)(frames * 1000.0 / rate);
                    long wait = due - sw.ElapsedMilliseconds;
                    if (wait > 0) { Thread.Sleep((int)Math.Min(wait, 50)); continue; }
                    if (wait < -500) { frames = (long)(sw.ElapsedMilliseconds * rate / 1000.0); }   // fell behind: don't try to catch up
                    frames++;
                    if (!Enabled) continue;
                    try
                    {
                        bool changed;
                        var f = Grab(out changed);
                        if (f == null) { Info = "Window not found or minimised"; continue; }
                        if (!changed) continue;   // same picture, same pointer: nothing to send (cameras and previews keep showing the last one)
                        EmitFrame(f, SourceMeta);
                        fpsCount++;
                        if (fpsClock.ElapsedMilliseconds >= 1000) { shownFps = fpsCount * 1000.0 / fpsClock.ElapsedMilliseconds; fpsCount = 0; fpsClock.Restart(); }
                        Info = f.W + "×" + f.H + " · " + shownFps.ToString("0") + " fps" + (method.Length > 0 ? method : " (only when the screen changes)");
                        Error = null;
                    }
                    catch (Exception e) { Error = "Capture failed: " + e.Message; Thread.Sleep(500); }
                }
            }
            finally
            {
                if (dd != null) { dd.Dispose(); dd = null; ddFor = null; }
                timeEndPeriod(1);
            }
        }

        VideoFrame lastRaw, lastOut; Point lastPtr;

        VideoFrame Grab(out bool changed)
        {
            changed = true;
            VideoFrame f; Rectangle area;
            if (what.Key.StartsWith("screen:"))
            {
                var s = Screen.AllScreens.FirstOrDefault(x => "screen:" + x.DeviceName == what.Key) ?? Screen.PrimaryScreen;
                area = s.Bounds;
                f = GrabDup(s.DeviceName);
                if (f == null) { f = GrabGdi(area, IntPtr.Zero); method = " · basic capture"; }
                else
                {
                    method = "";
                    area = dd.Bounds;
                    var ptr = cursor.On ? Cursor.Position : Point.Empty;
                    if (f == lastRaw && ptr == lastPtr && lastOut != null) { changed = false; return lastOut; }
                    lastRaw = f; lastPtr = ptr;
                    if (cursor.On) f = DesktopDup.WithCursor(f, area, Buf(f.W, f.H));
                }
            }
            else
            {
                var p = System.Diagnostics.Process.GetProcessesByName(what.Key.Substring(4)).FirstOrDefault(x => x.MainWindowHandle != IntPtr.Zero);
                if (p == null || IsIconic(p.MainWindowHandle)) return null;
                RECT r; GetWindowRect(p.MainWindowHandle, out r);
                area = Rectangle.FromLTRB(r.L, r.T, r.R, r.B);
                if (area.Width < 2 || area.Height < 2) return null;
                f = GrabGdi(area, p.MainWindowHandle); method = "";
            }
            // Max size: shrink with the sharp scaler
            int limit = int.Parse(maxH.Key);
            if (limit > 0 && f.H > limit)
            {
                int w = Math.Max(2, (int)Math.Round(f.W * (limit / (double)f.H)) & ~1);
                var small = Buf(w, limit);
                Frames.Place(f, small, "stretch");
                f = small;
            }
            lastOut = f;
            return f;
        }

        VideoFrame GrabDup(string device)
        {
            if (dd != null && ddFor != device) { dd.Dispose(); dd = null; }
            if (dd == null)
            {
                if (ddClock.ElapsedMilliseconds < ddRetryAt) return null;
                string why;
                dd = DesktopDup.Open(device, out why);
                if (dd == null) { ddRetryAt = ddClock.ElapsedMilliseconds + 3000; return null; }
                ddFor = device;
            }
            try { return dd.Grab(); }
            catch { dd.Dispose(); dd = null; ddRetryAt = 0; return null; }   // display changed: reopen next frame
        }

        VideoFrame GrabGdi(Rectangle area, IntPtr hwnd)
        {
            using (var bmp = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    if (hwnd == IntPtr.Zero) g.CopyFromScreen(area.Location, Point.Empty, area.Size);
                    else { var hdc = g.GetHdc(); PrintWindow(hwnd, hdc, 2 /* PW_RENDERFULLCONTENT */); g.ReleaseHdc(hdc); }
                    if (cursor.On)
                    {
                        var ci = new CURSORINFO { cbSize = Marshal.SizeOf(typeof(CURSORINFO)) };
                        if (GetCursorInfo(ref ci) && (ci.flags & 1) != 0 && area.Contains(ci.pos))
                        {
                            var hdc = g.GetHdc();
                            DrawIconEx(hdc, ci.pos.X - area.X, ci.pos.Y - area.Y, ci.hCursor, 0, 0, 0, IntPtr.Zero, 3);
                            g.ReleaseHdc(hdc);
                        }
                    }
                }
                return Frames.FromBitmap(bmp);
            }
        }

        public override void Process(float[] input, float[] output) { Array.Clear(output, 0, output.Length); }
    }

    // ================================================================== media player (video file / YouTube)
    // Two Media Foundation readers: one for pictures (sent out at their timestamps) and one for sound
    // (resampled to 48 kHz into a short buffer the audio engine drains). Works with files and http(s) URLs.
    class MediaPlayer
    {
        [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)] static extern void MFStartup(int version, int flags);
        [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)] static extern void MFCreateMediaType(out IMFMediaType type);
        [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)] static extern void MFCreateAttributes(out IMFAttributes attributes, int size);
        [DllImport("mfreadwrite.dll", ExactSpelling = true, PreserveSig = false)]
        static extern void MFCreateSourceReaderFromURL([MarshalAs(UnmanagedType.LPWStr)] string url, IMFAttributes attributes, out IMFSourceReader reader);

        static readonly Guid MT_MAJOR = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f"), MT_SUB = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        static readonly Guid AUDIO = new Guid("73647561-0000-0010-8000-00AA00389B71"), VIDEO = new Guid("73646976-0000-0010-8000-00AA00389B71");
        static readonly Guid FLOAT = new Guid("00000003-0000-0010-8000-00AA00389B71"), RGB32 = new Guid("00000016-0000-0010-8000-00AA00389B71");
        static readonly Guid NV12 = new Guid("3231564E-0000-0010-8000-00AA00389B71");
        static readonly Guid CHANNELS = new Guid("37e48bf5-645e-4c5b-89de-ada9e29b696a"), RATE = new Guid("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
        static readonly Guid FRAME_SIZE = new Guid("1652c33d-d6b2-4012-b834-72030849a37d"), STRIDE = new Guid("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
        static readonly Guid VIDEO_PROCESSING = new Guid("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");
        const int FIRST_VIDEO = unchecked((int)0xFFFFFFFC), FIRST_AUDIO = unchecked((int)0xFFFFFFFD), ALL = unchecked((int)0xFFFFFFFE), EOS = 2;
        const double VideoDelay = 0.12;   // pictures wait a moment so they line up with the sound that's still in the buffer
        static bool started;

        public readonly Ring Sound = new Ring(Audio.RATE);
        public event Action<VideoFrame> Picture;
        public event Action Ended;
        public volatile string Error;
        public volatile bool Paused;
        public double Position { get { return pos; } }
        public double Duration;
        volatile bool stop;
        volatile float pos;
        Thread vt, at;
        string vUrl, aUrl;
        long epoch;   // shared start, so a loop restarts both together

        public void Open(string videoUrl, string audioUrl)
        {
            Close();
            vUrl = videoUrl; aUrl = audioUrl; stop = false; Error = null; pos = 0;
            Sound.Skip(Sound.Count);
            epoch = Stopwatch.GetTimestamp();
            if (vUrl != null) { vt = new Thread(VideoLoop) { IsBackground = true, Name = "video" }; vt.SetApartmentState(ApartmentState.MTA); vt.Start(); }
            if (aUrl != null) { at = new Thread(AudioLoop) { IsBackground = true, Name = "video-audio" }; at.SetApartmentState(ApartmentState.MTA); at.Start(); }
        }

        public void Close()
        {
            stop = true;
            if (vt != null) vt.Join(1500);
            if (at != null) at.Join(1500);
            vt = at = null;
        }

        // video: asks the decoder for NV12 (what it makes natively) and converts here; only when that isn't offered
        // does it fall back to Windows' RGB32 converter (slow, and it fails on some streams)
        static IMFSourceReader Reader(string url, bool video, out bool nv12)
        {
            if (!started) { MFStartup(0x00020070, 0); started = true; }
            nv12 = false;
            IMFAttributes attrs; MFCreateAttributes(out attrs, 1);
            IMFSourceReader r; MFCreateSourceReaderFromURL(url, attrs, out r);
            r.SetStreamSelection(ALL, false);
            r.SetStreamSelection(video ? FIRST_VIDEO : FIRST_AUDIO, true);
            IMFMediaType want; MFCreateMediaType(out want);
            want.SetGUID(MT_MAJOR, video ? VIDEO : AUDIO); want.SetGUID(MT_SUB, video ? NV12 : FLOAT);
            try { r.SetCurrentMediaType(video ? FIRST_VIDEO : FIRST_AUDIO, IntPtr.Zero, want); nv12 = video; }
            catch
            {
                if (!video) throw;
                Marshal.ReleaseComObject(want); Marshal.ReleaseComObject(r);
                attrs.SetUINT32(VIDEO_PROCESSING, 1);
                MFCreateSourceReaderFromURL(url, attrs, out r);
                r.SetStreamSelection(ALL, false); r.SetStreamSelection(FIRST_VIDEO, true);
                MFCreateMediaType(out want);
                want.SetGUID(MT_MAJOR, VIDEO); want.SetGUID(MT_SUB, RGB32);
                r.SetCurrentMediaType(FIRST_VIDEO, IntPtr.Zero, want);
            }
            Marshal.ReleaseComObject(want);
            return r;
        }

        // NV12 (full-size brightness plane, then half-size interleaved colour plane) → BGRA, BT.709 limited range
        internal static void Nv12ToBgra(IntPtr p, int len, int w, int h, int stride, byte[] buf, VideoFrame f)
        {
            if (buf.Length < len) return;
            Marshal.Copy(p, buf, 0, len);
            int rows = len * 2 / 3 / Math.Max(1, stride);    // the decoder may pad the height (1080 → 1088)
            int uvBase = stride * Math.Max(h, rows);
            var px = f.Px;
            System.Threading.Tasks.Parallel.For(0, h, y =>
            {
                int yRow = y * stride, uvRow = uvBase + (y >> 1) * stride, o = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    int Y = (buf[yRow + x] - 16) * 298;
                    int ui = uvRow + (x & ~1);
                    if (ui + 1 >= len) { px[o] = px[o + 1] = px[o + 2] = 0; px[o + 3] = 255; o += 4; continue; }
                    int U = buf[ui] - 128, V = buf[ui + 1] - 128;
                    int R = (Y + 459 * V + 128) >> 8, G = (Y - 55 * U - 136 * V + 128) >> 8, B = (Y + 541 * U + 128) >> 8;
                    px[o] = (byte)(B < 0 ? 0 : B > 255 ? 255 : B);
                    px[o + 1] = (byte)(G < 0 ? 0 : G > 255 ? 255 : G);
                    px[o + 2] = (byte)(R < 0 ? 0 : R > 255 ? 255 : R);
                    px[o + 3] = 255; o += 4;
                }
            });
        }

        double Now() { return (Stopwatch.GetTimestamp() - epoch) / (double)Stopwatch.Frequency; }

        void Restart()
        {
            epoch = Stopwatch.GetTimestamp();
        }

        void VideoLoop()
        {
            IMFSourceReader r = null;
            try
            {
                while (!stop)
                {
                    bool nv12;
                    r = Reader(vUrl, true, out nv12);
                    IMFMediaType t; r.GetCurrentMediaType(FIRST_VIDEO, out t);
                    long size; t.GetUINT64(FRAME_SIZE, out size);
                    int w = (int)(size >> 32), h = (int)(size & 0xffffffff), stride = nv12 ? w : w * 4;
                    try { int s; t.GetUINT32(STRIDE, out s); stride = s; } catch { }
                    Marshal.ReleaseComObject(t);
                    var raw = new byte[0];
                    double first = -1, pauseShift = 0;
                    while (!stop)
                    {
                        int idx, flags; long ts; IMFSample smp;
                        r.ReadSample(FIRST_VIDEO, 0, out idx, out flags, out ts, out smp);
                        if (smp != null)
                        {
                            double sec = ts / 1e7;
                            if (first < 0) first = sec;
                            double due = sec - first + VideoDelay;
                            // wait for this picture's time (holding while paused)
                            while (!stop)
                            {
                                if (Paused) { double p0 = Now(); Thread.Sleep(20); pauseShift += Now() - p0; continue; }
                                double left = due + pauseShift - Now();
                                if (left <= 0.002) break;
                                Thread.Sleep((int)Math.Max(1, Math.Min(20, left * 1000 - 1)));
                            }
                            bool late = Now() - (due + pauseShift) > 0.25;   // far behind: drop the picture, keep the clock
                            if (!late)
                            {
                                IMFMediaBuffer b; smp.ConvertToContiguousBuffer(out b);
                                IntPtr p; int max, len; b.Lock(out p, out max, out len);
                                var f = new VideoFrame(w, h);
                                if (nv12)
                                {
                                    if (raw.Length < len) raw = new byte[len];
                                    Nv12ToBgra(p, len, w, h, Math.Abs(stride), raw, f);
                                }
                                else
                                {
                                    for (int y = 0; y < h; y++)
                                    {
                                        IntPtr src = stride >= 0 ? p + y * stride : p + (h - 1 - y) * (-stride);
                                        Marshal.Copy(src, f.Px, y * w * 4, w * 4);
                                    }
                                    for (int i = 3; i < f.Px.Length; i += 4) f.Px[i] = 255;
                                }
                                b.Unlock(); Marshal.ReleaseComObject(b);
                                var cb = Picture; if (cb != null) cb(f);
                            }
                            Marshal.ReleaseComObject(smp);
                            pos = (float)(sec - first);
                        }
                        if ((flags & EOS) != 0) break;
                    }
                    Marshal.ReleaseComObject(r); r = null;
                    if (stop) break;
                    var e = Ended; if (e != null) e();
                    break;   // the owner decides whether to loop (it calls Open again)
                }
            }
            catch (Exception e) { if (!stop) Error = "Video: " + e.Message.Trim(); }
            finally { if (r != null) try { Marshal.ReleaseComObject(r); } catch { } }
        }

        void AudioLoop()
        {
            IMFSourceReader r = null;
            try
            {
                bool unused;
                r = Reader(aUrl, false, out unused);
                IMFMediaType t; r.GetCurrentMediaType(FIRST_AUDIO, out t);
                int ch, rate; t.GetUINT32(CHANNELS, out ch); t.GetUINT32(RATE, out rate);
                Marshal.ReleaseComObject(t);
                double step = rate / (double)Audio.RATE, frac = 0;
                float lastL = 0, lastR = 0;
                var tmp = new float[0]; var outBuf = new float[Audio.RATE];
                while (!stop)
                {
                    int idx, flags; long ts; IMFSample smp;
                    r.ReadSample(FIRST_AUDIO, 0, out idx, out flags, out ts, out smp);
                    if (smp != null)
                    {
                        IMFMediaBuffer b; smp.ConvertToContiguousBuffer(out b);
                        IntPtr p; int max, len; b.Lock(out p, out max, out len);
                        int n = len / 4; if (tmp.Length < n) tmp = new float[n];
                        Marshal.Copy(p, tmp, 0, n);
                        b.Unlock(); Marshal.ReleaseComObject(b); Marshal.ReleaseComObject(smp);
                        // linear resampling to 48 kHz, stereo
                        int frames = n / Math.Max(1, ch), o = 0;
                        for (int i = 0; i < frames; i++)
                        {
                            float L = tmp[i * ch], R = ch > 1 ? tmp[i * ch + 1] : L;
                            while (frac < 1)
                            {
                                if (o + 2 > outBuf.Length) break;
                                outBuf[o++] = lastL + (L - lastL) * (float)frac; outBuf[o++] = lastR + (R - lastR) * (float)frac;
                                frac += step;
                            }
                            frac -= 1; lastL = L; lastR = R;
                        }
                        // keep only ~0.1 s queued so sound and pictures stay together
                        while (!stop && (Sound.Count > Audio.RATE / 10 || Paused)) Thread.Sleep(5);
                        Sound.Write(outBuf, o / 2);
                    }
                    if ((flags & EOS) != 0) break;
                }
            }
            catch (Exception e) { if (!stop && vUrl == null) Error = "Audio: " + e.Message.Trim(); }   // a silent video is fine
            finally { if (r != null) try { Marshal.ReleaseComObject(r); } catch { } }
        }
    }

    // Shared by the video file and YouTube nodes: video out (pink), its sound out (blue, B), play/loop/restart.
    abstract class MediaNode : Node
    {
        protected readonly MediaPlayer player = new MediaPlayer();
        protected Param playing, loop;
        protected string videoUrl, audioUrl, label = "";
        bool primed;

        protected MediaNode()
        {
            HasInput = false; OutKind = PortKind.Video; Out2 = true; Out2Kind = PortKind.Audio;
            player.Picture += f => { if (Enabled && playing.On) EmitFrame(f, SourceMeta); };
            player.Ended += () =>
            {
                if (loop.On && !stopped) ThreadPool.QueueUserWorkItem(_ => Play());
                else playing.On = false;
            };
        }

        protected void AddPlaybackParams()
        {
            playing = Toggle("Playing", true);
            playing.OnChanged = () => player.Paused = !playing.On;
            loop = Toggle("Loop", true);
            Button("Restart", () => { playing.On = true; Play(); });
        }

        volatile bool stopped = true;
        protected void Play()
        {
            if (videoUrl == null && audioUrl == null) return;
            stopped = false; player.Paused = !playing.On;
            player.Open(videoUrl, audioUrl);
        }

        public override void Start() { stopped = false; if (videoUrl != null || audioUrl != null) Play(); }
        public override void Stop() { stopped = true; player.Close(); }
        public override void OnEnableChanged(bool on) { if (on) { playing.On = true; Play(); } else player.Paused = true; }

        public override void Process(float[] input, float[] output)
        {
            Array.Clear(output, 0, output.Length);
            // the sound goes out of the second (blue) output
            var s = player.Sound;
            if (!primed) { if (s.Count < B * 2) { Array.Clear(Out2Buf, 0, Out2Buf.Length); return; } primed = true; }
            int n = s.Read(Out2Buf, B);
            if (n < B) { Array.Clear(Out2Buf, n * 2, (B - n) * 2); primed = false; }
            if (player.Error != null) Error = player.Error;
            else if (label.Length > 0) Info = label + "  " + Time(player.Position) + (playing.On ? "" : "  (paused)");
        }

        static string Time(double s) { var t = TimeSpan.FromSeconds(Math.Max(0, s)); return (int)t.TotalMinutes + ":" + t.Seconds.ToString("00"); }
    }

    // ================================================================== video file
    class VideoFileNode : MediaNode
    {
        readonly Param file;
        public VideoFileNode()
        {
            file = Text("File", "(no file)");
            file.OnChanged = Load;
            Button("Choose file…", Choose);
            AddPlaybackParams();
        }
        public override string SourceMeta { get { return "Video: " + (file.Key.Length > 0 ? Path.GetFileName(file.Key) : "none"); } }
        public override void Loaded() { Load(); }

        void Choose()
        {
            using (var d = new OpenFileDialog { Title = "Choose a video", Filter = "Videos|*.mp4;*.m4v;*.mov;*.mkv;*.webm;*.wmv;*.avi|All files|*.*" })
            {
                if (d.ShowDialog() != DialogResult.OK) return;
                file.Key = d.FileName; Load();
            }
        }

        void Load()
        {
            string path = file.Key.Trim();
            if (path.Length == 0) { videoUrl = audioUrl = null; player.Close(); Info = null; return; }
            if (!File.Exists(path)) { Error = "File not found: " + Path.GetFileName(path); return; }
            Error = null; label = Path.GetFileName(path);
            videoUrl = audioUrl = path;
            if (Engine.Running) { playing.On = true; Play(); }
        }
    }

    // ================================================================== YouTube
    // yt-dlp (tools\yt-dlp.exe) only looks up the direct stream addresses; the streams are then played like a
    // file. The adverts YouTube shows in its own player are separate streams and aren't fetched.
    class YouTubeNode : MediaNode
    {
        public override string[] Needs { get { return new[] { "yt-dlp" }; } }
        readonly Param link, quality;
        string title = "";
        public YouTubeNode()
        {
            link = Text("Link", "(paste a YouTube link)");
            link.OnChanged = Resolve;
            quality = Choice("Quality", () => new List<Option> { new Option("360", "360p"), new Option("480", "480p"), new Option("720", "720p"), new Option("1080", "1080p") }, "720", "720p");
            quality.OnChanged = Resolve;
            AddPlaybackParams();
        }
        public override string SourceMeta { get { return "YouTube: " + (title.Length > 0 ? title : link.Key); } }
        public override void Loaded() { Resolve(); }
        public override void Start() { if (videoUrl == null && link.Key.Trim().Length > 0) Resolve(); else base.Start(); }

        void Resolve()
        {
            string url = link.Key.Trim(), q = quality.Key;
            player.Close(); videoUrl = audioUrl = null;
            if (url.Length == 0) { Info = null; Error = null; return; }
            string exe = Installer.Tool("yt-dlp.exe");
            if (exe == null) { Error = "yt-dlp isn't there yet (it's downloaded by itself)"; return; }
            Error = null; Info = "Looking up the video…";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    // Windows' own readers: WebM VP9 or AV1 pictures (YouTube's H.264 MP4 is fragmented, which Windows'
                    // MP4 reader can't play) + AAC sound; H.264 or a single combined MP4 only as a last resort
                    string h = "[height<=" + q + "]";
                    string fmt = "bv*[ext=webm][vcodec^=vp9]" + h + "+ba[ext=m4a]/bv*[vcodec^=av01]" + h + "+ba[ext=m4a]/bv*[ext=mp4][vcodec^=avc1]" + h + "+ba[ext=m4a]/b[ext=mp4]" + h + "/b[ext=mp4]";
                    var psi = new ProcessStartInfo(exe, "--no-playlist --no-warnings -f \"" + fmt + "\" --print title --print urls \"" + url.Replace("\"", "") + "\"")
                    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                    using (var p = System.Diagnostics.Process.Start(psi))
                    {
                        string outp = p.StandardOutput.ReadToEnd(), err = p.StandardError.ReadToEnd();
                        p.WaitForExit(60000);
                        var lines = outp.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        var urls = lines.Where(l => l.StartsWith("http")).ToList();
                        if (urls.Count == 0) { Error = "YouTube: " + (err.Trim().Split('\n').LastOrDefault() ?? "no playable stream found").Trim(); return; }
                        title = lines.FirstOrDefault(l => !l.StartsWith("http")) ?? "";
                        label = title.Length > 40 ? title.Substring(0, 40) + "…" : title;
                        videoUrl = urls[0]; audioUrl = urls.Count > 1 ? urls[1] : urls[0];
                        Error = null;
                        if (Engine.Running) { playing.On = true; Play(); }
                    }
                }
                catch (Exception e) { Error = "YouTube: " + e.Message; }
            });
        }
    }

    // ================================================================== preview
    // ================================================================== resize
    // Scales video up or down to a set size with the sharp scaler (Lanczos-3), e.g. 1080p → 720p.
    class ResizeNode : Node
    {
        readonly Param size, how, sharpen;
        VideoFrame[] bufs = new VideoFrame[4]; int next;   // rotate so a frame being shown elsewhere isn't overwritten
        VideoFrame work;

        VideoFrame Buf(int w, int h)
        {
            var o = bufs[next];
            if (o == null || o.W != w || o.H != h) bufs[next] = o = new VideoFrame(w, h);
            next = (next + 1) % bufs.Length;
            return o;
        }

        public ResizeNode()
        {
            InKind = PortKind.Video; OutKind = PortKind.Video;
            size = Choice("Size", () => new List<Option> {
                new Option("3840x2160", "2160p (3840×2160)"), new Option("2560x1440", "1440p (2560×1440)"),
                new Option("1920x1080", "1080p (1920×1080)"), new Option("1280x720", "720p (1280×720)"),
                new Option("854x480", "480p (854×480)"), new Option("640x360", "360p (640×360)"),
                new Option("1080x1920", "Vertical 1080×1920"), new Option("720x1280", "Vertical 720×1280"),
                new Option("1080x1080", "Square 1080×1080") }, "1280x720", "720p (1280×720)");
            how = Choice("Shape", () => new List<Option> {
                new Option("fit", "Keep shape (black bars)"), new Option("fill", "Fill (crop the edges)"), new Option("stretch", "Stretch") },
                "fit", "Keep shape (black bars)");
            sharpen = F("Sharpen", 0, 100, 40, "%");
        }

        // off: the video passes through at its own size
        public override bool BypassWhenOff { get { return false; } }
        public override void Process(float[] input, float[] output) { Array.Clear(output, 0, output.Length); }

        public override void OnFrame(VideoFrame f, string meta)
        {
            if (!Enabled) { EmitFrame(f, meta); Info = "Off: passing " + f.W + "×" + f.H + " through"; return; }
            var p = size.Key.Split('x');
            int w, h;
            if (p.Length != 2 || !int.TryParse(p[0], out w) || !int.TryParse(p[1], out h)) { w = 1280; h = 720; }
            double sh = sharpen.Value / 100.0;
            if (f.W == w && f.H == h && sh <= 0) { EmitFrame(f, meta); Info = w + "×" + h + " (already that size)"; return; }
            VideoFrame o;
            if (sh > 0)
            {
                if (work == null || work.W != w || work.H != h) work = new VideoFrame(w, h);
                Frames.Place(f, work, how.Key);
                o = Buf(w, h);
                Frames.Sharpen(work, o, sh);
            }
            else { o = Buf(w, h); Frames.Place(f, o, how.Key); }
            Info = f.W + "×" + f.H + " → " + w + "×" + h + (sh > 0 ? " · sharpened" : "");
            EmitFrame(o, meta);
        }
    }

    // ================================================================== crop
    // Cuts edges off the picture (e.g. an app's buttons, or your own small self-view in a call), pixel for pixel.
    class CropNode : Node
    {
        readonly Param left, right, top, bottom;
        readonly VideoFrame[] bufs = new VideoFrame[4]; int next;

        public CropNode()
        {
            InKind = PortKind.Video; OutKind = PortKind.Video;
            left = F("Left", 0, 49, 0, "%", 1);
            right = F("Right", 0, 49, 0, "%", 1);
            top = F("Top", 0, 49, 0, "%", 1);
            bottom = F("Bottom", 0, 49, 0, "%", 1);
        }

        public override bool BypassWhenOff { get { return false; } }
        public override void Process(float[] input, float[] output) { Array.Clear(output, 0, output.Length); }

        public override void OnFrame(VideoFrame f, string meta)
        {
            if (!Enabled) { EmitFrame(f, meta); Info = "Off: not cropping"; return; }
            int x0 = (int)(f.W * left.Value / 100), x1 = f.W - (int)(f.W * right.Value / 100);
            int y0 = (int)(f.H * top.Value / 100), y1 = f.H - (int)(f.H * bottom.Value / 100);
            int w = Math.Max(2, (x1 - x0) & ~1), h = Math.Max(2, (y1 - y0) & ~1);   // even sizes (cameras need them)
            if (x0 == 0 && y0 == 0 && w == f.W && h == f.H) { EmitFrame(f, meta); Info = w + "×" + h; return; }
            var o = bufs[next];
            if (o == null || o.W != w || o.H != h) bufs[next] = o = new VideoFrame(w, h);
            next = (next + 1) % bufs.Length;
            for (int y = 0; y < h; y++) Buffer.BlockCopy(f.Px, ((y0 + y) * f.W + x0) * 4, o.Px, y * w * 4, w * 4);
            Info = f.W + "×" + f.H + " → " + w + "×" + h;
            EmitFrame(o, meta);
        }
    }

    class PreviewNode : Node
    {
        volatile VideoFrame last;
        PreviewWindow win;
        int count; readonly Stopwatch clock = Stopwatch.StartNew(); double fps;

        public PreviewNode()
        {
            InKind = PortKind.Video; HasOutput = false;
            Button("Show preview", Show);
        }

        public override bool BypassWhenOff { get { return false; } }
        public override void Process(float[] input, float[] output) { Array.Clear(output, 0, output.Length); }

        public override void OnFrame(VideoFrame f, string meta)
        {
            if (!Enabled) return;
            last = f; count++;
            if (clock.ElapsedMilliseconds >= 1000) { fps = count * 1000.0 / clock.ElapsedMilliseconds; count = 0; clock.Restart(); }
            Info = f.W + "×" + f.H + " · " + fps.ToString("0") + " fps";
            var w = win; if (w != null) w.Show(f);
        }

        void Show()
        {
            if (win == null || win.IsDisposed) win = new PreviewWindow(Title);
            win.Show(); win.Activate();
            if (last != null) win.Show(last);
        }
    }

    class PreviewWindow : Form
    {
        // Shows the video pixel for pixel when it fits (the window opens at the video's own size); when the window
        // is a different size, the picture is scaled with the sharp scaler, never Windows' blurry stretching.
        Bitmap bmp; volatile bool pending; bool sized;
        VideoFrame lastFrame, scaled;
        public PreviewWindow(string title)
        {
            Text = title; Size = new Size(800, 480); StartPosition = FormStartPosition.CenterScreen; BackColor = Color.Black;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Theme.Apply(this); BackColor = Color.Black;
            Resize += delegate { if (lastFrame != null) { Load(lastFrame); Invalidate(); } };
        }

        public void Show(VideoFrame f)
        {
            if (IsDisposed || pending) return;   // drop frames while the last one is still being drawn
            pending = true;
            try { BeginInvoke((Action)(() => { Load(f); pending = false; Invalidate(); })); } catch { pending = false; }
        }

        void Load(VideoFrame f)
        {
            lastFrame = f;
            if (!sized)   // first picture: open at its real size (as far as the screen allows)
            {
                sized = true;
                var wa = Screen.FromControl(this).WorkingArea;
                double s = Math.Min(1, Math.Min(wa.Width * 0.9 / f.W, wa.Height * 0.9 / f.H));
                ClientSize = new Size((int)(f.W * s), (int)(f.H * s));
                return;   // resizing the window loads it again
            }
            var c = ClientSize;
            if (c.Width < 2 || c.Height < 2) return;
            double k = Math.Min(c.Width / (double)f.W, c.Height / (double)f.H);
            int w = Math.Max(1, (int)Math.Round(f.W * k)), h = Math.Max(1, (int)Math.Round(f.H * k));
            var show = f;
            if (w != f.W || h != f.H)
            {
                if (scaled == null || scaled.W != w || scaled.H != h) scaled = new VideoFrame(w, h);
                Frames.Scale(f, 0, 0, f.W, f.H, scaled, 0, 0, w, h);
                show = scaled;
            }
            if (bmp == null || bmp.Width != show.W || bmp.Height != show.H) { if (bmp != null) bmp.Dispose(); bmp = new Bitmap(show.W, show.H, PixelFormat.Format32bppArgb); }
            var d = bmp.LockBits(new Rectangle(0, 0, show.W, show.H), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            for (int y = 0; y < show.H; y++) Marshal.Copy(show.Px, y * show.W * 4, d.Scan0 + y * d.Stride, show.W * 4);
            bmp.UnlockBits(d);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Color.Black);
            if (bmp == null) return;
            var c = ClientSize;
            e.Graphics.InterpolationMode = InterpolationMode.NearestNeighbor;   // already the right size: copy the pixels as they are
            e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
            e.Graphics.DrawImage(bmp, new Rectangle((c.Width - bmp.Width) / 2, (c.Height - bmp.Height) / 2, bmp.Width, bmp.Height));
        }

        protected override void Dispose(bool disposing) { if (disposing && bmp != null) bmp.Dispose(); base.Dispose(disposing); }
    }

    // ================================================================== window output (share it as a window)
    // The picture in a window of its own, under a name you choose, so a call or streaming app can share that
    // window like any other app (pick it under "share a window"). It opens by itself while the layout runs.
    class WindowOutNode : Node
    {
        readonly Param name;
        volatile PreviewWindow win;

        public WindowOutNode()
        {
            InKind = PortKind.Video; HasOutput = false;
            name = Text("Window name", "Audio Nodes video");
            name.OnChanged = () => { var w = win; if (w != null && !w.IsDisposed) w.Text = WinTitle; };
            Button("Open the window", Open);
        }

        string WinTitle { get { string t = name.Key.Trim(); return t.Length > 0 ? t : "Audio Nodes video"; } }
        public override bool BypassWhenOff { get { return false; } }
        public override void Process(float[] input, float[] output) { Array.Clear(output, 0, output.Length); }

        public override void Start()
        {
            var main = Application.OpenForms.Count > 0 ? Application.OpenForms[0] : null;
            if (main != null) try { main.BeginInvoke((Action)Open); } catch { }
        }

        public override void OnFrame(VideoFrame f, string meta)
        {
            if (!Enabled) return;
            var w = win;
            if (w != null && !w.IsDisposed) { w.Show(f); Info = "Showing " + f.W + "×" + f.H + " in \"" + WinTitle + "\""; }
            else Info = "The window is closed (\"Open the window\" brings it back)";
        }

        void Open()
        {
            var w = win;
            if (w == null || w.IsDisposed) win = w = new PreviewWindow(WinTitle);
            w.Show();
        }
    }

    // ================================================================== virtual camera (OBS)
    // Writes frames into the shared memory OBS Studio's "OBS Virtual Camera" reads ("OBSVirtualCamVideo"):
    // a header, then 3 rotating NV12 frames. OBS must be installed (its camera is registered then); OBS itself
    // doesn't need to run, but OBS's own virtual camera mustn't be on at the same time.
    class VirtualCamNode : Node
    {
        public override string[] Needs { get { return new[] { "obs" }; } }
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr CreateFileMapping(IntPtr file, IntPtr attrs, int protect, int high, int low, string name);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr OpenFileMapping(int access, bool inherit, string name);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr MapViewOfFile(IntPtr map, int access, int high, int low, IntPtr bytes);
        [DllImport("kernel32.dll")] static extern bool UnmapViewOfFile(IntPtr view);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        const string Name = "OBSVirtualCamVideo";
        const int HeaderSize = 96, FrameHeader = 32;

        readonly Param res, fps, mirror, upside;
        volatile VideoFrame latest;
        IntPtr map, view; int cx, cy; int[] offsets = new int[3];
        Thread thread; volatile bool stop;

        public VirtualCamNode()
        {
            InKind = PortKind.Video; HasOutput = false;
            res = Choice("Resolution", () => new List<Option> { new Option("1280x720", "1280×720"), new Option("1920x1080", "1920×1080"), new Option("640x360", "640×360") }, "1280x720", "1280×720");
            res.OnChanged = () => { if (Engine.Running) { Stop(); Start(); } };
            fps = F("Frames per second", 5, 60, 30, "fps");
            mirror = Toggle("Mirror (flip left/right)", false);
            upside = Toggle("Upside down (flip top/bottom)", false);
        }

        public override bool BypassWhenOff { get { return false; } }
        public static bool ObsInstalled { get { return Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(@"CLSID\{A3FCE0F5-3493-419F-958A-ABA1250EC20B}") != null; } }

        public override void OnFrame(VideoFrame f, string meta) { latest = f; }
        public override void Process(float[] input, float[] output) { Array.Clear(output, 0, output.Length); }

        public override void Start()
        {
            Stop();
            if (!ObsInstalled) { Error = "Install OBS Studio (obsproject.com) to get its virtual camera"; return; }
            var parts = res.Key.Split('x'); cx = int.Parse(parts[0]); cy = int.Parse(parts[1]);
            var existing = OpenFileMapping(4 /* FILE_MAP_READ */, false, Name);
            if (existing != IntPtr.Zero) { CloseHandle(existing); Error = "OBS's own virtual camera is on; stop it in OBS first"; return; }
            int frame = cx * cy * 3 / 2, size = HeaderSize;
            for (int i = 0; i < 3; i++) { offsets[i] = size; size += frame + FrameHeader; size = (size + 31) & ~31; }
            map = CreateFileMapping(new IntPtr(-1), IntPtr.Zero, 0x04 /* PAGE_READWRITE */, 0, size, Name);
            if (map == IntPtr.Zero) { Error = "Can't create the camera feed"; return; }
            view = MapViewOfFile(map, 0xF001F /* FILE_MAP_ALL_ACCESS */, 0, 0, IntPtr.Zero);
            // header: write_idx, read_idx, state, offsets[3], type, cx, cy, (pad), interval (u64), reserved[8]
            Marshal.WriteInt32(view, 0, 0); Marshal.WriteInt32(view, 4, 0); Marshal.WriteInt32(view, 8, 1 /* STARTING */);
            for (int i = 0; i < 3; i++) Marshal.WriteInt32(view, 12 + i * 4, offsets[i]);
            Marshal.WriteInt32(view, 24, 0); Marshal.WriteInt32(view, 28, cx); Marshal.WriteInt32(view, 32, cy);
            Marshal.WriteInt64(view, 40, (long)(1e7 / Math.Max(1, fps.Value)));
            Error = null; stop = false;
            thread = new Thread(Run) { IsBackground = true, Name = "virtual-camera" };
            thread.Start();
        }

        public override void Stop()
        {
            stop = true; var t = thread; thread = null; if (t != null) t.Join(1000);
            if (view != IntPtr.Zero) { Marshal.WriteInt32(view, 8, 3 /* STOPPING */); UnmapViewOfFile(view); view = IntPtr.Zero; }
            if (map != IntPtr.Zero) { CloseHandle(map); map = IntPtr.Zero; }
        }

        void Run()
        {
            var canvas = new VideoFrame(cx, cy); var nv12 = new byte[cx * cy * 3 / 2];
            var sw = Stopwatch.StartNew(); long n = 0; VideoFrame shown = null; bool shownM = false, shownU = false;
            for (int i = cx * cy; i < nv12.Length; i++) nv12[i] = 128;   // black until the first picture
            while (!stop)
            {
                long due = (long)(n * 1000.0 / Math.Max(1, fps.Value)); long wait = due - sw.ElapsedMilliseconds;
                if (wait > 0) { Thread.Sleep((int)Math.Min(wait, 30)); continue; }
                n++;
                var f = Enabled ? latest : null;
                bool fm = mirror.On, fu = upside.On;
                if (f != shown || fm != shownM || fu != shownU)
                {
                    shown = f; shownM = fm; shownU = fu;
                    if (f == null) { Array.Clear(nv12, 0, cx * cy); for (int i = cx * cy; i < nv12.Length; i++) nv12[i] = 128; }
                    else
                    {
                        Frames.Fit(f, canvas);
                        if (fm) Frames.FlipH(canvas);
                        if (fu) Frames.FlipV(canvas);
                        Frames.ToNv12(canvas, nv12);
                    }
                }
                int inc = Marshal.ReadInt32(view, 0) + 1;
                Marshal.WriteInt32(view, 0, inc);
                int off = offsets[inc % 3];
                Marshal.WriteInt64(view, off, (long)(sw.Elapsed.TotalSeconds * 1e7));   // 100 ns units
                Marshal.Copy(nv12, 0, view + off + FrameHeader, nv12.Length);
                Marshal.WriteInt32(view, 4, inc);
                Marshal.WriteInt32(view, 8, 2 /* READY */);
                Info = (f == null ? "Sending black (no picture coming in)" : "Sending " + cx + "×" + cy) + " to \"OBS Virtual Camera\"";
            }
        }
    }
}
