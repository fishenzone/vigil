using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Thread = System.Threading.Thread;
using System.Windows.Forms;

namespace Vigil
{
    internal static class Tests
    {
        static int count;
        static void Check(bool ok, string description)
        {
            if (!ok) throw new Exception(description);
            count++;
        }

        static void Logic()
        {
            var h = new History();
            h.Observe(0, 100000000000, true);
            Check(!h.Rate.HasValue && h.Total == 0, "Startup counts data before launch");
            h.Observe(2.5, 100000000250, true);
            Check(h.Rate == 100 && h.Total == 250, "Rate must use elapsed time");
            h.Observe(5, 100000000250, true);
            Check(h.Rate == 0, "Idle interval");
            h.Observe(6, null, true);
            h.Observe(7, 100000004000, true);
            Check(h.Total == 250 && !h.Rate.HasValue && h.HasGaps, "Missing sample");
            h.Observe(9, 0, true);
            Check(h.Total == 250 && !h.Rate.HasValue, "Counter reset");
            h.Observe(80, 500, true);
            Check(h.Total == 250 && !h.Rate.HasValue, "Long sleep");
            h.Observe(82, 600, true);
            Check(h.Total == 350 && h.Recent(3) == 100 && h.Recent(1) == 0, "Window boundary");

            h = new History();
            h.Observe(0, 0, true);
            Check(!h.Observe(1, History.Limit-1, true), "Early notification");
            Check(h.Observe(2, History.Limit, true), "Missing notification");
            Check(!h.Observe(4, History.Limit+1, true), "Duplicate notification");
            h.Observe(905, History.Limit+1, true);
            Check(!h.Observe(910, 3*History.Limit, true), "Cooldown");
            h.Observe(1811, 3*History.Limit, true);
            Check(h.Observe(1815, 4*History.Limit, true), "New threshold crossing");
            h.Alerts = false;
            h.Observe(4000, 4*History.Limit, true);
            Check(!h.Observe(4005, 5*History.Limit, true), "Disabled notification");
            h = new History();
            for (int i=0; i<=4000; i++) h.Observe(i*2, i, true);
            Check(h.Samples.Count == 1800 && h.Total == 4000 && h.Recent(900) == 450, "History bounds");
            h.Observe(12000, 5000, false);
            Check(h.HasData && h.Total == 4000 && h.Samples.Count == 0, "Expired history hides total");
            h = new History();
            h.Observe(0, 0, false, "A");
            Check(!h.Observe(2, History.Limit, false, "A") && h.LastAlert == null, "Visible cooldown");
            h.Observe(905, History.Limit, true, "A");
            Check(h.Observe(907, 2 * History.Limit, true, "A"), "Tray crossing after visible crossing");
            h.Observe(909, 4 * History.Limit, true, "A|B");
            Check(h.Total == 2 * History.Limit && h.HasGaps && !h.Rate.HasValue, "Disk added");
            h.Observe(911, 4 * History.Limit + 10, true, "A|B");
            Check(h.Total == 2 * History.Limit + 10, "Disk change recovery");
            Check(h.RecentHasGaps, "Partial 15-minute total not labeled");
            for (int i=1; i<=15; i++) h.Observe(911 + i*60, 4*History.Limit + 10, true, "A|B");
            Check(!h.RecentHasGaps && h.HasGaps, "Expired gap incorrectly tainted current window");
            var drives = new Disk();
            drives.Track(new Dictionary<string, long> { {"A", 500}, {"B", 600} });
            string members = drives.Members;
            drives.Track(new Dictionary<string, long> { {"B", 900}, {"A", 500} });
            Check(drives.Members == members, "Reordered disks changed identity");
            drives.Track(new Dictionary<string, long> { {"A", 1}, {"B", 2000} });
            Check(drives.Members != members, "Growing total hid a single drive reset");
            var writers = new WriterHistory();
            long start = DateTime.UtcNow.ToFileTimeUtc();
            var batch = new[] {
                new Writer { Pid=0, Name="Unattributed", Bytes=1000, Slot=start },
                new Writer { Pid=4, Name="System", Bytes=800, Slot=start },
                new Writer { Pid=19, Name="First", Started=1, Bytes=400, Slot=start },
                new Writer { Pid=18, Name="Second", Bytes=400, Slot=start },
                new Writer { Pid=1, Name="Small", Bytes=200, Slot=start }
            };
            writers.Add(batch, 2, start + WriterHistory.Step);
            var top = writers.Live;
            Check(top.Length == 4 && top[0].Name == "Unattributed" && top[0].Rate == 500 &&
                top[1].Name == "System" && top[2].Pid == 18 && top[3].Pid == 19, "Physical write ranking");
            long next = start + WriterHistory.Step;
            writers.Add(new[] {
                new Writer { Pid=19, Name="First", Started=1, Bytes=950, Slot=next },
                new Writer { Pid=19, Name="New", Started=2, Bytes=1200, Slot=next+WriterHistory.Step },
                new Writer { Pid=1, Name="Small", Bytes=1000, Slot=next }
            }, 6, next+2*WriterHistory.Step);
            var totals = writers.Rows(View.Session);
            Check(totals[0].Bytes == 1350 && totals[0].Name == "First" && totals[1].Name=="Small"
                && totals[2].Name=="New", "Lifetime identity and non-top writer");
            Check(writers.Rows(View.Spikes)[0].Bytes == 1200 && writers.Rows(View.Spikes)[0].Slot == next+WriterHistory.Step, "Spike time and size");
            writers.Expire(start + TimeSpan.TicksPerSecond * 900);
            Check(writers.Rows(View.Recent)[0].Bytes == 1350, "Inclusive cutoff");
            writers.Expire(start + TimeSpan.TicksPerSecond * 901);
            Check(writers.Rows(View.Recent)[2].Bytes == 950, "Expire old bucket");
            writers.Add(new Writer[0], 6, start + TimeSpan.TicksPerSecond * 910);
            Check(writers.Live.Length == 0 && writers.Rows(View.Recent).Length == 0
                && writers.Rows(View.Session)[0].Bytes == 1350, "Empty frame retains session");
            writers = new WriterHistory();
            writers.Add(Enumerable.Range(1, 5000).Select(i => new Writer { Pid=(uint)i, Started=5, Slot=start, Bytes=1 }), 6, next);
            Check(writers.Partial && writers.Bytes==5000, "Session bounded, bytes preserved");
            writers.Add(new[] {
                new Writer { Pid=5010, Started=6, Name="Database", Slot=next, Bytes=2000 },
                new Writer { Pid=5011, Started=6, Name="Download", Slot=next, Bytes=1000 },
                new Writer { Pid=5010, Started=6, Name="Database", Slot=next+WriterHistory.Step, Bytes=400 }
            }, 4, next + 2*WriterHistory.Step);
            Check(writers.Live[0].Pid == 5010 && writers.Live[0].Rate == 600 && writers.Live[1].Pid == 5011,
                  "Session identity limit hid new live writers");
            Check(writers.Rows(View.Recent)[0].Pid == 5010 && writers.Rows(View.Recent)[0].Bytes == 2400,
                  "Session identity limit hid recent writers");
            Check(writers.Rows(View.Session)[0].Bytes == 4304, "Session overflow lost bytes");
            Check(!writers.RecentPartial && !writers.SpikesPartial, "Session cap leaked into other views");
            writers = new WriterHistory();
            writers.Add(new[] {
                new Writer { Pid=4, Slot=start, Bytes=300 },
                new Writer { Pid=4, Slot=next, Bytes=5000 }
            }, 3, next + TimeSpan.TicksPerSecond);
            Check(writers.Rows(View.Session).Single().Bytes == 5300 &&
                  writers.Rows(View.Spikes).Single().Bytes == 300 &&
                  writers.Rows(View.Recent).Single().Bytes == 300, "Pause counted an unfinished interval as complete");
            writers = new WriterHistory();
            writers.Add(new[] {
                new Writer { Pid=4, Slot=start, Bytes=5000 },
                new Writer { Pid=4, Slot=next, Bytes=300 }
            }, 3, next + WriterHistory.Step, start + TimeSpan.TicksPerSecond);
            Check(writers.Rows(View.Session).Single().Bytes == 5300 &&
                  writers.Rows(View.Spikes).Single().Bytes == 300 &&
                  writers.Rows(View.Recent).Single().Bytes == 300, "Startup counted an unfinished interval as complete");
            RollingLimit(start);
            DelayedWriters(start);
            Check(DiskTrace.SameThread(100, 100) && !DiskTrace.SameThread(201, 200) &&
                !DiskTrace.SameThread(0, 200), "Thread reuse or missing identity");
            Check(DiskTrace.Covers(0, 100) && DiskTrace.Covers(100, 100) &&
                !DiskTrace.Covers(99, 100), "Reused issuer within interval");
            IntPtr payload = Marshal.AllocHGlobal(52);
            try
            {
                uint tid;
                long bytes;
                Marshal.WriteInt32(payload, 8, 4096);
                Marshal.WriteInt32(payload, 48, 77);
                Marshal.WriteInt32(payload, 40, 88);
                var r = new DiskTrace.Record { Provider = DiskTrace.DiskProvider, Data = payload,
                    Length = 52, Version = 3, Opcode = 11 };
                Check(DiskTrace.IsWrite(r) && DiskTrace.Decode(r, out tid, out bytes) && tid == 77 && bytes == 4096, "DiskIo v3 x64 issuer");
                r.Flags = 0x20;
                Check(DiskTrace.Decode(r, out tid, out bytes) && tid == 88, "DiskIo v3 x86 issuer");
                r.Length = 12;
                Check(!DiskTrace.Decode(r, out tid, out bytes), "Short event");
                r.Length = 52;
                r.Version = 2;
                Check(!DiskTrace.Decode(r, out tid, out bytes), "Unknown event version");
                r.Opcode = 10;
                Check(!DiskTrace.IsWrite(r), "Disk reads excluded");
                r.Opcode = 11;
                r.Provider = Guid.NewGuid();
                Check(!DiskTrace.IsWrite(r), "Other providers excluded");
                EventBuckets(payload);
            }
            finally { Marshal.FreeHGlobal(payload); }
            using (var losses = new DiskTrace())
                Check(!losses.Missing(0,0) && losses.Missing(1,0) && !losses.Missing(1,0)
                    && losses.Missing(1,1) && !losses.Missing(1,1), "Loss must affect only the current frame");
            Check(Dashboard.Amount(10000000000) == "10 GB", "Decimal GB");
            var disk = new Disk();
            Check(disk.Read().HasValue, "Windows disk counter: " + disk.Error);
            using (var processes = new Processes())
            {
                processes.Refresh(0);
                if (processes.Elevated) Thread.Sleep(6000); // Wait for real UTC buckets and ETW delivery.
                processes.Refresh(6);
                Check(processes.Error == null && processes.Enabled == processes.Elevated &&
                    (processes.Top != null) == processes.Elevated, "Windows disk events: " + processes.Error);
                processes.Pause();
                Check(processes.Top == null && processes.Bytes == 0, "Pause clears live rows");
                if (processes.Elevated)
                {
                    processes.Refresh(12);
                    using (var duplicate = new Processes())
                    {
                        duplicate.Refresh(0);
                        Check(!duplicate.Enabled && duplicate.Error != null && duplicate.Error.Contains("already in use"),
                            "Duplicate kernel logger started");
                    }
                    processes.Refresh(18);
                    Check(processes.Enabled && processes.Error == null, "Duplicate stopped the original logger");
                    processes.Toggle(19);
                    Check(!processes.Enabled && processes.Error == null, "Pause");
                    processes.Toggle(20);
                    Check(processes.Enabled && processes.Top == null && processes.Error == null, "Restart");
                }
            }
        }

