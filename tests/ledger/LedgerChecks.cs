using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using DesktopMonitor.Nearby;

internal static class LedgerChecks
{
    private static readonly Guid A = new Guid("10000000-0000-4000-8000-000000000001");
    private static readonly Guid B = new Guid("20000000-0000-4000-8000-000000000002");
    private static readonly Guid Session = new Guid("a1000000-0000-4000-8000-000000000001");
    private static readonly Guid OtherSession = new Guid("b2000000-0000-4000-8000-000000000002");
    private const int MainPid = 71001, Writer = 71002;
    private static readonly Encoding Utf8 = new UTF8Encoding(false);
    private static int assertions;
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string newName, string existing, IntPtr reserved);

    private static void Check(bool ok, string label)
    { assertions++; if (!ok) throw new InvalidOperationException(label); }

    private sealed class Processes : ILedgerProcesses
    {
        internal DateTime MainBirth, WorkerBirth;
        internal int Child = Writer, Calls;
        internal bool MainValid = true, ChildValid = true, Vanish;
        internal ManualResetEvent Entered, Go;
        public bool IsMain(int pid, DateTime start)
        {
            if (Entered != null) { Entered.Set(); Go.WaitOne(6000); }
            return MainValid && pid == MainPid && start == MainBirth;
        }
        public bool ChildStart(int main, DateTime mainStart, int child, out DateTime childStart)
        {
            Calls++; childStart = WorkerBirth;
            return ChildValid && (!Vanish || Calls < 2) && main == MainPid && mainStart == MainBirth && child == Child;
        }
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly string Root;
        internal readonly DateTime Start, ChildStart, Now;
        internal readonly Processes Process;
        internal readonly LedgerSource Source;
        internal string MainFile, WorkerFile;
        internal Fixture() : this(new DateTime(2026, 11, 25, 13, 0, 0, DateTimeKind.Utc)) { }
        internal Fixture(DateTime birth)
        {
            Root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "synthetic-" + Guid.NewGuid().ToString("N").Substring(0,16));
            Directory.CreateDirectory(Root);
            Start = birth; ChildStart = birth.AddSeconds(1); Now = birth.AddSeconds(50);
            Process = new Processes { MainBirth = Start, WorkerBirth = ChildStart };
            Source = new LedgerSource(Root);
            MainFile = FileOf(Session, MainPid, 0, 1, Start, 0, Started(ChildStart, Writer));
            WorkerFile = FileOf(Session, Writer, 0, 1, ChildStart, 0, "ordinary line\r\n");
        }
        internal string FileOf(Guid session, int pid, int thread, int instance, DateTime prefix, int segment, string content)
        {
            string day = LedgerSource.DayFolder(Root, prefix.Date);
            Directory.CreateDirectory(day);
            string name = String.Format(CultureInfo.InvariantCulture, "codex-desktop-{0:D}-{1}-t{2}-i{3}-{4:HHmmss}-{5}.log",
                                        session, pid, thread, instance, prefix, segment);
            string path = Path.Combine(day, name);
            File.WriteAllText(path, content, Utf8);
            File.SetCreationTimeUtc(path, prefix);
            return path;
        }
        internal LedgerEngine Engine() { return new LedgerEngine(MainPid, Start, Source, Process); }
        internal void Append(string text) { File.AppendAllText(WorkerFile, text, Utf8); }
        public void Dispose()
        {
            string basePath = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory).TrimEnd('\\') + "\\synthetic-";
            if (!Path.GetFullPath(Root).StartsWith(basePath, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("fixture directory");
            Directory.Delete(Root, true);
        }
    }

    private static string Time(DateTime t) { return t.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture); }
    private static string Started(DateTime t, int pid) { return Time(t) + " info [app-server-host] App server utility started pid=" + pid + "\r\n"; }
    private static string Exited(DateTime t) { return Time(t) + " info [app-server-host] App server utility exited code=0\r\n"; }
    private static string Edge(DateTime t, Guid id, bool active)
    {
        return Time(t) + " info [host-app-server-manager] thread_stream_view_activity_changed active=" +
            (active ? "true" : "false") + " conversationId=" + id.ToString("D") + " historyAttached=false resumeState=resumed\r\n";
    }
    private static ViewLedgerSnapshot Sample(LedgerEngine e, DateTime now) { return e.Sample(now, 8 * 1024 * 1024); }
    private static void Contains(ViewLedgerSnapshot s, Guid id, string label)
    {
        Check(s.Complete && s.IsRetained(id) && s.RetainedViewIds.Length == 1 && s.HostUnattributed && s.LocalViewIds.Length == 0, label + " / " + s.Status);
    }
    private static void Unknown(ViewLedgerSnapshot s, string label)
    { Check(!s.Complete && s.RetainedViewIds.Length == 0 && !s.IsRetained(A) && s.WriterGeneration == 0 && !s.LastRetentionStartedUtc(A).HasValue, label + " / " + s.Status); }

    private static void RetentionIntervals()
    {
        using (var f = new Fixture())
        {
            var e = f.Engine();
            DateTime firstB = f.ChildStart.AddMilliseconds(10), firstA = firstB.AddMilliseconds(20);
            f.Append(Edge(firstB, B, true) + Edge(firstA, A, true));
            var original = Sample(e, f.Now);
            Check(original.Complete && original.WriterGeneration == f.ChildStart.Ticks, "verified writer identity on complete snapshot");
            Check(original.LastRetentionStartedUtc(A) == firstA && original.LastRetentionStartedUtc(B) == firstB, "per-ID intervals aligned after sorting");
            Check(original.LastRetentionStartedUtc(A).Value.Kind == DateTimeKind.Utc && !original.LastRetentionStartedUtc(Guid.Empty).HasValue, "only known ID returns UTC interval");
            DateTime duplicateA = firstA.AddMilliseconds(700), releaseB = duplicateA.AddMilliseconds(90);
            f.Append(Edge(duplicateA, A, true) + Edge(releaseB, B, false) + Edge(releaseB, B, false));
            var afterRelease = Sample(e, f.Now);
            Check(afterRelease.Complete && afterRelease.LastViewEventUtc == releaseB && afterRelease.LastRetentionStartedUtc(A) == firstA, "later duplicate and foreign edge cannot renew A");
            Check(!afterRelease.IsRetained(B) && !afterRelease.LastRetentionStartedUtc(B).HasValue && afterRelease.WriterGeneration == original.WriterGeneration, "release clears only its credential");
            Check(original.LastRetentionStartedUtc(B) == firstB, "published pre-release snapshot remains immutable");
            DateTime nextB = releaseB.AddMilliseconds(40), releaseA = nextB.AddMilliseconds(30), nextA = releaseA.AddMilliseconds(10);
            f.Append(Edge(nextB, B, true) + Edge(releaseA, A, false) + Edge(nextA, A, true));
            var renewed = Sample(e, f.Now);
            Check(renewed.LastRetentionStartedUtc(B) == nextB && renewed.LastRetentionStartedUtc(A) == nextA, "genuine re-entry renews both IDs independently");
            Check(original.LastRetentionStartedUtc(A) == firstA && afterRelease.LastRetentionStartedUtc(A) == firstA, "later reacquisition never changes earlier snapshot");
            var reopened = Sample(f.Engine(), f.Now);
            Check(reopened.WriterGeneration == renewed.WriterGeneration && reopened.LastRetentionStartedUtc(A) == nextA && reopened.LastRetentionStartedUtc(B) == nextB, "replay reconstructs identical intervals");
        }
        using (var f = new Fixture())
        {
            var e = f.Engine(); var rows = new StringBuilder(); byte[] suffix = new byte[8];
            for (int i = 1; i <= 8192; i++) rows.Append(Edge(f.ChildStart, new Guid(i, 0, 0, suffix), true));
            f.Append(rows.ToString()); var atLimit = Sample(e, f.Now);
            Check(atLimit.Complete && atLimit.RetainedViewIds.Length == 8192 && atLimit.LastRetentionStartedUtc(new Guid(8192, 0, 0, suffix)) == f.ChildStart, "bounded snapshot at exact limit");
            f.Append(Edge(f.ChildStart, new Guid(8193, 0, 0, suffix), true)); var overflow = Sample(e, f.Now);
            Unknown(overflow, "retention overflow cannot publish a partial map");
            Check(overflow.Status == "coverage-limit" && !overflow.LastRetentionStartedUtc(new Guid(1, 0, 0, suffix)).HasValue && atLimit.RetainedViewIds.Length == 8192, "old bounded snapshot survives overflow independently");
        }
    }

    private static void Incremental()
    {
        using (var f = new Fixture())
        {
            var e = f.Engine(); DateTime t = f.ChildStart.AddSeconds(1);
            string one = Edge(t, A, true);
            f.Append(one + one + Edge(t, B, false));
            f.Append("2026-11-25T13:00:03.000Z info [other] ignored " + Edge(t, B, true));
            f.FileOf(Session, Writer, 6, 1, f.ChildStart, 0, Edge(t, B, true));
            f.FileOf(OtherSession, Writer, 0, 1, f.ChildStart, 0, Edge(t, B, true));
            var s = Sample(e, f.Now); Contains(s, A, "duplicate and unrelated event");
            Check(s.ViewEventCount == 3 && s.FilesRead == 2 && s.Rotations == 0 && s.LastViewEventUtc == t, "counts");
            Guid[] copy = s.RetainedViewIds; copy[0] = B; Contains(s, A, "snapshot copies");
            Check(Sample(e, f.Now).ViewEventCount == 3, "no repeated replay");
            string tail = Edge(t.AddSeconds(1), A, false);
            using (var writer = new FileStream(f.WorkerFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                byte[] bytes = Utf8.GetBytes(tail);
                writer.Write(bytes, 0, bytes.Length - 8); writer.Flush(true);
                s = Sample(e, f.Now); Unknown(s, "split record hides old positive"); Check(s.Status == "partial-log-line", "split status");
                writer.Write(bytes, bytes.Length - 8, 8); writer.Flush(true);
                s = Sample(e, f.Now); Check(s.Complete && s.RetainedViewIds.Length == 0 && s.ViewEventCount == 4, "negative edge while shared writer open");
            }
            f.Append(Edge(t.AddSeconds(2), B, true)); Contains(Sample(e, f.Now), B, "tail append");
            f.Append("[file-logger] dropped 2 lines due to backpressure\r\n");
            s = Sample(e, f.Now); Unknown(s, "explicit loss"); Check(s.Status == "log-history-gap", "explicit loss reason");
        }
        using (var f = new Fixture())
        {
            var e = f.Engine(); f.Append(Edge(f.ChildStart, A, true));
            ViewLedgerSnapshot s = null; int polls = 0;
            while (polls++ < 150) { s = e.Sample(f.Now, 7); if (s.Complete) break; Unknown(s, "budget never publishes partial result"); }
            Contains(s, A, "tiny budget resumes"); Check(polls > 20, "multiple bounded reads");
        }
    }

    private static void Rotation()
    {
        using (var f = new Fixture())
        {
            var e = f.Engine(); f.Append(Edge(f.ChildStart, A, true)); Contains(Sample(e, f.Now), A, "first segment");
            DateTime t = f.ChildStart.AddSeconds(2);
            string release = Edge(t, A, false);
            string one = f.FileOf(Session, Writer, 0, 1, f.ChildStart, 1, release.Substring(0, release.Length - 3));
            Unknown(Sample(e, f.Now), "partial rotated tail");
            File.AppendAllText(one, release.Substring(release.Length - 3) + Edge(t, B, true), Utf8);
            var s = Sample(e, f.Now); Contains(s, B, "rotate with incomplete final line"); Check(s.Rotations == 1, "rotation counted");
            Contains(Sample(f.Engine(), f.Now), B, "cold contiguous rotation");
            f.FileOf(Session, Writer, 0, 1, f.ChildStart, 3, Edge(t, A, true));
            s = Sample(e, f.Now); Unknown(s, "missing segment"); Check(s.Status == "log-segment-gap", "gap reason");
        }
        using (var f = new Fixture())
        {
            for (int i = 1; i <= 4; i++) f.FileOf(Session, Writer, 0, 1, f.ChildStart, i, Edge(f.ChildStart, A, true));
            var s = Sample(f.Engine(), f.Now); Unknown(s, "ambiguous circular rotation"); Check(s.Status == "ring-history-unverified", "ring reason");
        }
        using (var f = new Fixture())
        {
            f.Append(Edge(f.ChildStart, A, true)); var e = f.Engine(); Contains(Sample(e, f.Now), A, "before truncation");
            File.WriteAllText(f.WorkerFile, "\n", Utf8); Unknown(Sample(e, f.Now), "truncated writer");
        }
        using (var f = new Fixture())
        {
            f.Append(Edge(f.ChildStart, A, true)); var e = f.Engine(); Contains(Sample(e, f.Now), A, "before overwrite");
            File.WriteAllText(f.WorkerFile, "ordinary line\r\n" + Edge(f.ChildStart, B, true), Utf8);
            Unknown(Sample(e, f.Now), "same-length rewrite");
        }
        using (var f = new Fixture())
        {
            f.Append(Edge(f.ChildStart, A, true)); var e = f.Engine(); Contains(Sample(e, f.Now), A, "before replaced handle");
            using (var verified = LedgerSource.OpenSegment(f.WorkerFile))
            {
                File.Move(f.WorkerFile, f.WorkerFile + ".old");
                f.FileOf(Session, Writer, 0, 1, f.ChildStart, 0, Edge(f.ChildStart, B, true));
                Check(verified.CanRead && !verified.CanWrite, "read-only handle permits writer rename/delete");
            }
            Unknown(Sample(e, f.Now), "new inode same name");
        }
    }

    private static void CrossDay()
    {
        using (var f = new Fixture(new DateTime(2026, 12, 31, 23, 59, 0, DateTimeKind.Utc)))
        {
            f.Append(Edge(f.ChildStart, A, true)); var e = f.Engine(); Contains(Sample(e, f.Now), A, "old UTC day");
            DateTime day = f.Start.Date.AddDays(1).AddHours(1);
            Unknown(Sample(e, day), "new UTC day without writer logs");
            f.FileOf(Session, MainPid, 0, 1, day, 0, "ignored\r\n");
            f.FileOf(Session, Writer, 0, 1, day.AddMinutes(1), 0, "ignored\r\n");
            var s = Sample(f.Engine(), day.AddMinutes(5)); Contains(s, A, "reopen after year/UTC day transition");
            Check(s.Rotations == 2 && s.FilesRead == 4, "day reopen includes both streams");
            Check(s.WriterGeneration == f.ChildStart.Ticks && s.LastRetentionStartedUtc(A) == f.ChildStart, "UTC rollover preserves the original interval");
            f.FileOf(Session, Writer, 0, 1, day.AddMinutes(1), 1, Edge(day.AddMinutes(2), A, false) + Edge(day.AddMinutes(3), B, true));
            Contains(Sample(e, day.AddMinutes(4)), B, "cross-day release and retain");
            f.FileOf(Session, MainPid, 0, 1, day.AddDays(2), 0, "ignored\n");
            f.FileOf(Session, Writer, 0, 1, day.AddDays(2), 0, Edge(day.AddDays(2), A, true));
            Unknown(Sample(f.Engine(), day.AddDays(2).AddMinutes(1)), "missing intermediate day");
            Unknown(Sample(f.Engine(), day.AddDays(20)), "older than logger retention");
        }
    }

    private static void Generation()
    {
        using (var f = new Fixture())
        {
            var e = f.Engine(); f.Append(Edge(f.ChildStart, A, true)); var previous = Sample(e, f.Now); Contains(previous, A, "verified writer");
            File.AppendAllText(f.MainFile, Exited(f.Now), Utf8); Unknown(Sample(e, f.Now), "utility exit");
            DateTime start = f.Now.AddSeconds(3);
            f.Process.WorkerBirth = start; // Same OS PID reused in the same appSession.
            File.AppendAllText(f.MainFile, Started(start, Writer), Utf8);
            f.FileOf(Session, Writer, 0, 1, start, 0, Edge(start, B, true));
            var next = Sample(e, start.AddSeconds(1)); Contains(next, B, "utility process generation replacement");
            Check(next.WriterGeneration == start.Ticks && next.WriterGeneration != previous.WriterGeneration && previous.WriterGeneration == f.ChildStart.Ticks, "PID reuse starts a new writer generation");
            Check(!next.LastRetentionStartedUtc(A).HasValue && next.LastRetentionStartedUtc(B) == start && previous.LastRetentionStartedUtc(A) == f.ChildStart, "utility restart isolates old ID intervals");
            f.Process.ChildValid = false; Unknown(Sample(e, start.AddSeconds(1)), "child ancestry mismatch");
        }
        using (var f = new Fixture())
        {
            f.Append(Edge(f.ChildStart, A, true)); f.Process.Vanish = true;
            Unknown(Sample(f.Engine(), f.Now), "writer dies during replay");
        }
        using (var f = new Fixture())
        {
            f.Append(Edge(f.ChildStart, A, true));
            f.FileOf(OtherSession, MainPid, 0, 1, f.Start, 0, Started(f.ChildStart, Writer));
            Unknown(Sample(f.Engine(), f.Now), "ambiguous GUI PID generation");
        }
        using (var f = new Fixture())
        {
            f.Append(Edge(f.ChildStart, A, true)); f.Append(Edge(f.ChildStart, B, true).Replace("active=true", "active=other"));
            Unknown(Sample(f.Engine(), f.Now), "unknown selected event fields");
        }
        using (var f = new Fixture())
        {
            DateTime restart = f.Start.AddHours(2); DateTime child = restart.AddSeconds(1);
            f.Append(Edge(f.ChildStart, A, true)); f.Process.MainBirth = restart; f.Process.WorkerBirth = child;
            f.FileOf(OtherSession, MainPid, 0, 1, restart, 0, Started(child, Writer));
            f.FileOf(OtherSession, Writer, 0, 1, child, 0, Edge(child, B, true));
            var current = new LedgerEngine(MainPid, restart, f.Source, f.Process);
            Contains(Sample(current, child.AddMinutes(1)), B, "same PID new desktop generation");
            Unknown(Sample(f.Engine(), child.AddMinutes(1)), "old desktop generation denied");
        }
    }

    private static void Async()
    {
        DateTime now = DateTime.UtcNow;
        DateTime start = now.Date.AddTicks((now - now.Date).Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond).AddSeconds(-10);
        using (var f = new Fixture(start)) using (var entered = new ManualResetEvent(false)) using (var go = new ManualResetEvent(false))
        using (var ledger = new ViewLedger(f.Source, f.Process))
        {
            f.Append(Edge(f.ChildStart, A, true)); f.Process.Entered = entered; f.Process.Go = go;
            var elapsed = Stopwatch.StartNew(); var s = ledger.Poll(MainPid, start);
            Check(elapsed.ElapsedMilliseconds < 500 && s.Pending && entered.WaitOne(2000), "poll does not block for OS or file IO");
            Unknown(ledger.Poll(MainPid + 90, start), "new process invalidates while prior read is in flight");
            go.Set(); Thread.Sleep(100); Unknown(ledger.Poll(MainPid + 90, start), "old background result discarded");
            elapsed.Restart();
            do { s = ledger.Poll(MainPid, start); if (s.Complete) break; Thread.Sleep(20); } while (elapsed.ElapsedMilliseconds < 4000);
            Contains(s, A, "async result");
            Unknown(ledger.Poll(0, DateTime.MinValue), "invalid window owner clears cached ID");
            ledger.Dispose(); Unknown(ledger.Poll(MainPid, start), "dispose suppresses prior candidates");
        }
    }

    private static void Guardrails()
    {
        using (var f = new Fixture())
        {
            f.Append(Edge(f.ChildStart, A, true));
            f.Append(Time(f.ChildStart) + " info [host-app-server-manager] thread_stream_view_activity_changed\n");
            var s = Sample(f.Engine(), f.Now); Unknown(s, "named edge with missing fields");
            Check(s.Status == "event-schema-or-time-unknown", "fieldless record reason");
        }
        using (var f = new Fixture())
        {
            f.Append(Edge(f.ChildStart, A, true));
            string nativeFile=@"\\?\"+Path.GetFullPath(f.WorkerFile);
            string alias=@"\\?\"+Path.Combine(Path.GetDirectoryName(Path.GetFullPath(f.WorkerFile)),"second-name.fixture");
            bool linked = CreateHardLinkW(alias,nativeFile,IntPtr.Zero);
            int linkError = Marshal.GetLastWin32Error();
            if (!linked && (linkError == 5 || linkError == 50))
                Console.WriteLine("SKIP synthetic hardlink fixture (Win32 {0})", linkError);
            else
            {
                Check(linked, "fixture hardlink available (Win32 " + linkError + ")");
                var s = Sample(f.Engine(), f.Now); Unknown(s, "multi-linked log rejected before reading");
                Check(s.Status == "source-unverified" && s.ViewEventCount == 0, "hardlink verification precedes projection");
            }
        }
        using (var f = new Fixture())
        {
            f.Append(Edge(f.ChildStart, A, true));
            f.FileOf(Session, Writer, 0, 2, f.ChildStart, 0, Edge(f.ChildStart, B, true));
            var s = Sample(f.Engine(), f.Now); Unknown(s, "new logger instance"); Check(s.Status == "unknown-logger-instance", "unknown instance reason");
        }
        using (var f = new Fixture())
        {
            f.Append(Edge(f.ChildStart.AddSeconds(5), A, true) + Edge(f.ChildStart, B, true));
            Unknown(Sample(f.Engine(), f.Now), "clock moved backwards");
        }
        using (var f = new Fixture())
        {
            var e = f.Engine(); f.Append(Edge(f.ChildStart, A, true)); Contains(Sample(e, f.Now), A, "before missing origin");
            string moved = f.WorkerFile + ".holding"; File.Move(f.WorkerFile, moved);
            Unknown(Sample(e, f.Now), "previously retained source disappears");
            File.Move(moved, f.WorkerFile); Unknown(Sample(e, f.Now), "missing interval is not silently cleared");
        }
    }

    private static void FieldOrder()
    {
        using (var f = new Fixture())
        {
            string header = Time(f.ChildStart) + " info [host-app-server-manager] thread_stream_view_activity_changed ";
            string[] fields = { "active=true", "conversationId=" + A.ToString("D").ToUpperInvariant(),
                                "historyAttached=true", "resumeState=needs_resume" };
            int cases = 0;
            for (int a = 0; a < 4; a++) for (int b = 0; b < 4; b++) for (int c = 0; c < 4; c++)
            {
                if (a == b || a == c || b == c) continue;
                int d = 6 - a - b - c;
                string line = header + String.Join(" ", new[] { fields[a], fields[b], fields[c], fields[d] }) + (++cases % 2 == 0 ? "\n" : "\r\n");
                var r = new LedgerRecords(LedgerRole.Utility);
                foreach (byte value in Utf8.GetBytes(line)) r.Feed(new[] { value }, 1, f.ChildStart, f.Now);
                Guid[] ids; DateTime[] starts; r.CopyRetention(out ids, out starts);
                Check(r.Failure == null && r.Count == 1 && ids.Length == 1 && ids[0] == A && starts[0] == f.ChildStart, "split permutation " + cases);
            }
            string valid = String.Join(" ", fields);
            foreach (string invalid in new[] { valid + " active=false", valid.Replace("historyAttached=true", "active=true"),
                valid.Replace("active=true", "active=True"), valid.Replace("needs_resume", "attaching"), valid + " extra=text",
                valid.Replace("historyAttached=true ", ""), valid.Replace("=", "=\t"), valid.Replace(" ", "  "),
                valid + " ", valid + "\r ", valid.Replace(A.ToString("D"), Guid.Empty.ToString("D")), valid.Replace("true", "trüе") })
            {
                var r = new LedgerRecords(LedgerRole.Utility); byte[] input = Utf8.GetBytes(header + invalid + "\n");
                r.Feed(input, input.Length, f.ChildStart, f.Now);
                Check(r.Failure == "event-schema-or-time-unknown" && r.Count == 0, "malformed named field denied");
            }
        }
    }

    private static void Recovery()
    {
        const int all = 8 * 1024 * 1024;
        using (var f = new Fixture())
        {
            var e = f.Engine(); string good = "ordinary line\r\n" + Edge(f.ChildStart, A, true);
            string correct = Edge(f.ChildStart.AddMilliseconds(5), B, true);
            string bad = correct.Replace("resumeState=resumed", "resumeState=broken");
            string after = Edge(f.ChildStart.AddMilliseconds(9), A, false);
            File.WriteAllText(f.WorkerFile, good + bad + after, Utf8);
            ViewLedgerSnapshot s = null;
            for (int i = 0; i < 200; i++) { s = e.Sample(f.Now, 7, 0); if (s.Status != "catching-up") break; }
            Unknown(s, "split corrupt line invalidates the full ledger");
            f.Append(Edge(f.ChildStart.AddMilliseconds(10), A, true));
            Check(e.Sample(f.Now, 1, 60000).Status == "event-schema-or-time-unknown", "append after corrupt row cannot trigger a cold replay");
            File.WriteAllText(f.WorkerFile, good + after, Utf8);
            Check(e.Sample(f.Now, 1, 120000).Status == "event-schema-or-time-unknown", "deleting the corrupt event does not repair it");
            File.WriteAllText(f.WorkerFile, good + correct.Replace(B.ToString("D"), A.ToString("D")) + after, Utf8);
            Check(e.Sample(f.Now, 1, 180000).Status == "event-schema-or-time-unknown", "repair keeps the event's known conversation identity");
            File.WriteAllText(f.WorkerFile, good + correct.Replace("active=true", "active=false") + after, Utf8);
            Check(e.Sample(f.Now, 1, 240000).Status == "event-schema-or-time-unknown", "repair keeps the event's known retention direction");
            File.WriteAllText(f.WorkerFile, good + correct + after, Utf8);
            Check(e.Sample(f.Now, 1, 299999).Status == "event-schema-or-time-unknown", "replay interval uses monotonic time");
            s = e.Sample(f.Now, 1, 300000);
            Check(s.Status == "catching-up" && s.ViewEventCount == 0, "both streams restart from zero under shared budget");
            for (int i = 0; i < 200; i++) { s = e.Sample(f.Now, 13, 300001); if (s.Status != "catching-up") break; }
            Contains(s, B, "repaired same generation replays all edges");
            Check(s.ViewEventCount == 3 && s.LastRetentionStartedUtc(B) == f.ChildStart.AddMilliseconds(5) && s.WriterGeneration == f.ChildStart.Ticks,
                  "recovered counts, interval and OS generation");
        }
        using (var f = new Fixture())
        {
            var e = f.Engine(); f.Append(Edge(f.ChildStart, A, true)); Contains(e.Sample(f.Now, all, 0), A, "gap starting evidence");
            string two = f.FileOf(Session, Writer, 0, 1, f.ChildStart, 2, Edge(f.ChildStart.AddSeconds(2), A, false));
            Unknown(e.Sample(f.Now, all, 0), "missing middle segment");
            File.Move(two, two + ".holding");
            var s = e.Sample(f.Now, 1, 60000);
            Check(s.Status == "log-segment-removed", "removing unseen high segment cannot disguise a gap");
            Check(e.Sample(f.Now, 1, 120000).Status == "log-segment-removed", "missing history never enters a cold payload replay");
            f.FileOf(Session, Writer, 0, 1, f.ChildStart, 1, Edge(f.ChildStart.AddSeconds(1), B, true));
            File.Move(two + ".holding", two);
            Contains(e.Sample(f.Now, all, 180000), B, "restored contiguous generation");
            File.Move(two, two + ".holding");
            Unknown(e.Sample(f.Now, all, 180001), "previously verified tail missing");
            Unknown(e.Sample(f.Now, all, 240001), "replay cannot forget previously verified tail");
        }
        using (var f = new Fixture())
        {
            var e = f.Engine(); string first = "ordinary line\r\n" + Edge(f.ChildStart, A, true);
            File.WriteAllText(f.WorkerFile, first, Utf8); Contains(e.Sample(f.Now, all, 0), A, "prefix before rewrite");
            File.WriteAllText(f.WorkerFile, first.Replace(A.ToString("D"), B.ToString("D")), Utf8);
            Unknown(e.Sample(f.Now, all, 0), "same-length rewrite detected");
            Unknown(e.Sample(f.Now, all, 60000), "cold read refuses changed previously verified prefix");
            Check(e.Sample(f.Now, 1, 120000).Status == "log-replaced-or-truncated", "unchanged rejected replacement is not reread");
            File.WriteAllText(f.WorkerFile, first, Utf8); File.SetLastWriteTimeUtc(f.WorkerFile, f.Now);
            Contains(e.Sample(f.Now, all, 180000), A, "restored original bytes permit recovery");
            f.Append("[file-logger] dropped 1 line\n"); Unknown(e.Sample(f.Now, all, 180001), "confirmed drop");
            File.WriteAllText(f.WorkerFile, first, Utf8);
            Check(e.Sample(f.Now, 1, 240001).Status == "log-history-gap", "known data loss prevents repeated cold reads");
        }
    }

    private static int Live()
    {
        foreach (Process process in Process.GetProcessesByName("ChatGPT")) using (process)
        {
            DateTime start;
            try { if (process.MainWindowHandle == IntPtr.Zero) continue; start = process.StartTime.ToUniversalTime(); }
            catch { continue; }
            var policy = new LedgerProcesses(); if (!policy.IsMain(process.Id, start)) continue;
            var engine = new LedgerEngine(process.Id, start, new LedgerSource(), policy);
            ViewLedgerSnapshot sample = null;
            for (int i = 0; i < 45; i++)
            {
                sample = engine.Sample(DateTime.UtcNow, 1024 * 1024);
                if (sample.Status != "catching-up") break;
            }
            bool intervalsValid = sample.Complete && sample.WriterGeneration > 0;
            foreach (Guid id in sample.RetainedViewIds)
            {
                DateTime? at = sample.LastRetentionStartedUtc(id);
                intervalsValid &= at.HasValue && at.Value.Kind == DateTimeKind.Utc && sample.LastViewEventUtc.HasValue && at.Value <= sample.LastViewEventUtc.Value;
            }
            Console.WriteLine("verifiedMain=True complete={0} status={1} files={2} rotations={3} viewEdges={4} observedPositive={5} hostUnattributed={6} assertedLocal={7} intervalsVerified={8}",
                sample.Complete, sample.Status, sample.FilesRead, sample.Rotations, sample.ViewEventCount,
                sample.RetainedViewIds.Length, sample.HostUnattributed, sample.LocalViewIds.Length, intervalsValid);
            return intervalsValid ? 0 : 3;
        }
        Console.WriteLine("verifiedMain=False"); return 2;
    }

    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--live") return Live();
        try { Incremental(); Rotation(); CrossDay(); Generation(); Async(); Guardrails(); RetentionIntervals(); FieldOrder(); Recovery(); Console.WriteLine("PASS {0} assertions", assertions); return 0; }
        catch (Exception e) { Console.Error.WriteLine("FAIL " + e.GetType().Name + " " + e.Message); return 1; }
    }
}
