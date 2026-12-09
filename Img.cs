// Pictures and text for the video nodes (Windows: System.Drawing).
// Frames made here are premultiplied BGRA: where alpha < 255 the colour is already multiplied by it, so a
// picture is laid over another with  dst = src + dst × (1 − alpha).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;

namespace AppToMic
{
    // the same "Choose file…" helper the Linux/macOS version has, so shared nodes can use it
    static class Ui
    {
        public static void PickFile(string title, string typeName, string[] patterns, Action<string> picked)
        {
            using (var d = new System.Windows.Forms.OpenFileDialog { Title = title, Filter = typeName + "|" + string.Join(";", patterns) + "|All files|*.*" })
            {
                if (d.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
                try { picked(d.FileName); } catch { }
            }
        }

        public static void PickSave(string title, string typeName, string ext, string name, Action<string> picked)
        {
            using (var d = new System.Windows.Forms.SaveFileDialog { Title = title, Filter = typeName + "|*" + ext, FileName = name, DefaultExt = ext })
            {
                if (d.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
                try { picked(d.FileName); } catch { }
            }
        }
    }

    static class Img
    {
        // a JPEG/PNG/GIF/BMP file's bytes → a frame (null if it can't be read)
        public static VideoFrame Decode(byte[] data)
        {
            try
            {
                using (var ms = new MemoryStream(data))
                using (var src = Image.FromStream(ms, false, false))
                using (var bmp = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppPArgb))
                {
                    using (var g = Graphics.FromImage(bmp)) { g.Clear(Color.Transparent); g.DrawImage(src, 0, 0, src.Width, src.Height); }
                    return FromBitmap(bmp);
                }
            }
            catch { return null; }
        }

        static VideoFrame FromBitmap(Bitmap bmp)
        {
            var f = new VideoFrame(bmp.Width, bmp.Height);
            var d = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try { for (int y = 0; y < f.H; y++) Marshal.Copy(d.Scan0 + y * d.Stride, f.Px, y * f.W * 4, f.W * 4); }
            finally { bmp.UnlockBits(d); }
            return f;
        }

        // Text as a picture: white letters with a dark outline (readable on anything), wrapped to maxWidth,
        // centred lines; box: a dark half-transparent box behind it. Returns null for empty text.
        public static VideoFrame Text(string text, int size, int maxWidth, bool box)
        {
            if (string.IsNullOrWhiteSpace(text) || size < 4) return null;
            using (var family = new FontFamily("Segoe UI"))
            using (var font = new Font(family, size, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var probe = new Bitmap(1, 1))
            using (var pg = Graphics.FromImage(probe))
            {
                var lines = Wrap(text, maxWidth - size, delegate(string w) { return pg.MeasureString(w, font, PointF.Empty, StringFormat.GenericTypographic).Width; });
                float lineH = size * 1.25f, pad = size * 0.4f, w0 = 0;
                foreach (var l in lines) w0 = Math.Max(w0, pg.MeasureString(l, font, PointF.Empty, StringFormat.GenericTypographic).Width);
                int W = Math.Max(1, (int)Math.Ceiling(w0 + pad * 2)), H = Math.Max(1, (int)Math.Ceiling(lines.Count * lineH + pad * 2));
                using (var bmp = new Bitmap(W, H, PixelFormat.Format32bppPArgb))
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAlias;
                    if (box) using (var b = new SolidBrush(Color.FromArgb(150, 0, 0, 0))) g.FillRectangle(b, 0, 0, W, H);
                    using (var path = new GraphicsPath())
                    using (var pen = new Pen(Color.FromArgb(230, 0, 0, 0), Math.Max(2, size / 7f)) { LineJoin = LineJoin.Round })
                    {
                        for (int i = 0; i < lines.Count; i++)
                        {
                            float lw = pg.MeasureString(lines[i], font, PointF.Empty, StringFormat.GenericTypographic).Width;
                            path.AddString(lines[i], family, (int)FontStyle.Bold, size, new PointF((W - lw) / 2, pad + i * lineH), StringFormat.GenericTypographic);
                        }
                        g.DrawPath(pen, path);
                        g.FillPath(Brushes.White, path);
                    }
                    return FromBitmap(bmp);
                }
            }
        }

        // words onto lines no wider than max (a word longer than a line gets a line of its own)
        public static List<string> Wrap(string text, float max, Func<string, float> measure)
        {
            var lines = new List<string>();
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