        static void RollingLimit(long start)
        {
            var history = new WriterHistory();
            const int count = 80;
            for (int i = 0; i < 420; i++)
            {
                long slot = start + i * WriterHistory.Step;
                history.Add(Enumerable.Range(1, count).Select(pid => new Writer {
                    Pid = (uint)pid, Started = 1, Slot = slot, Bytes = 1
                }), 2, slot + WriterHistory.Step);
            }
            Check(history.RecentPartial && !history.Partial && !history.SpikesPartial &&
                history.Rows(View.Recent)[0].Bytes == 410 && history.Rows(View.Session)[0].Bytes == 420,
                "Rolling capacity must expire only the oldest intervals");
            history.Add(new[] {
                new Writer { Pid=1, Started=1, Slot=start + 10 * WriterHistory.Step, Bytes=500, Late=true },
                new Writer { Pid=1, Started=1, Slot=start + 11 * WriterHistory.Step, Bytes=100, Late=true }
            }, 2, start + 421 * WriterHistory.Step);
            Check(history.Observed(1, 1) == 1020 && history.SpikesPartial &&
                history.Rows(View.Spikes)[0].Bytes == 101 && history.Rows(View.Recent)[0].Bytes == 509,
                "Late correction crossed a partially evicted bucket");
            history.Expire(start + 921 * TimeSpan.TicksPerSecond);
            Check(!history.RecentPartial && history.Rows(View.Recent)[0].Bytes == 509, "Stale capacity warning");
            history.MarkGap(start + 921 * TimeSpan.TicksPerSecond);
            Check(history.RecentPartial && history.SpikesPartial && history.Partial, "Missing gap warning");
            history.Expire(start + 1821 * TimeSpan.TicksPerSecond);
            Check(!history.RecentPartial && history.Rows(View.Recent).Length == 0 &&
                history.SpikesPartial && history.Partial, "Rolling gap did not expire independently");
            history.Add(new[] { new Writer { Pid=4, Slot=start, Bytes=99 } }, 2, start + WriterHistory.Step);
            history.Expire(start);
            Check(history.RecentPartial && history.Rows(View.Recent).Length == 0 &&
                history.Rows(View.Session).Length > 0, "Backward time adjustment retained future intervals");
            Check(!DiskTrace.ClockChanged(start, start + TimeSpan.TicksPerSecond / 2) &&
                DiskTrace.ClockChanged(start, start - WriterHistory.Step) &&
                DiskTrace.ClockChanged(start, start + WriterHistory.Step), "QPC and UTC discontinuity detection");
        }

