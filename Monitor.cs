using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.ComponentModel;
using System.Security.Principal;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Checks")]

namespace Vigil
{
    internal struct Interval
    {
        public double Start, End;
        public long Bytes;
        public double Rate { get { return Bytes / (End - Start); } }
    }

    internal sealed class History
    {
        public const long Limit = 10000000000;
        public readonly Queue<Interval> Samples = new Queue<Interval>();
        public long Total { get; private set; }
        public bool HasData { get; private set; }
        public bool HasGaps { get; private set; }
        double lastGap = double.NegativeInfinity;
        public bool RecentHasGaps { get { return Now - lastGap < 900; } }
        public double? Rate { get; private set; }
        public long? LastCounter { get; private set; }
        public double Now { get; private set; }
        public bool Alerts = true;
        public double? LastAlert { get; private set; }
        bool above;
        string disks;

        // Only include complete intervals. A boundary sample can straddle the window.
        public long Recent(double seconds)
        {
            long sum = 0;
            foreach (var item in Samples)
                if (item.Start >= Now - seconds) sum += item.Bytes;
            return sum;
        }

        internal static bool ValidInterval(long? start, long? end, double elapsed, string before, string after)
        {
            return start.HasValue && end >= start && before == after && elapsed > 0 && elapsed <= 65;
        }

        public bool Observe(double now, long? raw, bool inTray, string members = null)
        {
            double elapsed = now - Now;
            Rate = null;
            if (ValidInterval(LastCounter, raw, elapsed, disks, members))
            {
                var sample = new Interval { Start = Now, End = now, Bytes = raw.Value - LastCounter.Value };
                HasData = true;
                Samples.Enqueue(sample);
                Rate = sample.Rate;
                Total += sample.Bytes;
            }
            else if (!raw.HasValue || LastCounter.HasValue || HasGaps)
            {
                HasGaps = true;
                lastGap = now;
            }
            disks = members;
            LastCounter = raw;
            Now = now;
            while (Samples.Count > 2000 || (Samples.Count > 0 && Samples.Peek().End <= now - 3600))
                Samples.Dequeue();

            bool high = Recent(900) >= Limit;
            bool notify = inTray && Alerts && high && !above && (!LastAlert.HasValue || now - LastAlert.Value >= 1800);
            above = high;
            if (notify) LastAlert = now;
            return notify;
        }
    }

    internal sealed class Measurement
    {
        long? last;
        string disks;
        double start, previous;
        public bool Running { get; private set; }
        public bool Partial { get; private set; }
        public long? Bytes { get; private set; }
        public double Seconds { get; private set; }

        public void Toggle(double now, long? raw, string members)
        {
            if (Running) { Update(now, raw, members); Running = false; return; }
            if (!raw.HasValue) return;
            start = previous = now;
            last = raw;
            disks = members;
            Seconds = 0;
            Partial = false;
            Bytes = null;
            Running = true;
        }

        public void Update(double now, long? raw, string members)
        {
            if (!Running) return;
            if (History.ValidInterval(last, raw, now - previous, disks, members))
                Bytes = (Bytes ?? 0) + (raw.Value - last.Value);
            else Partial = true;
            Seconds = now - start;
            last = raw;
            previous = now;
            disks = members;
        }
    }

    internal sealed class Disk
    {
        PerformanceCounterCategory category;
        Dictionary<string, long> previous;
        long generation;
        public string Members { get; private set; }
        public string Error { get; private set; }

        // A reset on one drive can be hidden by activity on the others. Carry
        // changes across extra measurement clicks between dashboard samples.
        internal void Track(Dictionary<string, long> current)
        {
            long value;
            if (previous == null || current.Count != previous.Count ||
                current.Any(x => !previous.TryGetValue(x.Key, out value) || x.Value < value))
                Members = (++generation).ToString(System.Globalization.CultureInfo.InvariantCulture);
            previous = current;
        }

