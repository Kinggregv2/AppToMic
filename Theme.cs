// Dark theme. The app is always dark.
//
// The UI code refers to "SystemColors.X". This class has the same name inside the AppToMic namespace,
// so those references resolve here and get dark colors instead of Windows' light system colors.
// Regular WinForms controls, title bars and menus are darkened by Theme below.
using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AppToMic
{
    static class SystemColors
    {
        public static Color AppWorkspace { get { return Theme.Canvas; } }       // node canvas
        public static Color Window { get { return Theme.Panel; } }              // node body, text boxes
        public static Color Control { get { return Theme.Raised; } }            // node header, parameter rows, buttons
        public static Color ControlLight { get { return Theme.Raised2; } }      // meter background
        public static Color ControlLightLight { get { return Theme.Hint; } }    // hints on the canvas
        public static Color ControlDark { get { return Theme.Border; } }        // borders
        public static Color ControlText { get { return Theme.Text; } }
        public static Color GrayText { get { return Theme.Dim; } }
        public static Color Highlight { get { return Theme.Accent; } }
        public static Color HighlightText { get { return Color.White; } }
        public static Color GradientInactiveCaption { get { return Theme.Fill; } }   // value bars, toggles that are on
    }

    static class Theme
    {
        public static readonly Color Canvas = Color.FromArgb(24, 24, 28);
        public static readonly Color Back = Color.FromArgb(32, 32, 36);
        public static readonly Color Panel = Color.FromArgb(40, 40, 46);
        public static readonly Color Raised = Color.FromArgb(52, 52, 60);
        public static readonly Color Raised2 = Color.FromArgb(62, 62, 70);
        public static readonly Color Border = Color.FromArgb(78, 78, 88);
        public static readonly Color Text = Color.FromArgb(230, 230, 234);
        public static readonly Color Dim = Color.FromArgb(150, 150, 160);
        public static readonly Color Hint = Color.FromArgb(110, 110, 120);
        public static readonly Color Accent = Color.FromArgb(61, 123, 224);
        public static readonly Color Fill = Color.FromArgb(44, 70, 108);
        public static readonly Color Good = Color.FromArgb(110, 200, 120);
        public static readonly Color Bad = Color.FromArgb(240, 100, 100);
        public static readonly Color Warn = Color.FromArgb(235, 170, 70);

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        public static void Init()
        {
            ToolStripManager.Renderer = new DarkRenderer();
        }

        // Darken a form and everything on it (including controls added later), plus its title bar.
        // A one-line text box with OK / Cancel. Returns the text, or null if cancelled.
        public static string Prompt(IWin32Window owner, string title, string text, string okText)
        {
            using (var f = new Form())
            {
                f.Text = title; f.StartPosition = owner != null ? FormStartPosition.CenterParent : FormStartPosition.CenterScreen; f.Size = new Size(420, 140);
                f.MinimizeBox = false; f.MaximizeBox = false; f.ShowInTaskbar = false; f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.Font = new Font("Segoe UI", 9.5f);
                var box = new TextBox { Dock = DockStyle.Top, Text = text ?? "" };
                var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(6) };
                var ok = new Button { Text = okText ?? "OK", AutoSize = true, DialogResult = DialogResult.OK };
                var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
                bar.Controls.Add(cancel); bar.Controls.Add(ok);
                f.Controls.Add(box); f.Controls.Add(bar); f.Padding = new Padding(10);
                f.AcceptButton = ok; f.CancelButton = cancel;
                Apply(f);
                box.SelectAll();
                return f.ShowDialog(owner) == DialogResult.OK ? box.Text : null;
            }
        }

        public static void Apply(Form f)
        {
            f.BackColor = Back; f.ForeColor = Text;
            f.HandleCreated += delegate { DarkTitle(f.Handle); };
            if (f.IsHandleCreated) DarkTitle(f.Handle);
            Style(f);
        }

        static void DarkTitle(IntPtr h)
        {
            int on = 1;
            try { if (DwmSetWindowAttribute(h, 20, ref on, 4) != 0) DwmSetWindowAttribute(h, 19, ref on, 4); } catch { }
        }

        static void Style(Control c)
        {
            var b = c as Button;
            if (b != null)
            {
                b.FlatStyle = FlatStyle.Flat; b.BackColor = Raised; b.ForeColor = Text;
                b.FlatAppearance.BorderColor = Border;
                b.FlatAppearance.MouseOverBackColor = Raised2;
                b.FlatAppearance.MouseDownBackColor = Accent;
            }
            else if (c is TextBox) { c.BackColor = Panel; c.ForeColor = Text; ((TextBox)c).BorderStyle = BorderStyle.FixedSingle; }
            else if (c is NodeEditor) { }
            else if (c is Label) { if (c.BackColor != Color.Transparent) c.BackColor = Back; }
            else if (!(c is Form)) { c.BackColor = Back; c.ForeColor = Text; }
            foreach (Control k in c.Controls) Style(k);
            c.ControlAdded += (s, e) => Style(e.Control);
        }

        class DarkRenderer : ToolStripProfessionalRenderer
        {
            public DarkRenderer() : base(new DarkTable()) { RoundedEdges = false; }

            // Menus paint their own background, margin, highlight, border and separators. Left to the base renderer,
            // these come out in Windows' light system colours whenever Windows reports visual styles as off (virtual
            // machines, Remote Desktop, "Adjust for best performance"), while the text stays light: almost invisible.
            protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
            {
                if (!(e.ToolStrip is ToolStripDropDown)) { base.OnRenderToolStripBackground(e); return; }
                using (var b = new SolidBrush(Panel)) e.Graphics.FillRectangle(b, new Rectangle(Point.Empty, e.ToolStrip.Size));
            }
            protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
            {
                using (var b = new SolidBrush(Panel)) e.Graphics.FillRectangle(b, e.AffectedBounds);
            }
            protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
            {
                if (!(e.ToolStrip is ToolStripDropDown)) { base.OnRenderToolStripBorder(e); return; }
                using (var p = new Pen(Border)) e.Graphics.DrawRectangle(p, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            }
            protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
            {
                if (!(e.ToolStrip is ToolStripDropDown)) { base.OnRenderMenuItemBackground(e); return; }
                if (!e.Item.Selected || !e.Item.Enabled) return;   // the menu's own background shows
                var r = new Rectangle(2, 0, e.Item.Width - 4, e.Item.Height - 1);
                using (var b = new SolidBrush(Raised2)) e.Graphics.FillRectangle(b, r);
                using (var p = new Pen(Accent)) e.Graphics.DrawRectangle(p, r);
            }
            protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
            {
                int y = e.Item.Height / 2;
                using (var p = new Pen(Border)) e.Graphics.DrawLine(p, 4, y, e.Item.Width - 4, y);
            }
            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                e.TextColor = e.Item.Enabled ? Text : Dim;
                base.OnRenderItemText(e);
            }
            protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
            {
                e.ArrowColor = Text;
                base.OnRenderArrow(e);
            }
            protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
            {
                var r = e.ImageRectangle;
                using (var br = new SolidBrush(Accent)) e.Graphics.FillRectangle(br, r);
                using (var p = new Pen(Color.White, 2))
                    e.Graphics.DrawLines(p, new[] { new Point(r.Left + 3, r.Top + r.Height / 2), new Point(r.Left + r.Width / 2 - 1, r.Bottom - 4), new Point(r.Right - 3, r.Top + 3) });
            }
        }

        class DarkTable : ProfessionalColorTable
        {
            public override Color ToolStripDropDownBackground { get { return Panel; } }
            public override Color ImageMarginGradientBegin { get { return Panel; } }
            public override Color ImageMarginGradientMiddle { get { return Panel; } }
            public override Color ImageMarginGradientEnd { get { return Panel; } }
            public override Color MenuBorder { get { return Border; } }
            public override Color MenuItemBorder { get { return Accent; } }
            public override Color MenuItemSelected { get { return Raised2; } }
            public override Color MenuItemSelectedGradientBegin { get { return Raised2; } }
            public override Color MenuItemSelectedGradientEnd { get { return Raised2; } }
            public override Color MenuItemPressedGradientBegin { get { return Raised; } }
            public override Color MenuItemPressedGradientEnd { get { return Raised; } }
            public override Color SeparatorDark { get { return Border; } }
            public override Color SeparatorLight { get { return Panel; } }
            public override Color CheckBackground { get { return Accent; } }
            public override Color CheckSelectedBackground { get { return Accent; } }
            public override Color CheckPressedBackground { get { return Accent; } }
        }
    }
}