        static void DelayedWriters(long start)
        {
            long step = WriterHistory.Step;
            var history = new WriterHistory();
            history.Add(Enumerable.Range(1, 5).Select(i => new Writer {
                Pid = (uint)i, Started = 7, Slot = start + step, Bytes = i * 10
            }), 2, start + 2 * step);
            history.Add(new[] {
                new Writer { Pid=1, Started=7, Slot=start, Bytes=25, Late=true },
                new Writer { Pid=1, Started=7, Slot=start+step, Bytes=100, Late=true },
                new Writer { Pid=1, Started=8, Slot=start+step, Bytes=80, Late=true },
                new Writer { Pid=1, Started=7, Slot=start+2*step, Bytes=20 }
            }, 2, start + 3*step);
            var top = history.Rows(View.Spikes);
            Check(top.Length == 4 && top[0].Bytes == 110 && top[0].Slot == start+step &&
                top[1].Started == 8 && top[1].Bytes == 80, "Late updates lost or merged across lifetimes");
            Check(history.Live.Single().Rate == 10 && history.Bytes == 20 && history.DelayedBytes == 205 &&
                history.Observed(1, 7) == 155 && history.Rows(View.Recent)[0].Bytes == 155 &&
                !history.SpikesPartial && !history.RecentPartial, "Delayed writes shifted into current frame");
            history.Expire(start + 901 * TimeSpan.TicksPerSecond);
            Check(history.Rows(View.Recent)[0].Bytes == 130, "Out-of-order interval did not expire");
            history.Expire(start + 903 * TimeSpan.TicksPerSecond);
            Check(history.Rows(View.Recent).Single().Bytes == 20 && history.Rows(View.Spikes)[0].Bytes == 110,
                "Corrected interval left a residual or removed a session spike");
            history.Add(new[] { new Writer { Pid=1, Started=7, Slot=start, Bytes=500, Late=true } },
                2, start + 905 * TimeSpan.TicksPerSecond);
            Check(history.Observed(1, 7) == 655 && history.Rows(View.Recent).Length == 0 &&
                history.Live.Length == 0 && history.SpikesPartial, "Expired correction invented a spike");
        }

        [DllImport("kernel32.dll")]
        static extern uint GetCurrentThreadId();

