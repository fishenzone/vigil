using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Vigil
{
    // One static, in-app backdrop. Only the readings and controls paint over it.
    internal sealed class Glass
    {
        public readonly bool Dark, Transparent, Contrast;
        public readonly Color Canvas, Paper, Ink, Muted, Accent, OnAccent, Good, Warn, Line;
        readonly Color track;

        public Glass(bool dark, bool transparent, bool contrast)
        {
            Dark = dark;
            Contrast = contrast;
            Transparent = transparent && !contrast;
            Canvas = contrast ? SystemColors.Window : Tone(0xeaf3f1, 0x0b1628);
            Paper = contrast ? SystemColors.Window : Tone(0xfcfefd, 0x142338);
            Ink = contrast ? SystemColors.WindowText : Tone(0x162d36, 0xf6faff);
            Muted = contrast ? Ink : Tone(0x415963, 0xc3d3e7);
            Accent = contrast ? SystemColors.Highlight : Tone(0x006c66, 0x67f2d6);
            OnAccent = contrast ? SystemColors.HighlightText : Tone(0xffffff, 0x062a31);
            Good = contrast ? Ink : Tone(0x006048, 0x62f5c5);
            Warn = contrast ? Ink : Tone(0x932e04, 0xffc475);
            track = contrast ? SystemColors.Window : Tone(0x42636a, 0xb2d9ff);
            Line = contrast ? Ink : Color.FromArgb(46, track);
        }

        Color Tone(int light, int dark)
        {
            return Color.FromArgb((Dark ? dark : light) | unchecked((int)0xff000000));
        }

        static bool Preference(string name, bool fallback)
        {
            try
            {
                object value = Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", name, null);
                return value is int ? (int)value != 0 : fallback;
            }
            catch (Exception ex)
            {
                if (!(ex is System.Security.SecurityException || ex is UnauthorizedAccessException ||
                      ex is System.IO.IOException)) throw;
                return fallback;
            }
        }

        public static Glass SystemTheme(bool? dark)
        {
            return new Glass(dark ?? !Preference("AppsUseLightTheme", true),
                Preference("EnableTransparency", false), SystemInformation.HighContrast);
        }

        public static GraphicsPath Round(float x, float y, float w, float h, float radius)
        {
            float d = Math.Min(radius * 2, Math.Min(w, h));
            var path = new GraphicsPath();
            path.AddArc(x, y, d, d, 180, 90);
            path.AddArc(x+w-d, y, d, d, 270, 90);
            path.AddArc(x+w-d, y+h-d, d, d, 0, 90);
            path.AddArc(x, y+h-d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static void Box(Graphics g, Color color, float x, float y, float w, float h, float radius = 0)
        {
            if (w <= 0 || h <= 0) return;
            using (var brush = new SolidBrush(color))
            {
                if (radius == 0) { g.FillRectangle(brush, x, y, w, h); return; }
                using (var path = Round(x, y, w, h, radius)) g.FillPath(brush, path);
            }
        }

        // A single colour field supplies all the panes. Keep the
        // ends quiet so the title and session status always have a clear background.
        void Wallpaper(Graphics g)
        {
            int w = Dashboard.W, h = Dashboard.H;
            using (var sky = new LinearGradientBrush(new Point(0, 0), new Point(w, h),
                Tone(0xb2e9db, 0x114a69), Tone(0xc3d0d9, 0x372871)))
                g.FillRectangle(sky, 0, 0, w, h);
            Wave(g, new[] {new Point(264, -146), new Point(585, 25), new Point(690, 250), new Point(w+40, -8)},
                Color.Transparent, Color.Transparent);
            Wave(g, new[] {new Point(-40, 132), new Point(325, 128), new Point(300, 643), new Point(w+40, 138)},
                Tone(0x98b1be, 0x663ae4), Tone(0x60b5a9, 0x064bdc));
            Wave(g, new[] {new Point(-40, 577), new Point(152, 798), new Point(435, 215), new Point(w+40, 373)},
                Tone(0x609590, 0x054cd2), Tone(0x94e2c8, 0x00a8cb));
            Wave(g, new[] {new Point(-40, 733), new Point(229, 454), new Point(592, 892), new Point(w+40, 456)},
                Tone(0x99dece, 0x168795), Tone(0x819cae, 0x4135b8));
            using (var top = new LinearGradientBrush(new Point(0, 0), new Point(0, 320),
                Color.FromArgb(124, Canvas), Color.FromArgb(0, Canvas)) { WrapMode = WrapMode.TileFlipXY })
                g.FillRectangle(top, 0, 0, w, 320);
            using (var bottom = new LinearGradientBrush(new Point(0, h-250), new Point(0, h),
                Color.FromArgb(0, Canvas), Canvas) { WrapMode = WrapMode.TileFlipXY })
                g.FillRectangle(bottom, 0, h-250, w, 250);
        }

        static void Wave(Graphics g, Point[] curve, Color left, Color right)
        {
            if (left.A != 0)
            {
                using (var body = new GraphicsPath())
                using (var b = new LinearGradientBrush(new Point(-1, 0), new Point(Dashboard.W+1, 0), left, right))
                {
                    body.AddBeziers(curve);
                    body.AddLine(curve[3].X, Dashboard.H+1, curve[0].X, Dashboard.H+1);
                    g.FillPath(b, body);
                }
            }
            using (var edge = new Pen(Color.FromArgb(132, Color.White), 1.5f))
            {
                g.DrawBeziers(edge, curve);
                edge.Color = Color.FromArgb(6, Color.White);
                for (int w = 4; w <= 80; w += 8)
                {
                    edge.Width = w;
                    g.DrawBeziers(edge, curve);
                }
            }
        }

        void Panel(Graphics g, Rectangle r, Bitmap wall, Bitmap frost)
        {
            const int radius = 26;
            using (var path = Round(r.X, r.Y, r.Width, r.Height, radius))
            {
                if (!Transparent)
                {
                    using (var b = new SolidBrush(Paper)) g.FillPath(b, path);
                    using (var pen = new Pen(Line)) g.DrawPath(pen, path);
                    return;
                }
                for (int i = 9; i > 0; i -= 2)
                    Box(g, Color.FromArgb(8, 0, 25, 72), r.X-i, r.Y+5-i,
                        r.Width+2*i, r.Height+2*i, radius+i);

                // Re-sample a wider area along the rim, then neutralize the
                // displacement under the text. No shared desktop pixels involved.
                var save = g.Save();
                g.SetClip(path);
                g.DrawImage(wall, r, r.X-16, r.Y-12, r.Width+32, r.Height+24, GraphicsUnit.Pixel);
                using (var inner = Round(r.X+2, r.Y+2, r.Width-4, r.Height-4, radius-2))
                    g.SetClip(inner);
                float sx = frost.Width / (float)Dashboard.W, sy = frost.Height / (float)Dashboard.H;
                g.DrawImage(frost, r, r.X*sx, r.Y*sy, r.Width*sx, r.Height*sy, GraphicsUnit.Pixel);
                g.Restore(save);
                using (var tint = new LinearGradientBrush(r, Color.FromArgb(Dark ? 219 : 238, Paper),
                    Color.FromArgb(Dark ? 170 : 164, Paper), 32f))
                    g.FillPath(tint, path);
                using (var edge = new LinearGradientBrush(r, Color.White, Color.Transparent, 66f))
                {
                    var glint = Color.FromArgb(Dark ? 184 : 255, Color.White);
                    var shade = Color.FromArgb(Dark ? 24 : 100, Color.White);
                    edge.InterpolationColors = new ColorBlend {
                        Positions = new[] {0f, .29f, .7f, 1f},
                        Colors = new[] {glint, shade, shade, glint}
                    };
                    using (var pen = new Pen(edge, 1.7f)) g.DrawPath(pen, path);
                }
            }
        }

        public Bitmap Background(Size size, float scale, Rectangle[] panels, Rectangle[] groups)
        {
            var image = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(image))
            {
                g.ScaleTransform(scale, scale);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Canvas);
                if (Transparent)
                {
                    using (var wall = new Bitmap(Dashboard.W, Dashboard.H, PixelFormat.Format32bppPArgb))
                    using (var blur = new Bitmap(36, 34, PixelFormat.Format32bppPArgb))
                    {
                        using (var field = Graphics.FromImage(wall))
                        {
                            field.SmoothingMode = SmoothingMode.AntiAlias;
                            Wallpaper(field);
                        }
                        using (var sample = Graphics.FromImage(blur))
                        {
                            sample.InterpolationMode = InterpolationMode.HighQualityBilinear;
                            sample.DrawImage(wall, 0, 0, blur.Width, blur.Height);
                        }
                        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                        g.DrawImage(wall, 0, 0, Dashboard.W, Dashboard.H);
                        foreach (var panel in panels) Panel(g, panel, wall, blur);
                    }
                }
                else foreach (var panel in panels) Panel(g, panel, null, null);
                foreach (var r in groups)
                {
                    using (var path = Round(r.X, r.Y, r.Width, r.Height, r.Height/2f))
                    using (var b = new SolidBrush(Contrast ? Paper : Color.FromArgb(Dark ? 31 : 25, track)))
                    using (var pen = new Pen(Contrast ? Ink : Color.FromArgb(31, track)))
                    {
                        g.FillPath(b, path);
                        g.DrawPath(pen, path);
                    }
                }
            }
            return image;
        }
    }

    internal enum Glyph { None, Start, Stop, Pause, Tray, Sun, Moon, Cpu, Gpu, Memory, Drive, Battery }
    internal enum ButtonKind { Action, Primary, Segment, Toggle }

    // Retain the native button's input, focus and accessibility behavior.
    internal sealed class GlassButton : Button
    {
        readonly Dashboard dashboard;
        readonly ButtonKind kind;
        readonly Glyph glyph;
        bool active, over, pressed;
        public GlassButton[] Group;

        public GlassButton(Dashboard owner, ButtonKind style, Glyph symbol)
        {
            dashboard = owner;
            kind = style;
            glyph = symbol;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
            UseVisualStyleBackColor = false;
            DoubleBuffered = true;
            // Button defaults to opaque, which skips OnPaintBackground during
            // WM_PAINT and leaves the previous control under the glass.
            SetStyle(ControlStyles.Opaque, false);
        }

        public bool Active
        {
            get { return active; }
            set
            {
                if (value == active) return;
                active = value;
                if (kind == ButtonKind.Segment)
                    AccessibleDescription = (active ? "Selected. " : "") + "Use Left or Right to switch";
                Invalidate();
            }
        }

        protected override bool ProcessDialogKey(Keys key)
        {
            if (Group != null && (key == Keys.Right || key == Keys.Left))
            {
                int next = Array.IndexOf(Group, this) + (key == Keys.Right ? 1 : -1);
                var target = Group[(next + Group.Length) % Group.Length];
                target.Focus();
                target.PerformClick();
                return true;
            }
            return base.ProcessDialogKey(key);
        }

        protected override void OnMouseEnter(EventArgs e) { over = true; base.OnMouseEnter(e); Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { over = false; base.OnMouseLeave(e); Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            pressed = e.Button == MouseButtons.Left;
            base.OnMouseDown(e);
            Invalidate();
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            pressed = false;
            base.OnMouseCaptureChanged(e);
            Invalidate();
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            dashboard.PaintBackdrop(e.Graphics, Location);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var t = dashboard.Theme;
            float scale = dashboard.Zoom;
            g.ScaleTransform(scale, scale);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            float w = Width/scale, h = Height/scale;
            bool segment = kind == ButtonKind.Segment, toggle = kind == ButtonKind.Toggle;
            bool strong = Enabled && (kind == ButtonKind.Primary || (toggle && active) ||
                (t.Contrast && segment && active));
            Color ink = !Enabled ? t.Muted : strong ? t.OnAccent : segment && active ? t.Accent :
                segment && !over ? t.Muted : t.Ink;
            if (!segment || active || over)
            {
                Color face = strong ? t.Accent : t.Paper;
                if (t.Transparent && !strong)
                    face = segment && active ? (t.Dark ? Color.FromArgb(46, 77, 102) : Color.White) :
                        Color.FromArgb(over ? 236 : 171, t.Paper);
                using (var path = Glass.Round(1, 1, w-2, h-2, h/2))
                {
                    if (t.Transparent && (!segment || active))
                        Glass.Box(g, Color.FromArgb(34, 5, 28, 63), 1, 3, w-2, h-3, h/2);
                    using (var fill = new SolidBrush(face)) g.FillPath(fill, path);
                    if (t.Transparent || (over && !t.Contrast))
                    {
                        Color light = Color.FromArgb(pressed ? 25 : over ? 32 : strong ? 18 : 32, Color.White);
                        using (var sheen = new LinearGradientBrush(new Point(0, 0), new Point(0, (int)h),
                            light, Color.FromArgb(pressed ? 35 : 0, t.Ink)))
                            g.FillPath(sheen, path);
                    }
                    using (var rim = new Pen(t.Transparent ? Color.FromArgb(t.Dark ? 76 : 174, Color.White) : t.Line))
                        g.DrawPath(rim, path);
                }
            }

            Glyph icon = glyph;
            if (icon == Glyph.Start && active) icon = Glyph.Stop;
            if (icon == Glyph.Pause && !active) icon = Enabled ? Glyph.Start : Glyph.None;
            if (icon == Glyph.Moon && t.Dark) icon = Glyph.Sun;
            float center = h/2;
            if (toggle)
            {
                Glass.Box(g, strong ? t.OnAccent : t.Muted, active ? w-h+5 : 5, 5, h-10, h-10, h/2);
                DrawText(g, ink, (w + (active ? 9-h : h-9))/2, center);
            }
            else
            {
                if (icon != Glyph.None)
                {
                    float space = 0;
                    if (Text.Length > 0)
                        using (var format = StringFormat.GenericTypographic)
                            space = 8 + g.MeasureString(Text, Font, int.MaxValue, format).Width/scale;
                    Symbol(g, icon, ink, (w-space)/2, center);
                }
                if (Text.Length > 0) DrawText(g, ink, w/2 + (icon == Glyph.None ? 0 : 11), center);
            }
            if (Focused && ShowFocusCues)
            {
                using (var outline = Glass.Round(3, 3, w-6, h-6, h/2))
                using (var pen = new Pen(ink, 1.8f)) g.DrawPath(pen, outline);
            }
        }

        void DrawText(Graphics g, Color color, float x, float y)
        {
            using (var b = new SolidBrush(color))
            using (var f = new StringFormat(StringFormat.GenericTypographic))
            {
                f.Alignment = f.LineAlignment = StringAlignment.Center;
                var state = g.Save();
                g.ResetTransform();
                g.DrawString(Text, Font, b, x*dashboard.Zoom, y*dashboard.Zoom, f);
                g.Restore(state);
            }
        }

        public static void Symbol(Graphics g, Glyph icon, Color ink, float x, float y)
        {
            var state = g.Save();
            g.TranslateTransform(x, y);
            using (var p = new Pen(ink, 1.6f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            using (var b = new SolidBrush(ink))
            {
                switch (icon)
                {
                    case Glyph.Start:
                        g.FillPolygon(b, new[] {new Point(-4,-6), new Point(6,0), new Point(-4,6)});
                        break;
                    case Glyph.Stop: Glass.Box(g, ink, -5, -5, 10, 10, 2); break;
                    case Glyph.Pause:
                        Glass.Box(g, ink, -5, -5, 3, 10, 1);
                        Glass.Box(g, ink, 2, -5, 3, 10, 1);
                        break;
                    case Glyph.Tray:
                        g.DrawLine(p, 0, -7, 0, 2);
                        g.DrawLines(p, new[] {new Point(-4,-2), new Point(0,2), new Point(4,-2)});
                        g.DrawLines(p, new[] {new Point(-7,2), new Point(-7,6), new Point(7,6), new Point(7,2)});
                        break;
                    case Glyph.Moon:
                        using (var path = new GraphicsPath())
                        {
                            path.AddArc(-7, -7, 14, 14, 5, 260);
                            path.AddBezier(-0.6f, -7, -2, -2, 2, 2, 7, 0.6f);
                            g.DrawPath(p, path);
                        }
                        break;
                    case Glyph.Sun:
                        g.DrawEllipse(p, -3.5f, -3.5f, 7, 7);
                        for (int i = 0; i < 8; i++) { g.DrawLine(p, 6, 0, 8, 0); g.RotateTransform(45); }
                        break;
                    case Glyph.Cpu:
                        g.DrawRectangle(p, -5, -5, 10, 10);
                        g.FillRectangle(b, -2, -2, 4, 4);
                        for (int i = 0; i < 4; i++)
                        {
                            g.DrawLine(p, 5, -2, 7, -2);
                            g.DrawLine(p, 5, 2, 7, 2);
                            g.RotateTransform(90);
                        }
                        break;
                    case Glyph.Gpu:
                        g.DrawRectangle(p, -8, -5, 16, 10);
                        g.DrawEllipse(p, -5, -2, 4, 4);
                        g.DrawEllipse(p, 1, -2, 4, 4);
                        g.DrawLine(p, -5, 7, 2, 7);
                        break;
                    case Glyph.Memory:
                        g.DrawRectangle(p, -8, -5, 16, 9);
                        for (int i = -4; i <= 4; i += 4) g.DrawLine(p, i, -2, i, 1);
                        g.DrawLine(p, -6, 6, 6, 6);
                        break;
                    case Glyph.Drive:
                        using (var path = Glass.Round(-7, -6, 14, 12, 3)) g.DrawPath(p, path);
                        g.DrawLine(p, -7, 1, 7, 1);
                        g.FillEllipse(b, 3, 2.5f, 2, 2);
                        break;
                    case Glyph.Battery:
                        using (var path = Glass.Round(-8, -5, 14, 10, 2)) g.DrawPath(p, path);
                        g.DrawLine(p, 8, -2, 8, 2);
                        g.FillRectangle(b, -6, -3, 5, 6);
                        break;
                }
            }
            g.Restore(state);
        }
    }
}
