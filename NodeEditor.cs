// Node canvas: drag nodes, wire outputs to inputs, tweak parameters inline, zoom with Ctrl + wheel
// (or the wheel over empty canvas). Colors come from Theme.cs (dark).
//
// Coordinates: node X/Y are world units. "Layout" space = world + pan (unzoomed); the screen is layout × zoom.
// All drawing happens in layout space under a scale transform, and mouse positions are converted with L().
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace AppToMic
{
    class NodeEditor : Control
    {
        public Graph Graph;
        public event Action Changed;

        const int NodeW = 220, HeaderH = 24, MeterH = 5, RowH = 22, StatusH = 20, PortR = 6, PortHit = 12, BitH = 18;
        const float MinZoom = 0.3f, MaxZoom = 2.5f;
        PointF pan = new PointF(30, 30);
        float zoom = 1f;
        readonly HashSet<Node> selection = new HashSet<Node>();
        readonly Dictionary<Node, PointF> dragOrigins = new Dictionary<Node, PointF>();
        PointF boxStart;
        enum DragKind { None, Node, Link, Param, Pan, Box }
        DragKind drag;
        Node dragNode; Param dragParam; int dragFromPort;
        Point dragStart; PointF mouse, dragOrigin; float dragNorm;
        readonly Dictionary<Node, float> meters = new Dictionary<Node, float>();
        readonly Timer timer = new Timer { Interval = 33 };
        readonly Font small, bold;

        public NodeEditor()
        {
            typeSoon = new Timer();
            typeSoon.Tick += delegate { TypeValue(); };
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            BackColor = SystemColors.AppWorkspace;
            small = new Font("Segoe UI", 8.5f);
            bold = new Font("Segoe UI", 9f, FontStyle.Bold);
            timer.Tick += delegate { Invalidate(); };
            timer.Start();
        }

        void Fire() { if (Changed != null) Changed(); }

        List<Node> Snapshot() { lock (Graph.Lock) return Graph.Nodes.ToList(); }
        List<Link> Links() { lock (Graph.Lock) return Graph.Links.ToList(); }

        PointF L(Point screen) { return new PointF(screen.X / zoom, screen.Y / zoom); }

        // ---------------------------------------------------------------- geometry (layout space)
        int HeightOf(Node n)
        {
            var note = n as NoteNode;
            if (note != null) return HeaderH + 8 + NoteTextHeight(note) + 8;
            return HeaderH + MeterH + 4 + PortRow(n) + n.Params.Count * RowH + BitRows(n) * BitH + StatusH;
        }

        static int BitRows(Node n) { return Math.Max(n.BitIns, n.BitOuts); }

        // nodes with a language or "B" input get a row of their own for it, so the settings' number pins don't collide with it
        static int PortRow(Node n) { return n.LangIn || n.In2 ? RowH : 0; }

        // the 16 bit pins sit below the settings, one per row, bit 0 (1) at the top
        float BitY(Node n, int bit) { return RectOf(n).Top + HeaderH + MeterH + 4 + PortRow(n) + n.Params.Count * RowH + (bit + 0.5f) * BitH; }

        // notes: the wrapped text decides the height
        static readonly Graphics measure = Graphics.FromImage(new Bitmap(1, 1));
        int NoteTextHeight(NoteNode n)
        {
            string s = n.Note.Key.Length > 0 ? n.Note.Key : n.Note.Label;
            lock (measure) return Math.Max(RowH, (int)Math.Ceiling(measure.MeasureString(s, Font, NodeW - 16).Height));
        }
        RectangleF RectOf(Node n) { return new RectangleF(n.X + pan.X, n.Y + pan.Y, NodeW, HeightOf(n)); }
        PointF InPort(Node n, int port)
        {
            var r = RectOf(n);
            if (port >= Node.SetPort) { var pr = ParamRect(n, port - Node.SetPort); return new PointF(r.Left, pr.Top + pr.Height / 2); }
            if (port >= Node.BitPort) return new PointF(r.Left, BitY(n, port - Node.BitPort));
            // port 0 sits on the header; the language input (1) and the second input "B" (2) on the first row
            if (port == 3) return new PointF(r.Left, r.Bottom - StatusH / 2f);   // the "on" input sits by the status line
            return port != 0 ? new PointF(r.Left, r.Top + HeaderH + MeterH + 4 + RowH / 2f) : new PointF(r.Left, r.Top + HeaderH / 2f);
        }
        PointF OutPort(Node n, int fromPort = 0)
        {
            var r = RectOf(n);
            if (fromPort >= Node.BitPort) return new PointF(r.Right, BitY(n, fromPort - Node.BitPort));
            return fromPort == 1 ? new PointF(r.Right, r.Top + HeaderH + MeterH + 4 + RowH / 2f) : new PointF(r.Right, r.Top + HeaderH / 2f);
        }
        RectangleF ParamRect(Node n, int i)
        {
            var r = RectOf(n);
            if (n is NoteNode) return new RectangleF(r.Left + 4, r.Top + HeaderH + 4, NodeW - 8, r.Height - HeaderH - 8);   // the whole text: click to edit
            return new RectangleF(r.Left + 6, r.Top + HeaderH + MeterH + 4 + PortRow(n) + i * RowH, NodeW - 12, RowH - 3);
        }

        static RectangleF BoxRect(PointF a, PointF b)
        {
            return RectangleF.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
        }

        static float Dist(PointF a, PointF b) { float dx = a.X - b.X, dy = a.Y - b.Y; return (float)Math.Sqrt(dx * dx + dy * dy); }
        static PointF LinkMid(PointF a, PointF b) { return new PointF((a.X + b.X) / 2, (a.Y + b.Y) / 2); }

        Node NodeAt(PointF p)
        {
            var nodes = Snapshot();
            for (int i = nodes.Count - 1; i >= 0; i--) if (RectOf(nodes[i]).Contains(p)) return nodes[i];
            return null;
        }

        // input port under p: returns the node and which input (0 main, 1 language)
        Node InPortAt(PointF p, out int port)
        {
            var nodes = Snapshot();
            for (int i = nodes.Count - 1; i >= 0; i--)
            {
                var n = nodes[i];
                for (int b = 0; b < n.BitIns; b++) if (Dist(InPort(n, Node.BitPort + b), p) <= BitH / 2f) { port = Node.BitPort + b; return n; }
                for (int k = 0; k < n.Params.Count; k++)
                    if (n.Params[k].Wireable && Dist(InPort(n, Node.SetPort + k), p) <= 8) { port = Node.SetPort + k; return n; }
                if (n.LangIn && Dist(InPort(n, 1), p) <= PortHit) { port = 1; return n; }
                if (n.In2 && Dist(InPort(n, 2), p) <= PortHit) { port = 2; return n; }
                if (n.HasEnable && Dist(InPort(n, 3), p) <= PortHit) { port = 3; return n; }
                if (n.HasInput && Dist(InPort(n, 0), p) <= PortHit) { port = 0; return n; }
            }
            port = 0; return null;
        }

        Node OutPortAt(PointF p, out int fromPort)
        {
            var nodes = Snapshot();
            for (int i = nodes.Count - 1; i >= 0; i--)
            {
                var n = nodes[i];
                for (int b = 0; b < n.BitOuts; b++) if (Dist(OutPort(n, Node.BitPort + b), p) <= BitH / 2f) { fromPort = Node.BitPort + b; return n; }
                if (n.Out2 && Dist(OutPort(n, 1), p) <= PortHit) { fromPort = 1; return n; }
                if (n.HasOutput && Dist(OutPort(n, 0), p) <= PortHit) { fromPort = 0; return n; }
            }
            fromPort = 0; return null;
        }

        Link LinkAt(PointF p) { return Links().FirstOrDefault(l => Dist(LinkMid(OutPort(l.From, l.FromPort), InPort(l.To, l.Port)), p) <= 12); }

        // ---------------------------------------------------------------- text (DrawString so it follows the zoom)
        static readonly StringFormat Near = Fmt(StringAlignment.Near), Far = Fmt(StringAlignment.Far), Center = Fmt(StringAlignment.Center);
        static StringFormat Fmt(StringAlignment a)
        {
            return new StringFormat(StringFormatFlags.NoWrap) { Alignment = a, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };
        }
        static void Txt(Graphics g, string s, Font f, RectangleF r, Color c, StringFormat fmt) { g.DrawString(s, f, c.ToBrush(), r, fmt); }

        // ---------------------------------------------------------------- painting
        // If drawing ever fails, skip that one picture and say so: an error that leaves OnPaint makes Windows Forms
        // replace the whole canvas with a red X until the app is restarted.
        protected override void OnPaint(PaintEventArgs e)
        {
            try { DrawCanvas(e.Graphics); }
            catch (Exception ex)
            {
                try { e.Graphics.ResetTransform(); e.Graphics.DrawString("Drawing problem: " + ex.Message, Font, Brushes.OrangeRed, 8, 8); } catch { }
            }
        }

        void DrawCanvas(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            if (Graph == null) return;
            var nodes = Snapshot();

            if (nodes.Count == 0)
                Txt(g, "Right-click anywhere to add a node.", Font, ClientRectangle, SystemColors.ControlLightLight, Center);

            g.ScaleTransform(zoom, zoom);
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            foreach (var l in Links())
            {
                var kindL = l.From.KindOut(l.FromPort);
                var col = kindL == PortKind.Binary ? BinColor(Graph.BinOf(l)) : PortColor(kindL);
                PointF a = OutPort(l.From, l.FromPort), b = InPort(l.To, l.Port);
                float glow = Glow(l.Active, now);
                if (glow > 0)   // something just passed along this wire: a soft halo, fading out
                    using (var halo = new Pen(Color.FromArgb((int)(110 * glow), col), 8f)) DrawLink(g, halo, a, b, false);
                using (var pen = new Pen(glow > 0 ? Mix(col, Color.White, 0.45f * glow) : col, 2f + glow)) DrawLink(g, pen, a, b, true);
                if (glow > 0) DrawFlow(g, l, col, a, b, glow, now);
            }
            if (drag == DragKind.Link && dragNode != null)
                using (var pen = new Pen(PortColor(dragNode.KindOut(dragFromPort)), 2f)) DrawLink(g, pen, OutPort(dragNode, dragFromPort), mouse, false);

            foreach (var n in nodes) DrawNode(g, n);
            if (drag == DragKind.Box)
            {
                var b = BoxRect(boxStart, mouse);
                using (var fill = new SolidBrush(Color.FromArgb(40, SystemColors.Highlight))) g.FillRectangle(fill, b);
                using (var pen = new Pen(SystemColors.Highlight, 1f / zoom)) g.DrawRectangle(pen, b.X, b.Y, b.Width, b.Height);
            }
            g.ResetTransform();

            if (Math.Abs(zoom - 1) > 0.01f)
                Txt(g, Math.Round(zoom * 100) + "%", small, new RectangleF(Width - 70, Height - 22, 62, 18), SystemColors.GrayText, Far);
        }

        // Which way it's going: streams (audio, video) get dashes running from the sender to the receiver;
        // single messages (on/off, language, text) send one bright pulse along the wire.
        static void DrawFlow(Graphics g, Link l, Color col, PointF a, PointF b, float glow, long now)
        {
            var kind = l.From.KindOut(l.FromPort);
            double freq = System.Diagnostics.Stopwatch.Frequency;
            var bright = Mix(col, Color.White, 0.7f);
            if (kind == PortKind.Audio || kind == PortKind.Video)
            {
                using (var dp = new Pen(Color.FromArgb((int)(255 * glow), bright), 3f))
                {
                    dp.DashPattern = new[] { 1.5f, 3f };                       // in pen widths: 4.5 px dash, 9 px gap
                    double t = now / freq;
                    dp.DashOffset = (float)(-((t * 20) % 4.5));                 // shrinking offset moves the dashes forward, ~60 px/s
                    DrawLink(g, dp, a, b, false);
                }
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
                float r = 5f - i;
                using (var br = new SolidBrush(Color.FromArgb((int)(255 * (1 - i * 0.25f)), bright))) g.FillEllipse(br, p.X - r, p.Y - r, 2 * r, 2 * r);
            }
        }

        // a point along a wire (same curve as DrawLink), u from 0 (sender) to 1 (receiver)
        static PointF BezierAt(PointF a, PointF b, float u)
        {
            float dx = Math.Max(40, Math.Abs(b.X - a.X) / 2);
            PointF p1 = new PointF(a.X + dx, a.Y), p2 = new PointF(b.X - dx, b.Y);
            float v = 1 - u;
            float c0 = v * v * v, c1 = 3 * v * v * u, c2 = 3 * v * u * u, c3 = u * u * u;
            return new PointF(c0 * a.X + c1 * p1.X + c2 * p2.X + c3 * b.X, c0 * a.Y + c1 * p1.Y + c2 * p2.Y + c3 * b.Y);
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
            return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }

        static void DrawLink(Graphics g, Pen pen, PointF a, PointF b, bool handle)
        {
            float dx = Math.Max(40, Math.Abs(b.X - a.X) / 2);
            g.DrawBezier(pen, a, new PointF(a.X + dx, a.Y), new PointF(b.X - dx, b.Y), b);
            if (handle)
            {
                var m = LinkMid(a, b);
                g.FillEllipse(SystemColors.Window.ToBrush(), m.X - 4, m.Y - 4, 8, 8);
                g.DrawEllipse(SystemColors.ControlText.ToPen(), m.X - 4, m.Y - 4, 8, 8);
            }
        }

        void DrawNode(Graphics g, Node n)
        {
            var r = RectOf(n);
            bool sel = selection.Contains(n);
            var note = n as NoteNode;
            if (note != null)
            {
                g.FillRectangle(SystemColors.Window.ToBrush(), r);
                var nh = new RectangleF(r.X, r.Y, r.Width, HeaderH);
                g.FillRectangle((sel ? SystemColors.Highlight : SystemColors.Control).ToBrush(), nh);
                Txt(g, n.Title, bold, new RectangleF(r.X + 10, r.Y, r.Width - 20, HeaderH), sel ? SystemColors.HighlightText : SystemColors.ControlText, Near);
                bool empty = note.Note.Key.Length == 0;
                using (var br = new SolidBrush(empty ? SystemColors.GrayText : SystemColors.ControlText))
                    g.DrawString(empty ? note.Note.Label : note.Note.Key, Font, br, new RectangleF(r.X + 8, r.Y + HeaderH + 8, NodeW - 16, r.Height - HeaderH - 8));
                g.DrawRectangle(sel ? new Pen(SystemColors.Highlight, 2) : SystemColors.ControlDark.ToPen(), r.X, r.Y, r.Width, r.Height);
                return;
            }
            if (n.Category.Length > 0)   // its place on the Controls page, above the node
                Txt(g, "▸ " + n.Category, small, new RectangleF(r.X + 2, r.Y - 16, r.Width - 4, 15), SystemColors.GrayText, Near);
            g.FillRectangle(SystemColors.Window.ToBrush(), r);
            var header = new RectangleF(r.X, r.Y, r.Width, HeaderH);
            g.FillRectangle((sel ? SystemColors.Highlight : SystemColors.Control).ToBrush(), header);
            Txt(g, n.Title, bold, new RectangleF(r.X + 10, r.Y, r.Width - 20, HeaderH), sel ? SystemColors.HighlightText : SystemColors.ControlText, Near);

            // level meter
            float pk = n.Peak; n.Peak = 0;
            float shown; meters.TryGetValue(n, out shown);
            shown = Math.Max(Math.Min(pk, 1.2f), shown * 0.85f); meters[n] = shown;
            var mr = new RectangleF(r.X, r.Y + HeaderH, r.Width, MeterH);
            g.FillRectangle(SystemColors.ControlLight.ToBrush(), mr);
            float lvl = Math.Min(1f, (float)Math.Sqrt(shown));
            g.FillRectangle((shown >= 1f ? SystemColors.ControlText : SystemColors.Highlight).ToBrush(), mr.X, mr.Y, mr.Width * lvl, mr.Height);

            for (int i = 0; i < n.Params.Count; i++) DrawParam(g, n.Params[i], ParamRect(n, i));

            var st = n.Status;
            if (!string.IsNullOrEmpty(st))
                Txt(g, st, small, new RectangleF(r.X + (n.HasEnable ? 14 : 8), r.Bottom - StatusH, r.Width - (n.HasEnable ? 22 : 16), StatusH - 2), n.Error != null ? Theme.Bad : SystemColors.GrayText, Near);

            g.DrawRectangle(sel ? new Pen(SystemColors.Highlight, 2) : SystemColors.ControlDark.ToPen(), r.X, r.Y, r.Width, r.Height);
            float glow = Glow(n.Active, System.Diagnostics.Stopwatch.GetTimestamp());
            if (glow > 0)   // something just went in or out of this node
                using (var gp = new Pen(Color.FromArgb((int)(200 * glow), PortColor(n.HasOutput ? n.OutKind : n.InKind)), 2.5f))
                    g.DrawRectangle(gp, r.X - 2, r.Y - 2, r.Width + 4, r.Height + 4);

            // binary dots are bright when on, dim when off
            if (n.HasInput) DrawPort(g, InPort(n, 0), n.InKind, n.InKind != PortKind.Binary || n.BinIn);
            if (n.LangIn) DrawPort(g, InPort(n, 1), PortKind.Language, true);
            if (n.In2) DrawPort(g, InPort(n, 2), n.KindIn2, n.KindIn2 != PortKind.Binary || n.BinIn2);
            if (n.HasEnable)
            {
                DrawPort(g, InPort(n, 3), PortKind.Binary, n.Enabled);
                if (!n.Enabled) Txt(g, !n.BypassWhenOff ? "OFF" : n.IsSource ? "OFF (muted)" : "OFF (bypassed)", small, new RectangleF(r.X + 8, r.Bottom - StatusH, r.Width - 16, StatusH - 2), Theme.Warn, Far);
            }
            if (n.HasOutput) DrawPort(g, OutPort(n), n.OutKind, n.OutKind != PortKind.Binary || n.Bin);
            if (n.Out2) DrawPort(g, OutPort(n, 1), n.Out2Kind, n.Out2Kind != PortKind.Binary || n.Bin2);
            // A / B labels next to doubled ports
            if (n.In2) { PortLabel(g, "A", InPort(n, 0), true); PortLabel(g, "B", InPort(n, 2), true); }
            if (n.Out2 && n.Out2Kind == n.OutKind) { PortLabel(g, "A", OutPort(n, 0), false); PortLabel(g, "B", OutPort(n, 1), false); }
            // a small number pin by each setting that a number can drive; a driven setting gets a yellow edge
            var numCol = PortColor(PortKind.Number);
            for (int i = 0; i < n.Params.Count; i++)
            {
                var prm = n.Params[i];
                if (!prm.Wireable) continue;
                var pr = ParamRect(n, i);
                var at = InPort(n, Node.SetPort + i);
                if (prm.Wired)
                {
                    using (var b = new SolidBrush(numCol)) { g.FillRectangle(b, pr.X, pr.Y, 3, pr.Height); g.FillEllipse(b, at.X - 4.5f, at.Y - 4.5f, 9, 9); }
                    using (var pen = new Pen(SystemColors.ControlText, 1.5f)) g.DrawEllipse(pen, at.X - 4.5f, at.Y - 4.5f, 9, 9);
                }
                else
                {
                    using (var b = new SolidBrush(SystemColors.Window)) g.FillEllipse(b, at.X - 3.5f, at.Y - 3.5f, 7, 7);
                    using (var pen = new Pen(Color.FromArgb(150, numCol), 1.5f)) g.DrawEllipse(pen, at.X - 3.5f, at.Y - 3.5f, 7, 7);
                }
            }
            if (n.LangIn || n.In2)
                Txt(g, n.LangIn && n.In2 ? "language · B" : n.LangIn ? "language" : "B", small,
                    new RectangleF(r.X + 14, r.Top + HeaderH + MeterH + 4, r.Width - 28, RowH - 3), SystemColors.GrayText, Near);
            // bit pins: a row each, labelled with the bit's value
            for (int b = 0; b < BitRows(n); b++)
            {
                bool on = b < n.BitIns ? n.BitIn[b] : n.BitOut[b];
                float y = BitY(n, b);
                var row = new RectangleF(r.X + 14, y - BitH / 2f, r.Width - 28, BitH);
                Txt(g, "bit " + b + "  (" + (1 << b) + ")", small, row, on ? SystemColors.ControlText : SystemColors.GrayText, b < n.BitIns ? Near : Far);
                if (b < n.BitIns) DrawPort(g, InPort(n, Node.BitPort + b), PortKind.Binary, n.BitIn[b]);
                if (b < n.BitOuts) DrawPort(g, OutPort(n, Node.BitPort + b), PortKind.Binary, n.BitOut[b]);
            }
        }

        void PortLabel(Graphics g, string s, PointF p, bool left)
        {
            var r = left ? new RectangleF(p.X - PortR - 16, p.Y - 9, 12, 18) : new RectangleF(p.X + PortR + 4, p.Y - 9, 12, 18);
            Txt(g, s, bold, r, SystemColors.GrayText, Center);
        }

        // One color per kind of connection. Add an entry here when a new PortKind is added.
        static readonly Dictionary<PortKind, Color> PortColors = new Dictionary<PortKind, Color>
        {
            { PortKind.Audio, Color.FromArgb(40, 110, 210) },     // blue
            { PortKind.Text, Color.FromArgb(225, 125, 20) },      // orange
            { PortKind.Language, Color.FromArgb(160, 90, 210) },  // purple
            { PortKind.Binary, Color.FromArgb(57, 255, 20) },     // neon green when 1, dark green when 0 (BinColor)
            { PortKind.Video, Color.FromArgb(225, 70, 120) },     // pink
            { PortKind.Number, Color.FromArgb(240, 200, 40) },    // yellow
        };
        static Color PortColor(PortKind k) { Color c; return PortColors.TryGetValue(k, out c) ? c : SystemColors.ControlText; }

        // on/off: neon green for 1, dark green for 0
        static readonly Color BinOn = Color.FromArgb(57, 255, 20), BinOff = Color.FromArgb(18, 70, 28);
        static Color BinColor(bool on) { return on ? BinOn : BinOff; }

        static void DrawPort(Graphics g, PointF p, PortKind kind, bool lit)
        {
            var c = PortColor(kind);
            if (kind == PortKind.Binary) c = BinColor(lit);
            else if (!lit) c = Color.FromArgb(c.R / 4 + 20, c.G / 4 + 20, c.B / 4 + 20);
            using (var b = new SolidBrush(c)) g.FillEllipse(b, p.X - PortR, p.Y - PortR, PortR * 2, PortR * 2);
            using (var pen = new Pen(SystemColors.ControlText, 1.5f)) g.DrawEllipse(pen, p.X - PortR, p.Y - PortR, PortR * 2, PortR * 2);
        }

        void DrawParam(Graphics g, Param p, RectangleF r)
        {
            g.FillRectangle(SystemColors.Control.ToBrush(), r);
            if (p.Kind == ParamKind.Float)
                g.FillRectangle(SystemColors.GradientInactiveCaption.ToBrush(), r.X, r.Y, r.Width * p.Norm, r.Height);
            else if (p.Kind == ParamKind.Toggle && p.On)
                g.FillRectangle(SystemColors.GradientInactiveCaption.ToBrush(), r);
            var rr = new RectangleF(r.X + 5, r.Y, r.Width - 10, r.Height);
            if (p.Kind == ParamKind.Choice) Txt(g, p.Label + "  ▾", small, rr, SystemColors.ControlText, Near);
            else if (p.Kind == ParamKind.Button) Txt(g, p.Name, small, rr, SystemColors.ControlText, Center);
            else if (p.Kind == ParamKind.Text)
                Txt(g, p.Display().Replace("\r\n", " "), small, rr, p.Key.Length > 0 ? SystemColors.ControlText : SystemColors.GrayText, Near);
            else
            {
                string value = p.Display();
                if (p.Wired && p.Kind == ParamKind.Float && p.NumScale > 1)   // show what the wired number means
                    value += "  ← " + (p.LastIn < 0 ? "" : ((p.Min < 0 ? (short)p.LastIn : p.LastIn)).ToString()) + " " + p.NumUnit;
                Txt(g, p.Name, small, rr, SystemColors.ControlText, Near);
                Txt(g, value, small, rr, SystemColors.ControlText, Far);
            }
        }

        // ---------------------------------------------------------------- mouse
        protected override void OnMouseDown(MouseEventArgs e)
        {
            Focus();
            var p = L(e.Location);
            mouse = p;
            if (Graph == null) return;

            if (e.Button == MouseButtons.Right) { RightClick(p, e.Location); return; }
            if (e.Button == MouseButtons.Middle) { drag = DragKind.Pan; dragStart = e.Location; dragOrigin = pan; return; }
            if (e.Button != MouseButtons.Left) return;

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
            bool add = (ModifierKeys & (Keys.Control | Keys.Shift)) != 0;
            if (n == null)
            {   // left-drag on empty canvas: selection box (Shift/Ctrl adds to the selection)
                if (!add) selection.Clear();
                drag = DragKind.Box; boxStart = p; return;
            }

            if ((ModifierKeys & Keys.Control) != 0 && !n.Params.Where((prm, i) => ParamRect(n, i).Contains(p)).Any())
            {   // Ctrl+click: add / remove this node from the selection
                if (!selection.Remove(n)) selection.Add(n);
                Invalidate(); return;
            }
            if (!selection.Contains(n)) { if (!add) selection.Clear(); selection.Add(n); }
            Graph.BringToFront(n);
            for (int i = 0; i < n.Params.Count; i++)
            {
                if (!ParamRect(n, i).Contains(p)) continue;
                var prm = n.Params[i];
                if (prm.Kind == ParamKind.Float) { drag = DragKind.Param; dragParam = prm; dragNode2 = n; dragStart = e.Location; dragNorm = prm.Norm; Cursor = Cursors.SizeWE; }
                else if (prm.Kind == ParamKind.Toggle) { prm.On = !prm.On; if (prm.OnChanged != null) prm.OnChanged(); Fire(); }
                else if (prm.Kind == ParamKind.Button) { if (prm.OnChanged != null) prm.OnChanged(); }
                else if (prm.Kind == ParamKind.Text) EditText(n, prm);
                else ShowChoices(prm, e.Location);
                return;
            }
            // dragging a node moves everything that's selected
            drag = DragKind.Node; dragNode = n; dragStart = e.Location;
            dragOrigins.Clear(); foreach (var s in selection) dragOrigins[s] = new PointF(s.X, s.Y);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            mouse = L(e.Location);
            float dx = (e.X - dragStart.X) / zoom, dy = (e.Y - dragStart.Y) / zoom;
            switch (drag)
            {
                case DragKind.Node: foreach (var kv in dragOrigins) { kv.Key.X = kv.Value.X + dx; kv.Key.Y = kv.Value.Y + dy; } break;
                case DragKind.Pan: pan = new PointF(dragOrigin.X + dx, dragOrigin.Y + dy); break;
                case DragKind.Param:
                    float range = (ModifierKeys & Keys.Shift) != 0 ? 1500f : 200f;
                    dragParam.Norm = dragNorm + (e.X - dragStart.X) / range;
                    if (dragParam.OnChanged != null) dragParam.OnChanged();
                    break;
            }
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            var p = L(e.Location);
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
                    ShowAddMenu(p, e.Location, from, fp);
                    Invalidate();
                    return;
                }
            }
            if (drag == DragKind.Box)
            {
                var box = BoxRect(boxStart, p);
                foreach (var n in Snapshot()) if (box.IntersectsWith(RectOf(n))) selection.Add(n);
            }
            if (drag == DragKind.Param && dragParam != null && Math.Abs(e.Location.X - dragStart.X) < 3 && dragNode2 != null)
            {   // a click on a number without dragging: type it in (after the double-click time, so double-click still resets)
                typeNode = dragNode2; typeParam = dragParam;
                typeSoon.Stop(); typeSoon.Interval = SystemInformation.DoubleClickTime; typeSoon.Start();
            }
            if (drag == DragKind.Node || drag == DragKind.Param) Fire();
            drag = DragKind.None; dragNode = null; dragParam = null; dragNode2 = null;
            Cursor = Cursors.Default;
            Invalidate();
        }

        Timer typeSoon;
        Node dragNode2, typeNode;   // the node whose number is being dragged / is about to be typed in
        Param typeParam;

        void TypeValue()
        {
            typeSoon.Stop();
            var n = typeNode; var prm = typeParam;
            if (n == null || prm == null) return;
            var text = Theme.Prompt(FindForm(), n.Title + ": " + prm.Name + (prm.Unit.Length > 0 ? " (" + prm.Unit + ")" : ""), prm.TypedText, "OK");
            if (text == null || !prm.SetTyped(text)) return;
            if (prm.OnChanged != null) prm.OnChanged();
            Fire(); Invalidate();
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

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            if (typeSoon != null) typeSoon.Stop();   // a double-click resets the number instead of opening the typing box
            var p = L(e.Location);
            var n = NodeAt(p);
            if (n == null) return;
            for (int i = 0; i < n.Params.Count; i++)
                if (ParamRect(n, i).Contains(p) && n.Params[i].Kind == ParamKind.Float)
                { n.Params[i].Value = n.Params[i].Default; Fire(); }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            var p = L(e.Location);
            var n = NodeAt(p);
            bool ctrl = (ModifierKeys & Keys.Control) != 0;
            if (n != null && !ctrl)
            {
                for (int i = 0; i < n.Params.Count; i++)
                {
                    var prm = n.Params[i];
                    if (ParamRect(n, i).Contains(p) && prm.Kind == ParamKind.Float)
                    {
                        float step = (ModifierKeys & Keys.Shift) != 0 ? 0.002f : 0.01f;
                        prm.Norm += Math.Sign(e.Delta) * step; Fire(); return;
                    }
                }
                if (!ctrl) return;
            }
            // zoom around the cursor: keep the world point under it fixed
            float old = zoom;
            zoom = Math.Max(MinZoom, Math.Min(MaxZoom, zoom * (e.Delta > 0 ? 1.12f : 1 / 1.12f)));
            if (zoom == old) return;
            var world = new PointF(e.X / old - pan.X, e.Y / old - pan.Y);
            pan = new PointF(e.X / zoom - world.X, e.Y / zoom - world.Y);
            Invalidate();
        }

        protected override bool IsInputKey(Keys k) { return k == Keys.Delete || base.IsInputKey(k); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Delete && selection.Count > 0) { foreach (var n in selection.ToList()) Graph.Remove(n); selection.Clear(); Fire(); }
            else if (e.Control && e.KeyCode == Keys.Z && lastTidy != null) UndoTidy();
            else if (e.Control && e.KeyCode == Keys.L) TidyUp();
            else if (e.Control && e.KeyCode == Keys.A) { foreach (var n in Snapshot()) selection.Add(n); Invalidate(); }
            else if (e.Shift && e.KeyCode == Keys.A)
            {   // Shift+A: add menu at the mouse, like Blender
                var screen = PointToClient(Cursor.Position);
                ShowAddMenu(L(screen), screen, null, 0);
            }
            else if (e.Control && (e.KeyCode == Keys.D0 || e.KeyCode == Keys.NumPad0))
            {   // Ctrl+0: back to 100 %, keeping the centre where it is
                var c = new PointF(Width / 2f / zoom - pan.X, Height / 2f / zoom - pan.Y);
                zoom = 1; pan = new PointF(Width / 2f - c.X, Height / 2f - c.Y); Invalidate();
            }
        }

        // ---------------------------------------------------------------- menus
        void RightClick(PointF p, Point screen)
        {
            var menu = new ContextMenuStrip();
            var n = NodeAt(p);
            int port;
            var inN = InPortAt(p, out port);
            var link = LinkAt(p);
            if (link != null && n == null)
            {
                menu.Items.Add("Remove connection", null, delegate { Graph.Disconnect(link); Fire(); });
            }
            else if (inN != null)
            {
                menu.Items.Add("Disconnect inputs", null, delegate
                {
                    foreach (var l in Links().Where(x => x.To == inN && x.Port == port)) Graph.Disconnect(l);
                    Fire();
                });
            }
            else if (n != null)
            {
                if (!selection.Contains(n)) { selection.Clear(); selection.Add(n); }
                menu.Items.Add("Rename…", null, delegate { Rename(n); });
                if (selection.Any(x => x.IsControl)) menu.Items.Add("Controls category…", null, delegate { SetCategory(n); });
                menu.Items.Add("Reset settings", null, delegate
                {
                    foreach (var prm in n.Params) if (prm.Kind == ParamKind.Float || prm.Kind == ParamKind.Toggle) prm.Value = prm.Default;
                    n.Reset(); Fire();
                });
                menu.Items.Add("Disconnect", null, delegate
                {
                    foreach (var l in Links().Where(x => x.To == n || x.From == n)) Graph.Disconnect(l);
                    Fire();
                });
                menu.Items.Add("Duplicate", null, delegate
                {
                    var c = NodeTypes.Create(n.Type);
                    for (int i = 0; i < n.Params.Count; i++) c.Params[i].Load(n.Params[i].Save());
                    c.Loaded();
                    if (n.TitleCustom) { c.Title = n.Title; c.TitleCustom = true; }
                    c.Category = n.Category;
                    c.X = n.X + 30; c.Y = n.Y + 30; Graph.Add(c); selection.Clear(); selection.Add(c); Fire();
                });
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(selection.Count > 1 ? "Tidy " + selection.Count + " nodes (Ctrl+L)" : "Tidy layout (Ctrl+L)", null, delegate { TidyUp(); });
                if (lastTidy != null) menu.Items.Add("Undo tidy (Ctrl+Z)", null, delegate { UndoTidy(); });
                menu.Items.Add(new ToolStripSeparator());
                if (selection.Count > 1)
                    menu.Items.Add("Delete " + selection.Count + " nodes", null, delegate { foreach (var x in selection.ToList()) Graph.Remove(x); selection.Clear(); Fire(); });
                else
                    menu.Items.Add("Delete", null, delegate { Graph.Remove(n); selection.Remove(n); Fire(); });
            }
            else
            {
                menu.Dispose();
                ShowAddMenu(p, screen, null, 0);
                return;
            }
            menu.Closed += delegate { BeginInvoke((Action)menu.Dispose); };
            menu.Show(this, screen);
        }

        // ---------------------------------------------------------------- add menu (with search)
        // Categories as submenus; typing in the search box at the top lists matching nodes from every group
        // (Enter adds the first). With a wire being dragged (from), only nodes that can take it are offered,
        // and the new node gets connected.
        void ShowAddMenu(PointF at, Point screen, Node from, int fromPort)
        {
            var world = new PointF(at.X - pan.X, at.Y - pan.Y);
            var menu = new ContextMenuStrip();
            var search = new ToolStripTextBox { AutoSize = false, Width = 240, BackColor = SystemColors.Window, ForeColor = SystemColors.ControlText, BorderStyle = BorderStyle.FixedSingle };
            search.TextBox.Font = Font;
            // which node types fit the dragged wire (checked on a throwaway instance of each)
            var fits = new Dictionary<string, bool>();
            foreach (var e in NodeTypes.All)
            {
                if (from == null) { fits[e.Type] = true; continue; }
                try { var probe = NodeTypes.Create(e.Type); fits[e.Type] = new[] { 0, 2, 3, 1 }.Concat(Enumerable.Range(Node.BitPort, 16)).Any(pt => Graph.Fits(from, probe, pt, fromPort)); }
                catch { fits[e.Type] = false; }
            }
            var types = NodeTypes.All.Where(e => fits[e.Type]).ToList();

            Action<NodeTypes.Entry> add = entry =>
            {
                menu.Close();
                var nn = NodeTypes.Create(entry.Type);
                nn.X = world.X; nn.Y = world.Y;
                if (from != null) nn.X += 10;
                Graph.Add(nn); selection.Clear(); selection.Add(nn);
                if (from != null) Graph.Connect(from, nn, PickPort(from, fromPort, nn), fromPort);
                Fire(); Invalidate();
            };
            Func<NodeTypes.Entry, string, ToolStripMenuItem> item = (entry, text) =>
            {
                var it = new ToolStripMenuItem(text.Replace("&", "&&")); var en = entry;   // && shows a literal & in menus
                it.Click += delegate { add(en); };
                return it;
            };
            var matches = new List<NodeTypes.Entry>();
            Action rebuild = () =>
            {
                menu.SuspendLayout();
                while (menu.Items.Count > 1) { var x = menu.Items[1]; menu.Items.RemoveAt(1); x.Dispose(); }
                var words = search.Text.ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                matches.Clear();
                menu.Items.Add(new ToolStripSeparator());
                if (words.Length == 0)
                {
                    foreach (var cat in NodeTypes.Categories)
                    {
                        var inCat = types.Where(x => x.Category == cat).ToList();
                        if (inCat.Count == 0) continue;
                        var sub = new ToolStripMenuItem(cat.Replace("&", "&&"));
                        foreach (var entry in inCat) sub.DropDownItems.Add(item(entry, entry.Name));
                        menu.Items.Add(sub);
                    }
                    if (types.Count == 0) menu.Items.Add(new ToolStripMenuItem("(no node takes this wire)") { Enabled = false });
                }
                else
                {
                    // every word must appear in the name, group or short id; names that start with the search come first
                    matches.AddRange(types.Where(x => words.All(w => (x.Name + " " + x.Category + " " + x.Type).ToLowerInvariant().Contains(w)))
                                          .OrderBy(x => x.Name.ToLowerInvariant().StartsWith(words[0]) ? 0 : 1).ThenBy(x => x.Name));
                    foreach (var entry in matches) menu.Items.Add(item(entry, entry.Name + "   · " + entry.Category));
                    if (matches.Count == 0) menu.Items.Add(new ToolStripMenuItem("(nothing matches)") { Enabled = false });
                    else menu.Items[2].Font = new Font(menu.Font, FontStyle.Bold);   // Enter adds this one
                }
                menu.ResumeLayout();
            };
            search.TextChanged += delegate { rebuild(); };
            search.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; if (matches.Count > 0) add(matches[0]); }
                else if (e.KeyCode == Keys.Escape) menu.Close();
                else if (e.KeyCode == Keys.Down && menu.Items.Count > 2) { e.SuppressKeyPress = true; menu.Items[2].Select(); }
            };
            menu.Items.Add(search);
            rebuild();
            menu.Closed += delegate { BeginInvoke((Action)menu.Dispose); };
            menu.Show(this, screen);
            search.Focus();
        }

        // Rename a node; an empty name goes back to the default one.
        // Puts the selected controls into a category of the Controls page ("Planes", or "Planes/Fine tuning" for one inside another).
        void SetCategory(Node n)
        {
            var nodes = selection.Where(x => x.IsControl).ToList();
            if (nodes.Count == 0) return;
            string now = (n.IsControl ? n : nodes[0]).Category;
            var text = Theme.Prompt(FindForm(), "Controls category  (inside another: Outer/Inner, empty: none)", now, "OK");
            if (text == null) return;
            text = Node.CleanCategory(text);
            foreach (var x in nodes) x.Category = text;
            Fire(); Invalidate();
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
            if (selection.Count <= 1) pan = new PointF(40 - which.Min(n => n.X), 40 - which.Min(n => n.Y));
            Fire(); Invalidate();
        }
        public void UndoTidy()
        {
            if (lastTidy == null) return;
            foreach (var kv in lastTidy) { kv.Key.X = kv.Value[0]; kv.Key.Y = kv.Value[1]; }
            lastTidy = null;
            Fire(); Invalidate();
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
            pan = new PointF(40 - (left + dx), 40 - (top + dy));
            Fire(); Invalidate();
        }

        public void Rename(Node n)
        {
            using (var f = new Form())
            {
                f.Text = "Rename"; f.StartPosition = FormStartPosition.CenterParent; f.Size = new Size(380, 140);
                f.MinimizeBox = false; f.MaximizeBox = false; f.ShowInTaskbar = false; f.Font = Font; f.FormBorderStyle = FormBorderStyle.FixedDialog;
                var box = new TextBox { Dock = DockStyle.Top, Text = n.Title };
                var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(6) };
                var ok = new Button { Text = "Rename", AutoSize = true, DialogResult = DialogResult.OK };
                var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
                bar.Controls.Add(cancel); bar.Controls.Add(ok);
                f.Controls.Add(box); f.Controls.Add(bar); f.Padding = new Padding(10);
                f.AcceptButton = ok; f.CancelButton = cancel;
                Theme.Apply(f);
                box.SelectAll();
                if (f.ShowDialog(FindForm()) != DialogResult.OK) return;
                var name = box.Text.Trim();
                var entry = NodeTypes.All.FirstOrDefault(x => x.Type == n.Type);
                if (name.Length == 0 && entry != null) { n.Title = entry.Name; n.TitleCustom = false; }
                else if (name.Length > 0) { n.Title = name; n.TitleCustom = true; }
                Fire(); Invalidate();
            }
        }

        // Text parameter: small dialog with a multi-line box. OK stores the text and runs OnChanged.
        void EditText(Node n, Param p)
        {
            using (var f = new Form())
            {
                f.Text = n.Title + ": " + p.Name; f.StartPosition = FormStartPosition.CenterParent;
                f.Size = new Size(480, 260); f.MinimizeBox = false; f.MaximizeBox = false; f.ShowInTaskbar = false; f.Font = Font;
                var box = new TextBox { Multiline = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical, AcceptsReturn = p.Lines, Text = p.Key };
                var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(6) };
                var ok = new Button { Text = p.Label2 ?? "OK", AutoSize = true, DialogResult = DialogResult.OK };
                var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
                bar.Controls.Add(cancel); bar.Controls.Add(ok);
                f.Controls.Add(box); f.Controls.Add(bar);
                if (!p.Lines) f.AcceptButton = ok;   // Enter = OK (notes: Enter = new line)
                f.CancelButton = cancel;             // Esc = cancel
                Theme.Apply(f);
                if (f.ShowDialog(FindForm()) != DialogResult.OK) return;
                p.Key = box.Text;
                if (p.OnChanged != null) p.OnChanged();
                Fire();
            }
        }

        void ShowChoices(Param p, Point screen)
        {
            var menu = new ContextMenuStrip();
            List<Option> opts;
            Cursor = Cursors.WaitCursor;
            try { opts = p.Options(); } catch { opts = new List<Option>(); }
            Cursor = Cursors.Default;
            if (opts.Count == 0) menu.Items.Add(new ToolStripMenuItem("(nothing found)") { Enabled = false });
            // long lists (languages) get a scrollable menu
            if (opts.Count > 30) menu.MaximumSize = new Size(400, Math.Max(300, Screen.FromControl(this).WorkingArea.Height - 80));
            foreach (var o in opts)
            {
                var opt = o;
                var item = new ToolStripMenuItem(opt.Label) { Checked = opt.Key == p.Key };
                item.Click += delegate
                {
                    p.Key = opt.Key; p.Label = opt.Label;
                    if (p.OnChanged != null) p.OnChanged();
                    Fire();
                };
                menu.Items.Add(item);
            }
            menu.Closed += delegate { BeginInvoke((Action)menu.Dispose); };
            menu.Show(this, screen);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) timer.Dispose();
            base.Dispose(disposing);
        }
    }

    static class ColorExt
    {
        static readonly Dictionary<Color, SolidBrush> brushes = new Dictionary<Color, SolidBrush>();
        static readonly Dictionary<Color, Pen> pens = new Dictionary<Color, Pen>();
        public static Brush ToBrush(this Color c)
        {
            SolidBrush b; if (!brushes.TryGetValue(c, out b)) brushes[c] = b = new SolidBrush(c); return b;
        }
        public static Pen ToPen(this Color c)
        {
            Pen p; if (!pens.TryGetValue(c, out p)) pens[c] = p = new Pen(c); return p;
        }
    }
}
