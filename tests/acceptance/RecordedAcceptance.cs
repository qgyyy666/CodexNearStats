using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using DesktopMonitor;
using DesktopMonitor.Nearby;

internal static class RecordedAcceptance
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private const string Ns = "DesktopMonitor.Nearby.";
    private const string FutureVersion = "39.9.101.0";
    private const string OfficialFamily = "OpenAI.Codex_2p2nqsd0c76g0", OfficialApp = OfficialFamily + "!App";
    private static readonly Guid A = new Guid("10000000-0000-4000-8000-000000000001"),
        B = new Guid("20000000-0000-4000-8000-000000000002"), C = new Guid("30000000-0000-4000-8000-000000000003"),
        D = new Guid("40000000-0000-4000-8000-000000000004");
    private static readonly List<string> checks = new List<string>();
    private static readonly Dictionary<string, object> report = new Dictionary<string, object>();
    private static readonly List<Pulse> observations = new List<Pulse>();

    private static void Check(bool condition, string name)
    { if (!condition) throw new InvalidOperationException(name); checks.Add(name); }

    private static string Title(Guid id)
    { return "acceptance-" + (id == A ? "a" : id == B ? "b" : id == C ? "c" : "d") + "-private"; }

    private static bool NoLocalNumbers(Pulse p)
    {
        var v = p.Data;
        if (!p.Bound.HasValue && (p.Reasoning != null || v != null && v.Reasoning != null)) return false;
        return v == null || !v.TotalInput.HasValue && !v.TotalOutput.HasValue && !v.CacheHit.HasValue &&
            !v.CacheMiss.HasValue && !v.TotalReasoning.HasValue && !v.ContextUsed.HasValue && !v.ContextLimit.HasValue;
    }

    private sealed class Sources : ObservationInputs
    {
        private readonly SurfaceWitness witness = new SurfaceWitness();
        private readonly LocalTitleCatalog collisionCatalog;
        private readonly DateTime initial = DateTime.UtcNow;
        private readonly long started = Stopwatch.GetTimestamp();
        internal readonly IntPtr Window = new IntPtr(73123);
        internal HostProcess Host;
        internal long Milliseconds;
        internal Guid Selection = A;
        internal string Row = "row-A-private";
        internal int Rings = 1, Percent = 20, SurfaceCalls;
        internal bool Front = true, SimpleUi, BadLedger, NoProvider, BadTitle, MissingTitle;
        internal Action BeforeLedger, BeforeSurface, BeforeTitle;
        internal Guid[] Retained = { A, B, C, D };
        internal int? ChangeOnSurfaceCall;
        internal long Epoch = 82;
        internal Sources(string home) : base(home)
        {
            collisionCatalog = new LocalTitleCatalog(Path.Combine(home, "collision-catalog"));
            ReplaceHost(FutureVersion);
        }

        internal void ReplaceHost(string version)
        {
            Host = new HostProcess { Pid = 77211, Started = initial.AddMinutes(-10).AddSeconds(++Epoch),
                Package = "OpenAI.Codex_" + version + "_x64__2p2nqsd0c76g0", Version = version, Image = "synthetic-private-path" };
        }
        internal override long Timestamp { get { return started + Milliseconds * Stopwatch.Frequency / 1000; } }
        internal override DateTime UtcNow { get { return initial.AddMilliseconds(Milliseconds); } }
        internal override IntPtr Foreground() { return Front ? Window : new IntPtr(99123); }
        internal override HostProcess AtWindow(IntPtr hwnd) { return Front && hwnd == Window ? Host : null; }
        internal override HostProcess FindHost() { return Host; }
        internal override bool Alive(HostProcess process) { return ReferenceEquals(process, Host); }
        internal override SurfaceObservation ReadSurface(bool inspectBackground)
        {
            SurfaceCalls++;
            if (BeforeSurface != null) BeforeSurface();
            if (NoProvider) throw new IOException("acceptance-exception-private " + Title(A) + " " + A);
            if (ChangeOnSurfaceCall == SurfaceCalls) { Selection = B; Row = "late-row-B-private"; }
            var tree = new RecordedTree(MissingTitle ? null : Title(Selection), Row, Rings, Percent, SimpleUi);
            return SurfaceProbe.Read(tree, Window, (uint)Host.Pid, witness);
        }
        internal override void ResetSurface() { witness.Clear(); base.ResetSurface(); }

        internal override ViewLedgerSnapshot ReadLedger(HostProcess host)
        {
            if (BeforeLedger != null) BeforeLedger();
            var startedAt = initial.AddMinutes(-1);
            var tail = new LedgerTail(77215, startedAt, LedgerRole.Utility, null);
            var rows = new StringBuilder();
            foreach (Guid id in Retained)
            {
                rows.Append(startedAt.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture))
                    .Append(" info [host-app-server-manager] thread_stream_view_activity_changed ");
                string active = BadLedger ? "active=renamed-value" : "active=true";
                if (SimpleUi) rows.Append(active).Append(" conversationId=").Append(id.ToString("D"))
                    .Append(" historyAttached=false resumeState=resumed");
                else rows.Append("resumeState=resumed historyAttached=false conversationId=").Append(id.ToString("D"))
                    .Append(' ').Append(active);
                rows.Append("\r\n");
            }
            byte[] bytes = Encoding.ASCII.GetBytes(rows.ToString());
            tail.Records.Feed(bytes, bytes.Length, startedAt, UtcNow);
            if (tail.Records.Failure != null) return ViewLedgerSnapshot.Empty(tail.Records.Failure);
            return new ViewLedgerSnapshot("observed-host-unattributed", UtcNow, null, tail, true, startedAt.Ticks + Epoch);
        }

        internal override TitleProof ReadTitle(Guid id)
        {
            if (BeforeTitle != null) BeforeTitle();
            if (BadTitle) return collisionCatalog.Lookup(id);
            return base.ReadTitle(id);
        }
    }

    private sealed class Scenario : IDisposable
    {
        internal readonly Sources S;
        internal readonly Observer O;
        internal Scenario(string home) { S = new Sources(home); O = new Observer(false, S); }
        internal Pulse Next(int advance)
        {
            S.Milliseconds += advance; O.ProbeOnce(); Pulse p = O.Latest;
            observations.Add(p); return p;
        }
        internal Pulse Bound(Guid id)
        {
            var wall = Stopwatch.StartNew(); Pulse p;
            do
            {
                Thread.Sleep(35); p = Next(380);
                if (p.Bound == id) return p;
            } while (wall.ElapsedMilliseconds < 9000);
            throw new InvalidOperationException("no bound fixture after recovery at " + p.State + " / " +
                String.Join(",", p.Checks.Select(x => x.Key + "=" + x.Value)));
        }
        public void Dispose() { O.Dispose(); }
    }

    private static void SelectionAndUsage(string home)
    {
        using (var f = new Scenario(home))
        {
            Pulse a = f.Bound(A);
            Check(a.State == NearbyState.Ready && a.Retained == 4 && a.Data.TotalInput == 185 &&
                a.Data.ContextUsed == 200 && a.Data.ContextLimit == 1000 && a.Data.CacheMiss == 75 && a.Data.TotalReasoning == 4,
                "future fixture with renamed CSS, a progress control and reordered view fields binds the correct rollout");
            Check(a.AllowedSides != 0 && a.VerifiedSideBounds.Length == 4 && a.ProtectedBounds.Length >= 3,
                "production surface selection forwards positive placement evidence");
            Check(a.Reasoning != null && a.Reasoning.SessionId == A.ToString() &&
                a.Reasoning.Frame.Sessions.Any(s => ReferenceEquals(s, a.Reasoning.Session)) &&
                a.Reasoning.Session.CurrentTurn.Stats.ConfirmedRequests == 1 &&
                a.Data.Reasoning != null && a.Data.Reasoning.Reasoning == 4 && a.Data.Reasoning.Output == 15 &&
                a.Data.Reasoning.Requests == 1 && a.Checks[CompatibilityArea.Reasoning] == CompatibilityFinding.Available,
                "reasoning hover and openable detail snapshot originate from the same verified release observation");

            bool called = false, withdrew = false;
            f.S.BeforeLedger = delegate { called = true; withdrew = !f.O.Latest.Bound.HasValue && NoLocalNumbers(f.O.Latest); };
            f.S.Selection = B; // Deliberately keep the same recycled RuntimeId and native percentage.
            Pulse switching = f.Next(500);
            f.S.BeforeLedger = null;
            Check((!called || withdrew) && !switching.Bound.HasValue && NoLocalNumbers(switching),
                "same HWND, row ID and 20 percent withdraw prior owner before ledger I/O on changed title");
            Pulse b = f.Bound(B);
            Check(b.State == NearbyState.PartialMetrics && b.Checks[CompatibilityArea.TokenFields] == CompatibilityFinding.MissingFields &&
                b.Data.TotalInput == 165 && b.Data.TotalOutput == 35 && !b.Data.CacheHit.HasValue &&
                !b.Data.CacheMiss.HasValue && !b.Data.TotalReasoning.HasValue && b.Data.ContextUsed == 200,
                "partial new owner has independent input/output and blank cache and reasoning counters");
            Check(b.Reasoning != null && b.Reasoning.SessionId == B.ToString() &&
                b.Reasoning.Session.CurrentTurn.Stats.ReasoningRequests == 0 && b.Data.Reasoning != null &&
                !b.Data.Reasoning.Reasoning.HasValue && !b.Data.Reasoning.LastReasoning.HasValue &&
                b.Data.Reasoning.Output == 35 && b.Data.Reasoning.Requests == 1,
                "a recycled row and 20 percent never transfer the previous owner's four reasoning tokens");
            f.S.Percent = 77;
            b = f.Bound(B);
            Check(b.Data.NativePercent == 77 && !b.Data.ContextUsed.HasValue && !b.Data.ContextLimit.HasValue &&
                b.Data.TotalInput == 165 && !b.Data.CacheHit.HasValue,
                "asynchronous native sample keeps only proved totals and omits exact context");
            Check(b.Reasoning != null && b.Reasoning.SessionId == B.ToString() && b.Data.Reasoning != null &&
                b.Data.Reasoning.Output == 35 && !b.Data.Reasoning.Reasoning.HasValue && !b.ContextInSync,
                "asynchronous native percentage carries only the currently verified owner's reasoning observation");
            f.S.Percent = 20;
            f.S.Selection = C; f.S.Row = "row-C-private";
            Pulse c = f.Bound(C);
            Check(NoLocalNumbers(c) && c.NativePercent == 20 && c.TokenEvidence == "usage-unobserved" &&
                c.Checks[CompatibilityArea.TokenFields] != CompatibilityFinding.Available,
                "neutral unobserved rollout does not display zero or reuse adjacent counters");
            f.S.Selection = D; f.S.Row = "row-D-private";
            Pulse d = f.Bound(D);
            Check(NoLocalNumbers(d) && d.Checks[CompatibilityArea.TokenFields] == CompatibilityFinding.UnrecognizedFormat,
                "an opaque record after confirmed usage withdraws the same thread's old counters and context");

            f.S.Selection = A; f.S.Row = "row-A-private"; f.Bound(A);
            called = false; withdrew = false; f.S.Epoch++;
            f.S.BeforeTitle = delegate { called = true; withdrew = !f.O.Latest.Bound.HasValue && NoLocalNumbers(f.O.Latest); };
            Pulse writerChanged = f.Next(510); f.S.BeforeTitle = null;
            Check((!called || withdrew) && !writerChanged.Bound.HasValue && NoLocalNumbers(writerChanged),
                "replacement writer withdraws previously accepted metrics before catalog I/O");
            f.Bound(A);
            called = false; withdrew = false; f.S.Retained = new[] { B, C, D };
            f.S.BeforeTitle = delegate { called = true; withdrew = !f.O.Latest.Bound.HasValue && NoLocalNumbers(f.O.Latest); };
            Pulse released = f.Next(510); f.S.BeforeTitle = null;
            Check((!called || withdrew) && !released.Bound.HasValue && NoLocalNumbers(released),
                "a released view cannot leave its old metrics visible during catalog I/O");
            f.S.Retained = new[] { A, B, C, D }; f.Next(61000); f.Bound(A);
            f.O.SetHover(true); f.S.BadTitle = true;
            Pulse collision = f.Next(310);
            Check(!collision.Bound.HasValue && NoLocalNumbers(collision) && collision.Checks[CompatibilityArea.Thread] == CompatibilityFinding.Ambiguous,
                "nonunique title withdraws established numbers even with an identical native percentage");
            f.S.BadTitle = false; f.Next(61000); f.Bound(A);
            f.S.BadLedger = true;
            Pulse changedLog = f.Next(400);
            Check(!changedLog.Bound.HasValue && NoLocalNumbers(changedLog) &&
                changedLog.Checks[CompatibilityArea.Thread] == CompatibilityFinding.UnrecognizedFormat,
                "malformed real view record revokes ownership before local metric projection");
            f.S.BadLedger = false; f.Next(61000); f.Bound(A);
            f.S.ChangeOnSurfaceCall = f.S.SurfaceCalls + 2;
            Pulse midRead = f.Next(400);
            Check(!midRead.Bound.HasValue && !midRead.Drawable && NoLocalNumbers(midRead),
                "selection changes between two public observations cannot publish pending numbers");
            f.S.ChangeOnSurfaceCall = null; f.Bound(B);
            f.S.Front = false;
            Pulse background = f.Next(200);
            Check(background.State == NearbyState.InBackground && !background.Drawable && !background.Bound.HasValue && NoLocalNumbers(background),
                "loss of foreground withdraws the complete presentation");
            f.S.Front = true; f.Bound(B);
            f.S.ReplaceHost("40.0.0.0");
            called = false; withdrew = false;
            f.S.BeforeSurface = delegate { called = true; withdrew = !f.O.Latest.Bound.HasValue && NoLocalNumbers(f.O.Latest); };
            Pulse replacement = f.Next(200);
            f.S.BeforeSurface = null;
            Check((!called || withdrew) && !replacement.Bound.HasValue && NoLocalNumbers(replacement),
                "a new verified process generation revokes prior evidence before reading its surface");
            f.S.SimpleUi = true;
            Check(f.Bound(B).Data.TotalInput == 165, "new host generation rebinds by capability with the legacy image layout");
        }
    }

    private static void FailuresAndRecovery(string home)
    {
        using (var f = new Scenario(home))
        {
            f.Bound(A);
            f.S.MissingTitle = true;
            Pulse unowned = f.Next(420);
            Check(unowned.Drawable && !unowned.Bound.HasValue && NoLocalNumbers(unowned) && unowned.NativePercent == -1 &&
                unowned.AllowedSides != 0 && unowned.Checks[CompatibilityArea.Thread] == CompatibilityFinding.Unverified,
                "missing title keeps a proved neutral anchor while withdrawing every conversation number");
            f.S.MissingTitle = false; f.Bound(A);
            foreach (int rings in new[] { 0, 2 })
            {
                f.S.Rings = rings;
                Pulse p = f.Next(420);
                Check(!p.Drawable && !p.Bound.HasValue && NoLocalNumbers(p) &&
                    p.Checks[CompatibilityArea.Surface] == (rings == 0 ? CompatibilityFinding.NoContextRing : CompatibilityFinding.Ambiguous),
                    rings == 0 ? "non-context images and a plain percentage cannot replace an absent native ring" :
                        "two independently labelled native rings deny placement, attribution and metrics");
                var stages = CompatibilityReadout.Describe(p, null, null);
                Check(stages.Count == 8 && stages["Host"] == "Available" &&
                    new[] { "Thread", "SessionLog", "TokenFields", "Reasoning", "Overlay", "Interaction" }.All(key => stages[key] == "NotProbed"),
                    "public capability readout distinguishes downstream stages never evaluated after ring count " + rings);
                f.S.Rings = 1; f.Next(61000); f.Bound(A);
            }
            f.S.NoProvider = true;
            int calls = f.S.SurfaceCalls;
            var delays = new List<int>();
            for (int round = 0; round < 5; round++)
            {
                Pulse failure = f.Next(round == 0 ? 250 : 0);
                int delay = failure.RetryAfterSeconds;
                Check(!failure.Bound.HasValue && !failure.Drawable && failure.Checks[CompatibilityArea.Surface] == CompatibilityFinding.ProviderUnavailable &&
                    delay > 0 && delay <= 60 && f.S.SurfaceCalls == calls + round + 1, "provider failure budget round " + (round + 1));
                delays.Add(delay);
                for (int i = 0; i < 12; i++) f.Next(1);
                Check(f.S.SurfaceCalls == calls + round + 1, "repeated wakes do not probe before retry " + (round + 1));
                f.S.Milliseconds += delay * 1000;
            }
            Check(delays.SequenceEqual(new[] { 2, 5, 15, 60, 60 }), "production retry intervals plateau at a one-minute health probe");
            f.S.NoProvider = false;
            Pulse recovered = f.Bound(A);
            Check(recovered.Checks[CompatibilityArea.Surface] == CompatibilityFinding.Available && recovered.Data.TotalInput == 185,
                "recovered provider automatically rebuilds ownership and replays only proved counters");
            report["providerRetrySeconds"] = delays;
        }
    }

    private static void BinaryEvidence(Assembly release, string home)
    {
        var identity = release.GetType(Ns + "HostIdentity", true);
        var match = identity.GetMethod("TryMatch", Members);
        foreach (string ver in new[] { "26.1120.6357.0", FutureVersion, "40.0.0.0" })
        {
            string full = "OpenAI.Codex_" + ver + "_x64__2p2nqsd0c76g0";
            string path = @"C:\registered-fixture\" + full;
            const string relative = @"program-next\NewGui.exe";
            string actual = Path.Combine(path, relative);
            object[] good = { OfficialFamily, full, 0, OfficialApp, path, relative, actual, null };
            Check((bool)match.Invoke(null, good) && (string)good[7] == ver, "release accepts registered GUI evidence for synthetic version " + ver);
            object[] absentId = (object[])good.Clone(); absentId[2] = 15703; absentId[3] = null;
            Check((bool)match.Invoke(null, absentId), "release checks registered entry when AppModel ID is unavailable for " + ver);
            foreach (int index in new[] { 0, 1, 2, 3, 5, 6 })
            {
                object[] bad = (object[])good.Clone(); bad[index] = index == 2 ? (object)5 : "unregistered-private";
                Check(!(bool)match.Invoke(null, bad), "release rejects contradictory host signal " + index + " for " + ver);
            }
            object entry = identity.GetMethod("RegisteredEntry", Members).Invoke(null,
                new object[] { full, Path.Combine(home, "unregistered-fixture"), ver });
            Check(entry == null, "missing registration manifest cannot silently reinstate a historical GUI path for " + ver);
        }
        Type inputs = release.GetType(Ns + "ObservationInputs", true);
        var projection = release.GetType(Ns + "Projection", true);
        using (var reader = (IDisposable)Activator.CreateInstance(inputs, Members, null, new object[] { home }, null))
        {
            foreach (Guid id in new[] { A, B })
            {
                object proof = inputs.GetMethod("ReadTitle", Members).Invoke(reader, new object[] { id });
                Check((bool)proof.GetType().GetProperty("UniqueLocal").GetValue(proof, null) &&
                    ((string[])proof.GetType().GetProperty("UniqueNames").GetValue(proof, null)).SequenceEqual(new[] { Title(id) }),
                    "release catalog reads the synthetic exact owner " + (id == A ? "A" : "B"));
                var timer = Stopwatch.StartNew(); object selected = null;
                do
                {
                    object frame = inputs.GetMethod("ReadSession", Members).Invoke(reader, new object[] { id.ToString("D") });
                    selected = ((Array)frame.GetType().GetField("Sessions").GetValue(frame)).Cast<object>().FirstOrDefault(s =>
                        (bool)s.GetType().GetField("Loaded").GetValue(s) && (string)s.GetType().GetField("Id").GetValue(s) == id.ToString("D"));
                    if (selected == null) Thread.Sleep(45);
                } while (selected == null && timer.ElapsedMilliseconds < 8000);
                Check(selected != null, "release replay loaded selected synthetic owner " + (id == A ? "A" : "B"));
                object p = projection.GetMethod("From", Members).Invoke(null, new[] { selected });
                Check((long?)p.GetType().GetField("TotalInput").GetValue(p) == (id == A ? 185 : 165) &&
                    (long?)p.GetType().GetField("CacheHit").GetValue(p) == (id == A ? (long?)110 : null) &&
                    (long?)p.GetType().GetField("ContextUsed").GetValue(p) == 200,
                    "release projection preserves independent fields for synthetic owner " + (id == A ? "A" : "B"));
            }
        }
    }

    private static void Journal(Assembly release)
    {
        string directory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "diagnostics");
        Type journal = release.GetType(Ns + "CompatibilityJournal", true);
        Type area = release.GetType(Ns + "CompatibilityArea", true), finding = release.GetType(Ns + "CompatibilityFinding", true);
        using (var writer = (IDisposable)Activator.CreateInstance(journal, Members, null, new object[] { directory }, null))
        {
            var record = journal.GetMethod("Record", Members);
            foreach (Pulse p in observations)
                foreach (var entry in p.Checks)
                    record.Invoke(writer, new[] { p.Host == null ? null : p.Host.Version, Enum.Parse(area, entry.Key.ToString()), Enum.Parse(finding, entry.Value.ToString()) });
            record.Invoke(writer, new[] { "acceptance-version-private " + A, Enum.Parse(area, "Host"), Enum.Parse(finding, "Probe") });
            record.Invoke(writer, new[] { FutureVersion, Enum.Parse(area, "Overlay"), Enum.Parse(finding, "RenderFailed") });
            record.Invoke(writer, new[] { FutureVersion, Enum.Parse(area, "Overlay"), Enum.Parse(finding, "Available") });
        }
        string[] rows = null;
        var writing = Stopwatch.StartNew();
        while (writing.ElapsedMilliseconds < 2500 && rows == null)
        {
            try { rows = File.ReadAllLines(Path.Combine(directory, "compatibility.jsonl")); }
            catch (IOException) { Thread.Sleep(35); }
        }
        if (rows == null) throw new InvalidOperationException("missing diagnostic result in private scratch directory");
        var parser = new JavaScriptSerializer();
        var names = new HashSet<string>(new[] { "utc", "codexVersion", "area", "finding", "result" });
        bool unknown = false, recovered = false;
        foreach (string line in rows)
        {
            var row = parser.Deserialize<Dictionary<string, string>>(line);
            if (!names.SetEquals(row.Keys) || !Regex.IsMatch(row["utc"], @"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$") ||
                !Regex.IsMatch(row["codexVersion"], @"^(unknown|\d+\.\d+\.\d+\.\d+)$") || !Enum.IsDefined(area, row["area"]) ||
                !Enum.IsDefined(finding, row["finding"]) || !Regex.IsMatch(row["result"], "^(observed|available|recovered|waiting|changed|unavailable)$") ||
                line.Contains("acceptance") || line.Contains("private") || new[] { A, B, C, D }.Any(id => line.Contains(id.ToString("D"))))
                throw new InvalidOperationException("release diagnostic failed positive schema allowlist");
            if (row["codexVersion"] == "unknown" && row["finding"] == "Probe") unknown = true;
            if (row["area"] == "Overlay" && row["result"] == "recovered") recovered = true;
        }
        Check(unknown && recovered && rows.Length > 3, "release diagnostic records a normalized version and recovery without raw IDs, titles or exception text");
        report["journalRowsChecked"] = rows.Length;
    }

    [MTAThread] private static int Main(string[] args)
    {
        try
        {
            var release = Assembly.LoadFrom(args[0]); string home = args[1];
            Check(Path.GetFullPath(release.Location).Equals(Path.GetFullPath(args[0]), StringComparison.OrdinalIgnoreCase),
                "loaded the requested distribution file for API and IL verification");
            Check(release.GetType("RecordedAcceptance", false) == null && release.GetType("RecordedTree", false) == null &&
                release.GetType("MethodParity", false) == null && release.GetType("PrivateRelease", false) == null,
                "synthetic sources and native-window fixtures are absent from the shipping assembly");
            report["equalReleaseMethods"] = MethodParity.Verify(release);
            BinaryEvidence(release, home);
            SelectionAndUsage(home);
            FailuresAndRecovery(home);
            Journal(release);
            report["checks"] = checks; Console.WriteLine(new JavaScriptSerializer().Serialize(report)); return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e.GetBaseException()); return 1; }
    }
}
