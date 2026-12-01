using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Threading;

namespace DesktopMonitor.Nearby
{
    public sealed class ViewLedgerSnapshot
    {
        private readonly Guid[] observed;
        private readonly DateTime[] retentionStarts;
        public bool Complete { get; private set; }
        public bool Pending { get; private set; }
        public string Status { get; private set; }
        public DateTime? CheckedUtc { get; private set; }
        public DateTime? LastViewEventUtc { get; private set; }
        public long WriterGeneration { get; private set; }
        public int FilesRead { get; private set; }
        public int Rotations { get; private set; }
        public int ViewEventCount { get; private set; }

        // The reviewed event has neither a host field nor a window field. Disposal of a view
        // or host may omit a negative edge. IDs are corroboration of recorded edges only.
        public bool HostUnattributed { get { return true; } }
        public Guid[] RetainedViewIds { get { return (Guid[])observed.Clone(); } }
        public Guid[] LocalViewIds { get { return new Guid[0]; } }
        public bool IsRetained(Guid independentlyKnownId)
        {
            return Complete && Array.BinarySearch(observed, independentlyKnownId) >= 0;
        }

        // The first positive edge in this ID's current uninterrupted recorded interval.
        public DateTime? LastRetentionStartedUtc(Guid id)
        {
            int index = Array.BinarySearch(observed, id);
            return index >= 0 ? (DateTime?)retentionStarts[index] : null;
        }

        internal ViewLedgerSnapshot(string status, DateTime? checkedUtc, LedgerTail main, LedgerTail utility, bool complete, long writerGeneration)
        {
            Status = status; CheckedUtc = checkedUtc; Complete = complete;
            Pending = status == "pending" || status == "catching-up" || status == "partial-log-line" || status == "writer-changing";
            FilesRead = (main == null ? 0 : main.FilesRead) + (utility == null ? 0 : utility.FilesRead);
            Rotations = (main == null ? 0 : main.Rotations) + (utility == null ? 0 : utility.Rotations);
            if (utility != null) { ViewEventCount = utility.Records.Count; LastViewEventUtc = utility.Records.LastSelectedUtc; }
            if (complete && utility != null)
            {
                WriterGeneration = writerGeneration;
                utility.Records.CopyRetention(out observed, out retentionStarts);
            }
            else
            {
                observed = new Guid[0]; retentionStarts = new DateTime[0];
            }
        }

        internal static ViewLedgerSnapshot Empty(string status)
        {
            return new ViewLedgerSnapshot(status, null, null, null, false, 0);
        }
    }

    internal sealed class LedgerEngine
    {
        private readonly LedgerSource source;
        private readonly ILedgerProcesses processes;
        private readonly Stopwatch retryClock = Stopwatch.StartNew();
        private long nextReplayCheck = -1;
        private const int ReplayIntervalMs = 60000;
        internal readonly int Pid;
        internal readonly DateTime Started;
        private readonly LedgerTail main;
        private LedgerTail utility;
        private int childPid;
        private DateTime childStarted, announced;

        internal LedgerEngine(int pid, DateTime started, LedgerSource source, ILedgerProcesses processes)
        {
            Pid = pid; Started = started; this.source = source; this.processes = processes;
            main = new LedgerTail(pid, started, LedgerRole.Main, null);
        }

        private ViewLedgerSnapshot Result(string status, DateTime now, bool complete)
        {
            return new ViewLedgerSnapshot(status, now, main, utility, complete, complete ? childStarted.Ticks : 0);
        }

        internal ViewLedgerSnapshot Sample(DateTime now, int byteBudget)
        { return Sample(now, byteBudget, retryClock.ElapsedMilliseconds); }

        internal ViewLedgerSnapshot Sample(DateTime now, int byteBudget, long elapsedMs)
        {
            byte[] scratch = new byte[64 * 1024];
            try
            {
                if (!processes.IsMain(Pid, Started)) return Result("main-generation-unverified", now, false);
                string root = source.ResolveRoot();
                try { return ReadGeneration(root, now, scratch, ref byteBudget); }
                catch (LedgerIssue first)
                {
                    LedgerTail fault = main.Failure == first.Status ? main : utility;
                    if (fault == null || fault.Failure != first.Status) throw;
                    if (nextReplayCheck < 0) nextReplayCheck = elapsedMs + ReplayIntervalMs;
                    if (elapsedMs < nextReplayCheck) throw;
                    nextReplayCheck = elapsedMs + ReplayIntervalMs;
                    if (!fault.CanReplay(root, now, scratch) || (fault != main && !main.CanReplay(root, now, scratch))) throw;
                    // Start both streams at their process origins. Remaining byte budget and
                    // ordinary pending results also apply to this new replay.
                    main.Rewind();
                    if (utility != null) utility.Rewind();
                    return ReadGeneration(root, now, scratch, ref byteBudget);
                }
            }
            catch (LedgerIssue e) { return Result(e.Status, now, false); }
            catch (UnauthorizedAccessException) { return Result("source-unavailable", now, false); }
            catch (IOException) { return Result("source-unavailable", now, false); }
            catch (SecurityException) { return Result("source-unavailable", now, false); }
            catch (Win32Exception) { return Result("source-unavailable", now, false); }
            catch (NotSupportedException) { return Result("source-unavailable", now, false); }
            catch (ArgumentException) { return Result("source-unverified", now, false); }
            finally { Array.Clear(scratch, 0, scratch.Length); }
        }

