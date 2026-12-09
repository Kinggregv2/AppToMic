// Pictures and text for the video nodes (Linux/macOS: SkiaSharp, which Avalonia already brings along).
// Frames made here are premultiplied BGRA: where alpha < 255 the colour is already multiplied by it, so a
// picture is laid over another with  dst = src + dst × (1 − alpha).
using System;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace AppToMic
{
    static class Img
    {
        // a JPEG/PNG/GIF/WebP/BMP file's bytes → a frame (null if it can't be read)
        public static VideoFrame Decode(byte[] data)
        {
            try
            {
                using (var src = SKBitmap.Decode(data))
                {
                    if (src == null || src.Width < 1 || src.Height < 1) return null;
                    return FromBitmap(src);
                }
            }
            catch { return null; }
        }

        static VideoFrame FromBitmap(SKBitmap src)
        {
            var info = new SKImageInfo(src.Width, src.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using (var bgra = new SKBitmap(info))
            {
                if (!src.CopyTo(bgra, SKColorType.Bgra8888))
                    using (var c = new SKCanvas(bgra)) { c.Clear(SKColors.Transparent); c.DrawBitmap(src, 0, 0); }
                var f = new VideoFrame(src.Width, src.Height);
                var px = bgra.GetPixels();
                for (int y = 0; y < f.H; y++) Marshal.Copy(px + y * bgra.RowBytes, f.Px, y * f.W * 4, f.W * 4);
                return f;
            }
        }

        // Text as a picture: white letters with a dark outline (readable on anything), wrapped to maxWidth,
        // centred lines; box: a dark half-transparent box behind it. Returns null for empty text.
        public static VideoFrame Text(string text, int size, int maxWidth, bool box)
        {
            if (string.IsNullOrWhiteSpace(text) || size < 4) return null;
            using (var font = new SKFont(SKTypeface.FromFamilyName(null, SKFontStyle.Bold), size))
            using (var paint = new SKPaint { IsAntialias = true, Color = SKColors.White })
            using (var stroke = new SKPaint { IsAntialias = true, Color = new SKColor(0, 0, 0, 230), Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(2, size / 7f), StrokeJoin = SKStrokeJoin.Round })
            {
                var lines = Wrap(text, maxWidth - size, w => font.MeasureText(w));
                float lineH = size * 1.25f, pad = size * 0.4f;
                float w0 = 0; foreach (var l in lines) w0 = Math.Max(w0, font.MeasureText(l));
                int W = Math.Max(1, (int)Math.Ceiling(w0 + pad * 2)), H = Math.Max(1, (int)Math.Ceiling(lines.Count * lineH + pad * 2));
                var info = new SKImageInfo(W, H, SKColorType.Bgra8888, SKAlphaType.Premul);
                using (var bmp = new SKBitmap(info))
                using (var c = new SKCanvas(bmp))
                {
                    c.Clear(SKColors.Transparent);
                    if (box) using (var bp = new SKPaint { IsAntialias = true, Color = new SKColor(0, 0, 0, 150) }) c.DrawRoundRect(0, 0, W, H, size / 4f, size / 4f, bp);
                    for (int i = 0; i < lines.Count; i++)
                    {
                        float x = (W - font.MeasureText(lines[i])) / 2, y = pad + i * lineH + size;
                        c.DrawText(lines[i], x, y, font, stroke);
                        c.DrawText(lines[i], x, y, font, paint);
                    }
                    c.Flush();
                    return FromBitmap(bmp);
                }
            }
        }

        // words onto lines no wider than max (a word longer than a line gets a line of its own)
        public static System.Collections.Generic.List<string> Wrap(string text, float max, Func<string, float> measure)
        {
            var lines = new System.Collections.Generic.List<string>();
            foreach (var para in text.Replace("\r", "").Split('\n'))
            {
                string cur = "";
                foreach (var word in para.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string t = cur.Length == 0 ? word : cur + " " + word;
                    if (cur.Length > 0 && measure(t) > max) { lines.Add(cur); cur = word; }
                    else cur = t;
                }
                if (cur.Length > 0) lines.Add(cur);
            }
            return lines;
        }
    }
}