        static void EventBuckets(IntPtr payload)
        {
            long step = WriterHistory.Step;
            long start = (DateTime.UtcNow.ToFileTimeUtc() / step + 1) * step;
            var r = new DiskTrace.Record { Provider = DiskTrace.DiskProvider, Data = payload,
                Length = 52, Version = 3, Opcode = 11, Time = start };
            using (var trace = new DiskTrace())
            using (var self = Process.GetCurrentProcess())
            {
                trace.Take(start + DiskTrace.DeliveryDelay);
                Marshal.WriteInt32(payload, 8, 4096);
                Marshal.WriteInt32(payload, 48, (int)GetCurrentThreadId());
                Marshal.WriteInt64(payload, 40, Stopwatch.Frequency);
                Check(DiskTrace.Issued(r) == start - TimeSpan.TicksPerSecond &&
                    !DiskTrace.SameThread(start - 1, DiskTrace.Issued(r)), "Reused issuer before write completion");
                Marshal.WriteInt64(payload, 40, 0);
                trace.Receive(ref r);
                r.Time = start + step - 1;
                trace.Receive(ref r);
                // Same TID, but this delayed request predates the cached issuing thread.
                Marshal.WriteInt64(payload, 40, long.MaxValue);
                trace.Receive(ref r);
                Marshal.WriteInt64(payload, 40, 0);
                r.Time++;
                Marshal.WriteInt32(payload, 48, -1);
                trace.Receive(ref r);
                var rows = trace.Take(start + step + DiskTrace.DeliveryDelay);
                Check(rows.Single(w => w.Pid == 0).Bytes == 4096, "Invalid issue time credited to a cached writer");
                var row = rows.Single(w => w.Pid != 0);
                Check(!trace.Incomplete && trace.Seconds == 2 && row.Pid == self.Id &&
                    row.Bytes == 8192 && row.Slot == start, "Event attribution or bucket boundary");
                r.Time--;
                trace.Receive(ref r);
                var frame = trace.Take(start + 2 * step + DiskTrace.DeliveryDelay);
                row = frame.Single(w => !w.Late);
                Check(!trace.Incomplete && row.Pid == 0 && row.Bytes == 4096 && row.Slot == start + step,
                    "Late event shifted into wrong interval");
                var history = new WriterHistory();
                history.Add(rows, 2, start + step + DiskTrace.DeliveryDelay);
                history.Add(frame, 2, start + 2 * step + DiskTrace.DeliveryDelay);
                Check(trace.LateEvents == 1 && history.Bytes == 4096 && history.Observed(0, 0) == 12288 &&
                    history.Rows(View.Spikes).Length == 3 && history.Rows(View.Recent).Single(w => w.Pid == 0).Bytes == 12288 &&
                    history.Rows(View.Spikes).Single(w => w.Pid == 0 && w.Slot == start).Bytes == 8192,
                    "Late events must update their original bucket exactly once");
                Check(trace.Take(start + 3 * step + DiskTrace.DeliveryDelay).Count == 0 &&
                    !trace.Incomplete && trace.Seconds == 2, "Empty frame or lingering loss");
                // Simulate a burst through the native callback path without touching the disk.
                r.Time = start + 3 * step;
                Marshal.WriteInt32(payload, 48, (int)GetCurrentThreadId());
                for (int i = 0; i < 65536; i++) trace.Receive(ref r);
                var burst = trace.Take(start + 4 * step + DiskTrace.DeliveryDelay).Single();
                Check(!trace.Incomplete && burst.Pid == self.Id && burst.Bytes == 65536L * 4096,
                    "High-frequency completions lost or counted twice");
            }
        }

        static void HardwareTests()
        {
            Check(Sensors.Matches("CANGLONG Series-X8xR55xP-B2", "N.1.49MRO58", 1, 55), "Firmware gate");
            Check(!Sensors.Matches("Other", "N.1.49MRO58", 1, 55) &&
                !Sensors.Matches("CANGLONG Series-X8xR55xP-B2", "N.1.49MRO58", 1, 54) &&
                !Sensors.Matches("CANGLONG Series-X8xR55xP-B2", "N.1.40MRO56", 1, 55), "Firmware mismatch");
            var sample = new Readings();
            var data = new byte[40];
            data[0] = data[4] = 40;
            data[10] = 83;
            data[12] = 1;
            data[26] = 42;
            Sensors.ParseDisk(sample, data, 32);
            Check(sample.DriveC == null, "Short storage response");
            Sensors.ParseDisk(sample, data, 40);
            Check(sample.DriveC == 42 && sample.DriveWarning == 83, "Composite temperature");
            data[26] = 255;
            sample = new Readings();
            Sensors.ParseDisk(sample, data, 40);
            Check(sample.DriveC == null, "Invalid disk temperature");

            var state = new byte[32];
            state[1] = state[3] = 1;
            state[8] = 100;
            state[12] = 60;
            BitConverter.GetBytes(-14000).CopyTo(state, 16);
            Hardware.Battery(sample, state);
            Check(sample.BatteryPercent == 60 && sample.BatteryWatts == -14, "Battery discharge sign and units");
            state[3] = 0;
            state[2] = state[0] = 1;
            BitConverter.GetBytes(26000).CopyTo(state, 16);
            Hardware.Battery(sample, state);
            Check(sample.OnAc && sample.BatteryWatts == 26, "Charging sign and units");
            var before = new Dictionary<string, long> {
                {"pid_1_luid_a_eng_0", 10}, {"pid_2_luid_a_eng_0", 0}, {"pid_2_luid_b_eng_0", 0} };
            var after = new Dictionary<string, long> {
                {"pid_1_luid_a_eng_0", 3000010}, {"pid_2_luid_a_eng_0", 5000000}, {"pid_2_luid_b_eng_0", 7000000} };
            Check(GraphicsCounters.Busiest(before, after, 2) == 40, "GPU engine grouping and time units");
            Check(GraphicsCounters.Busiest(before, after, 30) == null, "Stale GPU baseline");

            var thermal = new Thermal();
            sample = new Readings { CpuC = 92, Cpu = 80 };
            for (int i = 0; i <= 150; i += 30)
            {
                sample.Time = i;
                Check(thermal.Update(sample, true) == "", "Heavy CPU load below high threshold");
            }
            sample.Cpu = 5;
            for (int i=180; i<300; i+=30)
            {
                sample.Time = i;
                Check(thermal.Update(sample, true) == "", "Transient heat");
            }
            sample.Time = 300;
            Check(thermal.Update(sample, true).Contains("CPU"), "Low-load heat trigger");
            sample.Time = 330;
            Check(thermal.Update(sample, true) == "" && thermal.Status == "CPU", "Duplicate heat warning");
            thermal = new Thermal();
            sample = new Readings { CpuC = 96 };
            thermal.Update(sample, true);
            sample.Time = 30;
            thermal.Update(sample, true);
            sample.Time = 60;
            Check(thermal.Update(sample, true).Contains("CPU"), "Sustained hot CPU");
            sample.Time = 130;
            Check(thermal.Update(sample, true) == "" && thermal.Status == "", "Gap breaks heat streak");
            sample.Time = 160;
            sample.CpuC = null;
            thermal.Update(sample, true);
            sample.Time = 190;
            sample.CpuC = 96;
            Check(thermal.Update(sample, true) == "" && thermal.Status == "", "Missing sensor breaks heat streak");
            thermal = new Thermal { Enabled = false };
            sample = new Readings { GpuC = 88, DriveC = 84, DriveWarning = 83, DriveSample = true };
            for (int i=0; i<=120; i+=30)
            {
                sample.Time = i;
                Check(thermal.Update(sample, true) == "", "Silenced alerts");
            }
            Check(thermal.Status.Contains("GPU") && thermal.Status.Contains("Disk 0"), "Visible warnings");
            thermal = new Thermal();
            sample = new Readings { CpuC = 96, Cpu = 5, DriveC = 85, DriveWarning = 83 };
            for (int i=0; i<=120; i+=30)
            {
                sample.Time = i;
                sample.DriveSample = i == 0 || i == 60;
                string result = thermal.Update(sample, i >= 90);
                Check((i == 90 ? result == "CPU 96 °C" : result == ""), "Minimize, CPU dedup or cached SSD alert");
            }
            sample.Time = 125;
            sample.DriveSample = true;
            Check(thermal.Update(sample, true) == "Disk 0 85 °C", "SSD fresh observation");
            var pending = new System.Threading.Tasks.TaskCompletionSource<Readings>().Task;
            Check(Hardware.Begin(ref pending, d => { throw new Exception("Duplicate worker"); }, 0) == null,
                  "A busy sensor was queued again");
        }