        private ViewLedgerSnapshot ReadGeneration(string root, DateTime now, byte[] scratch, ref int byteBudget)
        {
            main.Read(root, now, scratch, ref byteBudget);
            int pid = main.Records.WriterPid;
            if (pid <= 0 || !main.Records.WriterAnnouncedUtc.HasValue)
            { utility = null; return Result("no-live-announced-writer", now, false); }
            DateTime start, spawn = main.Records.WriterAnnouncedUtc.Value;
            if (!processes.ChildStart(Pid, Started, pid, out start) || start < Started ||
                start > spawn.AddSeconds(1) || start < spawn.AddMinutes(-1))
                return Result("writer-generation-unverified", now, false);
            if (utility == null || pid != childPid || start != childStarted || spawn != announced)
            {
                childPid = pid; childStarted = start; announced = spawn;
                utility = new LedgerTail(pid, start, LedgerRole.Utility, main.Session);
            }
            utility.Read(root, now, scratch, ref byteBudget);
            main.Read(root, now, scratch, ref byteBudget);
            DateTime confirmedStart;
            if (main.Records.WriterPid != childPid || main.Records.WriterAnnouncedUtc != announced ||
                !processes.ChildStart(Pid, Started, childPid, out confirmedStart) || confirmedStart != childStarted)
                return Result("writer-changing", now, false);
            nextReplayCheck = -1;
            return Result("observed-host-unattributed", now, true);
        }
    }

    public sealed class ViewLedger : IDisposable
    {
        private readonly object gate = new object();
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly LedgerSource source = new LedgerSource();
        private readonly ILedgerProcesses processes = new LedgerProcesses();
        private LedgerEngine current;
        private ViewLedgerSnapshot snapshot = ViewLedgerSnapshot.Empty("pending");
        private bool busy, disposed;
        private long lastFinished = -100000, sampleStarted = -100000;

        public ViewLedger() { }
#if LEDGER_TESTS
        internal ViewLedger(LedgerSource testSource, ILedgerProcesses testProcesses)
        { source = testSource; processes = testProcesses; }
#endif

        // Call with the independently verified GUI owner PID and its OS process creation time.
        // This method performs no process/file I/O and never waits for the background read.
        public ViewLedgerSnapshot Poll(int verifiedProcessId, DateTime verifiedProcessStartUtc)
        {
            lock (gate)
            {
                if (disposed) return ViewLedgerSnapshot.Empty("disposed");
                if (verifiedProcessId <= 0 || verifiedProcessStartUtc.Kind == DateTimeKind.Unspecified ||
                    verifiedProcessStartUtc == DateTime.MinValue)
                { current = null; snapshot = ViewLedgerSnapshot.Empty("main-generation-unverified"); return snapshot; }
                DateTime start = verifiedProcessStartUtc.ToUniversalTime();
                if (current == null || current.Pid != verifiedProcessId || current.Started != start)
                {
                    current = new LedgerEngine(verifiedProcessId, start, source, processes);
                    snapshot = ViewLedgerSnapshot.Empty("pending"); lastFinished = -100000; sampleStarted = -100000;
                }
                long age = clock.ElapsedMilliseconds - lastFinished;
                if (!busy && (age >= 350 || (snapshot.Pending && age >= 60)))
                {
                    busy = true;
                    if (!ThreadPool.QueueUserWorkItem(Refresh)) busy = false;
                }
                return clock.ElapsedMilliseconds - sampleStarted > 3500 ? ViewLedgerSnapshot.Empty("pending") : snapshot;
            }
        }

        private void Refresh(object unused)
        {
            while (true)
            {
                LedgerEngine engine;
                lock (gate) { engine = current; if (disposed || engine == null) { busy = false; return; } }
                DateTime started = DateTime.UtcNow;
                long startedAt = clock.ElapsedMilliseconds;
                ViewLedgerSnapshot next;
                try { next = engine.Sample(started, 8 * 1024 * 1024); }
                catch (Exception) { next = ViewLedgerSnapshot.Empty("source-unavailable"); }
                lock (gate)
                {
                    if (disposed || current == null) { busy = false; return; }
                    if (engine != current) continue;
                    snapshot = DateTime.UtcNow.Date == started.Date && clock.ElapsedMilliseconds - startedAt <= 3500
                        ? next : ViewLedgerSnapshot.Empty("pending");
                    sampleStarted = startedAt; lastFinished = clock.ElapsedMilliseconds; busy = false; return;
                }
            }
        }

        public void Dispose()
        {
            lock (gate) { disposed = true; current = null; snapshot = ViewLedgerSnapshot.Empty("disposed"); }
        }
    }
}
