// The Preview node's window. Shows the video pixel for pixel when it fits (the window opens at the video's own
// size); when the window is a different size, the picture is scaled with the sharp scaler, never a blurry stretch.
using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace AppToMic
{
    class PreviewWindow : Window
    {
        class Surface : Control
        {
            readonly PreviewWindow owner;
            public Surface(PreviewWindow w)
            {
                owner = w;
                RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.None);   // already the right size: copy the pixels as they are
            }

            protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs e)
            {
                base.OnPropertyChanged(e);
                if (e.Property == BoundsProperty && owner.lastFrame != null) { owner.Load(owner.lastFrame); InvalidateVisual(); }
            }

            public override void Render(DrawingContext g)
            {
                g.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
                var bmp = owner.bmp;
                if (bmp == null) return;
                double k = owner.Scaling;
                double w = bmp.PixelSize.Width / k, h = bmp.PixelSize.Height / k;
                // on whole screen pixels, so nothing is resampled
                double x = Math.Round((Bounds.Width - w) / 2 * k) / k, y = Math.Round((Bounds.Height - h) / 2 * k) / k;
                g.DrawImage(bmp, new Rect(0, 0, bmp.PixelSize.Width, bmp.PixelSize.Height), new Rect(x, y, w, h));
            }
        }

        readonly Surface surface;
        volatile bool pending; bool sized;
        VideoFrame lastFrame, scaled;
        WriteableBitmap bmp;

        public volatile bool IsClosed;

        double Scaling { get { double k = RenderScaling; return k > 0 ? k : 1; } }

        public PreviewWindow(string title)
        {
            Title = title; Width = 800; Height = 480;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Skin.Apply(this); Background = Brushes.Black;
            Content = surface = new Surface(this);
            Closed += delegate { IsClosed = true; var b = bmp; bmp = null; if (b != null) b.Dispose(); };
        }

        // From any thread. Frames arriving while the last one is still being drawn are dropped.
        public void ShowFrame(VideoFrame f)
        {
            if (IsClosed || pending || f == null) return;
            pending = true;
            Dispatcher.UIThread.Post(() =>
            {
                try { if (!IsClosed) { Load(f); surface.InvalidateVisual(); } }
                catch { }
                finally { pending = false; }
            });
        }

        void Load(VideoFrame f)
        {
            lastFrame = f;
            double k = Scaling;
            if (!sized)   // first picture: open at its real size (as far as the screen allows)
            {
                sized = true;
                var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary ?? (Screens.All.Count > 0 ? Screens.All[0] : null);
                // some desktops don't tell the screen's size: assume a common one
                double maxW = screen != null ? screen.WorkingArea.Width * 0.9 : 1600, maxH = screen != null ? screen.WorkingArea.Height * 0.9 : 900;
                double s = Math.Min(1, Math.Min(maxW / f.W, maxH / f.H));
                Width = f.W * s / k; Height = f.H * s / k;   // the picture is loaded again when the new size arrives
            }
            int cw = (int)Math.Round(surface.Bounds.Width * k), ch = (int)Math.Round(surface.Bounds.Height * k);
            if (cw < 2 || ch < 2) return;
            double fit = Math.Min(cw / (double)f.W, ch / (double)f.H);
            int w = Math.Max(1, (int)Math.Round(f.W * fit)), h = Math.Max(1, (int)Math.Round(f.H * fit));
            var show = f;
            if (w != f.W || h != f.H)
            {
                if (scaled == null || scaled.W != w || scaled.H != h) scaled = new VideoFrame(w, h);
                Frames.Scale(f, 0, 0, f.W, f.H, scaled, 0, 0, w, h);
                show = scaled;
            }
            if (bmp == null || bmp.PixelSize.Width != show.W || bmp.PixelSize.Height != show.H)
            {
                var old = bmp;
                bmp = new WriteableBitmap(new PixelSize(show.W, show.H), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
                if (old != null) old.Dispose();
            }
            using (var l = bmp.Lock())
                for (int y = 0; y < show.H; y++) Marshal.Copy(show.Px, y * show.W * 4, l.Address + y * l.RowBytes, show.W * 4);
        }
    }
}