        static void MeasureTests()
        {
            var m = new Measurement();
            m.Toggle(0, null, null);
            Check(!m.Running, "Started with no counter");
            m.Toggle(2, 800, "A");
            m.Update(2.5, 850, "A");
            m.Toggle(3, 900, "A");
            m.Update(4, 2000, "A");
            Check(!m.Running && !m.Partial && m.Bytes == 100 && m.Seconds == 1, "Window excludes other writes");
            m.Toggle(5, 2000, "A");
            m.Toggle(6, null, "A");
            Check(m.Partial && m.Bytes == null, "Gaps in isolated window");
            m.Toggle(7, 3000, "A");
            m.Toggle(8, 9000, "A|B");
            Check(m.Partial && m.Bytes == null, "Measurement after drive change");
        }

        // Benchmark overhead only. This includes device and pipe I/O.
        [StructLayout(LayoutKind.Sequential)]
        struct Io { public ulong Reads, Writes, Other, ReadBytes, WriteBytes, OtherBytes; }
        [DllImport("kernel32.dll")]
        static extern bool GetProcessIoCounters(Microsoft.Win32.SafeHandles.SafeProcessHandle process, out Io io);

        static ulong Written(Process process)
        {
            Io io;
            if (!GetProcessIoCounters(process.SafeHandle, out io))
                throw new Exception("Cannot read diagnostic I/O");
            return io.WriteBytes;
        }

        static void DiskWriter()
        {
            using (var self = Process.GetCurrentProcess())
            using (var trace = new DiskTrace())
            {
                trace.Start();
                CheckTrace("Vigil-Disk-Checks", true);
                TestWrite();
                long end = trace.Now;
                long due = end - end % WriterHistory.Step + WriterHistory.Step + DiskTrace.DeliveryDelay;
                while (trace.Now < due) Thread.Sleep(100);
                var sample = trace.Take(trace.Now);
                bool partial = trace.Incomplete;
                // Stop flushes ETW and joins the consumer. Taking a snapshot after
                // a fixed sleep can miss the final buffer even on a healthy trace.
                sample.AddRange(trace.Stop());
                partial |= trace.Incomplete;
                long started = self.StartTime.ToFileTimeUtc();
                long attributed = sample.Where(w => w.Pid == self.Id && w.Started == started &&
                    string.Equals(w.Name, self.ProcessName, StringComparison.OrdinalIgnoreCase)).Sum(w => w.Bytes);
                Console.WriteLine("Write-through expected={0}B self={1}B total={2}B unknown={3}B system={4}B partial={5}",
                    TestBytes, attributed, sample.Sum(w => w.Bytes), sample.Where(w => w.Pid == 0).Sum(w => w.Bytes),
                    sample.Where(w => w.Pid == 4).Sum(w => w.Bytes), partial);
                Check(!partial && attributed >= TestBytes, "Write-through disk request missing or wrongly attributed");
            }
        }

