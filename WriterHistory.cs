using System;
using System.Collections.Generic;
using System.Linq;

namespace Vigil
{
    internal enum View { Live, Recent, Session, Spikes }

    internal sealed class Writer
    {
        public uint Pid;
        public long Started, Bytes, Slot;
        public string Name;
        public double Rate;
        public bool Late;

        public Writer Copy(long bytes, long slot, double seconds)
        {
            return new Writer { Pid = Pid, Started = Started, Name = Name, Bytes = bytes,
                Slot = slot, Rate = bytes / seconds };
        }
    }

    // One writer per process lifetime, per two-second UTC time bucket.
    internal sealed class WriterHistory
    {
        internal const long Step = 2 * TimeSpan.TicksPerSecond;
        const int Capacity = 4096, MaxSamples = 32768;
        readonly Dictionary<Tuple<uint,long>, Writer> session = new Dictionary<Tuple<uint,long>, Writer>();
        readonly Dictionary<Tuple<uint,long>, Writer> recent = new Dictionary<Tuple<uint,long>, Writer>();
        readonly Queue<Writer> samples = new Queue<Writer>();
        readonly List<Writer> spikes = new List<Writer>(5);
        readonly Writer overflow = new Writer { Name = "Other writers" };
        long lastUpdate, partialUntil;
        public bool Partial { get; private set; }
        public bool SpikesPartial { get; private set; }
        public bool RecentPartial { get { return lastUpdate < partialUntil; } }
        public Writer[] Live;
        public long Bytes;

        const long Window = 900 * TimeSpan.TicksPerSecond;

        public void MarkGap(long now)
        {
            Partial = SpikesPartial = true;
            partialUntil = now + Window;
        }

        public void Expire(long now)
        {
            if (now < lastUpdate)
            {
                // A backwards clock adjustment invalidates the rolling queue's order.
                samples.Clear();
                recent.Clear();
                MarkGap(now);
            }
            lastUpdate = now;
            while (samples.Count > 0 && samples.Peek().Slot < now - Window) Remove();
        }

        void Remove()
        {
            var old = samples.Dequeue();
            var key = Tuple.Create(old.Pid, old.Started);
            var total = recent[key];
            total.Bytes -= old.Bytes;
            if (total.Bytes == 0) recent.Remove(key);
        }

        internal long Observed(uint pid, long started)
        {
            Writer row;
            return session.TryGetValue(Tuple.Create(pid, started), out row) ? row.Bytes : 0;
        }

        static void Accumulate(Dictionary<Tuple<uint,long>, Writer> totals, Tuple<uint,long> key, Writer row)
        {
            Writer total;
            if (!totals.TryGetValue(key, out total)) totals.Add(key, total = row.Copy(0, 0, 1));
            total.Bytes += row.Bytes;
        }

        public void Add(IEnumerable<Writer> batch, double seconds, long now, long since = 0)
        {
            Expire(now);
            var frame = new Dictionary<Tuple<uint,long>, Writer>();
            Bytes = 0;
            foreach (var row in batch.OrderBy(x => x.Slot))
            {
                if (row.Bytes <= 0) continue;
                var key = Tuple.Create(row.Pid, row.Started);
                if (session.Count >= Capacity && !session.ContainsKey(key))
                {
                    overflow.Bytes += row.Bytes;
                    Partial = true;
                }
                else Accumulate(session, key, row);
                if (row.Late) continue;
                Bytes += row.Bytes;
                Accumulate(frame, key, row);

                // A trace can start or stop halfway through a bucket. Keep the actual
                // bytes in session totals without presenting a full two-second interval.
                if (row.Slot < since || row.Slot > now - Step) continue;
                if (row.Slot >= now - Window)
                {
                    if (samples.Count == MaxSamples)
                    {
                        partialUntil = Math.Max(partialUntil, samples.Peek().Slot + Window + 1);
                        Remove();
                    }
                    samples.Enqueue(row);
                    Accumulate(recent, key, row);
                }

                if (spikes.Count < 4 || row.Bytes > spikes[3].Bytes)
                {
                    spikes.Add(row);
                    spikes.Sort((a,b) => b.Bytes.CompareTo(a.Bytes));
                    if (spikes.Count > 4) spikes.RemoveAt(4);
                }
            }
            Live = Rank(frame.Values).Select(x => x.Copy(x.Bytes, 0, seconds)).ToArray();
        }

        static Writer[] Rank(IEnumerable<Writer> data)
        {
            // Avoid sorting up to 32,768 entries on every repaint.
            var top = new List<Writer>(5);
            foreach (var row in data)
            {
                int i = 0;
                while (i < top.Count && (top[i].Bytes > row.Bytes ||
                    (top[i].Bytes == row.Bytes && top[i].Pid <= row.Pid))) i++;
                if (i == 4) continue;
                top.Insert(i, row);
                if (top.Count > 4) top.RemoveAt(4);
            }
            return top.ToArray();
        }

        public Writer[] Rows(View view)
        {
            if (view == View.Live) return Live;
            if (view == View.Recent) return Rank(recent.Values);
            if (view == View.Spikes) return spikes.ToArray();
            return Rank(overflow.Bytes > 0 ? session.Values.Concat(new[] {overflow}) : session.Values);
        }
    }
}
