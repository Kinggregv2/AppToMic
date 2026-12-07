// Dark theme. The app is always dark.
//
// The UI code refers to "SystemColors.X" (kept from the Windows version, where a class of that name
// stood in for Windows' light system colors). Standard controls get their dark look from Avalonia's
// Fluent theme; Btn below is the flat button the Windows version used.
using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace AppToMic
{
    static class SystemColors
    {
        public static Color AppWorkspace { get { return Skin.Canvas; } }       // node canvas
        public static Color Window { get { return Skin.Panel; } }              // node body, text boxes
        public static Color Control { get { return Skin.Raised; } }            // node header, parameter rows, buttons
        public static Color ControlLight { get { return Skin.Raised2; } }      // meter background
        public static Color ControlLightLight { get { return Skin.Hint; } }    // hints on the canvas
        public static Color ControlDark { get { return Skin.Border; } }        // borders
        public static Color ControlText { get { return Skin.Text; } }
        public static Color GrayText { get { return Skin.Dim; } }
        public static Color Highlight { get { return Skin.Accent; } }
        public static Color HighlightText { get { return Colors.White; } }
        public static Color GradientInactiveCaption { get { return Skin.Fill; } }   // value bars, toggles that are on
    }

    static class Skin
    {
        public static readonly Color Canvas = Color.FromRgb(24, 24, 28);
        public static readonly Color Back = Color.FromRgb(32, 32, 36);
        public static readonly Color Panel = Color.FromRgb(40, 40, 46);
        public static readonly Color Raised = Color.FromRgb(52, 52, 60);
        public static readonly Color Raised2 = Color.FromRgb(62, 62, 70);
        public static readonly Color Border = Color.FromRgb(78, 78, 88);
        public static readonly Color Text = Color.FromRgb(230, 230, 234);
        public static readonly Color Dim = Color.FromRgb(150, 150, 160);
        public static readonly Color Hint = Color.FromRgb(110, 110, 120);
        public static readonly Color Accent = Color.FromRgb(61, 123, 224);
        public static readonly Color Fill = Color.FromRgb(44, 70, 108);
        public static readonly Color Good = Color.FromRgb(110, 200, 120);
        public static readonly Color Bad = Color.FromRgb(240, 100, 100);
        public static readonly Color Warn = Color.FromRgb(235, 170, 70);

        // text sizes (the Windows version's 9.5 pt, 8.5 pt and 9 pt bold)
        public const double FontSize = 12.7, SmallSize = 11.3, BoldSize = 12;

        static readonly Dictionary<Color, IImmutableSolidColorBrush> brushes = new Dictionary<Color, IImmutableSolidColorBrush>();
        static readonly Dictionary<Color, IPen> pens = new Dictionary<Color, IPen>();

        public static IImmutableSolidColorBrush ToBrush(this Color c)
        {
            IImmutableSolidColorBrush b;
            lock (brushes) { if (!brushes.TryGetValue(c, out b)) brushes[c] = b = new ImmutableSolidColorBrush(c); }
            return b;
        }

        public static IPen ToPen(this Color c)
        {
            IPen p;
            lock (pens) { if (!pens.TryGetValue(c, out p)) pens[c] = p = new ImmutablePen(c.ToBrush(), 1); }
            return p;
        }

        public static IPen ToPen(this Color c, double width) { return new ImmutablePen(c.ToBrush(), width); }

        public static Color WithAlpha(this Color c, double a)
        {
            return Color.FromArgb((byte)Math.Max(0, Math.Min(255, a)), c.R, c.G, c.B);
        }

        public static void Apply(Window w)
        {
            w.Background = Back.ToBrush();
            w.Foreground = Text.ToBrush();
            w.FontSize = FontSize;
        }

        public static TextBlock Label(string text, Color? color = null, double size = FontSize, bool bold = false)
        {
            return new TextBlock
            {
                Text = text, FontSize = size, Foreground = (color ?? Text).ToBrush(),
                FontWeight = bold ? FontWeight.Bold : FontWeight.Normal, VerticalAlignment = VerticalAlignment.Center
            };
        }
    }

    // Flat button: Raised, lighter under the mouse, accent while pressed.
    class Btn : Button
    {
        Color normal = Skin.Raised, hover = Skin.Raised2, down = Skin.Accent;
        protected override Type StyleKeyOverride { get { return typeof(Btn); } }

        public Btn(string text = null)
        {
            Template = new FuncControlTemplate<Btn>((b, scope) =>
            {
                var cp = new ContentPresenter { Name = "PART_ContentPresenter" };
                cp[!ContentPresenter.ContentProperty] = b[!ContentProperty];
                cp[!ContentPresenter.BackgroundProperty] = b[!BackgroundProperty];
                cp[!ContentPresenter.BorderBrushProperty] = b[!BorderBrushProperty];
                cp[!ContentPresenter.BorderThicknessProperty] = b[!BorderThicknessProperty];
                cp[!ContentPresenter.PaddingProperty] = b[!PaddingProperty];
                cp[!ContentPresenter.HorizontalContentAlignmentProperty] = b[!HorizontalContentAlignmentProperty];
                cp[!ContentPresenter.VerticalContentAlignmentProperty] = b[!VerticalContentAlignmentProperty];
                return cp;
            });
            Content = text;
            Foreground = Skin.Text.ToBrush();
            BorderBrush = Skin.Border.ToBrush();
            BorderThickness = new Thickness(1);
            Padding = new Thickness(12, 5);
            MinHeight = 30;
            FontSize = Skin.FontSize;
            HorizontalContentAlignment = HorizontalAlignment.Center;
            VerticalContentAlignment = VerticalAlignment.Center;
            Paint();
        }

        public void SetColors(Color normalColor, Color hoverColor)
        {
            if (normal == normalColor && hover == hoverColor) return;
            normal = normalColor; hover = hoverColor; Paint();
        }

        void Paint() { Background = (IsPressed ? down : IsPointerOver ? hover : normal).ToBrush(); }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs e)
        {
            base.OnPropertyChanged(e);
            if (e.Property == IsPressedProperty || e.Property == IsPointerOverProperty) Paint();
            else if (e.Property == IsEnabledProperty) Opacity = IsEnabled ? 1 : 0.5;
        }
    }
}
