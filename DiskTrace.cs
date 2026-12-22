using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Text;
using System.IO;
using Microsoft.Win32.SafeHandles;

namespace Vigil
{
    // One real-time ETW session. No file names, stacks, network events or ETL.
    internal sealed class DiskTrace : IDisposable
    {
        // Native x64 layouts from evntrace.h and evntcons.h. No unmanaged allocations per event.
        [StructLayout(LayoutKind.Explicit, Size = 1024)]
        internal struct Properties
        {
            [FieldOffset(0)] public int Size;
            [FieldOffset(24)] public Guid Session;
            [FieldOffset(40)] public int Clock;
            [FieldOffset(44)] public int Flags;
            [FieldOffset(48)] public int BufferKB;
            [FieldOffset(52)] public int Minimum;
            [FieldOffset(56)] public int Maximum;
            [FieldOffset(64)] public int Mode;
            [FieldOffset(68)] public int FlushSeconds;
            [FieldOffset(72)] public int Providers;
            [FieldOffset(80)] public int BufferCount;
            [FieldOffset(88)] public uint Lost;
            [FieldOffset(100)] public uint BuffersLost;
            [FieldOffset(112)] public int FileOffset;
            [FieldOffset(116)] public int NameOffset;
        }

        [StructLayout(LayoutKind.Explicit, Size = 448)]
        struct LogFile
        {
            [FieldOffset(8)] public IntPtr Name;
            [FieldOffset(28)] public int Mode;
            [FieldOffset(424)] public IntPtr Callback;
        }

        [StructLayout(LayoutKind.Explicit, Size = 112)]
        internal struct Record
        {
            [FieldOffset(4)] public ushort Flags;
            [FieldOffset(16)] public long Time;
            [FieldOffset(24)] public Guid Provider;
            [FieldOffset(42)] public byte Version;
            [FieldOffset(45)] public byte Opcode;
            [FieldOffset(86)] public ushort Length;
            [FieldOffset(96)] public IntPtr Data;
        }

        delegate void Callback(ref Record record);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern int StartTrace(out ulong handle, string name, ref Properties props);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        internal static extern int ControlTrace(ulong handle, string name, ref Properties props, int operation);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern ulong OpenTrace(ref LogFile log);
        [DllImport("advapi32.dll")]
        static extern int ProcessTrace(ref ulong handle, int count, IntPtr begin, IntPtr end);
        [DllImport("advapi32.dll")]
        static extern int CloseTrace(ulong handle);
        [DllImport("kernel32.dll")]
        static extern SafeWaitHandle OpenThread(uint access, bool inherit, uint id);
        [DllImport("kernel32.dll")]
        static extern uint GetProcessIdOfThread(SafeWaitHandle thread);
        [DllImport("kernel32.dll")]
        static extern bool GetThreadTimes(SafeWaitHandle thread, out long start, out long end,
                                            out long kernel, out long user);

        internal static readonly Guid DiskProvider = new Guid("3d6fa8d4-fe05-11d0-9dda-00c04fd7ba7c");
        const int DiskIo = 0x100, NoSysConfig = 0x10000000;
        const int RealTime = 0x100, SystemLogger = 0x02000000, EventRecords = 0x10000000;
        readonly Callback callback;
        readonly object gate = new object();
        Thread consumer;
        IntPtr logger;
        Properties properties;
        ulong session, listener = ulong.MaxValue;
        int badEvents;
        internal int LateEvents { get; private set; }
        internal const long DeliveryDelay = 2 * TimeSpan.TicksPerSecond;
        uint lost, lostBuffers;
        internal bool Incomplete { get; private set; }
        volatile int consumerResult = -1;
        readonly SortedDictionary<long, Bucket> pending = new SortedDictionary<long, Bucket>();
        int threads;
        readonly Stopwatch elapsed = new Stopwatch();
        internal long Started { get; private set; }
        internal long Now { get { return Started + elapsed.Elapsed.Ticks; } }

