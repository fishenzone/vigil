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
        const int W = 888, H = 862;
        static readonly Color Canvas = Color.FromArgb(15, 18, 24), Panel = Color.FromArgb(24, 29, 37),
            Border = Color.FromArgb(44, 51, 62), White = Color.FromArgb(242, 246, 249),
            Muted = Color.FromArgb(163, 176, 191), Mint = Color.FromArgb(94, 232, 192),
            Blue = Color.FromArgb(149, 179, 255), Gold = Color.FromArgb(255, 195, 115);
        readonly History history = new History();
        readonly Processes processes = new Processes();
        readonly Disk disk = new Disk();
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly Timer timer = new Timer();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        readonly Button[] views = new Button[4];
        View view;
        readonly Button[] ranges = new Button[3];
        readonly Button alerts, minimize, temperatures, measure, live;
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
        internal bool InTray { get { return hidden; } }
        internal bool TrayVisible { get { return tray.Visible; } }
        internal Processes WritersState { get { return processes; } }
        internal int IntervalMs { get { return timer.Interval; } }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        public Dashboard()
        {
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Text = "Vigil";
            BackColor = Canvas;
            DoubleBuffered = true;
            using (var source = typeof(Dashboard).Assembly.GetManifestResourceStream("Vigil.ico"))
                Icon = new Icon(source, 32, 32);
            var screen = Screen.FromPoint(Cursor.Position).WorkingArea;
            using (var surface = CreateGraphics())
                zoom = Math.Min(surface.DpiX / 96f, Math.Min((screen.Width - 24f) / W, (screen.Height - 84f) / H));
            ClientSize = new Size(Px(W), Px(H));
            int dark = 1;
            DwmSetWindowAttribute(Handle, 20, ref dark, 4);

            minimize = ActionButton("To tray", 767, 19, 97, 34, SendToTray);
            minimize.AccessibleDescription = "Keep monitoring in the notification area";
            for (int i = 0; i < windows.Length; i++)
            {
                int seconds = windows[i];
                ranges[i] = ActionButton(new[] { "1 min", "15 min", "1 hour" }[i],
                    620 + 76 * i, 185, 71, 29, delegate { SelectRange(seconds); });
            }
            alerts = ActionButton("On", 778, 436, 64, 30, delegate {
                history.Alerts = !history.Alerts;
                Style(alerts, history.Alerts);
                alerts.Text = history.Alerts ? "On" : "Off";
                alerts.AccessibleName = "Write notifications " + alerts.Text;
                Invalidate();
            });
            alerts.AccessibleName = "Write notifications On";
            Style(alerts, true);
            temperatures = ActionButton("On", 778, 665, 64, 30, delegate {
                thermal.Enabled = !thermal.Enabled;
                Style(temperatures, thermal.Enabled);
                temperatures.Text = thermal.Enabled ? "On" : "Off";
                temperatures.AccessibleName = "Temperature notifications " + temperatures.Text;
                Invalidate();
            });
            temperatures.AccessibleName = "Temperature notifications On";
            Style(temperatures, true);
            measure = ActionButton("Measure writes", 445, 19, 143, 34, ToggleMeasurement);
            measure.AccessibleDescription = "Measure all host writes between two clicks";
            SelectRange(window);

            live = ActionButton("", 369, 433, 141, 30, ToggleLive);
            for (int i = 0; i < views.Length; i++)
            {
                View mode = (View)i;
                views[i] = ActionButton(new[] { "Live", "15 min", "Session", "Spikes" }[i],
                    48 + i * 117, 469, 111, 25, delegate { SelectView(mode); });
                views[i].AccessibleName = "Disk writers " + views[i].Text;
            }
            SelectView(View.Live);
            UpdateLiveButton();
            tray.Icon = Icon;
            tray.Text = Text;
            tray.Visible = true;
            menu.Items.Add("Open Vigil", null, delegate { Restore(); });
            menu.Items.Add("Exit", null, delegate { Close(); });
            tray.ContextMenuStrip = menu;
            tray.MouseClick += delegate(object sender, MouseEventArgs e) {
                if (e.Button == MouseButtons.Left) Restore();
            };
            tray.BalloonTipClicked += delegate { Restore(); };
            timer.Tick += delegate { Sample(); };
            Shown += delegate { Sample(); };
        }

        int Px(float n) { return (int)Math.Round(n * zoom); }

        Button ActionButton(string text, int x, int y, int width, int height, Action action)
        {
            var b = new Button { Text = text, FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand,
                Bounds = new Rectangle(Px(x), Px(y), Px(width), Px(height)),
                Font = new Font("Segoe UI Semibold", 13 * zoom, GraphicsUnit.Pixel),
                UseVisualStyleBackColor = false };
            b.FlatAppearance.BorderSize = 0;
            b.Click += delegate { action(); };
            Style(b, false);
            Controls.Add(b);
            return b;
        }

        static void Style(Button b, bool selected)
        {
            b.ForeColor = selected ? Mint : White;
            b.BackColor = selected ? Color.FromArgb(26, 65, 60) : Border;
            b.FlatAppearance.MouseOverBackColor = selected ? Color.FromArgb(35, 83, 75) : Color.FromArgb(60, 70, 85);
        }

        internal void SelectRange(int seconds)
        {
            window = seconds;
            for (int i = 0; i < windows.Length; i++) Style(ranges[i], windows[i] == seconds);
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
                hidden = false;
                WindowState = FormWindowState.Normal;
                Show();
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
            readings = next;
            string message = thermal.Update(next, hidden);
            if (hidden && message.Length > 0)
                tray.ShowBalloonTip(10000, "Sustained high temperature", message +
                    ". Check workload and cooling.", ToolTipIcon.Warning);
            if (!hidden)
            {
                Invalidate(new Rectangle(0, Px(650), Width, Px(165)));
                if (background) PollHardware(true);
            }
        }

        internal void ToggleMeasurement()
        {
            var raw = disk.Read();
            measurement.Toggle(clock.Elapsed.TotalSeconds, raw, disk.Members);
            measure.Enabled = measurement.Running || raw.HasValue;
            measure.Text = measurement.Running ? "Stop measuring" : "Measure writes";
            Style(measure, measurement.Running);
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
            using (var font = new Font(bold ? "Segoe UI Semibold" : "Segoe UI", size, GraphicsUnit.Pixel))
            using (var brush = new SolidBrush(ink))
            using (var format = new StringFormat(StringFormat.GenericTypographic))
            {
                format.FormatFlags |= StringFormatFlags.NoWrap;
                format.Trimming = StringTrimming.EllipsisCharacter;
                if (right) format.Alignment = StringAlignment.Far;
                g.DrawString(text, font, brush, new RectangleF(x, y, width > 0 ? width : W - x, size * 1.65f), format);
            }
        }

        static void Box(Graphics g, Color color, float x, float y, float w, float h, float radius = 0)
        {
            if (w <= 0) return;
            using (var brush = new SolidBrush(color))
            {
                if (radius == 0) { g.FillRectangle(brush, x, y, w, h); return; }
                float d = Math.Min(radius * 2, Math.Min(w, h));
                using (var path = new GraphicsPath())
                {
                    path.AddArc(x, y, d, d, 180, 90);
                    path.AddArc(x+w-d, y, d, d, 270, 90);
                    path.AddArc(x+w-d, y+h-d, d, d, 0, 90);
                    path.AddArc(x, y+h-d, d, d, 90, 90);
                    path.CloseFigure();
                    g.FillPath(brush, path);
                }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.ScaleTransform(zoom, zoom);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            Box(g, Mint, 24, 19, 34, 34, 8);
            Box(g, Canvas, 32, 35, 4, 9);
            Box(g, Canvas, 39, 27, 4, 17);
            Box(g, Canvas, 46, 31, 4, 13);
            LabelAt(g, "Vigil", 71, 20, 22, White, true);
            Box(g, Border, 140, 26, 1, 21);
            LabelAt(g, "All physical disks", 159, 26, 14, Muted);
            bool error = disk.Error != null;
            Box(g, error ? Gold : Mint, 611, 32, 8, 8, 4);
            LabelAt(g, error ? "Retrying" : "Live  ·  every 2 s", 630, 26, 14, error ? Gold : Mint, true);

            Box(g, Panel, 24, 72, 840, 330, 15);
            LabelAt(g, history.HasGaps ? "Session writes  ·  partial" : "Session writes", 48, 89, 15, Muted, true);
            LabelAt(g, !history.HasData ? "—" : Amount(history.Total), 46, 107, 40, Mint, true, 292);
            Box(g, Border, 341, 98, 1, 51);
            LabelAt(g, "Current rate", 370, 89, 15, Muted, true);
            LabelAt(g, history.Rate.HasValue ? Amount(history.Rate.Value) + "/s" : "—", 369, 118, 27, White, true);
            Box(g, Border, 603, 98, 1, 51);
            LabelAt(g, "Peak in view", 630, 89, 15, Muted, true);
            var visible = history.Samples.Where(s => s.End > history.Now - window).ToArray();
            double peak = visible.Length > 0 ? visible.Max(s => s.Rate) : 0;
            LabelAt(g, visible.Length == 0 ? "—" : Amount(peak) + "/s", 629, 118, 27, White, true);
            Box(g, Border, 48, 171, 792, 1);
            LabelAt(g, "Disk write rate", 48, 187, 17, White, true);
            Chart(g, visible, peak);
            if (e.ClipRectangle.Bottom >= Px(418) && e.ClipRectangle.Top <= Px(634)) Writers(g);
            AlertCard(g);
            HardwareCard(g);
            LabelAt(g, "Session   " + Elapsed(history.Now), 26, 830, 13, Muted, true);
            string footer = error ? "Disk counter unavailable  ·  Retrying automatically" :
                history.HasGaps ? "Sampling gaps excluded from totals" : "History stays in memory  ·  Close to end session";
            if (measurement.Running || measurement.Seconds > 0)
                footer = (measurement.Running ? "Measuring" : "Measured") + "   " + Elapsed(measurement.Seconds)
                    + "   ·   " + (measurement.Bytes.HasValue ? Amount(measurement.Bytes.Value) : "—")
                    + " across all disks" + (measurement.Partial ? "   ·   Partial" : "");
            LabelAt(g, footer, 200, 830, 13, error || measurement.Partial ? Gold :
                measurement.Running ? Mint : Muted, true, 661, true);
        }

        static string Degrees(int? value) { return value.HasValue ? value + " °C" : "—"; }
        static string Metric(double? value, string units)
        {
            return value.HasValue ? value.Value.ToString("0.#") + units : "—";
        }

        static void Stat(Graphics g, int x, string label, string value, string detail, bool warm)
        {
            if (x != 48) Box(g, Border, x - 19, 717, 1, 75);
            LabelAt(g, label, x, 705, 14, Muted, true, 152);
            LabelAt(g, value, x, 727, 24, warm ? Gold : White, true, 154);
            LabelAt(g, detail, x, 768, 13, Muted, false, 154);
        }

        void HardwareCard(Graphics g)
        {
            Box(g, Panel, 24, 650, 840, 164, 15);
            LabelAt(g, "Hardware", 48, 667, 18, White, true);
            bool fresh = readings != null && clock.Elapsed.TotalSeconds - readings.Time <= 45;
            var r = fresh ? readings : new Readings();
            string status = !fresh ? (readings == null && clock.Elapsed.TotalSeconds < 15 ? "Reading sensors…" : "Readings expired") :
                !string.IsNullOrEmpty(thermal.Status) ? "Sustained heat   ·   " + thermal.Status :
                !r.CpuC.HasValue ? "CPU sensor unavailable" : "Controller temperatures  ·  Windows usage";
            LabelAt(g, status, 160, 671, 13, fresh && !string.IsNullOrEmpty(thermal.Status) ? Gold : Muted, false, 410);
            LabelAt(g, "Temperature alerts", 590, 670, 14, White, true, 170, true);
            Stat(g, 48, "CPU", Degrees(r.CpuC), Metric(r.Cpu, "% usage"), r.CpuC >= 90);
            Stat(g, 214, "GPU", Degrees(r.GpuC), Metric(r.Gpu, "% busiest engine"), r.GpuC >= 85);
            Stat(g, 380, "RAM in use", Metric(r.UsedRam, " GiB"),
                 "VRAM   " + Metric(r.Vram, " GiB"), false);
            Stat(g, 546, "Disk 0", Degrees(r.DriveC),
                 r.DriveWarning.HasValue ? "Warn at " + Degrees(r.DriveWarning) : "No warning level",
                 r.DriveC >= r.DriveWarning);
            Stat(g, 712, "Battery", r.BatteryPercent.HasValue ? r.BatteryPercent + "%" : "—",
                 r.BatteryPercent.HasValue ? (r.OnAc ? "AC" : "Battery") + "   " +
                 Metric(r.BatteryWatts, " W") : "Unavailable", false);
        }

        const int LeftX = 134, RightX = 837, BaseY = 355, HeightY = 118;
        void Chart(Graphics g, Interval[] data, double peak)
        {
            double scale = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(1000, peak))));
            double cap = Math.Ceiling(Math.Max(1000, peak) / scale) * scale;
            double seconds = Math.Min(window, Math.Max(20, Math.Ceiling(history.Now / 4) * 4));
            for (int i = 0; i <= 2; i++)
            {
                int y = BaseY - i * HeightY / 2;
                Box(g, Border, LeftX, y, RightX - LeftX, 1);
                LabelAt(g, Amount(cap * i / 2) + "/s", 36, y-9, 12, Muted, false, 85, true);
            }
            for (int i = 0; i <= 4; i++)
            {
                var ago = seconds * (4 - i) / 4;
                string label = ago == 0 ? "Now" : "−" + (ago % 60 == 0 ? ago / 60 + " min" : ago + " s");
                LabelAt(g, label, LeftX + i * (RightX - LeftX) / 4f - (i == 4 ? 25 : 0), 365, 12, Muted);
            }
            if (data.Length == 0)
            {
                LabelAt(g, disk.Error != null ? "Windows disk counter unavailable" : "Waiting for two disk samples…",
                    315, 266, 16, White, true);
                if (disk.Error != null) LabelAt(g, disk.Error, 150, 301, 13, Gold, false, 670);
                return;
            }

            // Each interval occupies its actual duration, including slower tray sampling.
            double from = history.Now - seconds;
            float pixels = (float)((RightX - LeftX) / seconds);
            float lastY = 0;
            double lastEnd = -1;
            Interval? focus = null;
            using (var fill = new LinearGradientBrush(new Point(0, BaseY - HeightY), new Point(0, BaseY),
                Color.FromArgb(86, Mint), Color.FromArgb(7, Mint)))
            using (var pen = new Pen(Mint, 1.8f))
            {
                foreach (var s in data)
                {
                    float x = LeftX + (float)Math.Max(0, s.Start - from) * pixels;
                    float end = LeftX + (float)(s.End - from) * pixels;
                    float y = BaseY - (float)(s.Rate / cap * HeightY);
                    if (y < BaseY) g.FillRectangle(fill, x, y, end-x, BaseY-y);
                    if (lastEnd == s.Start) g.DrawLine(pen, x, lastY, x, y);
                    g.DrawLine(pen, x, y, end, y);
                    if (hover >= x && hover <= end) focus = s;
                    lastY = y;
                    lastEnd = s.End;
                }
            }
            if (history.Rate.HasValue) Box(g, Mint, RightX-4, lastY-4, 8, 8, 4);
            if (focus.HasValue)
            {
                var s = focus.Value;
                Box(g, White, hover, BaseY-HeightY, 1, HeightY);
                LabelAt(g, Elapsed(s.End) + "   ·   " + Amount(s.Rate) + "/s   ·   " + Amount(s.Bytes) + " in interval",
                        189, 190, 13, Mint, true, 424);
            }
            else if (disk.Error != null) LabelAt(g, "Counter unavailable", 189, 190, 13, Gold);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            float x = e.X / zoom, y = e.Y / zoom;
            float next = x >= LeftX && x <= RightX && y >= BaseY-HeightY && y <= BaseY ? x : -1;
            if (hover != next) { hover = next; Invalidate(new Rectangle(0, Px(180), Width, Px(213))); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hover = -1;
            Invalidate();
        }

        void UpdateLiveButton()
        {
            live.Text = !processes.Elevated ? "Admin required" :
                processes.StopPending ? "Retry stop" : processes.Enabled ? "Pause live" : "Start live";
            live.Enabled = processes.Elevated;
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
            for (int i = 0; i < views.Length; i++) Style(views[i], i == (int)mode);
            Invalidate();
        }

        void Writers(Graphics g)
        {
            Box(g, Panel, 24, 418, 510, 216, 15);
            LabelAt(g, "Disk writes by process", 48, 436, 18, White, true);
            bool current = view == View.Live;
            bool spikes = view == View.Spikes;
            Writer[] rows = processes.History.Rows(view);
            if (rows == null || rows.Length == 0)
            {
                string status = processes.Error ?? (!processes.Elevated ? "Live disk events require administrator access" :
                    !processes.Enabled ? "Live disk events paused" :
                    rows == null ? "Collecting disk events…" : processes.Partial ? "Incomplete disk events" : "No disk writes observed in this interval");
                LabelAt(g, status, 48, 538, 15, Muted, false, 460);
            }
            else
            {
                for (int i = 0; i < rows.Length; i++)
                {
                    var r = rows[i];
                    int y = 499 + i * 24;
                    LabelAt(g, r.Name, 48, y, 14, White, true, 145);
                    LabelAt(g, r.Pid == 0 ? "—" : r.Pid.ToString(), 196, y+1, 12, Muted, false, 50, true);
                    if (spikes)
                        LabelAt(g, DateTime.FromFileTime(r.Slot).ToString("MM-dd HH:mm:ss"), 265, y+1, 13, Blue);
                    else
                    {
                        Box(g, Border, 265, y+7, 126, 6, 3);
                        Box(g, Blue, 265, y+7, Math.Max(2, (float)(126*r.Bytes/rows[0].Bytes)), 6, 3);
                    }
                    LabelAt(g, current ? Amount(r.Rate) + "/s" : Amount(r.Bytes), 396, y, 14, White, true, 114, true);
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
            LabelAt(g, (partial ? "Partial  ·  " : "") + note, 48, 599, 13, partial ? Gold : Muted, false, 462);
        }

        void AlertCard(Graphics g)
        {
            Box(g, Panel, 550, 418, 314, 216, 15);
            LabelAt(g, "Write alert", 573, 436, 18, White, true);
            long recent = history.Recent(900);
            bool measured = history.Samples.Any(s => s.Start >= history.Now - 900);
            Color ink = recent >= History.Limit ? Gold : Mint;
            LabelAt(g, history.RecentHasGaps ? "Last 15 minutes  ·  partial" : "Last 15 minutes",
                573, 478, 14, history.RecentHasGaps ? Gold : Muted);
            LabelAt(g, measured ? Amount(recent) : "—", 573, 498, 26, ink, true);
            LabelAt(g, "/ 10 GB", 749, 507, 16, Muted, false, 90, true);
            Box(g, Border, 573, 546, 266, 7, 3);
            Box(g, ink, 573, 546, Math.Min(266, 266f * recent / History.Limit), 7, 3);
            LabelAt(g, !history.Alerts ? "Notifications paused" :
                recent >= History.Limit ? "High disk activity" : "Notify in tray at 10 GB in 15 min",
                573, 573, 14, recent >= History.Limit ? Gold : White, true);
            LabelAt(g, history.LastAlert.HasValue ? "Threshold crossed at " + Elapsed(history.LastAlert.Value) :
                "No processes will be stopped.", 573, 599, 13, Muted);
        }
    }
}
