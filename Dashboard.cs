using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Threading.Tasks;

[assembly: System.Reflection.AssemblyTitle("Vigil")]
[assembly: System.Reflection.AssemblyProduct("Vigil")]
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace Vigil
{
    internal static class Program
    {
        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var app = new Dashboard()) Application.Run(app);
        }
    }

    internal sealed class Dashboard : Form
    {
        internal const int W = 936, H = 868;
        static readonly Rectangle[] Panels = {
            new Rectangle(22, 74, 892, 322), new Rectangle(22, 410, 551, 246),
            new Rectangle(587, 410, 327, 246), new Rectangle(22, 670, 892, 156)
        };
        static readonly Rectangle RangeBar = new Rectangle(638, 181, 252, 38);
        static readonly Rectangle ViewBar = new Rectangle(44, 463, 506, 38);
        internal Glass Theme { get; private set; }
        internal float Zoom { get { return zoom; } }
        bool? dark;
        Bitmap backdrop;
        readonly Font buttonFont;
        readonly History history = new History();
        readonly Processes processes = new Processes();
        readonly Disk disk = new Disk();
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly Timer timer = new Timer();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        readonly GlassButton[] views = new GlassButton[4];
        View view;
        readonly GlassButton[] ranges = new GlassButton[3];
        readonly GlassButton alerts, temperatures, measure, live, appearance;
        readonly Thermal thermal = new Thermal();
        readonly Measurement measurement = new Measurement();
        Hardware hardware;
        Readings readings;
        bool polling;
        double lastPoll = -100;
        internal Readings Current { get { return readings; } }
        readonly float zoom;
        readonly int[] windows = { 60, 900, 3600 };
        int window = 60;
        float hover = -1;
        bool hidden;
        internal History Data { get { return history; } }
        internal bool HasBackdrop { get { return backdrop != null; } }
        internal bool InTray { get { return hidden; } }
        internal bool TrayVisible { get { return tray.Visible; } }
        internal Processes WritersState { get { return processes; } }
        internal int IntervalMs { get { return timer.Interval; } }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        internal Dashboard(float? renderScale = null)
        {
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.Manual;
            Text = "Vigil";
            Theme = Glass.SystemTheme(null);
            BackColor = Theme.Canvas;
            DoubleBuffered = true;
            using (var source = typeof(Dashboard).Assembly.GetManifestResourceStream("Vigil.ico"))
                Icon = new Icon(source, 32, 32);
            var screen = Screen.FromPoint(Cursor.Position).WorkingArea;
            using (var surface = CreateGraphics())
                zoom = Math.Min(renderScale ?? surface.DpiX / 96f,
                    Math.Min((screen.Width - 24f) / W, (screen.Height - 84f) / H));
            ClientSize = new Size(Px(W), Px(H));
            // CreateGraphics has already created a window at the default size.
            // Position the final frame on the same display used to choose the scale.
            Location = new Point(screen.Left + (screen.Width - Width)/2,
                screen.Top + (screen.Height - Height)/2);
            buttonFont = new Font("Segoe UI Semibold", 14 * zoom, GraphicsUnit.Pixel);
            measure = ActionButton("Measure writes", 550, 17, 176, 40, ToggleMeasurement,
                ButtonKind.Primary, Glyph.Start);
            measure.AccessibleDescription = "Measure all host writes between two clicks";
            var minimize = ActionButton("To tray", 736, 17, 128, 40, SendToTray, ButtonKind.Action, Glyph.Tray);
            minimize.AccessibleDescription = "Keep monitoring in the notification area";
            appearance = ActionButton("", 874, 17, 40, 40, delegate {
                dark = !Theme.Dark;
                ApplyTheme(Glass.SystemTheme(dark));
            }, ButtonKind.Action, Glyph.Moon);

            for (int i = 0; i < windows.Length; i++)
            {
                int seconds = windows[i];
                ranges[i] = Segment(new[] { "1 min", "15 min", "1 hour" }[i], "Chart range",
                    RangeBar, ranges, i, delegate { SelectRange(seconds); });
            }
            SelectRange(window);
            live = ActionButton("", 415, 424, 136, 34, ToggleLive, ButtonKind.Action, Glyph.Pause);
            for (int i = 0; i < views.Length; i++)
            {
                View mode = (View)i;
                views[i] = Segment(new[] { "Live", "15 min", "Session", "Spikes" }[i], "Disk writers",
                    ViewBar, views, i, delegate { SelectView(mode); });
            }
            SelectView(View.Live);
            UpdateLiveButton();
            alerts = ActionButton("", 814, 426, 76, 32, delegate {
                history.Alerts = !history.Alerts;
                SetSwitch(alerts, history.Alerts, "Write notifications");
                Invalidate();
            }, ButtonKind.Toggle);
            temperatures = ActionButton("", 814, 683, 76, 32, delegate {
                thermal.Enabled = !thermal.Enabled;
                SetSwitch(temperatures, thermal.Enabled, "Temperature notifications");
                Invalidate();
            }, ButtonKind.Toggle);
            SetSwitch(alerts, history.Alerts, "Write notifications");
            SetSwitch(temperatures, thermal.Enabled, "Temperature notifications");
            ApplyTheme(Theme);
            tray.Icon = Icon;
            tray.Text = Text;
            menu.Items.Add("Open Vigil", null, delegate { Restore(); });
            menu.Items.Add("Exit", null, delegate { Close(); });
            tray.ContextMenuStrip = menu;
            tray.MouseClick += delegate(object sender, MouseEventArgs e) {
                if (e.Button == MouseButtons.Left) Restore();
            };
            tray.BalloonTipClicked += delegate { Restore(); };
            timer.Tick += delegate { Sample(); };
            Shown += delegate { tray.Visible = true; Sample(); };
        }

        int Px(float n) { return (int)Math.Round(n * zoom); }

        GlassButton ActionButton(string text, int x, int y, int width, int height, Action action,
                                 ButtonKind kind, Glyph icon = Glyph.None)
        {
            var b = new GlassButton(this, kind, icon) {
                Text = text, Font = buttonFont,
                Bounds = Rectangle.FromLTRB(Px(x), Px(y), Px(x+width), Px(y+height))
            };
            b.Click += delegate { action(); };
            Controls.Add(b);
            return b;
        }

        GlassButton Segment(string text, string name, Rectangle bar, GlassButton[] group, int i, Action action)
        {
            int width = (bar.Width-6) / group.Length;
            var b = ActionButton(text, bar.X+3+i*width, bar.Y+3, width, bar.Height-6, action, ButtonKind.Segment);
            b.AccessibleName = name + " " + text;
            b.Group = group;
            b.AccessibleDescription = "Use Left or Right to switch";
            return b;
        }

        static void SetSwitch(GlassButton button, bool active, string name)
        {
            button.Active = active;
            button.Text = active ? "On" : "Off";
            button.AccessibleName = name + " " + button.Text;
        }

        internal void ApplyTheme(Glass theme)
        {
            Theme = theme;
            ReleaseBackdrop();
            BackColor = theme.Canvas;
            appearance.Enabled = !theme.Contrast;
            appearance.AccessibleName = theme.Contrast ? "Windows high contrast" :
                theme.Dark ? "Switch to light theme" : "Switch to dark theme";
            int caption = theme.Dark && !theme.Contrast ? 1 : 0;
            DwmSetWindowAttribute(Handle, 20, ref caption, 4);
            Invalidate(true);
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            // Re-read personalization only on a Windows setting or theme change.
            if ((m.Msg == 0x001A || m.Msg == 0x031A || m.Msg == 0x0015) &&
                appearance != null && !Disposing && !IsDisposed)
            {
                var next = Glass.SystemTheme(dark);
                if (next.Dark != Theme.Dark || next.Transparent != Theme.Transparent ||
                    next.Contrast != Theme.Contrast || next.Contrast) ApplyTheme(next);
            }
        }

        void ReleaseBackdrop()
        {
            if (backdrop != null) { backdrop.Dispose(); backdrop = null; }
        }

        internal void PaintBackdrop(Graphics g, Point origin)
        {
            if (hidden || Disposing || IsDisposed) return;
            if (backdrop == null)
                backdrop = Theme.Background(ClientSize, zoom, Panels, new[] { RangeBar, ViewBar });
            g.DrawImageUnscaled(backdrop, -origin.X, -origin.Y);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            PaintBackdrop(e.Graphics, Point.Empty);
        }

        internal void SelectRange(int seconds)
        {
            window = seconds;
            for (int i = 0; i < windows.Length; i++) ranges[i].Active = windows[i] == seconds;
            Invalidate();
        }

        void SetInterval()
        {
            int seconds = hidden ? (SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online ? 15 : 30) : 2;
            timer.Interval = seconds * 1000;
            timer.Start();
        }

        internal void SendToTray()
        {
            if (hidden) return;
            hidden = true;
            Hide();
            ReleaseBackdrop();
            hover = -1;
            SetInterval();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState == FormWindowState.Minimized) SendToTray();
        }

        internal void Restore()
        {
            if (hidden)
            {
                // Changing WindowState while the native window is hidden can
                // leave it minimized. Ignore resize notifications until it is back.
                Show();
                WindowState = FormWindowState.Normal;
                hidden = false;
                Invalidate(true);
                SetInterval();
                if (clock.Elapsed.TotalSeconds - history.Now >= 1) Sample();
                else
                {
                    processes.Refresh(clock.Elapsed.TotalSeconds);
                    UpdateLiveButton();
                    PollHardware(true);
                }
            }
            Activate();
        }

        async void PollHardware(bool force)
        {
            double now = clock.Elapsed.TotalSeconds;
            if (polling || (!force && now - lastPoll < 5.5)) return;
            bool background = hidden;
            lastPoll = now;
            polling = true;
            Readings next;
            try
            {
                next = await Task.Run(delegate {
                    if (hardware == null) hardware = new Hardware();
                    return hardware.Read(now, background);
                });
            }
            finally { polling = false; }
            if (IsDisposed || Disposing) return;
            if (clock.Elapsed.TotalSeconds - now > 15) return;
            ApplyReadings(next);
            if (!hidden && background) PollHardware(true);
        }

        internal void ApplyReadings(Readings next)
        {
            readings = next;
            string message = thermal.Update(next, hidden);
            if (hidden && message.Length > 0)
                tray.ShowBalloonTip(10000, "Sustained high temperature", message +
                    ". Check workload and cooling.", ToolTipIcon.Warning);
            if (!hidden) Invalidate(new Rectangle(0, Px(670), Width, Px(156)));
        }

        void ToggleMeasurement()
        {
            var raw = disk.Read();
            measurement.Toggle(clock.Elapsed.TotalSeconds, raw, disk.Members);
            measure.Enabled = measurement.Running || raw.HasValue;
            measure.Text = measurement.Running ? "Stop measuring" : "Measure writes";
            measure.Active = measurement.Running;
            Invalidate();
        }

        void ReadDisk()
        {
            long? raw = disk.Read();
            bool notify = history.Observe(clock.Elapsed.TotalSeconds, raw, hidden, disk.Members);
            measurement.Update(history.Now, raw, disk.Members);
            measure.Enabled = measurement.Running || raw.HasValue;
            string state = raw.HasValue ? Amount(history.Total) + " written" +
                (history.HasGaps ? " (partial)" : "") : "Disk counter unavailable";
            tray.Text = "Vigil • " + state;
            if (notify)
                tray.ShowBalloonTip(10000, "High disk writes", Amount(history.Recent(900)) +
                    " written in the last 15 minutes. Click to inspect.", ToolTipIcon.Warning);
        }

        void Sample()
        {
            ReadDisk();
            if (processes.StopPending) processes.Pause();
            processes.Refresh(history.Now);
            if (!hidden) UpdateLiveButton();
            SetInterval();
            PollHardware(false);
            if (!hidden) Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                timer.Dispose();
                processes.Dispose();
                tray.Dispose();
                menu.Dispose();
                ReleaseBackdrop();
                if (buttonFont != null) buttonFont.Dispose();
            }
            base.Dispose(disposing);
        }

        internal static string Amount(double bytes)
        {
            int index = 0;
            while (bytes >= 1000 && index < 5) { bytes /= 1000; index++; }
            return bytes.ToString(index == 0 ? "0" : bytes >= 100 ? "0.#" : "0.##") +
                new[] { " B", " kB", " MB", " GB", " TB", " PB" }[index];
        }

        static string Elapsed(double t)
        {
            var span = TimeSpan.FromSeconds(Math.Max(0, t));
            return string.Format("{0:00}:{1:00}:{2:00}", (int)span.TotalHours, span.Minutes, span.Seconds);
        }

        static void LabelAt(Graphics g, string text, float x, float y, float size, Color ink,
                            bool bold = false, float width = 0, bool right = false)
        {
            bool title = bold && size >= 19;
            using (var font = new Font(!title && bold ? "Segoe UI Semibold" : "Segoe UI", size,
                title ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel))
            using (var brush = new SolidBrush(ink))
            using (var format = new StringFormat(StringFormat.GenericTypographic))
            {
                format.FormatFlags |= StringFormatFlags.NoWrap;
                format.Trimming = StringTrimming.EllipsisCharacter;
                format.Alignment = right ? StringAlignment.Far : StringAlignment.Near;
                g.DrawString(text, font, brush, new RectangleF(x, y, width > 0 ? width : W - x, size * 1.65f), format);
            }
        }

        void Value(Graphics g, string value, float x, float y, float size, Color ink)
        {
            int split = value.IndexOf(' ');
            string number = split == -1 ? value : value.Substring(0, split);
            LabelAt(g, number, x, y, size, ink, true);
            if (split == -1) return;
            using (var font = new Font("Segoe UI", size, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var format = StringFormat.GenericTypographic)
            {
                float width = g.MeasureString(number, font, int.MaxValue, format).Width;
                LabelAt(g, value.Substring(split+1), x+width+7, y+size*.43f, size*.59f, ink, true);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.ScaleTransform(zoom, zoom);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            var clip = e.ClipRectangle;
            if (clip.Top < Px(74)) Header(g);
            if (clip.Top < Px(396) && clip.Bottom > Px(74)) Overview(g);
            if (clip.Top < Px(656) && clip.Bottom > Px(410))
            {
                if (clip.Left < Px(573)) Writers(g);
                if (clip.Right > Px(587)) AlertCard(g);
            }
            if (clip.Top < Px(826) && clip.Bottom > Px(670)) HardwareCard(g);
            if (clip.Bottom > Px(826)) Footer(g);
        }

        void Header(Graphics g)
        {
            Glass.Box(g, Color.FromArgb(95, 231, 195), 24, 19, 36, 36, 10);
            Color mark = Color.FromArgb(7, 37, 46);
            Glass.Box(g, mark, 32, 36, 4, 10, 1);
            Glass.Box(g, mark, 40, 27, 4, 19, 1);
            Glass.Box(g, mark, 48, 31, 4, 15, 1);
            LabelAt(g, "Vigil", 72, 17, 27, Theme.Ink, true);
            Glass.Box(g, Theme.Line, 147, 25, 1, 24);
            LabelAt(g, "All physical disks", 167, 26, 15, Theme.Ink, true);
            Color status = disk.Error == null ? Theme.Good : Theme.Warn;
            Glass.Box(g, Color.FromArgb(30, status), 307, 29, 16, 16, 8);
            Glass.Box(g, status, 311, 33, 8, 8, 4);
            LabelAt(g, disk.Error != null ? "Retrying" : "Live  ·  every 2 s", 330, 27, 14, status, true);
        }

        void Overview(Graphics g)
        {
            var visible = history.Samples.Where(s => s.End > history.Now - window).ToArray();
            double peak = visible.Length > 0 ? visible.Max(s => s.Rate) : 0;
            LabelAt(g, history.HasGaps ? "Session writes  ·  Partial" : "Session writes",
                47, 91, 16, history.HasGaps ? Theme.Warn : Theme.Muted, true);
            Value(g, !history.HasData ? "—" : Amount(history.Total), 45, 106, 46, Theme.Ink);
            Glass.Box(g, Theme.Line, 353, 100, 1, 56);
            LabelAt(g, "Current rate", 384, 95, 15, Theme.Muted, true);
            Value(g, history.Rate.HasValue ? Amount(history.Rate.Value) + "/s" : "—",
                383, 118, 34, Theme.Contrast ? Theme.Ink : Theme.Accent);
            Glass.Box(g, Theme.Line, 640, 100, 1, 56);
            LabelAt(g, "Peak in view", 671, 95, 15, Theme.Muted, true);
            Value(g, visible.Length == 0 ? "—" : Amount(peak) + "/s", 670, 118, 34, Theme.Ink);
            LabelAt(g, "Disk write rate", 47, 186, 19, Theme.Ink, true);
            Chart(g, visible, peak);
        }

        void Footer(Graphics g)
        {
            bool error = disk.Error != null;
            LabelAt(g, "Session   " + Elapsed(history.Now), 26, 837, 14, Theme.Muted, true);
            string footer = error ? "Disk counter unavailable  ·  Retrying automatically" :
                history.HasGaps ? "Sampling gaps excluded from totals" : "History stays in memory  ·  Close to end session";
            if (measurement.Running || measurement.Seconds > 0)
                footer = (measurement.Running ? "Measuring" : "Measured") + "   " + Elapsed(measurement.Seconds)
                    + "   ·   " + (measurement.Bytes.HasValue ? Amount(measurement.Bytes.Value) : "—")
                    + " across all disks" + (measurement.Partial ? "   ·   Partial" : "");
            LabelAt(g, footer, 200, 837, 14, error || measurement.Partial ? Theme.Warn :
                measurement.Running ? Theme.Good : Theme.Muted, true, 710, true);
        }

        static string Degrees(int? value) { return value.HasValue ? value + " °C" : "—"; }
        static string Metric(double? value, string units)
        {
            return value.HasValue ? value.Value.ToString("0.#") + units : "—";
        }

        void Stat(Graphics g, Glyph icon, int x, string label, string value, string detail, bool warm)
        {
            if (x != 47) Glass.Box(g, Theme.Line, x-20, 733, 1, 69);
            GlassButton.Symbol(g, icon, warm ? Theme.Warn : Theme.Muted, x+9, 738);
            LabelAt(g, warm ? label + "  ·  High" : label, x+25, 727, 14,
                warm ? Theme.Warn : Theme.Muted, true, 127);
            LabelAt(g, value, x-1, 746, 25, warm ? Theme.Warn : Theme.Ink, true, 154);
            LabelAt(g, detail, x, 783, 13, Theme.Muted, false, 154);
        }

        void HardwareCard(Graphics g)
        {
            LabelAt(g, "Hardware", 46, 685, 19, Theme.Ink, true);
            bool fresh = readings != null && clock.Elapsed.TotalSeconds - readings.Time <= 45;
            var r = fresh ? readings : new Readings();
            string status = !fresh ? (readings == null && clock.Elapsed.TotalSeconds < 15 ? "Reading sensors…" : "Readings expired") :
                !string.IsNullOrEmpty(thermal.Status) ? "Sustained heat   ·   " + thermal.Status :
                !r.CpuC.HasValue ? "CPU sensor unavailable" : "Controller temperatures  ·  Windows usage";
            LabelAt(g, status, 161, 690, 14, fresh && !string.IsNullOrEmpty(thermal.Status) ?
                Theme.Warn : Theme.Muted, false, 442);
            LabelAt(g, "Temperature alerts", 617, 689, 14, Theme.Ink, true, 184, true);
            Stat(g, Glyph.Cpu, 47, "CPU", Degrees(r.CpuC), Metric(r.Cpu, "% usage"), r.CpuC >= 90);
            Stat(g, Glyph.Gpu, 222, "GPU", Degrees(r.GpuC), Metric(r.Gpu, "% busiest engine"), r.GpuC >= 85);
            Stat(g, Glyph.Memory, 397, "RAM in use", Metric(r.UsedRam, " GiB"),
                 "VRAM   " + Metric(r.Vram, " GiB"), false);
            Stat(g, Glyph.Drive, 572, "Disk 0", Degrees(r.DriveC),
                 r.DriveWarning.HasValue ? "Warn at " + Degrees(r.DriveWarning) : "No warning level",
                 r.DriveC >= r.DriveWarning);
            Stat(g, Glyph.Battery, 747, "Battery", r.BatteryPercent.HasValue ? r.BatteryPercent + "%" : "—",
                 r.BatteryPercent.HasValue ? (r.OnAc ? "AC" : "Battery") + "   " +
                 Metric(r.BatteryWatts, " W") : "Unavailable", false);
        }

        const int LeftX = 129, RightX = 886, BaseY = 350, HeightY = 111;
        void Chart(Graphics g, Interval[] data, double peak)
        {
            double scale = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(1000, peak))));
            double cap = Math.Ceiling(Math.Max(1000, peak) / scale) * scale;
            double seconds = Math.Min(window, Math.Max(20, Math.Ceiling(history.Now / 4) * 4));
            for (int i = 0; i <= 2; i++)
            {
                int y = BaseY - i * HeightY / 2;
                Glass.Box(g, Theme.Line, LeftX, y, RightX - LeftX, 1);
                LabelAt(g, Amount(cap * i / 2) + "/s", 35, y-9, 13, Theme.Muted, false, 81, true);
            }
            for (int i = 0; i <= 4; i++)
            {
                var ago = seconds * (4 - i) / 4;
                string label = ago == 0 ? "Now" : "−" + (ago % 60 == 0 ? ago / 60 + " min" : ago + " s");
                LabelAt(g, label, LeftX + i * (RightX - LeftX) / 4f - (i == 4 ? 25 : 0), 358, 13, Theme.Muted);
            }
            if (data.Length == 0)
            {
                LabelAt(g, disk.Error != null ? "Windows disk counter unavailable" : "Waiting for two disk samples…",
                    315, 266, 16, Theme.Ink, true);
                if (disk.Error != null) LabelAt(g, disk.Error, 150, 301, 13, Theme.Warn, false, 670);
                return;
            }

            // Each interval occupies its actual duration, including slower tray sampling.
            double from = history.Now - seconds;
            float pixels = (float)((RightX - LeftX) / seconds);
            float lastY = 0;
            Interval? focus = null;
            Color color = Theme.Contrast ? Theme.Ink : Theme.Accent;
            using (var fill = new LinearGradientBrush(new Point(0, BaseY - HeightY), new Point(0, BaseY),
                Color.FromArgb(90, color), Color.FromArgb(4, color)))
            using (var pen = new Pen(color, 2.2f) { LineJoin = LineJoin.Round })
            {
                // One step line per uninterrupted run. Keep missing intervals blank.
                int first = 0;
                while (first < data.Length)
                {
                    int end = first + 1;
                    while (end < data.Length && data[end-1].End == data[end].Start) end++;
                    var line = new PointF[(end-first)*2];
                    for (int i = first; i < end; i++)
                    {
                        var s = data[i];
                        float x = LeftX + (float)Math.Max(0, s.Start - from) * pixels;
                        float to = LeftX + (float)(s.End - from) * pixels;
                        lastY = BaseY - (float)(s.Rate / cap * HeightY);
                        line[2*(i-first)] = new PointF(x, lastY);
                        line[2*(i-first)+1] = new PointF(to, lastY);
                        if (hover >= x && hover <= to) focus = s;
                    }
                    if (!Theme.Contrast)
                    {
                        using (var area = new GraphicsPath())
                        {
                            area.AddLines(line);
                            area.AddLine(line[line.Length-1].X, BaseY, line[0].X, BaseY);
                            g.FillPath(fill, area);
                        }
                    }
                    g.DrawLines(pen, line);
                    first = end;
                }
            }
            if (history.Rate.HasValue)
            {
                Glass.Box(g, Color.FromArgb(48, color), RightX-9, lastY-9, 18, 18, 9);
                Glass.Box(g, Theme.Paper, RightX-5, lastY-5, 10, 10, 5);
                Glass.Box(g, color, RightX-4, lastY-4, 8, 8, 4);
            }
            if (focus.HasValue)
            {
                var s = focus.Value;
                Glass.Box(g, Theme.Muted, hover, BaseY-HeightY, 1, HeightY);
                float y = BaseY - (float)(s.Rate / cap * HeightY);
                Glass.Box(g, color, hover-5, y-5, 10, 10, 5);
                Glass.Box(g, Theme.Paper, hover-2.5f, y-2.5f, 5, 5, 3);
                LabelAt(g, Elapsed(s.End) + "   ·   " + Amount(s.Rate) + "/s   ·   " + Amount(s.Bytes) + " in interval",
                        201, 191, 14, Theme.Ink, true, 428);
            }
            else if (disk.Error != null) LabelAt(g, "Counter unavailable", 201, 191, 14, Theme.Warn);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            float x = e.X / zoom, y = e.Y / zoom;
            float next = x >= LeftX && x <= RightX && y >= BaseY-HeightY && y <= BaseY ? x : -1;
            if (hover != next) { hover = next; Invalidate(new Rectangle(0, Px(180), Width, Px(195))); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hover < 0) return;
            hover = -1;
            Invalidate(new Rectangle(0, Px(180), Width, Px(195)));
        }

        void UpdateLiveButton()
        {
            live.Text = !processes.Elevated ? "Admin required" :
                processes.StopPending ? "Retry stop" : processes.Enabled ? "Pause live" : "Start live";
            live.Enabled = processes.Elevated;
            live.Active = processes.Enabled;
            live.AccessibleName = live.Text + " for physical disk writes";
        }

        void ToggleLive()
        {
            processes.Toggle(clock.Elapsed.TotalSeconds);
            UpdateLiveButton();
            Invalidate();
        }

        internal void SelectView(View mode)
        {
            view = mode;
            for (int i = 0; i < views.Length; i++) views[i].Active = i == (int)mode;
            Invalidate();
        }

        void Writers(Graphics g)
        {
            LabelAt(g, "Disk writes by process", 46, 427, 19, Theme.Ink, true);
            bool current = view == View.Live;
            bool spikes = view == View.Spikes;
            Writer[] rows = processes.History.Rows(view);
            if (rows == null || rows.Length == 0)
            {
                string status = processes.Error ?? (!processes.Elevated ? "Live disk events require administrator access" :
                    !processes.Enabled ? "Live disk events paused" :
                    rows == null ? "Collecting disk events…" : processes.Partial ? "Incomplete disk events" : "No disk writes observed in this interval");
                LabelAt(g, status, 47, 549, 15, Theme.Muted, false, 502);
            }
            else
            {
                for (int i = 0; i < rows.Length; i++)
                {
                    var r = rows[i];
                    int y = 509 + i * 27;
                    LabelAt(g, r.Name, 47, y, 15, Theme.Ink, true, 162);
                    LabelAt(g, r.Pid == 0 ? "—" : "PID " + r.Pid, 212, y+2, 13, Theme.Muted, false, 82);
                    if (spikes)
                        LabelAt(g, DateTime.FromFileTime(r.Slot).ToString("MM-dd HH:mm:ss"), 301, y+1, 14, Theme.Muted);
                    else
                    {
                        if (!Theme.Contrast) Glass.Box(g, Theme.Line, 301, y+8, 126, 6, 3);
                        Glass.Box(g, Theme.Contrast ? Theme.Ink : Theme.Accent, 301, y+8,
                            Math.Max(2, (float)(126d*r.Bytes/rows[0].Bytes)), 6, 3);
                    }
                    LabelAt(g, current ? Amount(r.Rate) + "/s" : Amount(r.Bytes), 433, y, 15, Theme.Ink, true, 116, true);
                }
            }
            bool partial = current ? processes.Partial : spikes ? processes.History.SpikesPartial :
                view == View.Recent ? !processes.Enabled || processes.History.RecentPartial : processes.History.Partial;
            string note = current ? (rows == null ? "Disk totals continue independently." :
                Amount(processes.Bytes) + " in " + processes.Period.ToString("0.#") + " s  ·  " +
                (processes.History.DelayedBytes > 0 ? Amount(processes.History.DelayedBytes) + " in earlier intervals" :
                    "System includes deferred writes")) :
                spikes ? "Largest 2 s writes  ·  Local start time  ·  This session" :
                view == View.Recent ? "Top writers in the last 15 minutes" : "Top writers since launch  ·  Includes exited processes";
            LabelAt(g, (partial ? "Partial  ·  " : "") + note, 47, 619, 13, partial ? Theme.Warn : Theme.Muted, false, 502);
        }

        void AlertCard(Graphics g)
        {
            LabelAt(g, "Write alert", 611, 427, 19, Theme.Ink, true);
            long recent = history.Recent(900);
            bool measured = history.Samples.Any(s => s.Start >= history.Now - 900);
            bool high = recent >= History.Limit;
            double fraction = (double)recent / History.Limit;
            Color ink = high ? Theme.Warn : Theme.Good;
            var dial = new Rectangle(618, 478, 94, 94);
            using (var track = new Pen(Theme.Line, 10))
            using (var arc = new Pen(ink, 10) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                if (Theme.Contrast) track.Width = 1;
                g.DrawEllipse(track, dial);
                if (recent > 0) g.DrawArc(arc, dial, -90, (float)Math.Min(360, fraction*360));
            }
            string percentage = !measured ? "—" : recent > History.Limit ? "Over" :
                recent > 0 && fraction < .01 ? "<1%" : (recent * 100 / History.Limit) + "%";
            using (var font = new Font("Segoe UI Semibold", 23, GraphicsUnit.Pixel))
            using (var b = new SolidBrush(ink))
            using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(percentage, font, b, dial, fmt);
            LabelAt(g, history.RecentHasGaps ? "15 min  ·  Partial" : "Last 15 minutes",
                739, 480, 15, history.RecentHasGaps ? Theme.Warn : Theme.Muted, true, 154);
            LabelAt(g, measured ? Amount(recent) : "—", 738, 503, 26, Theme.Ink, true, 154);
            LabelAt(g, "of 10 GB", 739, 543, 15, Theme.Muted, false);
            string status = !measured ? "Waiting for disk samples" : recent == History.Limit ? "Threshold reached" :
                high ? Amount(recent - History.Limit) + " above threshold" :
                Amount(History.Limit - recent) + " below threshold";
            LabelAt(g, status, 611, 594, 15, high ? Theme.Warn : Theme.Ink, true, 282);
            LabelAt(g, AlertNote(history.Alerts, history.LastAlert), 611, 619, 13, Theme.Muted, false, 282);
        }

        internal static string AlertNote(bool enabled, double? last)
        {
            if (last.HasValue) return (enabled ? "" : "Paused  ·  ") + "Last alert at " + Elapsed(last.Value);
            return enabled ? "Tray alert only  ·  No automatic stops" : "Tray notifications paused";
        }
    }
}