        const int TestBytes = 256 * 1024;
        static void TestWrite()
        {
            var path = Path.Combine(Path.GetTempPath(), "Vigil-test-" + Guid.NewGuid().ToString("N"));
            var data = new byte[TestBytes];
            new Random(17).NextBytes(data);
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.WriteThrough | FileOptions.DeleteOnClose))
            {
                file.Write(data, 0, data.Length);
                file.Flush(true);
            }
        }

        static void SlowBattery()
        {
            var release = new System.Threading.Tasks.TaskCompletionSource<bool>();
            int requests = 0;
            var hw = new Hardware(value => {
                System.Threading.Interlocked.Increment(ref requests);
                release.Task.Wait(6000);
                value.BatteryPercent = 99;
            });
            try
            {
                var first = hw.Read(0, false);
                var second = hw.Read(6, false);
                Check(!first.BatteryPercent.HasValue && !second.BatteryPercent.HasValue && requests == 1,
                      "Late battery result or duplicate request");
                Check(second.Cpu.HasValue && second.UsedRam > 0 &&
                      (!second.SupportedBoard || second.CpuC.HasValue), "Battery blocked other sensors");
            }
            finally { release.SetResult(true); }
        }

        [DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

        // DrawToBitmap prints the whole form. On screen, each button receives
        // WM_PAINT separately and can inherit pixels from a reused WinForms buffer.
        static void CheckButtonPaint(GlassButton button, Bitmap frame, Point origin)
        {
            using (var actual = new Bitmap(button.Width, button.Height))
            using (var g = Graphics.FromImage(actual))
            {
                g.Clear(Color.Magenta);
                var dc = g.GetHdc();
                try { SendMessage(button.Handle, 0x000F, dc, IntPtr.Zero); }
                finally { g.ReleaseHdc(dc); }

                for (int y = 0; y < actual.Height; y += 3)
                    for (int x = 0; x < actual.Width; x += 3)
                    {
                        var expected = frame.GetPixel(origin.X + button.Left + x, origin.Y + button.Top + y);
                        var pixel = actual.GetPixel(x, y);
                        if (pixel.R != expected.R || pixel.G != expected.G || pixel.B != expected.B)
                            throw new Exception("Stale button pixels in " + (button.AccessibleName ?? button.Text) +
                                " at " + x + "," + y + " expected " + expected + " got " + pixel);
                    }
            }
        }

        static Bitmap Capture(Dashboard app)
        {
            // A hidden form can have a handle while all its buttons are still
            // missing. Force creation, then verify the ink in the rendered image.
            var buttons = app.Controls.OfType<GlassButton>().ToArray();
            Check(buttons.Length == 13 && buttons.All(b => b.Handle != IntPtr.Zero), "Missing control");
            Check(Screen.FromControl(app).WorkingArea.Contains(app.Bounds), "Dashboard starts offscreen");
            Check(buttons.All(b => app.ClientRectangle.Contains(b.Bounds) &&
                !buttons.Any(other => b != other && b.Bounds.IntersectsWith(other.Bounds))),
                "Overlapping or clipped control at " + app.Zoom);
            using (var frame = new Bitmap(app.Width, app.Height))
            {
                app.DrawToBitmap(frame, new Rectangle(Point.Empty, app.Size));
                var origin = app.PointToScreen(Point.Empty);
                origin.Offset(-app.Left, -app.Top);
                var client = new Rectangle(origin, app.ClientSize);
                Check(new Rectangle(Point.Empty, frame.Size).Contains(client),
                    "Client " + client + " exceeds capture " + frame.Size);
                // Right-aligned chart labels and centred buttons must not change
                // the alignment of later headings, even on a second theme render.
                foreach (var heading in new[] {new Rectangle(72, 17, 61, 38),
                    new Rectangle(46, 427, 169, 28), new Rectangle(46, 685, 102, 28)})
                {
                    var area = Rectangle.Round(new RectangleF(heading.X*app.Zoom, heading.Y*app.Zoom,
                        heading.Width*app.Zoom, heading.Height*app.Zoom));
                    area.Offset(origin);
                    Check(HasInk(frame, area), "Misplaced heading at " + heading);
                }
                foreach (var b in buttons)
                {
                    var r = b.Bounds;
                    r.Offset(origin);
                    r.Inflate(-r.Width/5, -r.Height/4);
                    Check(HasInk(frame, r), "Blank control " + (b.AccessibleName ?? b.Text) + " at " + app.Zoom);
                    CheckButtonPaint(b, frame, origin);
                }
                return frame.Clone(client, frame.PixelFormat);
            }
        }

        static bool HasInk(Bitmap image, Rectangle area)
        {
            // A missing label leaves only the gently shaded face in the centre.
            int low = 765, high = 0;
            for (int y = area.Top; y < area.Bottom; y++)
                for (int x = area.Left; x < area.Right; x++)
                {
                    var c = image.GetPixel(x, y);
                    int sum = c.R + c.G + c.B;
                    low = Math.Min(low, sum);
                    high = Math.Max(high, sum);
                    if (high - low > 140) return true;
                }
            return false;
        }

        static void Example(Dashboard app)
        {
            long counter = 0;
            app.Data.Observe(0, counter, false);
            int[] rates = { 13,8,8,18,14,14,42,120,152,152,106,38,28,30,18,
                            15,32,28,75,134,196,171,101,63,38,31,31,52,68,54 };
            foreach (int rate in rates)
                app.Data.Observe(app.Data.Now+2, counter += rate*2000000L, false);
            app.WritersState.History.Add(new[] {
                new Writer { Pid=8204, Name="postgres", Bytes=2150000000, Slot=WriterHistory.Step },
                new Writer { Pid=4, Name="System", Bytes=840000000, Slot=WriterHistory.Step },
                new Writer { Pid=13260, Name="msbuild", Bytes=530000000, Slot=WriterHistory.Step },
                new Writer { Pid=9812, Name="git", Bytes=180000000, Slot=WriterHistory.Step }
            }, 60, 30*WriterHistory.Step);
            app.SelectView(View.Session);
            app.ApplyReadings(new Readings { CpuC=64, GpuC=43, Cpu=16.2, Gpu=8, UsedRam=18.6,
                Vram=1.2, DriveC=39, DriveWarning=83, BatteryPercent=80, OnAc=true, BatteryWatts=0 });
            var live = app.Controls.OfType<GlassButton>().Single(b => b.Text == "Admin required" || b.Text == "Pause live");
            live.Enabled = live.Active = true;
            live.Text = "Pause live";
            Check(!app.TrayVisible && app.Data.Total == 3700000000, "Example state");
        }

        // Synthetic data only. Do not show the form, start the timer or open an ETW session.
        static void Design(bool export)
        {
            using (var app = new Dashboard(1))
            {
                Example(app);
                foreach (bool dark in new[] {false, true})
                {
                    app.ApplyTheme(new Glass(dark, true, false));
                    using (var image = Capture(app))
                    {
                        if (export)
                            image.Save(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, dark ? "dark.png" : "light.png"),
                                System.Drawing.Imaging.ImageFormat.Png);
                        Check(app.Theme.Dark == dark && app.Theme.Transparent && app.Data.Total == 3700000000,
                            "Theme changed the example data");
                    }
                }
            }
            if (export) return;
            using (var app = new Dashboard(.76f))
            {
                app.ApplyTheme(new Glass(false, false, false));
                using (var empty = Capture(app))
                    Check(!app.Theme.Transparent && !app.Data.HasData, "Empty opaque dashboard");
                Example(app);
                app.SelectView(View.Spikes);
                app.Data.Observe(62, null, false);
                app.Data.Observe(64, 0, false);
                app.Data.Observe(66, 10469000000, false);
                app.ApplyReadings(new Readings { CpuC=99, GpuC=88, Cpu=100, Gpu=99.9, UsedRam=1043.6,
                    Vram=102.2, DriveC=83, DriveWarning=83, BatteryPercent=100, BatteryWatts=-120 });
                app.ApplyTheme(new Glass(true, true, true));
                using (var warning = Capture(app))
                {
                    Check(!app.Theme.Transparent && app.Data.HasGaps && app.Data.Recent(900) > History.Limit,
                        "High contrast, gap and threshold");
                    float z = app.Zoom;
                    Check(HasInk(warning, new Rectangle((int)(110*z), (int)(727*z), (int)(46*z), (int)(19*z))),
                        "Temperature warning needs text in high contrast");
                }
            }
            Check(Dashboard.AlertNote(false, 75).Contains("00:01:15") &&
                Dashboard.AlertNote(false, 75).Contains("Paused"), "Pausing hid the previous alert");
            using (var app = new Dashboard(1.5f))
            {
                Example(app);
                app.ApplyTheme(new Glass(false, true, false));
                using (var scaled = Capture(app))
                    Check(scaled.Size == app.ClientSize, "Incomplete scaled capture");
            }
        }

        static void ExerciseControls(Dashboard app)
        {
            var buttons = app.Controls.OfType<GlassButton>().ToArray();
            var theme = buttons.Single(b => b.Text.Length == 0);
            bool original = app.Theme.Dark;
            if (theme.Enabled)
            {
                theme.PerformClick();
                Check(app.Theme.Dark != original, "Theme button");
                theme.PerformClick();
                Check(app.Theme.Dark == original, "Restore theme");
            }
            foreach (string name in new[] {"Write notifications", "Temperature notifications"})
            {
                var toggle = buttons.Single(b => b.AccessibleName == name + " On");
                toggle.PerformClick();
                Check(!toggle.Active && toggle.AccessibleName == name + " Off", name + " disable");
                toggle.PerformClick();
                Check(toggle.Active && toggle.AccessibleName == name + " On", name + " restore");
            }
            foreach (var group in buttons.Where(b => b.Group != null).Select(b => b.Group).Distinct())
            {
                var last = group.Last();
                last.PerformClick();
                Check(last.Active && group.Count(b => b.Active) == 1, "Selection");
                var right = Message.Create(last.Handle, 0x100, (IntPtr)Keys.Right, IntPtr.Zero);
                Check(last.PreProcessMessage(ref right) && group.First().Active && !last.Active &&
                    app.ActiveControl == group.First(), "Arrow selection and keyboard focus");
            }
        }

        static void Preview()
        {
            SlowBattery();
            using (var app = new Dashboard())
            using (var timer = new Timer { Interval = 32500 })
            {
                bool done = false;
                EventHandler show = null;
                show = delegate {
                    timer.Stop();
                    timer.Tick -= show;
                    Check(app.Text == "Vigil" && typeof(Dashboard).Assembly.GetName().Name == "Vigil", "Application identity");
                    Check(app.Data.Samples.Count >= 2 && app.Data.Rate.HasValue, "No live disk data");
                    Check(app.TrayVisible && app.WritersState.Error == null, "Tray or disk reader");
                    ExerciseControls(app);
                    if (app.WritersState.Elevated) Check(app.WritersState.Top != null, "Missing disk frame");
                    var reading = app.Current;
                    Check(reading != null && reading.Cpu.HasValue && reading.UsedRam > 0, "Hardware polling failed");
                    Console.WriteLine("CPU {0} C, GPU {1} C, disk {2} C, RAM {3:F2} GiB, GPU {4:F1}%, VRAM {5:F2} GiB, battery {6}% {7} W",
                        reading.CpuC, reading.GpuC, reading.DriveC, reading.UsedRam, reading.Gpu, reading.Vram,
                        reading.BatteryPercent, reading.BatteryWatts);
                    foreach (View mode in Enum.GetValues(typeof(View)))
                    {
                        app.SelectView(mode);
                        app.Refresh();
                    }
                    using (var image = new Bitmap(app.Width, app.Height))
                    {
                        app.DrawToBitmap(image, new Rectangle(0, 0, app.Width, app.Height));
                        image.Save(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "preview.png"),
                                   System.Drawing.Imaging.ImageFormat.Png);
                    }
                    int countBefore = app.Data.Samples.Count;
                    app.Controls.OfType<GlassButton>().Single(b => b.Text == "Measure writes").PerformClick();
                    Check(app.Data.Samples.Count == countBefore, "Measurement changed rate samples");
                    app.SelectRange(900);
                    app.Refresh();
                    app.SelectRange(3600);
                    app.Refresh();
                    app.WindowState = FormWindowState.Minimized;
                    Check(!app.Visible && app.InTray && !app.HasBackdrop && app.TrayVisible &&
                        app.WritersState.Enabled == app.WritersState.Elevated && app.IntervalMs >= 15000, "Minimize failed");
                    timer.Interval = app.IntervalMs + 4500;
                    var last = app.Data.Now;
                    var scan = app.WritersState.LastScan;
                    uint pid;
                    long created;
                    using (var self = Process.GetCurrentProcess())
                    {
                        pid = (uint)self.Id;
                        created = self.StartTime.ToFileTimeUtc();
                    }
                    long before = app.WritersState.History.Observed(pid, created);
                    if (app.WritersState.Elevated) TestWrite();
                    timer.Tick += delegate {
                        timer.Stop();
                        Check(app.Data.Now > last && app.Data.Rate.HasValue, "No tray sample");
                        Check(app.Current.Time > last, "Missing tray temperature update");
                        if (app.WritersState.Elevated)
                            Check(app.WritersState.LastScan > scan && app.WritersState.Enabled &&
                                app.WritersState.History.Observed(pid, created) >= before + TestBytes, "Tray trace interrupted");
                        app.Restore();
                        app.Controls.OfType<GlassButton>().Single(b => b.Text == "Stop measuring").PerformClick();
                        CheckRestored(app);
                        app.Controls.OfType<GlassButton>().Single(b => b.Text == "To tray").PerformClick();
                        Check(!app.Visible && app.InTray && !app.HasBackdrop, "To tray failed");
                        app.Restore();
                        CheckRestored(app);
                        if (app.WritersState.Enabled)
                        {
                            var restored = new Timer { Interval = 9500 };
                            restored.Tick += delegate {
                                restored.Stop();
                                restored.Dispose();
                                Console.WriteLine("Trace late events={0}, partial history={1}",
                                    app.WritersState.LateEvents, app.WritersState.History.Partial);
                                Check(app.WritersState.Top != null && !app.WritersState.Partial, "No resumed disk frame");
                                Check(!app.WritersState.History.SpikesPartial && !app.WritersState.History.RecentPartial,
                                    "Live history has missing intervals");
                                done = true;
                                app.Close();
                            };
                            restored.Start();
                        }
                        else { done = true; app.Close(); }
                    };
                    timer.Start();
                };
                timer.Tick += show;
                timer.Start();
                Application.Run(app);
                Check(done && app.IsDisposed, "Window closed early");
            }
        }

        static void CheckRestored(Dashboard app)
        {
            app.Refresh();
            Check(app.Visible && IsWindowVisible(app.Handle) && app.WindowState == FormWindowState.Normal &&
                Screen.FromControl(app).WorkingArea.Contains(app.Bounds), "Window still minimized or offscreen");
            Check(!app.InTray && app.HasBackdrop && app.TrayVisible && app.WritersState.Error == null &&
                app.IntervalMs == 2000, "Dashboard did not resume painting and monitoring");
        }

        [DllImport("user32.dll")]
        static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr param, IntPtr extra);
        [DllImport("user32.dll")]
        static extern bool IsWindowVisible(IntPtr hwnd);

        static void Measure(Process child, string mode, int seconds)
        {
            child.Refresh();
            var cpu = child.TotalProcessorTime;
            ulong writes = Written(child);
            var clock = Stopwatch.StartNew();
            Thread.Sleep(seconds * 1000);
            child.Refresh();
            double elapsed = clock.Elapsed.TotalSeconds;
            double used = (child.TotalProcessorTime - cpu).TotalSeconds;
            Console.WriteLine("{0} elapsed={1:F2}s CPU={2:F2}ms machine={3:F4}% logicalCPUs={4} workingSet={5:F1}MiB private={6:F1}MiB IOwrite={7}B power={8} peakMiB={9:F1}",
                mode, elapsed, used * 1000, 100*used/elapsed/Environment.ProcessorCount,
                Environment.ProcessorCount, child.WorkingSet64/1048576d, child.PrivateMemorySize64/1048576d,
                Written(child) - writes, SystemInformation.PowerStatus.PowerLineStatus, child.PeakWorkingSet64/1048576d);
        }

        static void Benchmark()
        {
            var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Vigil.exe");
            CheckTrace("Vigil-Disk", false);
            using (var child = Process.Start(new ProcessStartInfo(path) { UseShellExecute = false }))
            {
                IntPtr hwnd = IntPtr.Zero;
                try
                {
                    Thread.Sleep(9000);
                    hwnd = child.MainWindowHandle;
                    Check(hwnd != IntPtr.Zero && IsWindowVisible(hwnd), "No dashboard");
                    CheckTrace("Vigil-Disk", true);
                    Measure(child, "open", 40);
                    Check(IsWindowVisible(hwnd), "Window hidden during benchmark");
                    Check(PostMessage(hwnd, 0x0112, (IntPtr)0xF020, IntPtr.Zero), "Minimize command failed");
                    Thread.Sleep(1500);
                    Check(!IsWindowVisible(hwnd) && !child.HasExited, "Tray transition failed");
                    Measure(child, "tray", 96);
                    Check(!IsWindowVisible(hwnd) && !child.HasExited, "Tray interrupted");
                    CheckTrace("Vigil-Disk", true);
                }
                finally
                {
                    if (!child.HasExited)
                    {
                        if (hwnd == IntPtr.Zero) child.CloseMainWindow();
                        else PostMessage(hwnd, 0x0010, IntPtr.Zero, IntPtr.Zero);
                        Check(child.WaitForExit(5000), "Test process did not close");
                    }
                }
                Check(child.ExitCode == 0, "Application exit code");
            }
            CheckTrace("Vigil-Disk", false);
        }

        static void CheckTrace(string name, bool expected)
        {
            var props = new DiskTrace.Properties { Size = Marshal.SizeOf(typeof(DiskTrace.Properties)),
                Flags = 0x20000, NameOffset = 120 };
            int status = DiskTrace.ControlTrace(0, name, ref props, 0);
            Check(status == (expected ? 0 : 4201), name + " expected " + (expected ? "active" : "absent") +
                ", Windows status " + status + ". Close any previous test instance first.");
            if (!expected) return;
            Console.WriteLine("{0} buffers={1} KiB lostEvents={2} lostBuffers={3}",
                name, props.BufferCount * props.BufferKB, props.Lost, props.BuffersLost);
            Check(props.BufferCount > 0 && props.Lost == 0 && props.BuffersLost == 0, "ETW buffer loss");
        }

        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [STAThread]
        static int Main(string[] args)
        {
            // Match the system-DPI-aware application manifest in the test host.
            SetProcessDPIAware();
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try
            {
                string mode = args.Length == 0 ? "" : args[0];
                if (args.Length == 1 && mode == "design") { Design(true); return 0; }
                if (args.Length > 1 || !new[] {"", "disk", "preview", "bench", "audit"}.Contains(mode))
                    throw new ArgumentException("Usage: Checks.exe [design|disk|preview|bench|audit]");
                bool admin;
                using (var scope = new Processes()) admin = scope.Elevated;
                if (!admin && (mode == "disk" || mode == "bench" || mode == "audit"))
                    throw new InvalidOperationException("Run this check from an elevated PowerShell window.");
                Console.WriteLine(admin ? "Elevated Windows checks" : "Standard checks (live ETW skipped)");
                Logic();
                HardwareTests();
                MeasureTests();
                Design(false);
                if (mode == "disk") DiskWriter();
                if (mode == "audit")
                    for (int i = 0; i < 3; i++) DiskWriter();
                if (mode == "preview" || mode == "audit") Preview();
                if (admin) CheckTrace("Vigil-Disk-Checks", false);
                if (mode == "bench" || mode == "audit") Benchmark();
                Console.WriteLine("{0} checks passed", count);
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
    }
}
