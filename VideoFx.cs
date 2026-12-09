// Video effect nodes that only work on pictures (the same file on Windows: VideoFx.cs in the repo root; keep it C# 5).
//   Picture-in-picture, Multi-view, Green screen, Image overlay, Blur region, Flip & rotate, Video delay,
//   Motion detect, Brightness → number, Clock / timer, Live subtitles, Image / MJPEG stream, Colour grading, Colour mixer
// Frames are BGRA. A frame whose alpha is below 255 is premultiplied (see Img.cs); most frames are opaque.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace AppToMic
{
    // ================================================================== helpers
    static class Fx
    {
        public static long Ms() { return Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency; }

        public static VideoFrame Copy(VideoFrame f, VideoFrame into)
        {
            if (into == null || into.W != f.W || into.H != f.H) into = new VideoFrame(f.W, f.H);
            Buffer.BlockCopy(f.Px, 0, into.Px, 0, f.Px.Length);
            return into;
        }

        // lays src (premultiplied) over dst at (x, y), opacity 0…1; clipped to dst
        public static void Blend(VideoFrame dst, VideoFrame src, int x, int y, double opacity)
        {
            if (src == null || opacity <= 0) return;
            int x0 = Math.Max(0, x), y0 = Math.Max(0, y), x1 = Math.Min(dst.W, x + src.W), y1 = Math.Min(dst.H, y + src.H);
            if (x1 <= x0 || y1 <= y0) return;
            int op = (int)Math.Round(Math.Min(1, opacity) * 256);
            var d = dst.Px; var s = src.Px; int dw = dst.W, sw = src.W;
            Parallel.For(y0, y1, yy =>
            {
                int di = (yy * dw + x0) * 4, si = ((yy - y) * sw + (x0 - x)) * 4;
                for (int xx = x0; xx < x1; xx++, di += 4, si += 4)
                {
                    int a = s[si + 3] * op >> 8;
                    if (a == 0) continue;
                    int inv = 255 - a;
                    for (int c = 0; c < 3; c++)
                    {
                        int v = (s[si + c] * op >> 8) + (d[di + c] * inv + 127) / 255;
                        d[di + c] = (byte)(v > 255 ? 255 : v);
                    }
                    int na = a + (d[di + 3] * inv + 127) / 255;
                    d[di + 3] = (byte)(na > 255 ? 255 : na);
                }
            });
        }

        // a scaled copy that keeps transparency (pictures, text): halves while far too big, then bilinear
        public static VideoFrame ScaleRgba(VideoFrame src, int w, int h)
        {
            w = Math.Max(1, w); h = Math.Max(1, h);
            while (src.W >= w * 2 && src.H >= h * 2 && src.W > 1 && src.H > 1) src = Half(src);
            var dst = new VideoFrame(w, h);
            var s = src.Px; var d = dst.Px; int sw = src.W, sh = src.H;
            double fx = sw / (double)w, fy = sh / (double)h;
            Parallel.For(0, h, y =>
            {
                double sy = Math.Max(0, (y + 0.5) * fy - 0.5);
                int y0 = Math.Min(sh - 1, (int)sy), y1 = Math.Min(sh - 1, y0 + 1); double ty = sy - y0;
                for (int x = 0; x < w; x++)
                {
                    double sx = Math.Max(0, (x + 0.5) * fx - 0.5);
                    int x0 = Math.Min(sw - 1, (int)sx), x1 = Math.Min(sw - 1, x0 + 1); double tx = sx - x0;
                    int a = (y0 * sw + x0) * 4, b = (y0 * sw + x1) * 4, c = (y1 * sw + x0) * 4, e = (y1 * sw + x1) * 4, o = (y * w + x) * 4;
                    for (int ch = 0; ch < 4; ch++)
                    {
                        double v = (s[a + ch] * (1 - tx) + s[b + ch] * tx) * (1 - ty) + (s[c + ch] * (1 - tx) + s[e + ch] * tx) * ty;
                        d[o + ch] = (byte)(v + 0.5);
                    }
                }
            });
            return dst;
        }

        static VideoFrame Half(VideoFrame src)
        {
            int w = src.W / 2, h = src.H / 2;
            var dst = new VideoFrame(w, h); var s = src.Px; var d = dst.Px; int sw = src.W;
            Parallel.For(0, h, y =>
            {
                for (int x = 0; x < w; x++)
                {
                    int a = ((y * 2) * sw + x * 2) * 4, c = a + sw * 4, o = (y * w + x) * 4;
                    for (int ch = 0; ch < 4; ch++) d[o + ch] = (byte)((s[a + ch] + s[a + 4 + ch] + s[c + ch] + s[c + 4 + ch] + 2) >> 2);
                }
            });
            return dst;
        }

        // scale src into the (x, y, w, h) box of dst keeping its shape (centred; the rest of the box is left as is)
        public static void FitInto(VideoFrame src, VideoFrame dst, int x, int y, int w, int h)
        {
            if (w < 2 || h < 2) return;
            double s = Math.Min(w / (double)src.W, h / (double)src.H);
            int fw = Math.Max(1, Math.Min(w, (int)Math.Round(src.W * s))), fh = Math.Max(1, Math.Min(h, (int)Math.Round(src.H * s)));
            Frames.Scale(src, 0, 0, src.W, src.H, dst, x + (w - fw) / 2, y + (h - fh) / 2, fw, fh);
        }

        public static void Fill(VideoFrame f, int x, int y, int w, int h, byte b, byte g, byte r)
        {
            int x0 = Math.Max(0, x), y0 = Math.Max(0, y), x1 = Math.Min(f.W, x + w), y1 = Math.Min(f.H, y + h);
            for (int yy = y0; yy < y1; yy++)
                for (int xx = x0, i = (yy * f.W + x0) * 4; xx < x1; xx++, i += 4) { f.Px[i] = b; f.Px[i + 1] = g; f.Px[i + 2] = r; f.Px[i + 3] = 255; }
        }

        // where a w×h thing goes inside a W×H picture: "tl", "tr", "bl", "br", "top", "bottom", "c"
        public static void Place(string where, int W, int H, int w, int h, int margin, out int x, out int y)
        {
            x = (W - w) / 2; y = (H - h) / 2;
            if (where == "tl" || where == "bl") x = margin;
            if (where == "tr" || where == "br") x = W - w - margin;
            if (where == "tl" || where == "tr" || where == "top") y = margin;
            if (where == "bl" || where == "br" || where == "bottom") y = H - h - margin;
        }

        public static List<Option> Corners(bool edges)
        {
            var l = new List<Option> { new Option("tl", "Top left"), new Option("tr", "Top right"), new Option("bl", "Bottom left"), new Option("br", "Bottom right") };
            if (edges) { l.Add(new Option("top", "Top middle")); l.Add(new Option("bottom", "Bottom middle")); }
            l.Add(new Option("c", "Centre"));
            return l;
        }

        // average brightness (0…255) of every 4th pixel of every 4th row
        public static double Luma(VideoFrame f)
        {
            long sum = 0, n = 0; var p = f.Px;
            for (int y = 0; y < f.H; y += 4)
                for (int x = 0, i = y * f.W * 4; x < f.W; x += 4, i += 16) { sum += (p[i] * 29 + p[i + 1] * 150 + p[i + 2] * 77) >> 8; n++; }
            return n == 0 ? 0 : sum / (double)n;
        }
    }

    // A few frames that take turns, so one still being shown further on isn't written over.
    class FramePool
    {
        readonly VideoFrame[] bufs = new VideoFrame[4]; int next;
        public VideoFrame Get(int w, int h)
        {
            lock (bufs)
            {
                var f = bufs[next];
                if (f == null || f.W != w || f.H != h) bufs[next] = f = new VideoFrame(w, h);
                next = (next + 1) % bufs.Length;
                return f;
            }
        }
    }

    // Base for nodes that take a picture, change it and pass it on. Off: the picture passes unchanged.
    abstract class VideoFxNode : Node
    {
        protected readonly FramePool Pool = new FramePool();
        protected VideoFxNode() { InKind = PortKind.Video; OutKind = PortKind.Video; }
        public override bool BypassWhenOff { get { return false; } }
        public override void Process(float[] input, float[] output) { Array.Clear(output, 0, output.Length); }
        public override void OnFrame(VideoFrame f, string meta)
        {
            if (!Enabled) { EmitFrame(f, meta); Info = "Off: passing the picture through"; return; }
            VideoFrame o;
            try { o = Apply(f); }
            catch (Exception e) { Error = e.Message; o = f; }
            EmitFrame(o ?? f, meta);
        }
        // the changed picture (from Pool, or f itself when nothing changes)
        protected abstract VideoFrame Apply(VideoFrame f);
    }

    // ================================================================== picture-in-picture
    // A: the big picture. B: the small one, laid over a corner (a green-screened B keeps its cut-out shape).
    class PipNode : Node
    {
        readonly Param corner, size, margin, border;
        readonly FramePool pool = new FramePool();
        volatile VideoFrame small; long smallAt, bigAt;
        VideoFrame scaledFrom, scaled; int scaledW;

        public PipNode()
        {
            InKind = PortKind.Video; OutKind = PortKind.Video; In2 = true;
            corner = Choice("Corner", () => Fx.Corners(false), "br", "Bottom right");
            size = F("Size", 10, 70, 30, "%");
            margin = F("Margin", 0, 20, 3, "%");
            border = F("Border", 0, 20, 2, "px");
        }

        public override bool BypassWhenOff { get { return false; } }
        public override void Process(float[] input, float[] output) { Array.Clear(output, 0, output.Length); }

        public override void OnFrameFrom(Node from, VideoFrame f, string meta, int port)
        {
            long now = Fx.Ms();
            if (port == 2)
            {
                small = f; smallAt = now;
                if (now - bigAt > 500) { EmitFrame(f, In2Meta); Info = "Only B is coming in: showing it full size"; }
                return;
            }
            bigAt = now;
            var s = small;
            if (!Enabled || s == null || now - smallAt > 1000) { EmitFrame(f, meta); Info = Enabled ? "Nothing on B: showing A alone" : "Off: showing A alone"; return; }
            lock (pool)
            {
                var o = pool.Get(f.W, f.H);
                Buffer.BlockCopy(f.Px, 0, o.Px, 0, f.Px.Length);
                int w = Math.Max(16, (int)(f.W * size.Value / 100)), h = Math.Max(9, (int)((long)w * s.H / Math.Max(1, s.W)));
                if (h > f.H * 0.9) { h = (int)(f.H * 0.9); w = Math.Max(16, (int)((long)h * s.W / Math.Max(1, s.H))); }
                int m = (int)(Math.Min(f.W, f.H) * margin.Value / 100), bd = (int)Math.Round(border.Value * f.H / 720.0);
                int x, y; Fx.Place(corner.Key, f.W, f.H, w, h, m + bd, out x, out y);
                bool cutOut = s.Px[3] < 255 || s.Px[s.Px.Length - 1] < 255;   // green-screened: no frame around it
                if (!cutOut)
                {
                    if (bd > 0) Fx.Fill(o, x - bd, y - bd, w + bd * 2, h + bd * 2, 255, 255, 255);
                    Frames.Scale(s, 0, 0, s.W, s.H, o, Math.Max(0, x), Math.Max(0, y), Math.Min(w, o.W - Math.Max(0, x)), Math.Min(h, o.H - Math.Max(0, y)));
                }
                else
                {
                    if (scaledFrom != s || scaledW != w) { scaled = Fx.ScaleRgba(s, w, h); scaledFrom = s; scaledW = w; }
                    Fx.Blend(o, scaled, x, y, 1);
                }
                Info = f.W + "×" + f.H + " with B in the corner";
                EmitFrame(o, CombineMeta(new[] { meta, In2Meta }));
            }
        }
    }

    // ================================================================== multi-view
    // Every wire into the input becomes a tile (up to 4): side by side, stacked or a 2×2 grid.
    // Tiles go in the order the source nodes sit on the canvas (top to bottom, then left to right).
    class MultiViewNode : Node
    {
        readonly Param layout, res, fps;
        readonly Dictionary<Node, VideoFrame> latest = new Dictionary<Node, VideoFrame>();
        readonly Dictionary<Node, long> seen = new Dictionary<Node, long>();
        readonly Dictionary<Node, string> metas = new Dictionary<Node, string>();
        readonly FramePool pool = new FramePool();
        long lastOut;

        public MultiViewNode()
        {
            InKind = PortKind.Video; OutKind = PortKind.Video;
            layout = Choice("Layout", () => new List<Option> { new Option("auto", "Automatic"), new Option("side", "Side by side"), new Option("stack", "Stacked"), new Option("grid", "2 × 2 grid") }, "auto", "Automatic");
            res = Choice("Size", () => new List<Option> { new Option("1280x720", "1280×720"), new Option("1920x1080", "1920×1080"), new Option("854x480", "854×480") }, "1280x720", "1280×720");
            fps = F("Frames per second", 5, 60, 30, "fps");
        }

        public override bool BypassWhenOff { get { return false; } }
        public override void Process(float[] input, float[] output) { Array.Clear(output, 0, output.Length); }

        public override void OnFrameFrom(Node from, VideoFrame f, string meta, int port)
        {
            if (port != 0) return;
            long now = Fx.Ms();
            List<Node> srcs; List<VideoFrame> frames; string allMeta;
            lock (latest)
            {
                latest[from] = f; seen[from] = now; metas[from] = meta;
                foreach (var k in seen.Where(kv => now - kv.Value > 2000).Select(kv => kv.Key).ToList()) { seen.Remove(k); latest.Remove(k); metas.Remove(k); }
                if (now - lastOut < 1000 / Math.Max(1, fps.Value)) return;
                lastOut = now;
                srcs = latest.Keys.OrderBy(n => n.Y).ThenBy(n => n.X).Take(4).ToList();
                frames = srcs.Select(n => latest[n]).ToList();
                allMeta = CombineMeta(srcs.Select(n => metas[n]));
            }
            if (!Enabled) { EmitFrame(frames[0], allMeta); Info = "Off: showing only the first picture"; return; }
            var p = res.Key.Split('x'); int W = int.Parse(p[0]), H = int.Parse(p[1]);
            lock (pool)
            {
                var o = pool.Get(W, H);
                Array.Clear(o.Px, 0, o.Px.Length);
                int n = frames.Count; string how = layout.Key;
                if (how == "auto") how = n <= 1 ? "one" : n == 2 ? "side" : "grid";
                if (n == 1) how = "one";
                for (int i = 0; i < n; i++)
                {
                    int x, y, w, h;
                    if (how == "one") { x = 0; y = 0; w = W; h = H; }
                    else if (how == "side") { w = W / n; h = H; x = i * w; y = 0; }
                    else if (how == "stack") { w = W; h = H / n; x = 0; y = i * h; }
                    else { w = W / 2; h = H / 2; x = (i % 2) * w; y = (i / 2) * h; }
                    Fx.FitInto(frames[i], o, x, y, w, h);
                }
                Info = n + (n == 1 ? " picture" : " pictures") + " → " + W + "×" + H;
                EmitFrame(o, allMeta);
            }
        }
    }

    // ================================================================== green screen
    // Takes out a green (or blue) background. B: what goes behind (optional). Without B the background is left
    // see-through, so a Picture-in-picture node shows only you; elsewhere it shows as black.
    class GreenScreenNode : Node
    {
        readonly Param key, strength, softness, spill;
        readonly FramePool pool = new FramePool();
        volatile VideoFrame back; long backAt;
        VideoFrame backScaled, backFrom;

        public GreenScreenNode()
        {
            InKind = PortKind.Video; OutKind = PortKind.Video; In2 = true;
            key = Choice("Screen colour", () => new List<Option> { new Option("g", "Green"), new Option("b", "Blue") }, "g", "Green");
            strength = F("Strength", 0, 100, 50, "%");
            softness = F("Soft edge", 0, 100, 30, "%");
            spill = F("Remove green tint", 0, 100, 60, "%");
        }

        public override bool BypassWhenOff { get { return false; } }
        public override void Process(float[] input, float[] output) { Array.Clear(output, 0, output.Length); }

        public override void OnFrameFrom(Node from, VideoFrame f, string meta, int port)
        {
            if (port == 2) { back = f; backAt = Fx.Ms(); return; }
            if (!Enabled) { EmitFrame(f, meta); Info = "Off: passing the picture through"; return; }
            var bg = back; if (bg != null && Fx.Ms() - backAt > 1000) bg = null;
            lock (pool)
            {
                if (bg != null && (backFrom != bg || backScaled == null || backScaled.W != f.W || backScaled.H != f.H))
                {
                    if (backScaled == null || backScaled.W != f.W || backScaled.H != f.H) backScaled = new VideoFrame(f.W, f.H);
                    Frames.Place(bg, backScaled, "fill"); backFrom = bg;
                }
                var o = pool.Get(f.W, f.H);
                bool blue = key.Key == "b";
                double t0 = 0.02 + (1 - strength.Value / 100) * 0.35, t1 = t0 + 0.01 + softness.Value / 100 * 0.3, sp = spill.Value / 100;
                var s = f.Px; var d = o.Px; var b = bg != null ? backScaled.Px : null; int W = f.W;
                Parallel.For(0, f.H, y =>
                {
                    for (int x = 0, i = y * W * 4; x < W; x++, i += 4)
                    {
                        int B = s[i], G = s[i + 1], R = s[i + 2];
                        int keyC = blue ? B : G, o1 = blue ? G : B, o2 = R, mx = Math.Max(o1, o2);
                        double dom = (keyC - mx) / 255.0;
                        double a = dom <= t0 ? 1 : dom >= t1 ? 0 : 1 - (dom - t0) / (t1 - t0);
                        if (dom > 0 && sp > 0) { int lim = mx + (int)((keyC - mx) * (1 - sp)); if (blue) B = Math.Min(B, lim); else G = Math.Min(G, lim); }
                        int ai = (int)(a * 255 + 0.5);
                        if (b != null)
                        {
                            d[i] = (byte)((B * ai + b[i] * (255 - ai) + 127) / 255);
                            d[i + 1] = (byte)((G * ai + b[i + 1] * (255 - ai) + 127) / 255);
                            d[i + 2] = (byte)((R * ai + b[i + 2] * (255 - ai) + 127) / 255);
                            d[i + 3] = 255;
                        }
                        else
                        {
                            d[i] = (byte)((B * ai + 127) / 255); d[i + 1] = (byte)((G * ai + 127) / 255); d[i + 2] = (byte)((R * ai + 127) / 255); d[i + 3] = (byte)ai;
                        }
                    }
                });
                Info = bg != null ? "Background from B" : "See-through background (wire a background into B)";
                EmitFrame(o, bg != null ? CombineMeta(new[] { meta, In2Meta }) : meta);
            }
        }
    }

    // ================================================================== image overlay
    class ImageOverlayNode : VideoFxNode
    {
        readonly Param file, where, size, opacity, margin;
        VideoFrame img, scaled; int scaledW, scaledH;

        public ImageOverlayNode()
        {
            file = Text("Picture", "(no picture)");
            file.OnChanged = Load;
            Button("Choose picture…", () => Ui.PickFile("Choose a picture", "Pictures", new[] { "*.png", "*.jpg", "*.jpeg", "*.gif", "*.bmp", "*.webp" }, path => { file.Key = path; Load(); }));
            where = Choice("Position", () => { var l = Fx.Corners(true); l.Add(new Option("full", "Cover the whole picture")); return l; }, "tr", "Top right");
            size = F("Size", 2, 100, 20, "%");
            opacity = F("Opacity", 0, 100, 100, "%");
            margin = F("Margin", 0, 20, 3, "%");
        }

        public override void Loaded() { Load(); }

        void Load()
        {
            string path = file.Key.Trim();
            img = null; scaled = null;
            if (path.Length == 0) { Info = "Choose a picture (a PNG keeps its see-through parts)"; Error = null; return; }
            try
            {
                var f = Img.Decode(File.ReadAllBytes(path));
                if (f == null) { Error = "Can't read that picture"; return; }
                img = f; Error = null; Info = Path.GetFileName(path) + " (" + f.W + "×" + f.H + ")";
            }
            catch (Exception e) { Error = "Picture: " + e.Message; }
        }

        protected override VideoFrame Apply(VideoFrame f)
        {
            var pic = img;
            if (pic == null) return f;
            int w, h;
            if (where.Key == "full") { w = f.W; h = f.H; }
            else
            {
                w = Math.Max(4, (int)(f.W * size.Value / 100)); h = Math.Max(4, (int)((long)w * pic.H / pic.W));
                if (h > f.H) { h = f.H; w = Math.Max(4, (int)((long)h * pic.W / pic.H)); }
            }
            lock (Pool)
            {
                if (scaled == null || scaledW != w || scaledH != h) { scaled = Fx.ScaleRgba(pic, w, h); scaledW = w; scaledH = h; }
                var o = Pool.Get(f.W, f.H);
                Buffer.BlockCopy(f.Px, 0, o.Px, 0, f.Px.Length);
                int x, y; Fx.Place(where.Key == "full" ? "c" : where.Key, f.W, f.H, w, h, (int)(Math.Min(f.W, f.H) * margin.Value / 100), out x, out y);
                Fx.Blend(o, scaled, x, y, opacity.Value / 100);
                return o;
            }
        }
    }

    // ================================================================== blur a region
    class BlurNode : VideoFxNode
    {
        readonly Param style, left, top, width, height, strength;

        public BlurNode()
        {
            style = Choice("Style", () => new List<Option> { new Option("blur", "Blur"), new Option("pixel", "Pixelate"), new Option("black", "Black box") }, "blur", "Blur");
            left = F("Left", 0, 100, 25, "%");
            top = F("Top", 0, 100, 25, "%");
            width = F("Width", 1, 100, 50, "%");
            height = F("Height", 1, 100, 50, "%");
            strength = F("Strength", 1, 100, 50, "%");
        }

        protected override VideoFrame Apply(VideoFrame f)
        {
            int x0 = (int)(f.W * left.Value / 100), y0 = (int)(f.H * top.Value / 100);
            int x1 = Math.Min(f.W, x0 + (int)Math.Ceiling(f.W * width.Value / 100)), y1 = Math.Min(f.H, y0 + (int)Math.Ceiling(f.H * height.Value / 100));
            if (x1 - x0 < 2 || y1 - y0 < 2) return f;
            var o = Pool.Get(f.W, f.H);
            Buffer.BlockCopy(f.Px, 0, o.Px, 0, f.Px.Length);
            double scale = f.H / 720.0, st = strength.Value / 100;
            if (style.Key == "black") Fx.Fill(o, x0, y0, x1 - x0, y1 - y0, 0, 0, 0);
            else if (style.Key == "pixel") Pixelate(o, x0, y0, x1, y1, Math.Max(2, (int)((4 + st * 60) * scale)));
            else
            {
                int r = Math.Max(1, (int)((2 + st * 40) * scale));
                for (int pass = 0; pass < 3; pass++) { BoxH(o, x0, y0, x1, y1, r); BoxV(o, x0, y0, x1, y1, r); }
            }
            Info = style.Label + " " + (x1 - x0) + "×" + (y1 - y0) + " at " + x0 + ", " + y0;
            return o;
        }

        static void Pixelate(VideoFrame f, int x0, int y0, int x1, int y1, int cell)
        {
            var p = f.Px; int W = f.W;
            int rows = (y1 - y0 + cell - 1) / cell;
            Parallel.For(0, rows, ry =>
            {
                int cy0 = y0 + ry * cell, cy1 = Math.Min(y1, cy0 + cell);
                for (int cx0 = x0; cx0 < x1; cx0 += cell)
                {
                    int cx1 = Math.Min(x1, cx0 + cell); long b = 0, g = 0, r = 0, n = 0;
                    for (int y = cy0; y < cy1; y++) for (int x = cx0, i = (y * W + cx0) * 4; x < cx1; x++, i += 4) { b += p[i]; g += p[i + 1]; r += p[i + 2]; n++; }
                    byte B = (byte)(b / n), G = (byte)(g / n), R = (byte)(r / n);
                    for (int y = cy0; y < cy1; y++) for (int x = cx0, i = (y * W + cx0) * 4; x < cx1; x++, i += 4) { p[i] = B; p[i + 1] = G; p[i + 2] = R; }
                }
            });
        }

        // running-sum box blur across each row of the region (edges repeat)
        static void BoxH(VideoFrame f, int x0, int y0, int x1, int y1, int r)
        {
            var p = f.Px; int W = f.W, len = x1 - x0;
            Parallel.For(y0, y1, () => new int[len * 3], (y, st, tmp) =>
            {
                int row = y * W * 4;
                for (int c = 0; c < 3; c++)
                {
                    int sum = 0;
                    for (int k = -r; k <= r; k++) sum += p[row + Math.Min(x1 - 1, Math.Max(x0, x0 + k)) * 4 + c];
                    for (int x = x0; x < x1; x++)
                    {
                        tmp[(x - x0) * 3 + c] = sum / (2 * r + 1);
                        sum += p[row + Math.Min(x1 - 1, x + r + 1) * 4 + c] - p[row + Math.Max(x0, x - r) * 4 + c];
                    }
                }
                for (int x = x0; x < x1; x++) { int i = row + x * 4, t = (x - x0) * 3; p[i] = (byte)tmp[t]; p[i + 1] = (byte)tmp[t + 1]; p[i + 2] = (byte)tmp[t + 2]; }
                return tmp;
            }, tmp => { });
        }

        static void BoxV(VideoFrame f, int x0, int y0, int x1, int y1, int r)
        {
            var p = f.Px; int W = f.W, len = y1 - y0;
            Parallel.For(x0, x1, () => new int[len * 3], (x, st, tmp) =>
            {
                for (int c = 0; c < 3; c++)
                {
                    int sum = 0;
                    for (int k = -r; k <= r; k++) sum += p[(Math.Min(y1 - 1, Math.Max(y0, y0 + k)) * W + x) * 4 + c];
                    for (int y = y0; y < y1; y++)
                    {
                        tmp[(y - y0) * 3 + c] = sum / (2 * r + 1);
                        sum += p[(Math.Min(y1 - 1, y + r + 1) * W + x) * 4 + c] - p[(Math.Max(y0, y - r) * W + x) * 4 + c];
                    }
                }
                for (int y = y0; y < y1; y++) { int i = (y * W + x) * 4, t = (y - y0) * 3; p[i] = (byte)tmp[t]; p[i + 1] = (byte)tmp[t + 1]; p[i + 2] = (byte)tmp[t + 2]; }
                return tmp;
            }, tmp => { });
        }
    }

    // ================================================================== flip & rotate
    class FlipRotateNode : VideoFxNode
    {
        readonly Param rotate, mirror, upside;

        public FlipRotateNode()
        {
            rotate = Choice("Turn", () => new List<Option> { new Option("0", "Not turned"), new Option("90", "90° right"), new Option("180", "Upside down (180°)"), new Option("270", "90° left") }, "0", "Not turned");
            mirror = Toggle("Mirror (flip left/right)", false);
            upside = Toggle("Flip top/bottom", false);
        }

        protected override VideoFrame Apply(VideoFrame f)
        {
            int turn = rotate.Key == "90" ? 1 : rotate.Key == "180" ? 2 : rotate.Key == "270" ? 3 : 0;
            if (turn == 0 && !mirror.On && !upside.On) { Info = "Nothing to change"; return f; }
            int W = turn % 2 == 1 ? f.H : f.W, H = turn % 2 == 1 ? f.W : f.H;
            var o = Pool.Get(W, H);
            var s = f.Px; var d = o.Px; int sw = f.W, sh = f.H; bool mx = mirror.On, my = upside.On;
            Parallel.For(0, H, y =>
            {
                for (int x = 0; x < W; x++)
                {
                    int X = mx ? W - 1 - x : x, Y = my ? H - 1 - y : y, sx, sy;   // flips apply to the turned picture
                    if (turn == 0) { sx = X; sy = Y; }
                    else if (turn == 1) { sx = Y; sy = sh - 1 - X; }
                    else if (turn == 2) { sx = sw - 1 - X; sy = sh - 1 - Y; }
                    else { sx = sw - 1 - Y; sy = X; }
                    Buffer.BlockCopy(s, (sy * sw + sx) * 4, d, (y * W + x) * 4, 4);
                }
            });
            Info = f.W + "×" + f.H + " → " + W + "×" + H;
            return o;
        }
    }

    // ================================================================== video delay
    // Holds pictures back (up to 2 s) so they line up with sound that is processed later (lip sync).
    class VideoDelayNode : Node
    {
        readonly Param delay;
        readonly Queue<KeyValuePair<long, VideoFrame>> queue = new Queue<KeyValuePair<long, VideoFrame>>();
        readonly Stack<VideoFrame> spare = new Stack<VideoFrame>();
        readonly Queue<string> metas = new Queue<string>();
        Thread thread; volatile bool stop;
        readonly AutoResetEvent wake = new AutoResetEvent(false);

        public VideoDelayNode()
        {
            InKind = PortKind.Video; OutKind = PortKind.Video;
            delay = F("Delay", 0, 2000, 200, "ms");
        }

        public override bool BypassWhenOff { get { return false; } }
        public override void Process(float[] input, float[] output) { Array.Clear(output, 0, output.Length); }

        public override void OnFrame(VideoFrame f, string meta)
        {
            if (!Enabled || delay.Value < 1) { EmitFrame(f, meta); Info = Enabled ? "No delay" : "Off: no delay"; return; }
            lock (queue)
            {
                if (queue.Count > 130) { spare.Push(queue.Dequeue().Value); metas.Dequeue(); }   // ~2 s at 60 fps
                VideoFrame c = null;
                while (spare.Count > 0 && c == null) { var s = spare.Pop(); if (s.W == f.W && s.H == f.H) c = s; }
                c = Fx.Copy(f, c);
                queue.Enqueue(new KeyValuePair<long, VideoFrame>(Fx.Ms() + (long)delay.Value, c)); metas.Enqueue(meta);
            }
            Info = "Pictures " + delay.Value.ToString("0") + " ms later";
            wake.Set();
        }

        public override void Start()
        {
            Stop(); stop = false;
            thread = new Thread(Run) { IsBackground = true, Name = "video-delay" };
            thread.Start();
        }

        public override void Stop()
        {
            stop = true; wake.Set();
            var t = thread; thread = null; if (t != null) t.Join(1000);
            lock (queue) { queue.Clear(); metas.Clear(); spare.Clear(); }
        }

        void Run()
        {
            VideoFrame shown = null;
            while (!stop)
            {
                VideoFrame f = null; string meta = ""; long wait = 50;
                lock (queue)
                {
                    if (queue.Count > 0)
                    {
                        long left = queue.Peek().Key - Fx.Ms();
                        if (left <= 0) { f = queue.Dequeue().Value; meta = metas.Dequeue(); } else wait = left;
                    }
                }
                if (f == null) { wake.WaitOne((int)Math.Min(50, Math.Max(1, wait))); continue; }
                EmitFrame(f, meta);
                lock (queue) { if (shown != null && spare.Count < 8) spare.Push(shown); }   // the one before is surely shown by now
                shown = f;
            }
        }
    }

    // ================================================================== motion detect → on/off
    class MotionNode : Node
    {
        readonly Param sens, area, hold;
        const int GW = 80, GH = 45;
        byte[] prev = new byte[GW * GH], cur = new byte[GW * GH]; bool havePrev;
        volatile int amount;   // % of the picture that moved (0–100)
        long lastMove = -100000; volatile bool fresh;

        public MotionNode()
        {
            InKind = PortKind.Video; OutKind = PortKind.Binary; Out2 = true; Out2Kind = PortKind.Number;
            sens = F("Sensitivity", 1, 100, 50, "%");
            area = F("Moving area needed", 0.1f, 50, 2, "%", 1);
            hold = F("Stay on for", 0, 30, 2, "s", 1);
        }

        public override bool BypassWhenOff { get { return false; } }

        public override void OnFrame(VideoFrame f, string meta)
        {
            if (!Enabled) return;
            var p = f.Px;
            for (int gy = 0; gy < GH; gy++)
            {
                int y = (int)((gy + 0.5) * f.H / GH);
                for (int gx = 0; gx < GW; gx++)
                {
                    int x = (int)((gx + 0.5) * f.W / GW), i = (y * f.W + x) * 4;
                    cur[gy * GW + gx] = (byte)((p[i] * 29 + p[i + 1] * 150 + p[i + 2] * 77) >> 8);
                }
            }
            if (havePrev)
            {
                int thr = 6 + (int)((100 - sens.Value) * 0.6), moved = 0;
                for (int i = 0; i < cur.Length; i++) if (Math.Abs(cur[i] - prev[i]) > thr) moved++;
                amount = (int)Math.Round(moved * 100.0 / cur.Length);
                if (moved * 100.0 / cur.Length >= area.Value) lastMove = Fx.Ms();
            }
            var t = prev; prev = cur; cur = t; havePrev = true; fresh = true;
        }

        public override void Process(float[] input, float[] output)
        {
            Array.Clear(output, 0, output.Length);
            if (!Enabled) { Bin = false; Num2 = 0; Info = "Off"; return; }
            bool on = Fx.Ms() - lastMove <= hold.Value * 1000;
            Bin = on; Num2 = amount;
            Info = fresh ? (on ? "Movement" : "Still") + " · " + amount + " % moving" : "No picture coming in";
        }
    }

    // ================================================================== brightness → number
    class BrightnessNode : Node
    {
        readonly Param dark, bright, top;
        volatile int level = -1;

        public BrightnessNode()
        {
            InKind = PortKind.Video; OutKind = PortKind.Number;
            dark = F("Dark at", 0, 255, 16, "", 0);
            bright = F("Bright at", 0, 255, 235, "", 0);
            top = F("Number when bright", 1, Num16.Max, 100, "", 0);
        }

        public override bool BypassWhenOff { get { return false; } }
        public override void OnFrame(VideoFrame f, string meta) { level = (int)Math.Round(Fx.Luma(f)); }

        public override void Process(float[] input, float[] output)
        {
            Array.Clear(output, 0, output.Length);
            int l = level;
            if (!Enabled || l < 0) { Num = 0; Info = Enabled ? "No picture coming in" : "Off: sends 0"; return; }
            double lo = Math.Min(dark.Value, bright.Value), hi = Math.Max(dark.Value, bright.Value);
            double t = hi > lo ? (l - lo) / (hi - lo) : (l >= hi ? 1 : 0);
            Num = (int)Math.Round(Math.Max(0, Math.Min(1, t)) * top.Value) & 0xFFFF;
            Info = "Brightness " + l + " / 255  →  " + Num;
        }
    }

    // ================================================================== clock / timer on the picture
    class ClockNode : VideoFxNode
    {
        readonly Param show, minutes, where, size, box;
        long started = Fx.Ms();
        string shownText; int shownSize; VideoFrame textPic;

        public ClockNode()
        {
            Out2 = true; Out2Kind = PortKind.Binary;
            show = Choice("Show", () => new List<Option> { new Option("clock", "Clock"), new Option("date", "Date and clock"), new Option("down", "Countdown"), new Option("up", "Stopwatch") }, "clock", "Clock");
            minutes = F("Countdown from", 0.5f, 600, 5, "min", 1);
            where = Choice("Position", () => Fx.Corners(true), "tr", "Top right");
            size = F("Size", 2, 25, 6, "%");
            box = Toggle("Dark box behind", true);
            Button("Restart countdown / stopwatch", () => started = Fx.Ms());
        }

        public override void Start() { started = Fx.Ms(); }

        string Now()
        {
            double sec = (Fx.Ms() - started) / 1000.0;
            if (show.Key == "down") sec = Math.Max(0, minutes.Value * 60 - sec);
            if (show.Key == "down" || show.Key == "up")
            {
                var t = TimeSpan.FromSeconds(Math.Floor(sec));
                return (t.TotalHours >= 1 ? ((int)t.TotalHours) + ":" + t.Minutes.ToString("00") : t.Minutes.ToString()) + ":" + t.Seconds.ToString("00");
            }
            var now = DateTime.Now;
            return show.Key == "date" ? now.ToString("ddd d MMM yyyy  HH:mm:ss") : now.ToString("HH:mm:ss");
        }

        public override void Process(float[] input, float[] output)
        {
            Array.Clear(output, 0, output.Length);
            Bin2 = show.Key == "down" && Fx.Ms() - started >= minutes.Value * 60000;   // B: on once the countdown reaches 0
        }

        protected override VideoFrame Apply(VideoFrame f)
        {
            string text = Now(); int px = Math.Max(8, (int)(f.H * size.Value / 100));
            lock (Pool)
            {
                if (text != shownText || px != shownSize) { textPic = Img.Text(text, px, f.W, box.On); shownText = text; shownSize = px; }
                if (textPic == null) return f;
                var o = Pool.Get(f.W, f.H);
                Buffer.BlockCopy(f.Px, 0, o.Px, 0, f.Px.Length);
                int x, y; Fx.Place(where.Key, f.W, f.H, textPic.W, textPic.H, px / 2, out x, out y);
                Fx.Blend(o, textPic, x, y, 1);
                Info = text;
                return o;
            }
        }
    }

    // ================================================================== live subtitles
    // A: the picture. B: text (from Speech to text, Translate, Text input…), shown along the bottom for a while.
    class SubtitlesNode : VideoFxNode
    {
        readonly Param where, size, keep, lines, box;
        readonly List<KeyValuePair<long, string>> said = new List<KeyValuePair<long, string>>();
        string shownText; int shownSize, shownW; VideoFrame textPic;

        public SubtitlesNode()
        {
            In2 = true; In2Kind = PortKind.Text;
            where = Choice("Position", () => new List<Option> { new Option("bottom", "Bottom"), new Option("top", "Top") }, "bottom", "Bottom");
            size = F("Size", 2, 15, 5, "%");
            keep = F("Show each line for", 1, 30, 5, "s", 1);
            lines = F("Lines at most", 1, 5, 2, "", 0);
            box = Toggle("Dark box behind", true);
        }

        public override void OnTextAt(string text, string meta, string lang, int port)
        {
            if (port != 2 || string.IsNullOrWhiteSpace(text)) return;
            lock (said) { said.Add(new KeyValuePair<long, string>(Fx.Ms(), text.Trim())); if (said.Count > 20) said.RemoveAt(0); }
        }

        protected override VideoFrame Apply(VideoFrame f)
        {
            long now = Fx.Ms();
            List<string> parts;
            lock (said) { said.RemoveAll(kv => now - kv.Key > keep.Value * 1000); parts = said.Select(kv => kv.Value).ToList(); }
            if (parts.Count == 0) { Info = "Waiting for text on B"; return f; }
            int px = Math.Max(8, (int)(f.H * size.Value / 100)), maxW = (int)(f.W * 0.9);
            lock (Pool)
            {
                string text = string.Join(" ", parts);
                if (text != shownText || px != shownSize || maxW != shownW)
                {
                    // keep only the newest lines: drop the oldest text until it fits
                    int max = Math.Max(1, (int)lines.Value); double lineH = px * 1.25;
                    var pic = Img.Text(text, px, maxW, box.On);
                    while (pic != null && parts.Count > 1 && pic.H > max * lineH + px) { parts.RemoveAt(0); text = string.Join(" ", parts); pic = Img.Text(text, px, maxW, box.On); }
                    textPic = pic; shownText = string.Join(" ", parts); shownSize = px; shownW = maxW;
                }
                if (textPic == null) return f;
                var o = Pool.Get(f.W, f.H);
                Buffer.BlockCopy(f.Px, 0, o.Px, 0, f.Px.Length);
                int x, y; Fx.Place(where.Key, f.W, f.H, textPic.W, textPic.H, px, out x, out y);
                Fx.Blend(o, textPic, x, y, 1);
                Info = shownText.Length > 60 ? "…" + shownText.Substring(shownText.Length - 60) : shownText;
                return o;
            }
        }
    }

    // ================================================================== image / MJPEG stream as video
    // A picture file (shown again when it changes on disk), a web picture (fetched again and again), or an
    // MJPEG stream (one JPEG after the other, as IP cameras and phone camera apps send).
    class ImageStreamNode : Node
    {
        readonly Param source, rate;
        Thread thread; volatile bool stop;
        volatile HttpWebRequest req;

        public ImageStreamNode()
        {
            HasInput = false; OutKind = PortKind.Video;
            source = Text("Picture or address", "(file, or http://… picture / MJPEG stream)");
            source.OnChanged = Restart;
            Button("Choose picture…", () => Ui.PickFile("Choose a picture", "Pictures", new[] { "*.jpg", "*.jpeg", "*.png", "*.gif", "*.bmp", "*.webp" }, path => { source.Key = path; Restart(); }));
            rate = F("Pictures per second", 1, 30, 10, "fps");
        }

        public override string SourceMeta { get { return "Picture: " + source.Key.Trim(); } }
        public override bool BypassWhenOff { get { return false; } }
        public override void Process(float[] input, float[] output) { Array.Clear(output, 0, output.Length); }

        void Restart() { if (Engine.Running) { Stop(); Start(); } }

        public override void Start()
        {
            Stop();
            string src = source.Key.Trim();
            if (src.Length == 0) { Info = "Choose a picture or paste an address"; Error = null; return; }
            stop = false; Error = null;
            thread = new Thread(() => Run(src)) { IsBackground = true, Name = "image-stream" };
            thread.Start();
        }

        public override void Stop()
        {
            stop = true;
            var r = req; if (r != null) try { r.Abort(); } catch { }
            var t = thread; thread = null; if (t != null) t.Join(1500);
        }

        void Emit(VideoFrame f, string what)
        {
            if (f == null) return;
            if (Enabled) EmitFrame(f, SourceMeta);
            Info = what + " · " + f.W + "×" + f.H;
        }

        void Wait(long since)
        {
            long due = since + (long)(1000 / Math.Max(1, rate.Value));
            while (!stop && Fx.Ms() < due) Thread.Sleep(10);
        }

        void Run(string src)
        {
            bool web = src.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || src.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            if (!web) { RunFile(src); return; }
            try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; } catch { }   // TLS 1.2 on older Windows
            while (!stop)
            {
                try { RunWeb(src); Error = null; }
                catch (Exception e) { if (stop) return; Error = "Picture stream: " + e.Message; }
                for (int i = 0; i < 20 && !stop; i++) Thread.Sleep(100);   // try again in 2 s
            }
        }

        void RunFile(string path)
        {
            DateTime stamp = DateTime.MinValue; VideoFrame pic = null;
            while (!stop)
            {
                long t = Fx.Ms();
                try
                {
                    var now = File.GetLastWriteTimeUtc(path);
                    if (!File.Exists(path)) { Error = "File not found: " + Path.GetFileName(path); pic = null; }
                    else if (now != stamp || pic == null)
                    {
                        var f = Img.Decode(File.ReadAllBytes(path));   // fails while another program is still writing it: tried again
                        if (f != null) { pic = f; stamp = now; Error = null; }
                    }
                }
                catch { }
                if (pic != null) Emit(pic, Path.GetFileName(path));
                Wait(t);
            }
        }

        void RunWeb(string url)
        {
            var r = (HttpWebRequest)WebRequest.Create(url);
            r.UserAgent = "AudioNodes"; r.Timeout = 10000; r.ReadWriteTimeout = 10000;
            req = r;
            using (var resp = (HttpWebResponse)r.GetResponse())
            using (var s = resp.GetResponseStream())
            {
                string type = (resp.ContentType ?? "").ToLowerInvariant();
                if (type.StartsWith("multipart")) { ReadMjpeg(s); return; }
                // one picture: show it, then fetch it again at the set rate
                long t = Fx.Ms();
                var ms = new MemoryStream(); s.CopyTo(ms);
                var f = Img.Decode(ms.ToArray());
                if (f == null) throw new Exception("that address didn't give a picture (" + (type.Length > 0 ? type : "unknown type") + ")");
                Emit(f, "Web picture");
                Wait(t);
            }
        }

        // JPEGs one after the other: each starts with FF D8 and ends with FF D9
        void ReadMjpeg(Stream s)
        {
            var buf = new byte[1 << 20]; int have = 0;
            long lastShown = 0; int start = -1;
            while (!stop)
            {
                if (have == buf.Length)
                {
                    if (start > 0) { Buffer.BlockCopy(buf, start, buf, 0, have - start); have -= start; start = 0; }
                    else if (buf.Length < (16 << 20)) Array.Resize(ref buf, buf.Length * 2);
                    else { have = 0; start = -1; }
                }
                int got = s.Read(buf, have, buf.Length - have);
                if (got <= 0) return;
                int from = Math.Max(1, have - 1); have += got;
                for (int i = from; i < have; i++)
                {
                    if (buf[i - 1] != 0xFF) continue;
                    if (buf[i] == 0xD8 && start < 0) start = i - 1;
                    else if (buf[i] == 0xD9 && start >= 0)
                    {
                        int end = i + 1;
                        long now = Fx.Ms();
                        if (now - lastShown >= 1000 / Math.Max(1, rate.Value) - 5)
                        {
                            var jpg = new byte[end - start]; Buffer.BlockCopy(buf, start, jpg, 0, jpg.Length);
                            var f = Img.Decode(jpg);
                            if (f != null) { Emit(f, "MJPEG stream"); lastShown = now; }
                        }
                        Buffer.BlockCopy(buf, end, buf, 0, have - end); have -= end; i = 0; start = -1;
                    }
                }
                if (start < 0 && have > 1) { buf[0] = buf[have - 1]; have = 1; }   // keep a possible half marker
            }
        }
    }

    // ================================================================== colour grading
    // Light (exposure, contrast, highlights, shadows, whites, blacks), colour (white balance, temperature, tint,
    // vibrance, saturation), vignette and grain, like a photo editor's basic panel, on live video.
    class ColourGradeNode : VideoFxNode
    {
        readonly Param exposure, contrast, highlights, shadows, whites, blacks;
        readonly Param wb, temp, tint, vibrance, saturation;
        readonly Param vigStyle, vignette, midpoint, feather, roundness, vigHigh;
        readonly Param grain, grainSize, roughness;
        readonly byte[] lutB = new byte[256], lutG = new byte[256], lutR = new byte[256];
        string lutKey;
        double autoR = 1, autoG = 1, autoB = 1;
        float[] vigMask; string vigKey;
        sbyte[] noise; int noiseN; string noiseKey;
        readonly Random rnd = new Random();

        public ColourGradeNode()
        {
            exposure = F("Exposure", -5, 5, 0, "EV", 2);
            contrast = F("Contrast", -100, 100, 0, "");
            highlights = F("Highlights", -100, 100, 0, "");
            shadows = F("Shadows", -100, 100, 0, "");
            whites = F("Whites", -100, 100, 0, "");
            blacks = F("Blacks", -100, 100, 0, "");
            wb = Choice("White balance", () => new List<Option> { new Option("shot", "As shot"), new Option("auto", "Auto") }, "shot", "As shot");
            temp = F("Temperature", -100, 100, 0, "");
            tint = F("Tint", -100, 100, 0, "");
            vibrance = F("Vibrance", -100, 100, 0, "");
            saturation = F("Saturation", -100, 100, 0, "");
            vigStyle = Choice("Vignette style", () => new List<Option> { new Option("high", "Highlight priority"), new Option("colour", "Colour priority"), new Option("paint", "Paint overlay") }, "high", "Highlight priority");
            vignette = F("Vignette", -100, 100, 0, "");
            midpoint = F("Vignette midpoint", 0, 100, 50, "");
            feather = F("Vignette feather", 0, 100, 50, "");
            roundness = F("Vignette roundness", -100, 100, 0, "");
            vigHigh = F("Vignette highlights", 0, 100, 0, "");
            grain = F("Grain", 0, 100, 0, "");
            grainSize = F("Grain size", 0, 100, 25, "");
            roughness = F("Grain roughness", 0, 100, 50, "");
        }

        static double Smooth(double a, double b, double x) { double t = Math.Max(0, Math.Min(1, (x - a) / (b - a))); return t * t * (3 - 2 * t); }

        // one channel value 0…1 (gamma) through exposure, whites/blacks, highlights/shadows and contrast
        double Tone(double v, double gain)
        {
            double lin = Math.Pow(v, 2.2) * gain * Math.Pow(2, exposure.Value);
            v = Math.Pow(Math.Max(0, lin), 1 / 2.2);
            double b0 = -0.1 * blacks.Value / 100, w0 = 1 - 0.25 * whites.Value / 100;
            v = (v - b0) / Math.Max(0.05, w0 - b0);
            v = Math.Max(0, Math.Min(1.5, v));
            double vc = Math.Min(1, v);
            v += shadows.Value / 100 * 0.35 * 4 * vc * Math.Pow(1 - vc, 3);
            v += highlights.Value / 100 * 0.35 * 4 * Math.Pow(vc, 3) * (1 - vc);
            vc = Math.Max(0, Math.Min(1, v));
            double s = vc < 0.5 ? 2 * vc * vc : 1 - 2 * (1 - vc) * (1 - vc);
            v = vc + contrast.Value / 100 * (s - vc);
            return Math.Max(0, Math.Min(1, v));
        }

        void AutoBalance(VideoFrame f)
        {
            long r = 0, g = 0, b = 0, n = 0; var p = f.Px;
            for (int y = 0; y < f.H; y += 8)
                for (int x = 0, i = y * f.W * 4; x < f.W; x += 8, i += 32) { b += p[i]; g += p[i + 1]; r += p[i + 2]; n++; }
            if (n == 0 || r == 0 || g == 0 || b == 0) return;
            double m = (r + g + b) / 3.0;
            double k = 0.05;   // follows slowly, so it doesn't flicker
            autoR += (Math.Max(0.5, Math.Min(2, m / r)) - autoR) * k;
            autoG += (Math.Max(0.5, Math.Min(2, m / g)) - autoG) * k;
            autoB += (Math.Max(0.5, Math.Min(2, m / b)) - autoB) * k;
        }

        protected override VideoFrame Apply(VideoFrame f)
        {
            bool auto = wb.Key == "auto";
            if (auto) AutoBalance(f); else { autoR = autoG = autoB = 1; }
            double t = temp.Value / 100, m = tint.Value / 100;
            double gR = (1 + 0.3 * t) * autoR, gG = (1 - 0.3 * m) * autoG, gB = (1 - 0.3 * t) * autoB;
            string key = string.Join(",", new[] { exposure.Value, contrast.Value, highlights.Value, shadows.Value, whites.Value, blacks.Value }.Select(x => x.ToString("0.00")))
                + "|" + gR.ToString("0.000") + "," + gG.ToString("0.000") + "," + gB.ToString("0.000");
            if (key != lutKey)
            {
                for (int i = 0; i < 256; i++)
                {
                    lutR[i] = (byte)Math.Round(Tone(i / 255.0, gR) * 255);
                    lutG[i] = (byte)Math.Round(Tone(i / 255.0, gG) * 255);
                    lutB[i] = (byte)Math.Round(Tone(i / 255.0, gB) * 255);
                }
                lutKey = key;
            }
            double sat = 1 + saturation.Value / 100, vib = vibrance.Value / 100;
            bool colour = Math.Abs(sat - 1) > 0.001 || Math.Abs(vib) > 0.001;
            double vigA = vignette.Value / 100; bool vig = Math.Abs(vigA) > 0.001;
            if (vig) MakeVignette(f.W, f.H);
            double gr = grain.Value / 100; bool doGrain = gr > 0.001;
            if (doGrain) MakeNoise();
            string vs = vigStyle.Key; double vh = vigHigh.Value / 100;
            int offX = rnd.Next(1024), offY = rnd.Next(1024);

            var o = Pool.Get(f.W, f.H);
            var s = f.Px; var d = o.Px; int W = f.W;
            var lr = lutR; var lg = lutG; var lb = lutB; var mask = vigMask; var nz = noise; int nn = noiseN;
            Parallel.For(0, f.H, y =>
            {
                for (int x = 0, i = y * W * 4; x < W; x++, i += 4)
                {
                    double B = lb[s[i]], G = lg[s[i + 1]], R = lr[s[i + 2]];
                    if (colour)
                    {
                        double Y = 0.299 * R + 0.587 * G + 0.114 * B;
                        double mx = Math.Max(R, Math.Max(G, B)), mn = Math.Min(R, Math.Min(G, B));
                        double cur = mx > 0 ? (mx - mn) / mx : 0;            // how colourful it already is
                        double k = sat * (1 + vib * (1 - cur) * (vib > 0 ? 1 : 0.6));
                        R = Y + (R - Y) * k; G = Y + (G - Y) * k; B = Y + (B - Y) * k;
                    }
                    if (vig)
                    {
                        double mm = mask[y * W + x] * vigA;   // −1 … 1, 0 in the middle
                        if (vs == "paint")
                        {
                            double target = mm < 0 ? 0 : 255, a = Math.Abs(mm);
                            R += (target - R) * a; G += (target - G) * a; B += (target - B) * a;
                        }
                        else
                        {
                            double Y = (0.299 * R + 0.587 * G + 0.114 * B) / 255;
                            if (mm < 0 && vh > 0) mm *= 1 - vh * Y * Y;   // highlights keep their brightness
                            double fct = 1 + mm;
                            R *= fct; G *= fct; B *= fct;
                            if (vs == "colour") { double top = Math.Max(R, Math.Max(G, B)); if (top > 255) { double q = 255 / top; R *= q; G *= q; B *= q; } }
                        }
                    }
                    if (doGrain)
                    {
                        double Y = (0.299 * R + 0.587 * G + 0.114 * B) / 255;
                        double n = nz[((y + offY) % nn) * nn + (x + offX) % nn] * gr * 0.35 * (1 - Math.Abs(2 * Y - 1) * 0.5);
                        R += n; G += n; B += n;
                    }
                    d[i] = (byte)(B < 0 ? 0 : B > 255 ? 255 : B + 0.5);
                    d[i + 1] = (byte)(G < 0 ? 0 : G > 255 ? 255 : G + 0.5);
                    d[i + 2] = (byte)(R < 0 ? 0 : R > 255 ? 255 : R + 0.5);
                    d[i + 3] = s[i + 3];
                }
            });
            Info = auto ? "Auto white balance on" : "Grading " + f.W + "×" + f.H;
            return o;
        }

        // 0 in the middle, 1 at the edges, shaped by midpoint, feather and roundness
        void MakeVignette(int W, int H)
        {
            string key = W + "x" + H + "|" + midpoint.Value + "|" + feather.Value + "|" + roundness.Value;
            if (key == vigKey) return;
            var m = new float[W * H];
            double r0 = 0.3 + midpoint.Value / 100 * 0.9, fw = 0.05 + feather.Value / 100 * 1.0, rd = roundness.Value / 100;
            double aspect = W / (double)H, ax = rd > 0 ? 1 + (aspect - 1) * rd : 1, p = rd < 0 ? 2 - rd * 4 : 2;
            Parallel.For(0, H, y =>
            {
                double v = Math.Abs((y + 0.5) / H * 2 - 1);
                for (int x = 0; x < W; x++)
                {
                    double u = Math.Abs((x + 0.5) / W * 2 - 1) * ax;
                    double dist = Math.Pow(Math.Pow(u, p) + Math.Pow(v, p), 1 / p);
                    m[y * W + x] = (float)Smooth(r0, r0 + fw, dist);
                }
            });
            vigMask = m; vigKey = key;
        }

        // a tile of film grain: coarse noise (size) mixed with fine noise (roughness), −127…127
        void MakeNoise()
        {
            string key = grainSize.Value + "|" + roughness.Value;
            if (key == noiseKey) return;
            const int N = 512;
            var r = new Random(7);
            int cell = 1 + (int)(grainSize.Value / 100 * 4);
            int cn = N / cell + 2;
            var coarse = new double[cn * cn];
            for (int i = 0; i < coarse.Length; i++) coarse[i] = r.NextDouble() + r.NextDouble() + r.NextDouble() - 1.5;
            var tile = new sbyte[N * N]; double rough = roughness.Value / 100;
            for (int y = 0; y < N; y++)
                for (int x = 0; x < N; x++)
                {
                    double fx = x / (double)cell, fy = y / (double)cell; int ix = (int)fx, iy = (int)fy; double tx = fx - ix, ty = fy - iy;
                    double c = (coarse[iy * cn + ix] * (1 - tx) + coarse[iy * cn + ix + 1] * tx) * (1 - ty) + (coarse[(iy + 1) * cn + ix] * (1 - tx) + coarse[(iy + 1) * cn + ix + 1] * tx) * ty;
                    double fine = r.NextDouble() + r.NextDouble() + r.NextDouble() - 1.5;
                    double v = (c * (1 - rough * 0.7) + fine * rough * 0.7) * 120;
                    tile[y * N + x] = (sbyte)Math.Max(-127, Math.Min(127, v));
                }
            noise = tile; noiseN = N; noiseKey = key;
        }
    }

    // ================================================================== colour mixer
    // Hue, saturation and brightness of each colour range on its own (reds, oranges, … magentas).
    class ColourMixerNode : VideoFxNode
    {
        static readonly string[] Names = { "Reds", "Oranges", "Yellows", "Greens", "Aquas", "Blues", "Purples", "Magentas" };
        static readonly double[] Centres = { 0, 30, 60, 120, 180, 240, 270, 300 };
        readonly Param[] hue = new Param[8], sat = new Param[8], lum = new Param[8];

        public ColourMixerNode()
        {
            for (int i = 0; i < 8; i++)
            {
                hue[i] = F(Names[i] + " hue", -100, 100, 0, "");
                sat[i] = F(Names[i] + " saturation", -100, 100, 0, "");
                lum[i] = F(Names[i] + " luminance", -100, 100, 0, "");
            }
        }

        protected override VideoFrame Apply(VideoFrame f)
        {
            var dh = new double[8]; var ds = new double[8]; var dl = new double[8]; bool any = false;
            for (int i = 0; i < 8; i++) { dh[i] = hue[i].Value / 100 * 30; ds[i] = sat[i].Value / 100; dl[i] = lum[i].Value / 100; any |= dh[i] != 0 || ds[i] != 0 || dl[i] != 0; }
            if (!any) { Info = "Nothing changed yet"; return f; }
            var o = Pool.Get(f.W, f.H);
            var s = f.Px; var d = o.Px; int W = f.W;
            Parallel.For(0, f.H, y =>
            {
                for (int x = 0, i = y * W * 4; x < W; x++, i += 4)
                {
                    double B = s[i] / 255.0, G = s[i + 1] / 255.0, R = s[i + 2] / 255.0;
                    double mx = Math.Max(R, Math.Max(G, B)), mn = Math.Min(R, Math.Min(G, B)), c = mx - mn;
                    if (c < 0.02) { d[i] = s[i]; d[i + 1] = s[i + 1]; d[i + 2] = s[i + 2]; d[i + 3] = s[i + 3]; continue; }   // greys have no colour
                    double h = mx == R ? 60 * (((G - B) / c) % 6) : mx == G ? 60 * ((B - R) / c + 2) : 60 * ((R - G) / c + 4);
                    if (h < 0) h += 360;
                    double l = (mx + mn) / 2, sv = c / (1 - Math.Abs(2 * l - 1) + 1e-9);
                    // the two neighbouring ranges share each hue
                    int a = 7; for (int k = 0; k < 8; k++) if (h >= Centres[k]) a = k;
                    int b2 = (a + 1) % 8; double span = (b2 == 0 ? 360 : Centres[b2]) - Centres[a];
                    double tt = (h - Centres[a]) / span, wa = 1 - tt, wb = tt;
                    double weight = Math.Min(1, sv * 2);   // pale colours change less
                    h += (dh[a] * wa + dh[b2] * wb) * weight;
                    sv *= 1 + (ds[a] * wa + ds[b2] * wb) * weight;
                    l *= 1 + (dl[a] * wa + dl[b2] * wb) * 0.5 * weight;
                    sv = Math.Max(0, Math.Min(1, sv)); l = Math.Max(0, Math.Min(1, l)); h = (h % 360 + 360) % 360;
                    double C = (1 - Math.Abs(2 * l - 1)) * sv, X = C * (1 - Math.Abs((h / 60) % 2 - 1)), m0 = l - C / 2;
                    double r1, g1, b1;
                    if (h < 60) { r1 = C; g1 = X; b1 = 0; } else if (h < 120) { r1 = X; g1 = C; b1 = 0; } else if (h < 180) { r1 = 0; g1 = C; b1 = X; }
                    else if (h < 240) { r1 = 0; g1 = X; b1 = C; } else if (h < 300) { r1 = X; g1 = 0; b1 = C; } else { r1 = C; g1 = 0; b1 = X; }
                    d[i] = (byte)Math.Round(Math.Max(0, Math.Min(1, b1 + m0)) * 255);
                    d[i + 1] = (byte)Math.Round(Math.Max(0, Math.Min(1, g1 + m0)) * 255);
                    d[i + 2] = (byte)Math.Round(Math.Max(0, Math.Min(1, r1 + m0)) * 255);
                    d[i + 3] = s[i + 3];
                }
            });
            Info = "Mixing colours " + f.W + "×" + f.H;
            return o;
        }
    }
}