        internal static bool ClockChanged(long traceTime, long utc)
        {
            return Math.Abs(traceTime - utc) > TimeSpan.TicksPerSecond;
        }
        long delivered, previous;
        internal double Seconds { get; private set; }

        sealed class Issuer
        {
            public SafeWaitHandle Handle;
            public Writer Row;
            public long Start, Last;
        }
        sealed class Bucket
        {
            public readonly Dictionary<uint, Issuer> Threads = new Dictionary<uint, Issuer>();
            public long Unknown;
        }

        internal DiskTrace()
        {
            if (IntPtr.Size != 8) throw new PlatformNotSupportedException();
            callback = Receive;
        }

        internal void Start()
        {
            if (session != 0 || consumer != null) throw new InvalidOperationException();
            // A second launch must not consume another kernel logger or stop the first.
            string name = System.Reflection.Assembly.GetEntryAssembly() == typeof(DiskTrace).Assembly
                ? "Vigil-Disk" : "Vigil-Disk-Checks";
            properties = new Properties { Size = Marshal.SizeOf(typeof(Properties)), Session = Guid.NewGuid(),
                Clock = 1, Flags = 0x20000, BufferKB = 64, Minimum = 32, Maximum = 128,
                Mode = SystemLogger | RealTime, FlushSeconds = 1, NameOffset = 120,
                Providers = NoSysConfig | DiskIo };
            ulong handleId;
            int status = StartTrace(out handleId, name, ref properties);
            if (status != 0) throw new Win32Exception(status);
            session = handleId;
            previous = Started = DateTime.UtcNow.ToFileTimeUtc();
            elapsed.Start();
            try
            {
                logger = Marshal.StringToHGlobalUni(name);
                var log = new LogFile { Name = logger, Mode = RealTime | EventRecords,
                    Callback = Marshal.GetFunctionPointerForDelegate(callback) };
                listener = OpenTrace(ref log);
                if (listener == ulong.MaxValue) throw new Win32Exception();
                consumer = new Thread(delegate() {
                    ulong handle = listener;
                    consumerResult = ProcessTrace(ref handle, 1, IntPtr.Zero, IntPtr.Zero);
                }) { IsBackground = true, Name = "Disk events" };
                consumer.Start();
                AppDomain.CurrentDomain.ProcessExit += StopOnExit;
            }
            catch { Dispose(); throw; }
        }

        internal static bool IsWrite(Record r)
        {
            return r.Opcode == 11 && r.Provider == DiskProvider;
        }

        // DiskIo_TypeGroup1 v3 has the issuing thread after two pointer-sized fields
        // and the response time. The event header itself may identify a completion worker.
        internal static bool Decode(Record r, out uint id, out long bytes)
        {
            int offset = (r.Flags & 0x20) != 0 ? 40 : 48;
            id = 0;
            bytes = 0;
            if (r.Version != 3 || r.Length < offset + 4 || r.Data == IntPtr.Zero) return false;
            bytes = (uint)Marshal.ReadInt32(r.Data, 8);
            id = (uint)Marshal.ReadInt32(r.Data, offset);
            if (id == uint.MaxValue) id = 0;
            return true;
        }

        // DiskIo v3 HighResResponseTime is in QPC ticks. An issuing thread can
        // exit and its ID can be reused before an asynchronous write completes.
        internal static long Issued(Record r)
        {
            long response = Marshal.ReadInt64(r.Data, (r.Flags & 0x20) != 0 ? 32 : 40);
            double ticks = response * (TimeSpan.TicksPerSecond / (double)Stopwatch.Frequency);
            return response < 0 || ticks >= r.Time ? 0 : r.Time - (long)Math.Ceiling(ticks);
        }

