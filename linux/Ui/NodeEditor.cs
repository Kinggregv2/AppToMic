// Node canvas: drag nodes, wire outputs to inputs, tweak parameters inline, zoom with Ctrl + wheel
// (or the wheel over empty canvas). Colors come from Skin.cs (dark).
//
// Coordinates: node X/Y are world units. "Layout" space = world + pan (unzoomed); the screen is layout × zoom.
// All drawing happens in layout space under a scale transform, and mouse positions are converted with L().
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AppToMic
{
    class NodeEditor : Control
    {
        public Graph Graph;
        public event Action Changed;

        const int NodeW = 220, HeaderH = 24, MeterH = 5, RowH = 22, StatusH = 20, PortR = 6, PortHit = 12, BitH = 18;
        const double MinZoom = 0.3, MaxZoom = 2.5;
        Point pan = new Point(30, 30);
        double zoom = 1;
        readonly HashSet<Node> selection = new HashSet<Node>();
        readonly Dictionary<Node, Point> dragOrigins = new Dictionary<Node, Point>();
        Point boxStart;
        enum DragKind { None, Node, Link, Param, Pan, Box }
        DragKind drag;
        Node dragNode; Param dragParam; int dragFromPort;
        Point dragStart, mouse, dragOrigin, lastScreen; float dragNorm;
        readonly Dictionary<Node, float> meters = new Dictionary<Node, float>();
        readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        static readonly Cursor SizeWE = new Cursor(StandardCursorType.SizeWestEast);

        public NodeEditor()
        {
            Focusable = true;
            ClipToBounds = true;
            timer.Tick += delegate { InvalidateVisual(); };
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); timer.Start(); }
        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { timer.Stop(); base.OnDetachedFromVisualTree(e); }

        void Fire() { if (Changed != null) Changed(); }
        public void Invalidate() { InvalidateVisual(); }

        List<Node> Snapshot() { lock (Graph.Lock) return Graph.Nodes.ToList(); }
        List<Link> Links() { lock (Graph.Lock) return Graph.Links.ToList(); }

        Point L(Point screen) { return new Point(screen.X / zoom, screen.Y / zoom); }

        // ---------------------------------------------------------------- geometry (layout space)
        double HeightOf(Node n)
        {
            var note = n as NoteNode;
            if (note != null) return HeaderH + 8 + NoteTextHeight(note) + 8;
            return HeaderH + MeterH + 4 + PortRow(n) + n.Params.Count * RowH + BitRows(n) * BitH + StatusH;
        }

        static int BitRows(Node n) { return Math.Max(n.BitIns, n.BitOuts); }

        // nodes with a language or "B" input get a row of their own for it, so the settings' number pins don't collide with it
        static int PortRow(Node n) { return n.LangIn || n.In2 ? RowH : 0; }

        // the 16 bit pins sit below the settings, one per row, bit 0 (1) at the top
        double BitY(Node n, int bit) { return RectOf(n).Top + HeaderH + MeterH + 4 + PortRow(n) + n.Params.Count * RowH + (bit + 0.5) * BitH; }

        // notes: the wrapped text decides the height
        double NoteTextHeight(NoteNode n)
        {
            string s = n.Note.Key.Length > 0 ? n.Note.Key : n.Note.Label;
            return Math.Max(RowH, Math.Ceiling(Text.Get(s, Skin.FontSize, false, SystemColors.ControlText, NodeW - 16, TextAlignment.Left, true).Height));
        }
        Rect RectOf(Node n) { return new Rect(n.X + pan.X, n.Y + pan.Y, NodeW, HeightOf(n)); }
        Point InPort(Node n, int port)
        {
            var r = RectOf(n);
            if (port >= Node.SetPort) { var pr = ParamRect(n, port - Node.SetPort); return new Point(r.Left, pr.Top + pr.Height / 2); }
            if (port >= Node.BitPort) return new Point(r.Left, BitY(n, port - Node.BitPort));
            // port 0 sits on the header; the language input (1) and the second input "B" (2) on the first row
            if (port == 3) return new Point(r.Left, r.Bottom - StatusH / 2.0);   // the "on" input sits by the status line
            return port != 0 ? new Point(r.Left, r.Top + HeaderH + MeterH + 4 + RowH / 2.0) : new Point(r.Left, r.Top + HeaderH / 2.0);
        }
        Point OutPort(Node n, int fromPort = 0)
        {
            var r = RectOf(n);
            if (fromPort >= Node.BitPort) return new Point(r.Right, BitY(n, fromPort - Node.BitPort));
            return fromPort == 1 ? new Point(r.Right, r.Top + HeaderH + MeterH + 4 + RowH / 2.0) : new Point(r.Right, r.Top + HeaderH / 2.0);
        }
        Rect ParamRect(Node n, int i)
        {
            var r = RectOf(n);
            if (n is NoteNode) return new Rect(r.Left + 4, r.Top + HeaderH + 4, NodeW - 8, r.Height - HeaderH - 8);   // the whole text: click to edit
            return new Rect(r.Left + 6, r.Top + HeaderH + MeterH + 4 + PortRow(n) + i * RowH, NodeW - 12, RowH - 3);
        }

        static Rect BoxRect(Point a, Point b)
        {
            return new Rect(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
        }

        static double Dist(Point a, Point b) { double dx = a.X - b.X, dy = a.Y - b.Y; return Math.Sqrt(dx * dx + dy * dy); }
        static Point LinkMid(Point a, Point b) { return new Point((a.X + b.X) / 2, (a.Y + b.Y) / 2); }

        Node NodeAt(Point p)
        {
            var nodes = Snapshot();
            for (int i = nodes.Count - 1; i >= 0; i--) if (RectOf(nodes[i]).Contains(p)) return nodes[i];
            return null;
        }

        // input port under p: returns the node and which input (0 main, 1 language)
        Node InPortAt(Point p, out int port)
        {
            var nodes = Snapshot();
            for (int i = nodes.Count - 1; i >= 0; i--)
            {
                var n = nodes[i];
                for (int b = 0; b < n.BitIns; b++) if (Dist(InPort(n, Node.BitPort + b), p) <= BitH / 2.0) { port = Node.BitPort + b; return n; }
                for (int k = 0; k < n.Params.Count; k++)
                    if (n.Params[k].Wireable && Dist(InPort(n, Node.SetPort + k), p) <= 8) { port = Node.SetPort + k; return n; }
                if (n.LangIn && Dist(InPort(n, 1), p) <= PortHit) { port = 1; return n; }
                if (n.In2 && Dist(InPort(n, 2), p) <= PortHit) { port = 2; return n; }
                if (n.HasEnable && Dist(InPort(n, 3), p) <= PortHit) { port = 3; return n; }
                if (n.HasInput && Dist(InPort(n, 0), p) <= PortHit) { port = 0; return n; }
            }
            port = 0; return null;
        }

        Node OutPortAt(Point p, out int fromPort)
        {
            var nodes = Snapshot();
            for (int i = nodes.Count - 1; i >= 0; i--)
            {
                var n = nodes[i];
                for (int b = 0; b < n.BitOuts; b++) if (Dist(OutPort(n, Node.BitPort + b), p) <= BitH / 2.0) { fromPort = Node.BitPort + b; return n; }
                if (n.Out2 && Dist(OutPort(n, 1), p) <= PortHit) { fromPort = 1; return n; }
                if (n.HasOutput && Dist(OutPort(n, 0), p) <= PortHit) { fromPort = 0; return n; }
            }
            fromPort = 0; return null;
        }

        Link LinkAt(Point p) { return Links().FirstOrDefault(l => Dist(LinkMid(OutPort(l.From, l.FromPort), InPort(l.To, l.Port)), p) <= 12); }

        // ---------------------------------------------------------------- text
        // Laid-out text is kept between frames: the canvas redraws 30 times a second and most strings don't change.
        static class Text
        {
            struct Key : IEquatable<Key>
            {
                public string S; public double Size, Width; public bool Bold, Wrap; public Color C; public TextAlignment Align;
                public bool Equals(Key o) { return S == o.S && Size == o.Size && Width == o.Width && Bold == o.Bold && Wrap == o.Wrap && C == o.C && Align == o.Align; }
                public override bool Equals(object o) { return o is Key && Equals((Key)o); }
                public override int GetHashCode() { return HashCode.Combine(S, Size, Width, Bold, Wrap, C, Align); }
            }
            static readonly Dictionary<Key, FormattedText> cache = new Dictionary<Key, FormattedText>();
            static readonly Typeface Regular = new Typeface(FontFamily.Default), BoldFace = new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold);

            public static FormattedText Get(string s, double size, bool bold, Color c, double width, TextAlignment align, bool wrap)
            {
                var k = new Key { S = s ?? "", Size = size, Width = Math.Max(1, width), Bold = bold, Wrap = wrap, C = c, Align = align };
                FormattedText ft;
                if (cache.TryGetValue(k, out ft)) return ft;
                if (cache.Count > 3000) cache.Clear();
                ft = new FormattedText(k.S, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, bold ? BoldFace : Regular, size, c.ToBrush());
                ft.MaxTextWidth = k.Width;
                ft.TextAlignment = align;
                if (!wrap) { ft.MaxLineCount = 1; ft.Trimming = TextTrimming.CharacterEllipsis; }
                cache[k] = ft;
                return ft;
            }
        }

        const TextAlignment Near = TextAlignment.Left, Far = TextAlignment.Right, Center = TextAlignment.Center;

        // one line, vertically centred in r, cut off with "…" when it doesn't fit
        static void Txt(DrawingContext g, string s, double size, bool bold, Rect r, Color c, TextAlignment align)
        {
            if (string.IsNullOrEmpty(s) || r.Width <= 1) return;
            var ft = Text.Get(s, size, bold, c, r.Width, align, false);
            g.DrawText(ft, new Point(r.X, r.Y + (r.Height - ft.Height) / 2));
        }

        const double Small = Skin.SmallSize, Bold = Skin.BoldSize, Normal = Skin.FontSize;

        // ---------------------------------------------------------------- painting
        // If drawing ever fails, skip that one picture and say so instead of taking the window down.
        public override void Render(DrawingContext g)
        {
            g.FillRectangle(SystemColors.AppWorkspace.ToBrush(), new Rect(Bounds.Size));
            try { DrawCanvas(g); }
            catch (Exception ex)
            {
                try { Txt(g, "Drawing problem: " + ex.Message, Normal, false, new Rect(8, 8, Math.Max(10, Bounds.Width - 16), 20), Colors.OrangeRed, Near); } catch { }
            }
        }

        void DrawCanvas(DrawingContext g)
        {
            if (Graph == null) return;
            var nodes = Snapshot();

            if (nodes.Count == 0)
                Txt(g, "Right-click anywhere to add a node.", Normal, false, new Rect(Bounds.Size), SystemColors.ControlLightLight, Center);

            using (g.PushTransform(Matrix.CreateScale(zoom, zoom)))
            {
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                foreach (var l in Links())
                {
                    var kindL = l.From.KindOut(l.FromPort);
                    var col = kindL == PortKind.Binary ? BinColor(Graph.BinOf(l)) : PortColor(kindL);
                    Point a = OutPort(l.From, l.FromPort), b = InPort(l.To, l.Port);
                    float glow = Glow(l.Active, now);
                    if (glow > 0)   // something just passed along this wire: a soft halo, fading out
                        DrawLink(g, col.WithAlpha(110 * glow).ToPen(8), a, b, false);
                    DrawLink(g, (glow > 0 ? Mix(col, Colors.White, 0.45f * glow) : col).ToPen(2 + glow), a, b, true);
                    if (glow > 0) DrawFlow(g, l, col, a, b, glow, now);
                }
                if (drag == DragKind.Link && dragNode != null)
                    DrawLink(g, PortColor(dragNode.KindOut(dragFromPort)).ToPen(2), OutPort(dragNode, dragFromPort), mouse, false);

                foreach (var n in nodes) DrawNode(g, n);
                if (drag == DragKind.Box)
                {
                    var b = BoxRect(boxStart, mouse);
                    g.FillRectangle(SystemColors.Highlight.WithAlpha(40).ToBrush(), b);
                    g.DrawRectangle(null, SystemColors.Highlight.ToPen(1 / zoom), b);
                }
            }

            if (Math.Abs(zoom - 1) > 0.01)
                Txt(g, Math.Round(zoom * 100) + "%", Small, false, new Rect(Bounds.Width - 70, Bounds.Height - 22, 62, 18), SystemColors.GrayText, Far);
        }

        // Which way it's going: streams (audio, video) get dashes running from the sender to the receiver;
        // single messages (on/off, language, text) send one bright pulse along the wire.
        static void DrawFlow(DrawingContext g, Link l, Color col, Point a, Point b, float glow, long now)
        {
            var kind = l.From.KindOut(l.FromPort);
            double freq = System.Diagnostics.Stopwatch.Frequency;
            var bright = Mix(col, Colors.White, 0.7f);
            if (kind == PortKind.Audio || kind == PortKind.Video)
            {
                double t = now / freq;
                // in pen widths: 4.5 px dash, 9 px gap; a shrinking offset moves the dashes forward, ~60 px/s
                var dp = new Pen(bright.WithAlpha(255 * glow).ToBrush(), 3) { DashStyle = new DashStyle(new double[] { 1.5, 3 }, -((t * 20) % 4.5)) };
                DrawLink(g, dp, a, b, false);
                return;
            }
            double age = (now - l.Active) / freq;
            if (age < 0 || age >= 0.9) return;
            float u = (float)(age / 0.9);
            for (int i = 0; i < 4; i++)   // a short comet: the head and a fading tail
            {
                float ut = u - i * 0.035f;
                if (ut < 0) break;
                var p = BezierAt(a, b, ut);
                double r = 5 - i;
                g.DrawEllipse(bright.WithAlpha(255 * (1 - i * 0.25)).ToBrush(), null, p, r, r);
            }
        }

        // a point along a wire (same curve as DrawLink), u from 0 (sender) to 1 (receiver)
        static Point BezierAt(Point a, Point b, double u)
        {
            double dx = Math.Max(40, Math.Abs(b.X - a.X) / 2);
            Point p1 = new Point(a.X + dx, a.Y), p2 = new Point(b.X - dx, b.Y);
            double v = 1 - u;
            double c0 = v * v * v, c1 = 3 * v * v * u, c2 = 3 * v * u * u, c3 = u * u * u;
            return new Point(c0 * a.X + c1 * p1.X + c2 * p2.X + c3 * b.X, c0 * a.Y + c1 * p1.Y + c2 * p2.Y + c3 * b.Y);
        }

        // 1 right after activity, fading to 0 over 1.2 s
        static float Glow(long when, long now)
        {
            if (when == 0) return 0;
            double age = (now - when) / (double)System.Diagnostics.Stopwatch.Frequency;
            // the sound thread can mark a wire after this redraw took its time, so the age can be slightly negative
            return age >= 1.2 ? 0 : age <= 0 ? 1 : (float)(1 - age / 1.2);
        }

        static Color Mix(Color a, Color b, float t)
        {
            return Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
        }

        static void DrawLink(DrawingContext g, IPen pen, Point a, Point b, bool handle)
        {
            double dx = Math.Max(40, Math.Abs(b.X - a.X) / 2);
            var geo = new StreamGeometry();
            using (var c = geo.Open())
            {
                c.BeginFigure(a, false);
                c.CubicBezierTo(new Point(a.X + dx, a.Y), new Point(b.X - dx, b.Y), b);
                c.EndFigure(false);
            }
            g.DrawGeometry(null, pen, geo);
            if (handle)
                g.DrawEllipse(SystemColors.Window.ToBrush(), SystemColors.ControlText.ToPen(), LinkMid(a, b), 4, 4);
        }

        void DrawNode(DrawingContext g, Node n)
        {
            var r = RectOf(n);
            bool sel = selection.Contains(n);
            var border = sel ? SystemColors.Highlight.ToPen(2) : SystemColors.ControlDark.ToPen();
            var note = n as NoteNode;
            if (note != null)
            {
                g.FillRectangle(SystemColors.Window.ToBrush(), r);
                g.FillRectangle((sel ? SystemColors.Highlight : SystemColors.Control).ToBrush(), new Rect(r.X, r.Y, r.Width, HeaderH));
                Txt(g, n.Title, Bold, true, new Rect(r.X + 10, r.Y, r.Width - 20, HeaderH), sel ? SystemColors.HighlightText : SystemColors.ControlText, Near);
                bool empty = note.Note.Key.Length == 0;
                var ft = Text.Get(empty ? note.Note.Label : note.Note.Key, Normal, false, empty ? SystemColors.GrayText : SystemColors.ControlText, NodeW - 16, Near, true);
                g.DrawText(ft, new Point(r.X + 8, r.Y + HeaderH + 8));
                g.DrawRectangle(null, border, r);
                return;
            }
            g.FillRectangle(SystemColors.Window.ToBrush(), r);
            g.FillRectangle((sel ? SystemColors.Highlight : SystemColors.Control).ToBrush(), new Rect(r.X, r.Y, r.Width, HeaderH));
            Txt(g, n.Title, Bold, true, new Rect(r.X + 10, r.Y, r.Width - 20, HeaderH), sel ? SystemColors.HighlightText : SystemColors.ControlText, Near);
            if (n.Category.Length > 0)   // its place on the Controls page, above the node
                Txt(g, "▸ " + n.Category, Small, false, new Rect(r.X + 2, r.Y - 16, r.Width - 4, 15), SystemColors.GrayText, Near);

            // level meter
            float pk = n.Peak; n.Peak = 0;
            float shown; meters.TryGetValue(n, out shown);
            shown = Math.Max(Math.Min(pk, 1.2f), shown * 0.85f); meters[n] = shown;
            var mr = new Rect(r.X, r.Y + HeaderH, r.Width, MeterH);
            g.FillRectangle(SystemColors.ControlLight.ToBrush(), mr);
            double lvl = Math.Min(1, Math.Sqrt(shown));
            g.FillRectangle((shown >= 1f ? SystemColors.ControlText : SystemColors.Highlight).ToBrush(), new Rect(mr.X, mr.Y, mr.Width * lvl, mr.Height));

            for (int i = 0; i < n.Params.Count; i++) DrawParam(g, n.Params[i], ParamRect(n, i));

            var st = n.Status;
            if (!string.IsNullOrEmpty(st))
                Txt(g, st, Small, false, new Rect(r.X + (n.HasEnable ? 14 : 8), r.Bottom - StatusH, r.Width - (n.HasEnable ? 22 : 16), StatusH - 2), n.Error != null ? Skin.Bad : SystemColors.GrayText, Near);

            g.DrawRectangle(null, border, r);
            float glow = Glow(n.Active, System.Diagnostics.Stopwatch.GetTimestamp());
            if (glow > 0)   // something just went in or out of this node
                g.DrawRectangle(null, PortColor(n.HasOutput ? n.OutKind : n.InKind).WithAlpha(200 * glow).ToPen(2.5), r.Inflate(2));

            // binary dots are bright when on, dim when off
            if (n.HasInput) DrawPort(g, InPort(n, 0), n.InKind, n.InKind != PortKind.Binary || n.BinIn);
            if (n.LangIn) DrawPort(g, InPort(n, 1), PortKind.Language, true);
            if (n.In2) DrawPort(g, InPort(n, 2), n.KindIn2, n.KindIn2 != PortKind.Binary || n.BinIn2);
            if (n.HasEnable)
            {
                DrawPort(g, InPort(n, 3), PortKind.Binary, n.Enabled);
                if (!n.Enabled) Txt(g, !n.BypassWhenOff ? "OFF" : n.IsSource ? "OFF (muted)" : "OFF (bypassed)", Small, false, new Rect(r.X + 8, r.Bottom - StatusH, r.Width - 16, StatusH - 2), Skin.Warn, Far);
            }
            if (n.HasOutput) DrawPort(g, OutPort(n), n.OutKind, n.OutKind != PortKind.Binary || n.Bin);
            if (n.Out2) DrawPort(g, OutPort(n, 1), n.Out2Kind, n.Out2Kind != PortKind.Binary || n.Bin2);
            // A / B labels next to doubled ports
            if (n.In2) { PortLabel(g, "A", InPort(n, 0), true); PortLabel(g, "B", InPort(n, 2), true); }
            if (n.Out2 && n.Out2Kind == n.OutKind) { PortLabel(g, "A", OutPort(n, 0), false); PortLabel(g, "B", OutPort(n, 1), false); }
            // a small number pin by each setting that a number can drive; a driven setting gets a yellow edge
            for (int i = 0; i < n.Params.Count; i++)
            {
                var prm = n.Params[i];
                if (!prm.Wireable) continue;
                var pr = ParamRect(n, i);
                if (prm.Wired) g.FillRectangle(PortColor(PortKind.Number).ToBrush(), new Rect(pr.X, pr.Y, 3, pr.Height));
                var at = InPort(n, Node.SetPort + i);
                if (prm.Wired) g.DrawEllipse(PortColor(PortKind.Number).ToBrush(), PortOutline, at, 4.5, 4.5);
                else g.DrawEllipse(SystemColors.Window.ToBrush(), PortColor(PortKind.Number).WithAlpha(150).ToPen(1.5), at, 3.5, 3.5);
            }
            if (n.LangIn || n.In2)
                Txt(g, n.LangIn && n.In2 ? "language · B" : n.LangIn ? "language" : "B", Small, false,
                    new Rect(r.X + 14, r.Top + HeaderH + MeterH + 4, r.Width - 28, RowH - 3), SystemColors.GrayText, Near);
            // bit pins: a row each, labelled with the bit's value
            for (int b = 0; b < BitRows(n); b++)
            {
                bool on = b < n.BitIns ? n.BitIn[b] : n.BitOut[b];
                double y = BitY(n, b);
                var row = new Rect(r.X + 14, y - BitH / 2.0, r.Width - 28, BitH);
                Txt(g, "bit " + b + "  (" + (1 << b) + ")", Small, false, row, on ? SystemColors.ControlText : SystemColors.GrayText, b < n.BitIns ? Near : Far);
                if (b < n.BitIns) DrawPort(g, InPort(n, Node.BitPort + b), PortKind.Binary, n.BitIn[b]);
                if (b < n.BitOuts) DrawPort(g, OutPort(n, Node.BitPort + b), PortKind.Binary, n.BitOut[b]);
            }
        }

        void PortLabel(DrawingContext g, string s, Point p, bool left)
        {
            var r = left ? new Rect(p.X - PortR - 16, p.Y - 9, 12, 18) : new Rect(p.X + PortR + 4, p.Y - 9, 12, 18);
            Txt(g, s, Bold, true, r, SystemColors.GrayText, Center);
        }

        // One color per kind of connection. Add an entry here when a new PortKind is added.
        static readonly Dictionary<PortKind, Color> PortColors = new Dictionary<PortKind, Color>
        {
            { PortKind.Audio, Color.FromRgb(40, 110, 210) },     // blue
            { PortKind.Text, Color.FromRgb(225, 125, 20) },      // orange
            { PortKind.Language, Color.FromRgb(160, 90, 210) },  // purple
            { PortKind.Binary, Color.FromRgb(57, 255, 20) },     // neon green when 1, dark green when 0 (BinColor)
            { PortKind.Video, Color.FromRgb(225, 70, 120) },     // pink
            { PortKind.Number, Color.FromRgb(240, 200, 40) },    // yellow
        };
        static Color PortColor(PortKind k) { Color c; return PortColors.TryGetValue(k, out c) ? c : SystemColors.ControlText; }

        // on/off: neon green for 1, dark green for 0
        static readonly Color BinOn = Color.FromRgb(57, 255, 20), BinOff = Color.FromRgb(18, 70, 28);
        static Color BinColor(bool on) { return on ? BinOn : BinOff; }

        static void DrawPort(DrawingContext g, Point p, PortKind kind, bool lit)
        {
            var c = PortColor(kind);
            if (kind == PortKind.Binary) c = BinColor(lit);
            else if (!lit) c = Color.FromRgb((byte)(c.R / 4 + 20), (byte)(c.G / 4 + 20), (byte)(c.B / 4 + 20));
            g.DrawEllipse(c.ToBrush(), PortOutline, p, PortR, PortR);
        }
        static readonly IPen PortOutline = SystemColors.ControlText.ToPen(1.5);

        void DrawParam(DrawingContext g, Param p, Rect r)
        {
            g.FillRectangle(SystemColors.Control.ToBrush(), r);
            if (p.Kind == ParamKind.Float)
                g.FillRectangle(SystemColors.GradientInactiveCaption.ToBrush(), new Rect(r.X, r.Y, r.Width * Math.Max(0, Math.Min(1, p.Norm)), r.Height));
            else if (p.Kind == ParamKind.Toggle && p.On)
                g.FillRectangle(SystemColors.GradientInactiveCaption.ToBrush(), r);
            var rr = new Rect(r.X + 5, r.Y, r.Width - 10, r.Height);
            if (p.Kind == ParamKind.Choice) Txt(g, p.Label + "  ▾", Small, false, rr, SystemColors.ControlText, Near);
            else if (p.Kind == ParamKind.Button) Txt(g, p.Name, Small, false, rr, SystemColors.ControlText, Center);
            else if (p.Kind == ParamKind.Text)
                Txt(g, p.Display().Replace("\r\n", " ").Replace('\n', ' '), Small, false, rr, p.Key.Length > 0 ? SystemColors.ControlText : SystemColors.GrayText, Near);
            else
            {
                string value = p.Display();
                if (p.Wired && p.Kind == ParamKind.Float && p.NumScale > 1)   // show what the wired number means
                    value += "  ← " + (p.LastIn < 0 ? "" : ((p.Min < 0 ? (short)p.LastIn : p.LastIn)).ToString()) + " " + p.NumUnit;
                Txt(g, value, Small, false, rr, SystemColors.ControlText, Far);
                double used = Text.Get(value, Small, false, SystemColors.ControlText, rr.Width, Far, false).WidthIncludingTrailingWhitespace;
                Txt(g, p.Name, Small, false, new Rect(rr.X, rr.Y, Math.Max(10, rr.Width - used - 6), rr.Height), SystemColors.ControlText, Near);
            }
        }

        // ---------------------------------------------------------------- mouse
        static bool Has(KeyModifiers m, KeyModifiers flag) { return (m & flag) != 0; }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            Focus();
            var pt = e.GetCurrentPoint(this);
            var screen = pt.Position;
            lastScreen = screen;
            var p = L(screen);
            mouse = p;
            if (Graph == null) return;
            var kind = pt.Properties.PointerUpdateKind;

            if (kind == PointerUpdateKind.RightButtonPressed) { RightClick(p); return; }
            if (kind == PointerUpdateKind.MiddleButtonPressed) { drag = DragKind.Pan; dragStart = screen; dragOrigin = pan; e.Pointer.Capture(this); return; }
            if (kind != PointerUpdateKind.LeftButtonPressed) return;
            if (e.ClickCount == 2) { DoubleClick(p); return; }
            e.Pointer.Capture(this);

            int fromPort;
            var outN = OutPortAt(p, out fromPort);
            if (outN != null) { drag = DragKind.Link; dragNode = outN; dragFromPort = fromPort; return; }

            int port;
            var inN = InPortAt(p, out port);
            if (inN != null)
            {   // grab an existing wire off this input and re-route it
                var l = Links().LastOrDefault(x => x.To == inN && x.Port == port);
                if (l != null) { Graph.Disconnect(l); drag = DragKind.Link; dragNode = l.From; dragFromPort = l.FromPort; Fire(); }
                return;
            }

            var n = NodeAt(p);
            bool ctrl = Has(e.KeyModifiers, KeyModifiers.Control), add = ctrl || Has(e.KeyModifiers, KeyModifiers.Shift);
            if (n == null)
            {   // left-drag on empty canvas: selection box (Shift/Ctrl adds to the selection)
                if (!add) selection.Clear();
                drag = DragKind.Box; boxStart = p; return;
            }

            if (ctrl && !n.Params.Where((prm, i) => ParamRect(n, i).Contains(p)).Any())
            {   // Ctrl+click: add / remove this node from the selection
                if (!selection.Remove(n)) selection.Add(n);
                InvalidateVisual(); return;
            }
            if (!selection.Contains(n)) { if (!add) selection.Clear(); selection.Add(n); }
            Graph.BringToFront(n);
            for (int i = 0; i < n.Params.Count; i++)
            {
                if (!ParamRect(n, i).Contains(p)) continue;
                var prm = n.Params[i];
                if (prm.Kind == ParamKind.Float) { drag = DragKind.Param; dragParam = prm; dragNode2 = n; dragStart = screen; dragNorm = prm.Norm; Cursor = SizeWE; }
                else if (prm.Kind == ParamKind.Toggle) { prm.On = !prm.On; if (prm.OnChanged != null) prm.OnChanged(); Fire(); }
                else if (prm.Kind == ParamKind.Button) { e.Pointer.Capture(null); if (prm.OnChanged != null) prm.OnChanged(); }
                else if (prm.Kind == ParamKind.Text) { e.Pointer.Capture(null); EditText(n, prm); }
                else { e.Pointer.Capture(null); ShowChoices(prm); }
                return;
            }
            // dragging a node moves everything that's selected
            drag = DragKind.Node; dragNode = n; dragStart = screen;
            dragOrigins.Clear(); foreach (var s in selection) dragOrigins[s] = new Point(s.X, s.Y);
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            var screen = e.GetPosition(this);
            lastScreen = screen;
            mouse = L(screen);
            double dx = (screen.X - dragStart.X) / zoom, dy = (screen.Y - dragStart.Y) / zoom;
            switch (drag)
            {
                case DragKind.Node: foreach (var kv in dragOrigins) { kv.Key.X = (float)(kv.Value.X + dx); kv.Key.Y = (float)(kv.Value.Y + dy); } break;
                case DragKind.Pan: pan = new Point(dragOrigin.X + dx, dragOrigin.Y + dy); break;
                case DragKind.Param:
                    double range = Has(e.KeyModifiers, KeyModifiers.Shift) ? 1500 : 200;
                    dragParam.Norm = dragNorm + (float)((screen.X - dragStart.X) / range);
                    if (dragParam.OnChanged != null) dragParam.OnChanged();
                    break;
            }
            if (drag != DragKind.None) InvalidateVisual();
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            e.Pointer.Capture(null);
            var p = L(e.GetPosition(this));
            if (drag == DragKind.Link && dragNode != null)
            {
                int port;
                var target = InPortAt(p, out port);
                if (target == null)
                {   // dropped on a node's body: pick the input that fits
                    target = NodeAt(p);
                    port = target == null ? 0 : PickPort(dragNode, dragFromPort, target);
                }
                if (target != null && Graph.Connect(dragNode, target, port, dragFromPort)) Fire();
                else if (target == null)
                {   // dropped on empty canvas: offer the nodes that can take this wire, and connect the one picked
                    var from = dragNode; int fp = dragFromPort;
                    drag = DragKind.None; dragNode = null;
                    ShowAddMenu(p, from, fp);
                    InvalidateVisual();
                    return;
                }
            }
            if (drag == DragKind.Box)
            {
                var box = BoxRect(boxStart, p);
                foreach (var n in Snapshot()) if (box.Intersects(RectOf(n))) selection.Add(n);
            }
            if (drag == DragKind.Param && dragParam != null && Math.Abs(e.GetPosition(this).X - dragStart.X) < 3 && dragNode2 != null)
            {   // a click on a number without dragging: type it in (after the double-click time, so double-click still resets)
                var prm = dragParam; var node = dragNode2;
                typeSoon.Stop();
                typeSoon.Tick -= typeTick;
                typeTick = delegate { typeSoon.Stop(); TypeValue(node, prm); };
                typeSoon.Tick += typeTick;
                typeSoon.Start();
            }
            if (drag == DragKind.Node || drag == DragKind.Param) Fire();
            drag = DragKind.None; dragNode = null; dragParam = null; dragNode2 = null;
            Cursor = Cursor.Default;
            InvalidateVisual();
        }

        readonly Avalonia.Threading.DispatcherTimer typeSoon = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        EventHandler typeTick;
        Node dragNode2;   // the node whose number is being dragged

        async void TypeValue(Node n, Param prm)
        {
            var text = await Ui.Prompt(Ui.OwnerOf(this), n.Title + ": " + prm.Name + (prm.Unit.Length > 0 ? " (" + prm.Unit + ")" : ""), prm.TypedText, "OK", false, true);
            if (text == null) return;
            if (!prm.SetTyped(text)) return;
            if (prm.OnChanged != null) prm.OnChanged();
            Fire(); InvalidateVisual();
        }

        // wire dropped on a node's body: use the first free input that fits, else the first that fits
        int PickPort(Node from, int fromPort, Node to)
        {
            var fitting = new[] { 0, 2, 3, 1 }.Concat(Enumerable.Range(Node.BitPort, 16)).Where(pt => Graph.Fits(from, to, pt, fromPort)).ToList();   // never a setting's pin: those only by dropping on the pin itself
            if (fitting.Count == 0) return 0;
            var used = Links().Where(l => l.To == to).Select(l => l.Port).ToList();
            foreach (var pt in fitting) if (!used.Contains(pt)) return pt;
            return fitting[0];
        }

        void DoubleClick(Point p)
        {
            typeSoon.Stop();   // a double-click resets the number instead of opening the typing box
            var n = NodeAt(p);
            if (n == null) return;
            for (int i = 0; i < n.Params.Count; i++)
                if (ParamRect(n, i).Contains(p) && n.Params[i].Kind == ParamKind.Float)
                {
                    n.Params[i].Value = n.Params[i].Default;
                    if (n.Params[i].OnChanged != null) n.Params[i].OnChanged();
                    Fire();
                }
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            if (Graph == null || e.Delta.Y == 0) return;
            e.Handled = true;
            var screen = e.GetPosition(this);
            var p = L(screen);
            var n = NodeAt(p);
            bool ctrl = Has(e.KeyModifiers, KeyModifiers.Control);
            if (n != null && !ctrl)
            {
                for (int i = 0; i < n.Params.Count; i++)
                {
                    var prm = n.Params[i];
                    if (ParamRect(n, i).Contains(p) && prm.Kind == ParamKind.Float)
                    {
                        float step = Has(e.KeyModifiers, KeyModifiers.Shift) ? 0.002f : 0.01f;
                        prm.Norm += Math.Sign(e.Delta.Y) * step;
                        if (prm.OnChanged != null) prm.OnChanged();
                        Fire(); return;
                    }
                }
                return;
            }
            // zoom around the cursor: keep the world point under it fixed
            double old = zoom;
            zoom = Math.Max(MinZoom, Math.Min(MaxZoom, zoom * (e.Delta.Y > 0 ? 1.12 : 1 / 1.12)));
            if (zoom == old) return;
            var world = new Point(screen.X / old - pan.X, screen.Y / old - pan.Y);
            pan = new Point(screen.X / zoom - world.X, screen.Y / zoom - world.Y);
            InvalidateVisual();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (Graph == null) return;
            bool ctrl = Has(e.KeyModifiers, KeyModifiers.Control), shift = Has(e.KeyModifiers, KeyModifiers.Shift);
            if (e.Key == Key.Delete && selection.Count > 0) { foreach (var n in selection.ToList()) Graph.Remove(n); selection.Clear(); Fire(); e.Handled = true; }
            else if (ctrl && e.Key == Key.Z && lastTidy != null) { UndoTidy(); e.Handled = true; }
            else if (ctrl && e.Key == Key.L) { TidyUp(); e.Handled = true; }
            else if (ctrl && e.Key == Key.A) { foreach (var n in Snapshot()) selection.Add(n); InvalidateVisual(); e.Handled = true; }
            else if (shift && e.Key == Key.A)
            {   // Shift+A: add menu at the mouse, like Blender
                ShowAddMenu(L(lastScreen), null, 0); e.Handled = true;
            }
            else if (ctrl && (e.Key == Key.D0 || e.Key == Key.NumPad0))
            {   // Ctrl+0: back to 100 %, keeping the centre where it is
                double w = Bounds.Width, h = Bounds.Height;
                var c = new Point(w / 2 / zoom - pan.X, h / 2 / zoom - pan.Y);
                zoom = 1; pan = new Point(w / 2 - c.X, h / 2 - c.Y); InvalidateVisual(); e.Handled = true;
            }
        }

        // ---------------------------------------------------------------- menus
        void RightClick(Point p)
        {
            var menu = new ContextMenu();
            var n = NodeAt(p);
            int port;
            var inN = InPortAt(p, out port);
            var link = LinkAt(p);
            if (link != null && n == null)
            {
                menu.Items.Add(Ui.Item("Remove connection", () => { Graph.Disconnect(link); Fire(); }));
            }
            else if (inN != null)
            {
                menu.Items.Add(Ui.Item("Disconnect inputs", () =>
                {
                    foreach (var l in Links().Where(x => x.To == inN && x.Port == port)) Graph.Disconnect(l);
                    Fire();
                }));
            }
            else if (n != null)
            {
                if (!selection.Contains(n)) { selection.Clear(); selection.Add(n); }
                menu.Items.Add(Ui.Item("Rename…", () => Rename(n)));
                if (selection.Any(x => x.IsControl)) menu.Items.Add(Ui.Item("Controls category…", () => SetCategory(n)));
                menu.Items.Add(Ui.Item("Reset settings", () =>
                {
                    foreach (var prm in n.Params) if (prm.Kind == ParamKind.Float || prm.Kind == ParamKind.Toggle) prm.Value = prm.Default;
                    n.Reset(); Fire();
                }));
                menu.Items.Add(Ui.Item("Disconnect", () =>
                {
                    foreach (var l in Links().Where(x => x.To == n || x.From == n)) Graph.Disconnect(l);
                    Fire();
                }));
                menu.Items.Add(Ui.Item("Duplicate", () =>
                {
                    var c = NodeTypes.Create(n.Type);
                    for (int i = 0; i < n.Params.Count; i++) c.Params[i].Load(n.Params[i].Save());
                    c.Loaded();
                    if (n.TitleCustom) { c.Title = n.Title; c.TitleCustom = true; }
                    c.Category = n.Category;
                    c.X = n.X + 30; c.Y = n.Y + 30; Graph.Add(c); selection.Clear(); selection.Add(c); Fire();
                }));
                menu.Items.Add(new Separator());
                menu.Items.Add(Ui.Item(selection.Count > 1 ? "Tidy " + selection.Count + " nodes (Ctrl+L)" : "Tidy layout (Ctrl+L)", TidyUp));
                if (lastTidy != null) menu.Items.Add(Ui.Item("Undo tidy (Ctrl+Z)", UndoTidy));
                menu.Items.Add(new Separator());
                if (selection.Count > 1)
                    menu.Items.Add(Ui.Item("Delete " + selection.Count + " nodes", () => { foreach (var x in selection.ToList()) Graph.Remove(x); selection.Clear(); Fire(); }));
                else
                    menu.Items.Add(Ui.Item("Delete", () => { Graph.Remove(n); selection.Remove(n); Fire(); }));
            }
            else
            {
                ShowAddMenu(p, null, 0);
                return;
            }
            menu.Open(this);
        }

        // ---------------------------------------------------------------- add menu (with search)
        // A search box above the node types, grouped by category; typing lists matching nodes from every group
        // (Enter adds the first). With a wire being dragged (from), only nodes that can take it are offered,
        // and the new node gets connected.
        void ShowAddMenu(Point at, Node from, int fromPort)
        {
            var world = new Point(at.X - pan.X, at.Y - pan.Y);
            // which node types fit the dragged wire (checked on a throwaway instance of each)
            var fits = new Dictionary<string, bool>();
            foreach (var e in NodeTypes.All)
            {
                if (from == null) { fits[e.Type] = true; continue; }
                try { var probe = NodeTypes.Create(e.Type); fits[e.Type] = new[] { 0, 2, 3, 1 }.Concat(Enumerable.Range(Node.BitPort, 16)).Any(pt => Graph.Fits(from, probe, pt, fromPort)); }
                catch { fits[e.Type] = false; }
            }
            var types = NodeTypes.All.Where(e => fits[e.Type]).ToList();

            var search = new TextBox { Width = 280, FontSize = Skin.FontSize, PlaceholderText = "Search…" };
            var list = new StackPanel();
            var scroll = new ScrollViewer { Content = list, MaxHeight = 420, Margin = new Thickness(0, 6, 0, 0), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            var panel = new StackPanel { Width = 280 };
            panel.Children.Add(search); panel.Children.Add(scroll);
            var fly = new Flyout { Content = panel, Placement = PlacementMode.Pointer };

            Action<NodeTypes.Entry> add = entry =>
            {
                fly.Hide();
                var nn = NodeTypes.Create(entry.Type);
                nn.X = (float)world.X; nn.Y = (float)world.Y;
                if (from != null) nn.X += 10;
                Graph.Add(nn); selection.Clear(); selection.Add(nn);
                if (from != null) Graph.Connect(from, nn, PickPort(from, fromPort, nn), fromPort);
                Fire(); InvalidateVisual(); Focus();
            };
            Func<NodeTypes.Entry, string, bool, Control> item = (entry, text, first) =>
            {
                var b = new Btn(text) { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, BorderThickness = new Thickness(0), MinHeight = 24, Padding = new Thickness(10, 3) };
                b.SetColors(Skin.Panel, Skin.Raised2);
                if (first) b.FontWeight = FontWeight.Bold;   // Enter adds this one
                var en = entry;
                b.Click += delegate { add(en); };
                return b;
            };
            var matches = new List<NodeTypes.Entry>();
            Action rebuild = () =>
            {
                list.Children.Clear();
                var words = (search.Text ?? "").ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                matches.Clear();
                if (words.Length == 0)
                {
                    foreach (var cat in NodeTypes.Categories)
                    {
                        var inCat = types.Where(x => x.Category == cat).ToList();
                        if (inCat.Count == 0) continue;
                        var head = Skin.Label(cat, Skin.Dim, Skin.SmallSize, true);
                        head.Margin = new Thickness(4, 8, 0, 2);
                        list.Children.Add(head);
                        foreach (var entry in inCat) list.Children.Add(item(entry, entry.Name, false));
                    }
                    if (types.Count == 0) list.Children.Add(Skin.Label("(no node takes this wire)", Skin.Dim));
                }
                else
                {
                    // every word must appear in the name, group or short id; names that start with the search come first
                    matches.AddRange(types.Where(x => words.All(w => (x.Name + " " + x.Category + " " + x.Type).ToLowerInvariant().Contains(w)))
                                          .OrderBy(x => x.Name.ToLowerInvariant().StartsWith(words[0]) ? 0 : 1).ThenBy(x => x.Name));
                    for (int i = 0; i < matches.Count; i++) list.Children.Add(item(matches[i], matches[i].Name + "   · " + matches[i].Category, i == 0));
                    if (matches.Count == 0) list.Children.Add(Skin.Label("(nothing matches)", Skin.Dim));
                }
            };
            search.TextChanged += delegate { rebuild(); };
            search.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter) { e.Handled = true; if (matches.Count > 0) add(matches[0]); }
                else if (e.Key == Key.Escape) { e.Handled = true; fly.Hide(); Focus(); }
            };
            rebuild();
            fly.Opened += delegate { search.Focus(); };
            fly.ShowAt(this, true);
        }

        // Rename a node; an empty name goes back to the default one.
        // Puts the selected controls into a category of the Controls page ("Planes", or "Planes/Fine tuning" for one inside another).
        async void SetCategory(Node n)
        {
            var nodes = selection.Where(x => x.IsControl).ToList();
            if (nodes.Count == 0) return;
            string now = (n.IsControl ? n : nodes[0]).Category;
            var text = await Ui.Prompt(Ui.OwnerOf(this), "Controls category  (inside another: Outer/Inner, empty: none)", now, "OK", false, true);
            if (text == null) return;
            text = Node.CleanCategory(text);
            foreach (var x in nodes) x.Category = text;
            Fire(); InvalidateVisual();
        }

        // Adds another layout's nodes and wires below the ones already here (the examples), selects them and
        // scrolls to them. The nodes start at once if the engine is running.
        // Tidy: the selected nodes if more than one is selected, otherwise all of them
        Dictionary<Node, float[]> lastTidy;
        public void TidyUp()
        {
            if (Graph == null) return;
            var which = selection.Count > 1 ? selection.ToList() : Snapshot();
            if (which.Count == 0) return;
            lastTidy = Tidy.Arrange(Graph, which, NodeW, n => (float)HeightOf(n));
            if (selection.Count <= 1) pan = new Point(40 - which.Min(n => n.X), 40 - which.Min(n => n.Y));
            Fire(); InvalidateVisual();
        }
        public void UndoTidy()
        {
            if (lastTidy == null) return;
            foreach (var kv in lastTidy) { kv.Key.X = kv.Value[0]; kv.Key.Y = kv.Value[1]; }
            lastTidy = null;
            Fire(); InvalidateVisual();
        }

        public void AddLayout(Graph other)
        {
            List<Node> mine = Snapshot(), theirs;
            List<Link> wires;
            lock (other.Lock) { theirs = other.Nodes.ToList(); wires = other.Links.ToList(); }
            if (theirs.Count == 0) return;
            float left = theirs.Min(n => n.X), top = theirs.Min(n => n.Y);
            float dx = (mine.Count > 0 ? mine.Min(n => n.X) : 0) - left;
            float dy = (mine.Count > 0 ? (float)mine.Max(n => n.Y + HeightOf(n)) + 120 : 0) - top;
            selection.Clear();
            foreach (var n in theirs) { n.Id = 0; n.X += dx; n.Y += dy; Graph.Add(n); selection.Add(n); }
            foreach (var l in wires) Graph.Connect(l.From, l.To, l.Port, l.FromPort);
            pan = new Point(40 - (left + dx), 40 - (top + dy));
            Fire(); InvalidateVisual();
        }

        public async void Rename(Node n)
        {
            var name = await Ui.Prompt(Ui.OwnerOf(this), "Rename", n.Title, "Rename", false, true);
            if (name == null) return;
            name = name.Trim();
            var entry = NodeTypes.All.FirstOrDefault(x => x.Type == n.Type);
            if (name.Length == 0 && entry != null) { n.Title = entry.Name; n.TitleCustom = false; }
            else if (name.Length > 0) { n.Title = name; n.TitleCustom = true; }
            Fire(); InvalidateVisual();
        }

        // Text parameter: small dialog with a multi-line box. OK stores the text and runs OnChanged.
        async void EditText(Node n, Param p)
        {
            // Enter = OK (notes: Enter = new line)
            var text = await Ui.Prompt(Ui.OwnerOf(this), n.Title + ": " + p.Name, p.Key, p.Label2 ?? "OK", true, !p.Lines);
            if (text == null) return;
            p.Key = text;
            if (p.OnChanged != null) p.OnChanged();
            Fire();
        }

        void ShowChoices(Param p)
        {
            var menu = new ContextMenu();
            List<Option> opts;
            try { opts = p.Options(); } catch { opts = new List<Option>(); }
            if (opts.Count == 0) menu.Items.Add(Ui.Item("(nothing found)", null, false));
            foreach (var o in opts)
            {
                var opt = o;
                var item = Ui.Item(opt.Label, () =>
                {
                    p.Key = opt.Key; p.Label = opt.Label;
                    if (p.OnChanged != null) p.OnChanged();
                    Fire();
                });
                if (opt.Key == p.Key) { item.ToggleType = MenuItemToggleType.Radio; item.IsChecked = true; }
                menu.Items.Add(item);
            }
            menu.Open(this);
        }
    }
}