        public long? Read()
        {
            try
            {
                if (category == null) category = new PerformanceCounterCategory("PhysicalDisk");
                var instances = category.ReadCategory()["Disk Write Bytes/sec"];
                if (instances == null || instances["_Total"] == null || instances.Count < 2)
                    throw new InvalidOperationException("No physical disk counter instances.");
                CounterSample sample = instances["_Total"].Sample;
                if (sample.CounterType != PerformanceCounterType.RateOfCountsPerSecond64 || sample.RawValue < 0)
                    throw new InvalidOperationException("Unexpected disk counter format.");
                Track(instances.Values.Cast<InstanceData>().ToDictionary(x => x.InstanceName, x => x.RawValue));
                Error = null;
                return sample.RawValue;
            }
            catch (Exception ex)
            {
                if (!(ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception ||
                      ex is UnauthorizedAccessException || ex is System.Security.SecurityException ||
                      ex is ArgumentException)) throw;
                Error = ex.Message;
                category = null;
                previous = null;
                return null;
            }
        }

    }

    internal sealed class Processes : IDisposable
    {
        DiskTrace trace;
        bool discardPending;
        public readonly bool Elevated;
        public bool StopPending { get; private set; }
        public bool Enabled { get; private set; }
        public string Error { get; private set; }
        public double LastScan { get; private set; }
        public double Period { get; private set; }
        public readonly WriterHistory History = new WriterHistory();
        public Writer[] Top { get { return History.Live; } }
        internal int LateEvents { get { return trace == null ? 0 : trace.LateEvents; } }
        public long Bytes { get; private set; }
        public bool Partial { get; private set; }

        public Processes()
        {
            using (var identity = WindowsIdentity.GetCurrent())
                Elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            Enabled = Elevated;
        }

        public void Toggle(double now)
        {
            if (!Elevated) return;
            if (Enabled || StopPending) { Enabled = false; Error = null; Pause(); }
            else { Enabled = true; Error = null; Refresh(now); }
        }

        public void Pause(bool clockChanged = false)
        {
            History.Live = null;
            Bytes = 0;
            Period = 0;
            Partial = false;
            if (trace == null) return;
            discardPending |= clockChanged || DiskTrace.ClockChanged(trace.Now, DateTime.UtcNow.ToFileTimeUtc());
            try
            {
                long time = trace.Now;
                var final = trace.Stop();
                if (!discardPending) History.Add(final, 1, time, trace.Started);
                History.Live = null;
                History.MarkGap(DateTime.UtcNow.ToFileTimeUtc());
                trace = null;
                discardPending = false;
                if (StopPending) Error = null;
                StopPending = false;
            }
            catch (Win32Exception ex) { StopPending = true; Failed("Stop", ex); }
        }

        void Failed(string operation, Win32Exception ex)
        {
            Enabled = false;
            Error = ex.NativeErrorCode == 183
                ? "Disk trace already in use. Check for another Vigil."
                : operation + " failed (Windows " + ex.NativeErrorCode + ")";
        }

        public void Refresh(double now)
        {
            long utc = DateTime.UtcNow.ToFileTimeUtc();
            // Windows converts QPC timestamps on the trace's original clock.
            // Rebase after wall-clock jumps so new writes cannot all appear late.
            if (Enabled && trace != null && DiskTrace.ClockChanged(trace.Now, utc))
                Pause(true);
            long time = trace != null && Enabled ? trace.Now : utc;
            History.Expire(time);
            if (!Enabled) return;
            if (trace != null && now - LastScan < 5.5) return;
            try
            {
                if (trace == null)
                {
                    if (History.Partial) History.MarkGap(time);
                    trace = new DiskTrace();
                    trace.Start();
                }
                else
                {
                    var bytes = trace.Take(time);
                    Period = trace.Seconds;
                    Partial = trace.Incomplete;
                    History.Add(bytes, Period > 0 ? Period : 1, time, trace.Started);
                    if (Partial) History.MarkGap(time);
                    if (Period <= 0 || Period > 65) History.Live = null;
                    Bytes = History.Bytes;
                }
                LastScan = now;
            }
            catch (Win32Exception ex)
            {
                Failed("Disk trace", ex);
                Pause();
            }
        }

        public void Dispose() { Pause(); }
    }
}