        internal void Receive(ref Record r)
        {
            try
            {
                if (!IsWrite(r)) return;
                long bytes;
                uint thread;
                if (!Decode(r, out thread, out bytes)) { Interlocked.Increment(ref badEvents); return; }
                long issued = Issued(r);
                lock (gate)
                {
                    long slot = r.Time - r.Time % WriterHistory.Step;
                    // Retain late bytes for the session, never shift them into a newer frame.
                    if (slot < delivered) { LateEvents++; Interlocked.Increment(ref badEvents); }
                    Bucket bucket;
                    if (!pending.TryGetValue(slot, out bucket))
                    {
                        if (pending.Count >= 64) { Interlocked.Increment(ref badEvents); return; }
                        pending.Add(slot, bucket = new Bucket());
                    }
                    Issuer issuer;
                    if (!bucket.Threads.TryGetValue(thread, out issuer))
                    {
                        if (thread == 0 || threads >= 1024)
                        {
                            if (thread != 0) Interlocked.Increment(ref badEvents);
                            bucket.Unknown += bytes;
                            return;
                        }
                        issuer = Owner(thread, issued, slot);
                        bucket.Threads.Add(thread, issuer);
                        threads++;
                    }
                    if (issuer == null || !SameThread(issuer.Start, issued)) bucket.Unknown += bytes;
                    else
                    {
                        issuer.Last = Math.Max(issuer.Last, issued);
                        issuer.Row.Bytes += bytes;
                    }
                }
            }
            catch (Exception) { Interlocked.Increment(ref badEvents); } // Never unwind through the native callback.
        }

        // Open each active thread just once per interval. Do not guess on exit or TID reuse.
        internal static bool SameThread(long start, long first) { return start > 0 && start <= first; }

        static Issuer Owner(uint id, long first, long slot)
        {
            var handle = OpenThread(0x0800, false, id);
            try
            {
                long start, end, kernel, user;
                if (handle.IsInvalid || !GetThreadTimes(handle, out start, out end, out kernel, out user)
                    || !SameThread(start, first)) return null;
                uint pid = GetProcessIdOfThread(handle);
                if (pid == 0) return null;
                var row = Identify(pid, first, slot);
                if (row == null) return null;
                var issuer = new Issuer { Handle = handle, Row = row, Start = start };
                handle = null;
                return issuer;
            }
            finally { if (handle != null) handle.Dispose(); }
        }

        // If a TID was reused inside a bucket, keep its ambiguous bytes unattributed.
        internal static bool Covers(long end, long last) { return end == 0 || last <= end; }

        static void Complete(Bucket bucket, long slot, List<Writer> rows)
        {
            var owners = new Dictionary<Tuple<uint,long>, Writer>();
            foreach (var issuer in bucket.Threads.Values)
            {
                if (issuer == null) continue;
                var row = issuer.Row;
                using (issuer.Handle)
                {
                    long start, end, kernel, user;
                    if (!GetThreadTimes(issuer.Handle, out start, out end, out kernel, out user)
                        || !Covers(end, issuer.Last))
                    {
                        bucket.Unknown += row.Bytes;
                        continue;
                    }
                }
                var key = Tuple.Create(row.Pid, row.Started);
                Writer prior;
                if (owners.TryGetValue(key, out prior)) prior.Bytes += row.Bytes;
                else owners.Add(key, row);
            }
            rows.AddRange(owners.Values);
            if (bucket.Unknown > 0) rows.Add(new Writer { Slot=slot, Bytes=bucket.Unknown, Name="Unattributed" });
        }

