using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Vigil
{
    internal sealed class Readings
    {
        public double? Cpu, Gpu, UsedRam, TotalRam, Vram, BatteryWatts;
        public int? CpuC, GpuC, DriveC, DriveWarning, BatteryPercent;
        public bool OnAc, SupportedBoard, DriveSample;
        public double Time;
    }

    // One instance per condition. A missing reading breaks continuity.
    internal sealed class Sustained
    {
        readonly double duration, maxGap;
        double? since, previous;
        public bool Active { get; private set; }

        public Sustained(double durationSeconds, double maxGapSeconds = 45)
        {
            duration = durationSeconds;
            maxGap = maxGapSeconds;
        }

        public void Observe(double now, bool high)
        {
            if (!high || !previous.HasValue || now <= previous || now - previous > maxGap)
                since = null;
            previous = now;
            if (high && !since.HasValue) since = now;
            Active = since.HasValue && now - since.Value >= duration;
        }
    }

    internal sealed class Thermal
    {
        readonly Sustained cpu = new Sustained(60), light = new Sustained(120),
                           gpu = new Sustained(120), drive = new Sustained(120, 95);
        readonly Dictionary<string, double> sent = new Dictionary<string, double>();
        readonly HashSet<string> reported = new HashSet<string>();
        public bool Enabled = true;
        public string Status { get; private set; }

        void Report(string name, bool high, int? value, double now, bool send,
                    List<string> active, List<string> warnings)
        {
            if (!high) { reported.Remove(name); return; }
            active.Add(name);
            double last;
            if (!send || reported.Contains(name) || (sent.TryGetValue(name, out last) && now-last < 1800)) return;
            warnings.Add(name + " " + value + " °C");
            sent[name] = now;
            reported.Add(name);
        }

        public string Update(Readings r, bool tray)
        {
            bool send = tray && Enabled;
            var warnings = new List<string>();
            var active = new List<string>();
            cpu.Observe(r.Time, r.CpuC >= 95);
            light.Observe(r.Time, r.CpuC >= 90 && r.Cpu < 20);
            gpu.Observe(r.Time, r.GpuC >= 85);
            if (r.DriveSample) drive.Observe(r.Time, r.DriveC >= r.DriveWarning);
            Report("CPU", cpu.Active || light.Active, r.CpuC, r.Time, send, active, warnings);
            Report("GPU", gpu.Active, r.GpuC, r.Time, send, active, warnings);
            Report("Disk 0", drive.Active, r.DriveC, r.Time, send && r.DriveSample, active, warnings);
            Status = string.Join(", ", active);
            return string.Join(", ", warnings);
        }
    }

    // Query only the two temperature bytes on the verified Canglong firmware.
    // The existing UWACPIDriver read command requires a write-capable handle.
    internal static class Sensors
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern SafeFileHandle CreateFile(string path, uint access, uint share,
            IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll")]
        static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int length,
            [Out] byte[] output, int size, out int returned, IntPtr overlapped);

        internal static bool Matches(string board, string bios, int major, int minor)
        {
            return board == "CANGLONG Series-X8xR55xP-B2" && bios == "N.1.49MRO58" &&
                   major == 1 && minor == 55;
        }

        static bool Supported()
        {
            using (var boards = new ManagementObjectSearcher("SELECT Product FROM Win32_BaseBoard"))
            using (var firmware = new ManagementObjectSearcher(
                "SELECT SMBIOSBIOSVersion, EmbeddedControllerMajorVersion, EmbeddedControllerMinorVersion FROM Win32_BIOS"))
            using (var boardRows = boards.Get())
            using (var biosRows = firmware.Get())
                foreach (ManagementObject board in boardRows)
                using (board)
                    foreach (ManagementObject bios in biosRows)
                    using (bios)
                        return Matches(board["Product"] as string, bios["SMBIOSBIOSVersion"] as string,
                            Convert.ToInt32(bios["EmbeddedControllerMajorVersion"]),
                            Convert.ToInt32(bios["EmbeddedControllerMinorVersion"]));
            return false;
        }

        internal static bool CanReadController()
        {
            try { return Supported(); }
            catch (ManagementException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (COMException) { return false; }
        }

        static int? Temperature(SafeFileHandle handle, bool cpu)
        {
            int returned;
            var output = new byte[4];
            var address = BitConverter.GetBytes(cpu ? 0x043E : 0x044F);
            if (!DeviceIoControl(handle, 0x9C40A488, address, 4, output, 4, out returned, IntPtr.Zero)
                || returned != 4 || output[0] == 0 || output[0] > 125) return null;
            return output[0];
        }

        internal static void Controller(Readings r)
        {
            if (!r.SupportedBoard) return;
            using (var handle = CreateFile(@"\\.\ACPIDriver", 0x40000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                if (handle.IsInvalid) return;
                r.CpuC = Temperature(handle, true);
                r.GpuC = Temperature(handle, false);
            }
        }

        internal static void ParseDisk(Readings r, byte[] data, int length)
        {
            // STORAGE_TEMPERATURE_DATA_DESCRIPTOR, first composite sensor only.
            if (length < 40 || length > data.Length || BitConverter.ToUInt32(data, 0) < 40 ||
                BitConverter.ToUInt32(data, 4) < 40 || BitConverter.ToUInt32(data, 4) > length ||
                BitConverter.ToUInt16(data, 12) == 0 || BitConverter.ToUInt16(data, 24) != 0) return;
            int value = BitConverter.ToInt16(data, 26), warning = BitConverter.ToInt16(data, 10);
            if (value > 0 && value <= 125) r.DriveC = value;
            if (warning >= 40 && warning <= 110) r.DriveWarning = warning;
        }

        internal static void Disk(Readings r)
        {
            // IOCTL_STORAGE_QUERY_PROPERTY, StorageDeviceTemperatureProperty.
            using (var handle = CreateFile(@"\\.\PhysicalDrive0", 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                var query = new byte[12];
                query[0] = 52;
                int length;
                var data = new byte[1024];
                if (!handle.IsInvalid && DeviceIoControl(handle, 0x2D1400, query, query.Length,
                    data, data.Length, out length, IntPtr.Zero)) ParseDisk(r, data, length);
            }
        }
    }

    internal sealed class Hardware
    {
        [DllImport("kernel32.dll")]
        static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [DllImport("kernel32.dll")]
        static extern bool GlobalMemoryStatusEx([In, Out] byte[] status);
        [DllImport("powrprof.dll")]
        static extern uint CallNtPowerInformation(int level, IntPtr input, int inputSize,
                                                   [Out] byte[] output, int size);
        readonly Lazy<bool> supported = new Lazy<bool>(Sensors.CanReadController);
        Task<Readings> controllerPoll, diskPoll, graphicsPoll, batteryPoll;
        readonly Action<Readings> readBattery;

        internal Hardware(Action<Readings> batterySource = null)
        {
            readBattery = batterySource ?? ReadBattery;
        }

        static void ReadBattery(Readings r)
        {
            var battery = new byte[32];
            if (CallNtPowerInformation(5, IntPtr.Zero, 0, battery, battery.Length) == 0)
                Battery(r, battery);
        }

        // A slow driver may finish late. Drop its result and never queue a second
        // request against it while the old one is in flight.
        internal static Task<Readings> Begin(ref Task<Readings> pending, Action<Readings> read, double now)
        {
            if (pending != null && !pending.IsCompleted) return null;
            pending = Task.Run(delegate {
                var value = new Readings { Time = now };
                try { read(value); }
                catch (Exception ex)
                {
                    if (!(ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception ||
                        ex is UnauthorizedAccessException || ex is System.Security.SecurityException ||
                        ex is ArgumentException || ex is NotSupportedException || ex is ManagementException ||
                        ex is COMException || ex is System.IO.IOException || ex is FormatException ||
                        ex is InvalidCastException || ex is OverflowException)) throw;
                    return new Readings { Time = now };
                }
                return value;
            });
            return pending;
        }

        static Readings Result(Task<Readings> task)
        {
            if (task != null && task.Status == TaskStatus.RanToCompletion) return task.Result;
            return new Readings();
        }
        readonly GraphicsCounters graphics = new GraphicsCounters();
        long lastTotal, lastIdle;
        double lastTime = -100, lastDisk = -100;
        int? driveC, warning;

        internal static void Battery(Readings r, byte[] state)
        {
            if (state[1] == 0) return;
            r.OnAc = state[0] != 0;
            uint full = BitConverter.ToUInt32(state, 8), remaining = BitConverter.ToUInt32(state, 12);
            int rate = BitConverter.ToInt32(state, 16);
            if (full > 0 && full != uint.MaxValue && remaining <= full)
                r.BatteryPercent = (int)Math.Round(100.0 * remaining / full);
            if (rate >= -500000 && rate <= 500000 && rate != -1 &&
                ((rate > 0 && state[2] != 0) || (rate < 0 && state[3] != 0) ||
                 (rate == 0 && state[2] == 0 && state[3] == 0))) r.BatteryWatts = rate / 1000.0;
        }

        internal Readings Read(double now, bool tray)
        {
            var r = new Readings { Time = now };
            long idle, kernel, user;
            if (GetSystemTimes(out idle, out kernel, out user))
            {
                long total = kernel + user, delta = total - lastTotal;
                if (delta > 0 && now - lastTime <= 45 && idle >= lastIdle && idle - lastIdle <= delta)
                    r.Cpu = 100.0 * (delta - (idle - lastIdle)) / delta;
                lastTotal = total;
                lastIdle = idle;
                lastTime = now;
            }
            bool sampleDisk = now - lastDisk >= 60 || now < lastDisk;
            var jobs = new List<Task>();
            var ec = Begin(ref controllerPoll, value => {
                value.SupportedBoard = supported.Value;
                Sensors.Controller(value);
            }, now);
            if (ec != null) jobs.Add(ec);
            var disk = sampleDisk ? Begin(ref diskPoll, Sensors.Disk, now) : null;
            if (disk != null) jobs.Add(disk);
            var gpu = tray ? null : Begin(ref graphicsPoll, graphics.Read, now);
            if (gpu != null) jobs.Add(gpu);
            var power = tray ? null : Begin(ref batteryPoll, readBattery, now);
            if (power != null) jobs.Add(power);
            Task.WaitAll(jobs.ToArray(), 2000);
            var temperatures = Result(ec);
            r.SupportedBoard = temperatures.SupportedBoard;
            r.CpuC = temperatures.CpuC;
            r.GpuC = temperatures.GpuC;
            if (sampleDisk)
            {
                var fresh = Result(disk);
                driveC = fresh.DriveC;
                warning = fresh.DriveWarning;
                lastDisk = now;
                r.DriveSample = true;
            }
            r.DriveC = driveC;
            r.DriveWarning = warning;
            if (tray)
            {
                if (graphicsPoll == null || graphicsPoll.IsCompleted) graphics.Reset();
            }
            else
            {
                var usage = Result(gpu);
                r.Vram = usage.Vram;
                r.Gpu = usage.Gpu;
                var memory = new byte[64];
                memory[0] = 64;
                if (GlobalMemoryStatusEx(memory))
                {
                    const double gib = 1073741824;
                    r.TotalRam = BitConverter.ToUInt64(memory, 8) / gib;
                    r.UsedRam = r.TotalRam - BitConverter.ToUInt64(memory, 16) / gib;
                }
                var battery = Result(power);
                r.BatteryPercent = battery.BatteryPercent;
                r.BatteryWatts = battery.BatteryWatts;
                r.OnAc = battery.OnAc;
            }
            return r;
        }
    }

    // The busiest engine across Windows adapters. Dedicated memory is summed separately.
    internal sealed class GraphicsCounters
    {
        PerformanceCounterCategory engines, memory;
        Dictionary<string, long> previous;
        double stamp;
        public void Reset() { previous = null; }

        internal static double? Busiest(Dictionary<string, long> before, Dictionary<string, long> after, double seconds)
        {
            if (before == null || seconds <= 0 || seconds > 15) return null;
            var totals = new Dictionary<string, long>();
            double? result = null;
            foreach (var pair in after)
            {
                long old, total;
                int start = pair.Key.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
                if (start < 0 || !before.TryGetValue(pair.Key, out old) || pair.Value < old) continue;
                string engine = pair.Key.Substring(start);
                totals.TryGetValue(engine, out total);
                totals[engine] = total += pair.Value - old;
                result = Math.Min(100, Math.Max(result ?? 0, total / (seconds * 100000)));
            }
            return result;
        }

        public void Read(Readings r)
        {
            try
            {
                if (memory == null) memory = new PerformanceCounterCategory("GPU Adapter Memory");
                var vram = memory.ReadCategory()["Dedicated Usage"];
                if (vram != null && vram.Count > 0)
                {
                    double bytes = 0;
                    foreach (InstanceData entry in vram.Values) bytes += entry.RawValue;
                    r.Vram = bytes / 1073741824;
                }
                if (engines == null) engines = new PerformanceCounterCategory("GPU Engine");
                var running = engines.ReadCategory()["Running Time"];
                var current = new Dictionary<string, long>();
                if (running != null)
                    foreach (InstanceData entry in running.Values) current[entry.InstanceName] = entry.RawValue;
                r.Gpu = Busiest(previous, current, r.Time - stamp);
                previous = current;
                stamp = r.Time;
            }
            catch (Exception ex)
            {
                if (!(ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception ||
                    ex is UnauthorizedAccessException || ex is System.Security.SecurityException ||
                    ex is ArgumentException || ex is NotSupportedException)) throw;
                Reset();
            }
        }
    }
}
