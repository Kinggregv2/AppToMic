// Video: frames travel along pink wires, pushed by the node that makes them (on its own thread).
//   Video file       anything ffmpeg can decode, video out + its audio out (blue)
//   YouTube          streamed through yt-dlp (only looks up the stream addresses; no ads are fetched)
//   Resize / Crop    change the picture
//   Preview          a window showing what arrives (Ui/PreviewWindow.cs)
//   Virtual camera   feeds a v4l2loopback device, so other apps can pick it as a webcam
// Screen and camera input are in Screen.cs and Camera.cs.
// Linux: decoding is done by ffmpeg child processes that write plain pictures to a pipe (FrameStream).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Proc = System.Diagnostics.Process;   // inside a node, "Process" is the node's own audio method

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

        // BGRA → NV12 (BT.601, limited range), what the virtual camera is fed. w and h must be even.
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
    }

    // ================================================================== pictures from a child process
    // ffmpeg (or gst-launch) writes a "YUV4MPEG2" stream to its stdout: one line of text with the size and frame
    // rate, then every picture as plain brightness + colour planes. That format needs no library to read and
    // carries its own size, so nothing has to be asked about the video beforehand.
    class FrameStream : IDisposable
    {
        public const int End = 0, New = 1, Same = 2;

        public int W, H;
        public double Fps;
        public int Matrix;            // 0 = guess from the size (HD: BT.709, smaller: BT.601), else 601 or 709
        public bool SkipSame;         // report a picture identical to the last one as Same, without converting it

        Process p; Stream s;
        int sx, sy, cw, ch;           // colour planes: shifts and size
        bool full;
        byte[] raw, prev; bool havePrev;
        volatile string err = "";
        volatile bool missing;

        public string LastError { get { return err; } }
        public bool ToolMissing { get { return missing; } }

        public static FrameStream Start(string exe, IEnumerable<string> args)
        {
            var fs = new FrameStream();
            var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            try { fs.p = Process.Start(psi); }
            catch (Exception) { fs.missing = true; fs.err = exe + " isn't installed"; return fs; }
            bool debug = Environment.GetEnvironmentVariable("APPTOMIC_DEBUG") != null;   // show everything the tool says
            if (debug) Console.Error.WriteLine("> " + exe + " " + string.Join(" ", args));
            fs.p.ErrorDataReceived += (o, e) =>
            {
                if (string.IsNullOrWhiteSpace(e.Data)) return;
                if (debug) Console.Error.WriteLine(exe + ": " + e.Data);
                fs.err = Clean(e.Data);
            };
            fs.p.BeginErrorReadLine();
            fs.s = fs.p.StandardOutput.BaseStream;
            return fs;
        }

        // ffmpeg prefixes messages with "[component @ 0x55d…] "
        static string Clean(string line)
        {
            line = line.Trim();
            if (line.StartsWith("[")) { int i = line.IndexOf("] "); if (i > 0) line = line.Substring(i + 2); }
            return line.Length > 160 ? line.Substring(0, 160) + "…" : line;
        }

        bool ReadExact(byte[] b, int n)
        {
            int at = 0;
            while (at < n)
            {
                int got;
                try { got = s.Read(b, at, n - at); } catch { return false; }
                if (got <= 0) return false;
                at += got;
            }
            return true;
        }

        string ReadLine(int max)
        {
            var sb = new StringBuilder();
            var one = new byte[1];
            while (sb.Length < max)
            {
                if (!ReadExact(one, 1)) return null;
                if (one[0] == (byte)'\n') return sb.ToString();
                sb.Append((char)one[0]);
            }
            return null;
        }

        // Waits for the stream to begin. False: it ended first (see LastError).
        public bool ReadHeader()
        {
            if (s == null) return false;
            string line = ReadLine(4096);
            if (line == null) return false;
            int at = line.IndexOf("YUV4MPEG2");
            if (at < 0) { if (err.Length == 0) err = "unexpected data from the decoder"; return false; }
            string chroma = "420";
            foreach (var tok in line.Substring(at).Split(' '))
            {
                if (tok.Length < 2) continue;
                string v = tok.Substring(1);
                switch (tok[0])
                {
                    case 'W': int.TryParse(v, out W); break;
                    case 'H': int.TryParse(v, out H); break;
                    case 'F':
                        var fr = v.Split(':'); double num, den;
                        if (fr.Length == 2 && double.TryParse(fr[0], out num) && double.TryParse(fr[1], out den) && den > 0) Fps = num / den;
                        break;
                    case 'C': chroma = v; break;
                    case 'X': if (v == "COLORRANGE=FULL") full = true; break;
                }
            }
            if (W < 1 || H < 1) { err = "the decoder gave no picture size"; return false; }
            if (chroma.StartsWith("444")) { sx = 0; sy = 0; }
            else if (chroma.StartsWith("422")) { sx = 1; sy = 0; }
            else if (chroma.StartsWith("420")) { sx = 1; sy = 1; }
            else { err = "unsupported picture format (" + chroma + ")"; return false; }
            if (chroma.Contains("p1")) { err = "unsupported picture format (" + chroma + ")"; return false; }   // 10-bit and deeper
            cw = (W + sx) >> sx; ch = (H + sy) >> sy;
            raw = new byte[W * H + 2 * cw * ch];
            prev = new byte[raw.Length];
            return true;
        }

        // Reads the next picture into `into` (W×H); pass null to skip it. Returns End, New or Same.
        public int Next(VideoFrame into)
        {
            string line = ReadLine(256);
            if (line == null || !line.StartsWith("FRAME")) return End;
            if (!ReadExact(raw, raw.Length)) return End;
            if (SkipSame)
            {
                bool same = havePrev && raw.AsSpan().SequenceEqual(prev);
                var t = prev; prev = raw; raw = t; havePrev = true;
                if (same) return Same;
                if (into != null) Convert(prev, into);
                return New;
            }
            if (into != null) Convert(raw, into);
            return New;
        }

        void Convert(byte[] src, VideoFrame f)
        {
            int w = W, h = H, uBase = w * h, vBase = uBase + cw * ch, cwl = cw, sxl = sx, syl = sy;
            bool hd = Matrix == 709 || (Matrix == 0 && h >= 720);
            // 8.8 fixed point: brightness scale and offset, then how much V goes to red, U and V to green, U to blue
            int ky, yOff, rv, gu, gv, bu;
            if (full) { ky = 256; yOff = 0; if (hd) { rv = 403; gu = 48; gv = 120; bu = 475; } else { rv = 359; gu = 88; gv = 183; bu = 454; } }
            else { ky = 298; yOff = 16; if (hd) { rv = 459; gu = 55; gv = 136; bu = 541; } else { rv = 409; gu = 100; gv = 208; bu = 516; } }
            var px = f.Px;
            System.Threading.Tasks.Parallel.For(0, h, y =>
            {
                int yRow = y * w, cRow = (y >> syl) * cwl, o = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    int Y = (src[yRow + x] - yOff) * ky;
                    int ci = cRow + (x >> sxl);
                    int U = src[uBase + ci] - 128, V = src[vBase + ci] - 128;
                    int R = (Y + rv * V + 128) >> 8, G = (Y - gu * U - gv * V + 128) >> 8, B = (Y + bu * U + 128) >> 8;
                    px[o] = (byte)(B < 0 ? 0 : B > 255 ? 255 : B);
                    px[o + 1] = (byte)(G < 0 ? 0 : G > 255 ? 255 : G);
                    px[o + 2] = (byte)(R < 0 ? 0 : R > 255 ? 255 : R);
                    px[o + 3] = 255; o += 4;
                }
            });
        }

        public void Dispose()
        {
            var q = p; p = null;
            if (q == null) return;
            try { if (!q.HasExited) q.Kill(true); } catch { }
            try { q.Dispose(); } catch { }
        }
    }

    static class Ffmpeg
    {
        // input options + "-i address"; web addresses reconnect when the connection drops (e.g. after a long pause)
        public static void AddInput(List<string> a, string url)
        {
            if (url.StartsWith("http://") || url.StartsWith("https://"))
                a.AddRange(new[] { "-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_delay_max", "5" });
            a.Add("-i"); a.Add(url);
        }

        // ffmpeg turns one-channel sound into stereo 3 dB quieter; a mono file should simply play on both sides
        // at its own level. Only local files are checked (asking about a web address would delay the start).
        public static void AddStereo(List<string> a, string url)
        {
            if (!url.StartsWith("http://") && !url.StartsWith("https://"))
            {
                string ch = (Sh.Run("ffprobe", "-v", "error", "-select_streams", "a:0", "-show_entries", "stream=channels", "-of", "csv=p=0", url) ?? "").Trim();
                if (ch == "1") { a.Add("-af"); a.Add("pan=stereo|c0=c0|c1=c0"); }
            }
            a.Add("-ac"); a.Add("2");
        }
    }

    // ================================================================== media player (video file / YouTube)
    // Two ffmpeg processes: one for pictures (sent out at their times) and one for sound (48 kHz, into a short
    // buffer the audio engine drains). Works with files and http(s) addresses.
    class MediaPlayer
    {
        const double VideoDelay = 0.12;   // pictures wait a moment so they line up with the sound that's still in the buffer

        public readonly Ring Sound = new Ring(Audio.RATE);
        public event Action<VideoFrame> Picture;
        public event Action Ended;
        public volatile string Error;
        public volatile bool Paused;
        public double Position { get { return pos; } }
        volatile bool stop;
        volatile float pos;
        Thread vt, at;
        string vUrl, aUrl;
        long epoch; volatile bool epochSet, audioDone;   // the moment playback began (set when the first sound or picture arrives)
        volatile FrameStream vproc; volatile Process aproc;
        readonly VideoFrame[] pool = new VideoFrame[6]; int next;
        readonly object openLock = new object();

        public void Open(string videoUrl, string audioUrl)
        {
            lock (openLock)
            {
                Close();
                vUrl = videoUrl; aUrl = audioUrl; stop = false; Error = null; pos = 0; epochSet = false; audioDone = aUrl == null;
                Sound.Skip(Sound.Count);
                if (vUrl != null) { vt = new Thread(VideoLoop) { IsBackground = true, Name = "video" }; vt.Start(); }
                if (aUrl != null) { at = new Thread(AudioLoop) { IsBackground = true, Name = "video-audio" }; at.Start(); }
            }
        }

        public void Close()
        {
            stop = true;
            var v = vproc; if (v != null) v.Dispose();
            var a = aproc; if (a != null) try { if (!a.HasExited) a.Kill(true); } catch { }
            var me = Thread.CurrentThread;
            if (vt != null && vt != me) vt.Join(1500);
            if (at != null && at != me) at.Join(1500);
            vt = at = null;
        }

        double Now() { return (Stopwatch.GetTimestamp() - epoch) / (double)Stopwatch.Frequency; }
        void Begin() { if (!epochSet) { epoch = Stopwatch.GetTimestamp(); epochSet = true; } }

        VideoFrame Buf(int w, int h)   // rotating frames, so one still being shown elsewhere isn't overwritten
        {
            var f = pool[next];
            if (f == null || f.W != w || f.H != h) pool[next] = f = new VideoFrame(w, h);
            next = (next + 1) % pool.Length;
            return f;
        }

        void VideoLoop()
        {
            FrameStream fs = null;
            try
            {
                var a = new List<string> { "-v", "error", "-nostdin" };
                Ffmpeg.AddInput(a, vUrl);
                // at most 60 pictures a second, at an even pace; plain 8-bit pictures
                a.AddRange(new[] { "-an", "-sn", "-map", "0:v:0", "-vf", "fps=fps='min(source_fps,60)'", "-pix_fmt", "yuv420p", "-f", "yuv4mpegpipe", "-" });
                fs = FrameStream.Start("ffmpeg", a); vproc = fs;
                if (!fs.ReadHeader())
                {
                    if (!stop) Error = fs.ToolMissing ? "ffmpeg isn't installed" : "Video: " + (fs.LastError.Length > 0 ? fs.LastError : "can't play this");
                    return;
                }
                double fps = fs.Fps > 0 ? fs.Fps : 30;
                long n = 0; double pauseShift = 0;
                while (!stop)
                {
                    double sec = n / fps, due = sec + VideoDelay;
                    bool late = epochSet && Now() - (due + pauseShift) > 0.25;   // far behind: drop the picture, keep the clock
                    var f = late ? null : Buf(fs.W, fs.H);
                    if (fs.Next(f) == FrameStream.End) break;
                    if (!epochSet)
                    {
                        // the first picture: start the clock with the sound (give it a moment to arrive), or alone
                        for (int i = 0; i < 300 && !stop && !epochSet && !audioDone; i++) Thread.Sleep(10);
                        Begin();
                    }
                    // wait for this picture's time (holding while paused)
                    while (!stop)
                    {
                        if (Paused) { double p0 = Now(); Thread.Sleep(20); pauseShift += Now() - p0; continue; }
                        double left = due + pauseShift - Now();
                        if (left <= 0.002) break;
                        Thread.Sleep((int)Math.Max(1, Math.Min(20, left * 1000 - 1)));
                    }
                    if (stop) break;
                    if (f != null) { var cb = Picture; if (cb != null) cb(f); }
                    pos = (float)sec; n++;
                }
                if (!stop)
                {
                    if (n == 0 && fs.LastError.Length > 0) { Error = "Video: " + fs.LastError; return; }
                    var e = Ended; if (e != null) e();   // the owner decides whether to loop (it calls Open again)
                }
            }
            catch (Exception e) { if (!stop) Error = "Video: " + e.Message.Trim(); }
            finally { if (fs != null) fs.Dispose(); }
        }

        void AudioLoop()
        {
            Process p = null;
            try
            {
                var psi = new ProcessStartInfo("ffmpeg") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
                var a = new List<string> { "-v", "error", "-nostdin" };
                Ffmpeg.AddInput(a, aUrl);
                a.AddRange(new[] { "-vn", "-sn", "-map", "0:a:0" });
                Ffmpeg.AddStereo(a, aUrl);
                a.AddRange(new[] { "-f", "f32le", "-ar", Audio.RATE.ToString(), "-" });
                foreach (var x in a) psi.ArgumentList.Add(x);
                p = Process.Start(psi); aproc = p;
                string err = "";
                p.ErrorDataReceived += (s, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) err = e.Data.Trim(); };
                p.BeginErrorReadLine();
                var stream = p.StandardOutput.BaseStream;
                var b = new byte[1920 * 8]; var fbuf = new float[1920 * 2];
                int have = 0; long total = 0;
                while (!stop)
                {
                    int got = stream.Read(b, have, b.Length - have);
                    if (got <= 0) break;
                    have += got;
                    int frames = have / 8;
                    if (frames == 0) continue;
                    Buffer.BlockCopy(b, 0, fbuf, 0, frames * 8);
                    int rest = have - frames * 8;
                    if (rest > 0) Buffer.BlockCopy(b, frames * 8, b, 0, rest);
                    have = rest;
                    // keep only ~0.1 s queued so sound and pictures stay together
                    while (!stop && (Sound.Count > Audio.RATE / 10 || Paused)) Thread.Sleep(5);
                    if (stop) break;
                    Begin();
                    Sound.Write(fbuf, frames); total += frames;
                    if (vUrl == null) pos = (float)(total / (double)Audio.RATE);
                }
                if (!stop && vUrl == null)
                {
                    if (total == 0) Error = "Audio: " + (err.Length > 0 ? err : "no sound in this file");
                    else { var e = Ended; if (e != null) e(); }
                }
            }
            catch (Exception e) { if (!stop && vUrl == null) Error = "Audio: " + e.Message.Trim(); }   // a silent video is fine
            finally { audioDone = true; if (p != null) { try { if (!p.HasExited) p.Kill(true); } catch { } try { p.Dispose(); } catch { } } }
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
        public override string[] Needs { get { return new[] { "ffmpeg" }; } }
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
            Ui.PickFile("Choose a video", "Videos", new[] { "*.mp4", "*.m4v", "*.mov", "*.mkv", "*.webm", "*.wmv", "*.avi" }, path => { file.Key = path; Load(); });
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
    // yt-dlp only looks up the direct stream addresses; the streams are then played like a file.
    // The adverts YouTube shows in its own player are separate streams and aren't fetched.
    class YouTubeNode : MediaNode
    {
        public override string[] Needs { get { return new[] { "ffmpeg", "yt-dlp" }; } }
        readonly Param link, quality;
        string title = "";
        int lookup;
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
            int mine = Interlocked.Increment(ref lookup);
            player.Close(); videoUrl = audioUrl = null;
            if (url.Length == 0) { Info = null; Error = null; return; }
            Error = null; Info = "Looking up the video…";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    // pictures and sound as separate streams; H.264 or VP9 first (AV1 is heavy to decode without a
                    // graphics card's help), anything else as a fallback
                    string h = "[height<=" + q + "]";
                    string fmt = "bv*" + h + "[vcodec!^=av01]+ba/bv*" + h + "+ba/b" + h + "/b";
                    var psi = new ProcessStartInfo("yt-dlp") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                    foreach (var a in new[] { "--no-playlist", "--no-warnings", "-f", fmt, "--print", "title", "--print", "urls", url })
                        psi.ArgumentList.Add(a);
                    Proc p;
                    try { p = Proc.Start(psi); }
                    catch (System.ComponentModel.Win32Exception) { Error = "yt-dlp isn't installed"; return; }
                    using (p)
                    {
                        string err = "";
                        p.ErrorDataReceived += (s, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) err = e.Data.Trim(); };
                        p.BeginErrorReadLine();
                        string outp = p.StandardOutput.ReadToEnd();
                        if (!p.WaitForExit(60000)) { try { p.Kill(true); } catch { } }
                        if (mine != lookup) return;   // the link or quality changed meanwhile
                        var lines = outp.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        var urls = lines.Where(l => l.StartsWith("http")).ToList();
                        if (urls.Count == 0) { Error = "YouTube: " + (err.Length > 0 ? err : "no playable stream found"); return; }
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

    // ================================================================== preview
    class PreviewNode : Node
    {
        volatile VideoFrame last;
        volatile PreviewWindow win;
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
            var w = win; if (w != null) w.ShowFrame(f);
        }

        void Show()   // on the UI thread (a button on the node)
        {
            var w = win;
            if (w == null || w.IsClosed) win = w = new PreviewWindow(Title);
            w.Show(); w.Activate();
            if (last != null) w.ShowFrame(last);
        }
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
            name.OnChanged = () => { var w = win; if (w != null && !w.IsClosed) w.Title = WinTitle; };
            Button("Open the window", Open);
        }

        string WinTitle { get { string t = name.Key.Trim(); return t.Length > 0 ? t : "Audio Nodes video"; } }
        public override bool BypassWhenOff { get { return false; } }
        public override void Process(float[] input, float[] output) { Array.Clear(output, 0, output.Length); }
        public override void Start() { Ui.Post(Open); }

        public override void OnFrame(VideoFrame f, string meta)
        {
            if (!Enabled) return;
            var w = win;
            if (w != null && !w.IsClosed) { w.ShowFrame(f); Info = "Showing " + f.W + "×" + f.H + " in \"" + WinTitle + "\""; }
            else Info = "The window is closed (\"Open the window\" brings it back)";
        }

        void Open()
        {
            var w = win;
            if (w == null || w.IsClosed) win = w = new PreviewWindow(WinTitle);
            w.Show();
        }
    }

    // ================================================================== virtual camera (v4l2loopback)
    // Linux has no built-in virtual webcam; the v4l2loopback kernel module adds one (/dev/videoN). ffmpeg writes
    // our pictures into it, and other apps (browsers, Discord, OBS, …) then list it as a camera.
    //   package: v4l2loopback-dkms (Arch, Debian), akmod-v4l2loopback (Fedora, from RPM Fusion)
    //   Audio Nodes installs and loads it itself (Platform/Installer.cs), under the name set on the node
    class VirtualCamNode : Node
    {
        public override string[] Needs { get { return new[] { "ffmpeg", "v4l2loopback" }; } }
        public const string SetupHint = "No virtual camera yet (it's installed automatically; if that failed, see the message above)";
        public static volatile string WantedName = "Audio Nodes Camera";

        readonly Param res, fps, mirror, upside, camName;
        volatile VideoFrame latest;
        int cx, cy; double rate;
        Thread thread; volatile bool stop;
        volatile Proc proc;

        public VirtualCamNode()
        {
            InKind = PortKind.Video; HasOutput = false;
            res = Choice("Resolution", () => new List<Option> { new Option("1280x720", "1280×720"), new Option("1920x1080", "1920×1080"), new Option("640x360", "640×360") }, "1280x720", "1280×720");
            res.OnChanged = () => { if (Engine.Running) { Stop(); Start(); } };
            fps = F("Frames per second", 5, 60, 30, "fps");
            mirror = Toggle("Mirror (flip left/right)", false);
            upside = Toggle("Upside down (flip top/bottom)", false);
            camName = Text("Camera name", "Audio Nodes Camera");
            camName.OnChanged = Rename;
        }

        public override bool BypassWhenOff { get { return false; } }

        public override void Loaded() { if (camName.Key.Trim().Length > 0) WantedName = camName.Key.Trim(); }

        // the name other apps list the camera under: the module is loaded again with it (asks for the password)
        void Rename()
        {
            string name = camName.Key.Trim();
            if (name.Length == 0) name = "Audio Nodes Camera";
            WantedName = name;
            if (OperatingSystem.IsMacOS()) return;
            var dev = Devices().FirstOrDefault();
            if (dev.Key != null && dev.Value == name) return;
            bool was = Engine.Running;
            Stop();
            Installer.RenameCamera(name, () => { if (was && Engine.Running) Start(); });
        }

        // loopback devices: /sys/devices/virtual/video4linux/videoN (name = the card label). Ours first.
        public static List<KeyValuePair<string, string>> Devices()
        {
            var list = new List<KeyValuePair<string, string>>();
            try
            {
                foreach (var d in Directory.GetDirectories("/sys/devices/virtual/video4linux", "video*"))
                {
                    string name = "";
                    try { name = File.ReadAllText(Path.Combine(d, "name")).Trim(); } catch { }
                    list.Add(new KeyValuePair<string, string>("/dev/" + Path.GetFileName(d), name));
                }
            }
            catch { }
            string want = WantedName;
            return list.OrderBy(x => x.Value == want ? 0 : x.Value.IndexOf("AppToMic", StringComparison.OrdinalIgnoreCase) >= 0 || x.Value.IndexOf("Audio Nodes", StringComparison.OrdinalIgnoreCase) >= 0 ? 1 : 2).ThenBy(x => x.Key).ToList();
        }

        public override void OnFrame(VideoFrame f, string meta) { latest = f; }
        public override void Process(float[] input, float[] output) { Array.Clear(output, 0, output.Length); }

        public override void Start()
        {
            Stop();
            if (OperatingSystem.IsMacOS())
            {   // a Mac camera other apps can pick needs a system extension of its own (like OBS's); none comes with Audio Nodes
                Error = "No virtual camera on macOS: show the picture with a Preview window and share that window, or capture it in OBS";
                return;
            }
            var dev = Devices().FirstOrDefault();
            if (dev.Key == null) { Error = SetupHint; return; }
            var parts = res.Key.Split('x'); cx = int.Parse(parts[0]); cy = int.Parse(parts[1]);
            rate = Math.Max(1, Math.Round(fps.Value));
            Error = null; stop = false;
            thread = new Thread(() => Run(dev.Key, dev.Value)) { IsBackground = true, Name = "virtual-camera" };
            thread.Start();
        }

        public override void Stop()
        {
            stop = true;
            var p = proc; if (p != null) try { if (!p.HasExited) p.Kill(true); } catch { }
            var t = thread; thread = null; if (t != null) t.Join(1000);
        }

        void Run(string device, string name)
        {
            Proc p = null;
            string err = "";
            try
            {
                var psi = new ProcessStartInfo("ffmpeg") { RedirectStandardInput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
                foreach (var a in new[] { "-v", "error", "-f", "rawvideo", "-pix_fmt", "nv12", "-video_size", cx + "x" + cy,
                                          "-framerate", rate.ToString("0"), "-i", "-", "-f", "v4l2", "-pix_fmt", "yuv420p", device })
                    psi.ArgumentList.Add(a);
                try { p = Proc.Start(psi); }
                catch (System.ComponentModel.Win32Exception) { Error = "ffmpeg isn't installed"; return; }
                proc = p;
                p.ErrorDataReceived += (s, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) err = e.Data.Trim(); };
                p.BeginErrorReadLine();
                var pipe = p.StandardInput.BaseStream;

                var canvas = new VideoFrame(cx, cy); var nv12 = new byte[cx * cy * 3 / 2];
                var sw = Stopwatch.StartNew(); long n = 0; VideoFrame shown = null; bool shownM = false, shownU = false;
                for (int i = cx * cy; i < nv12.Length; i++) nv12[i] = 128;   // black until the first picture
                string label = name.Length > 0 ? "\"" + name + "\"" : device;
                while (!stop)
                {
                    long due = (long)(n * 1000.0 / rate); long wait = due - sw.ElapsedMilliseconds;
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
                    pipe.Write(nv12, 0, nv12.Length); pipe.Flush();
                    Info = (f == null ? "Sending black (no picture coming in)" : "Sending " + cx + "×" + cy) + " to " + label;
                }
            }
            catch (Exception e)
            {
                if (!stop)
                {
                    Thread.Sleep(200);   // let ffmpeg's own message arrive
                    string why = err.Length > 0 ? err : e.Message.Trim();
                    if (why.IndexOf("ermission", StringComparison.Ordinal) >= 0) why = "no permission for " + device + " (add yourself to the \"video\" group)";
                    Error = "Virtual camera: " + why;
                }
            }
            finally { if (p != null) { try { if (!p.HasExited) p.Kill(true); } catch { } try { p.Dispose(); } catch { } } proc = null; }
        }
    }
}