        [DllImport("kernel32.dll")]
        static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint id);
        [DllImport("kernel32.dll")]
        static extern bool GetProcessTimes(SafeProcessHandle process, out long start, out long end,
                                            out long kernel, out long user);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags, StringBuilder name, ref int length);

        // Resolve once on first delivery, before a short-lived installer disappears.
        static Writer Identify(uint pid, long time, long slot)
        {
            var row = new Writer { Pid = pid, Slot = slot, Name = "Name unavailable" };
            if (pid == 4) row.Name = "System";
            else using (var handle = OpenProcess(0x1000, false, pid))
            {
                long start, end, kernel, user;
                if (handle.IsInvalid || !GetProcessTimes(handle, out start, out end, out kernel, out user)
                    || !SameThread(start, time)) return null;
                row.Started = start;
                int length = 512;
                var path = new StringBuilder(length);
                if (QueryFullProcessImageName(handle, 0, path, ref length))
                    row.Name = Path.GetFileNameWithoutExtension(path.ToString());
            }
            return row;
        }

        internal bool Missing(uint events, uint buffers)
        {
            bool gap = Interlocked.Exchange(ref badEvents, 0) != 0 || lost != events || lostBuffers != buffers;
            lost = events;
            lostBuffers = buffers;
            return gap;
        }

        int Control(int operation)
        {
            // ControlTrace also writes properties. Restore the required input fields.
            properties.Flags = 0x20000; // WNODE_FLAG_TRACED_GUID
            properties.FileOffset = 0;
            properties.NameOffset = 120;
            return ControlTrace(session, null, ref properties, operation);
        }

        internal List<Writer> Take(long now, bool drain = false)
        {
            if (session != 0)
            {
                if (consumerResult != -1) throw new Win32Exception(consumerResult == 0 ? 995 : consumerResult);
                int result = Control(0); // QUERY
                if (result != 0) throw new Win32Exception(result);
            }
            var resultRows = new List<Writer>();
            // Allow one flush interval plus a second for cross-CPU buffer delivery.
            long cutoff = now - DeliveryDelay;
            cutoff -= cutoff % WriterHistory.Step;
            Seconds = Math.Max(0, cutoff - previous) / (double)TimeSpan.TicksPerSecond;
            previous = cutoff;
            lock (gate)
            {
                Incomplete = Missing(properties.Lost, properties.BuffersLost) || cutoff < delivered;
                while (pending.Count > 0)
                {
                    var first = System.Linq.Enumerable.First(pending);
                    if (!drain && first.Key >= cutoff) break;
                    int from = resultRows.Count;
                    Complete(first.Value, first.Key, resultRows);
                    if (first.Key < delivered)
                        for (int i = from; i < resultRows.Count; i++) resultRows[i].Late = true;
                    threads -= first.Value.Threads.Count;
                    pending.Remove(first.Key);
                }
                // Empty intervals also close at the same boundary as the rate denominator.
                delivered = cutoff;
            }
            return resultRows;
        }

        void StopOnExit(object sender, EventArgs e)
        {
            try { Dispose(); }
            catch (Win32Exception error) { System.Diagnostics.Trace.TraceError(error.Message); }
        }

        public void Dispose() { Stop(); }

        internal List<Writer> Stop()
        {
            if (session != 0)
            {
                int status = Control(1); // STOP only this handle
                if (status != 0 && status != 4201) status = Control(1);
                if (status != 0 && status != 4201) throw new Win32Exception(status);
                session = 0;
            }
            if (logger == IntPtr.Zero) return new List<Writer>();
            // STOP flushes the last buffers. Do not drain buckets or release native
            // state while ProcessTrace can still call Receive.
            if (listener != ulong.MaxValue)
            {
                if (consumer != null && consumer.IsAlive) consumer.Join(2000);
                int status = CloseTrace(listener);
                if (status != 0 && status != 7007) throw new Win32Exception(status); // CLOSE_PENDING
                listener = ulong.MaxValue;
            }
            if (consumer != null && consumer.IsAlive && !consumer.Join(1000))
                throw new Win32Exception(1460); // Keep the callback rooted and retry later.
            AppDomain.CurrentDomain.ProcessExit -= StopOnExit;
            Marshal.FreeHGlobal(logger);
            logger = IntPtr.Zero;
            GC.KeepAlive(callback);
            return Take(Now, true);
        }
    }
}
