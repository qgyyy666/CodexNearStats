using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using DesktopMonitor;
using DesktopMonitor.Nearby;

internal static partial class ReasoningChecks
{
    private static object Project(string name, params object[] args)
    {
        var type = ProtocolFixture.Release.GetType("DesktopMonitor.Nearby.ReasoningProjection", true);
        return type.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, args);
    }

    private static object[] Items(object owner, string name)
    { return ((IEnumerable)Field(owner, name)).Cast<object>().ToArray(); }

    private static string Cell(object table, object row, string heading)
    {
        string[] cols = Items(table, "Columns").Cast<string>().ToArray();
        return (string)Items(row, "Cells")[Array.IndexOf(cols, heading)];
    }

    private static void HoverAndDetails()
    {
        var f = new ProtocolFixture();
        var a = U(100, 30, 20, 17);
        f.Start(A); f.Direct(A, "private-A", a, a); f.Legacy(A, a, a); f.Event("task_complete", A);
        f.Start(B, "gpt-6.2-sol", "medium");
        var b = U(35, 2, 10, 1);
        f.Direct(B, "private-B", b, U(135, 32, 30, 18));
        var session = f.State;
        session.Loaded = true;
        var other = new ProtocolFixture(Other);
        other.Start(B); other.Direct(B, "foreign", U(12, 0, 9, 7));
        var foreign = other.State;
        foreign.Loaded = true;
        var frame = new MonitorFrame { Sessions = new[] { session, foreign } };
        var target = new IndicatorSnapshot();
        Project("Hover", frame, session, target);
        var h = target.Reasoning;
        Check(h != null && h.Reasoning == 1 && h.Output == 10 && h.Requests == 1 && h.LastReasoning == 1 &&
            h.MeanReasoning == 1 && h.PeakReasoning == 1 && !h.ShareUnavailable &&
            h.Model.Contains("gpt-6.2-sol") && h.Effort.Contains("medium"), "current-turn hover exposes one reply and its configuration, independently of earlier rounds");
        DateTime verified = ProtocolFixture.Epoch.AddHours(1);
        object detail = Project("Details", frame, session, verified);
        var turns = Items(detail, "Turns");
        object history = Field(detail, "History");
        object[] rows = Items(history, "Rows");
        Check((string)Field(detail, "BindingKey") == Owner && (DateTime)Field(detail, "VerifiedUtc") == verified &&
            turns.Length == 2 && rows.Length == 2 && (string)Field(turns[0], "Key") == (string)Field(rows[1], "Key"),
            "detail is bound to the verified immutable frame and newest turn; history appears chronologically");
        Check((decimal?)Field(rows[0], "TrendValue") == 17 && (decimal?)Field(rows[1], "TrendValue") == 1 &&
            Cell(history, rows[0], "推理 token") == "17" && Cell(history, rows[1], "推理占比") == "10%",
            "history trend and rows report each turn's reasoning, output and weighted ratio");
        object events = Field(turns[0], "Events");
        object[] currentRows = Items(events, "Rows");
        Check(currentRows.Length == 1 && Cell(events, currentRows[0], "推理 token") == "1" &&
            Cell(events, currentRows[0], "输出 token") == "10" && ((string)Field(currentRows[0], "Detail")).Contains("private-B"),
            "the current turn event has its own receipt and output in the details table");
        object sessionEvents = Field(Field(detail, "All"), "Events");
        var cumulativeRows = Items(sessionEvents, "Rows");
        Check(cumulativeRows.Length == 2 && cumulativeRows.All(row => !((string)Field(row, "Detail")).Contains("foreign")),
            "history for one thread includes both turns and excludes an unrelated simultaneous conversation");
        var foreignPage = new[] { session.Samples.Last(), foreign.Samples.Single() };
        object page = Project("ArchiveRows", foreignPage, null, true, Owner, 0L, null);
        var pageRows = Items(page, "Rows");
        Check(pageRows.Length == 1 && Cell(page, pageRows[0], "推理 token") == "1", "archive projection independently checks each event's thread owner");
        var stale = session.ShallowCopy();
        Check(Project("Details", frame, stale, verified) == null, "an equal UUID in a different immutable snapshot cannot open details");
        Project("Hover", frame, stale, target);
        Check(!target.Reasoning.Output.HasValue && !target.Reasoning.Requests.HasValue && !target.Reasoning.Reasoning.HasValue,
            "rejecting obsolete binding clears the same reusable hover target");
        var delta = new ProtocolFixture();
        delta.Start(A);
        delta.Legacy(A, a, a);
        SessionData legacy = delta.State;
        legacy.Loaded = true;
        var oldFrame = new MonitorFrame { Sessions = new[] { legacy } };
        Project("Hover", oldFrame, legacy, target);
        Check(target.Reasoning.Reasoning == 17 && target.Reasoning.Output == 20 && !target.Reasoning.Requests.HasValue &&
            !target.Reasoning.LastReasoning.HasValue && !target.Reasoning.MeanReasoning.HasValue && !target.Reasoning.PeakReasoning.HasValue,
            "old writer displays measured spending while request-only hover fields remain unknown");
        object oldWindow = Project("Details", oldFrame, legacy, verified);
        object oldEvents = Field(Field(oldWindow, "All"), "Events");
        var oldRow = Items(oldEvents, "Rows").Single();
        Check(!Cell(oldEvents, oldRow, "事件类型").Contains("请求") && Cell(oldEvents, oldRow, "推理 token") == "17",
            "details explicitly distinguish the old writer's usage event from an identified request");

        var conflict = new ProtocolFixture();
        conflict.Start(A);
        conflict.Direct(A, "duplicate", a, a);
        var incompatible = U(100, 30, 20, 6);
        conflict.Direct(A, "duplicate", incompatible, incompatible);
        var disputed = conflict.State;
        disputed.Loaded = true;
        var disputedFrame = new MonitorFrame { Sessions = new[] { disputed } };
        Check(disputed.UsageCompatibility == "usage-conflict" && disputed.Total.Input == 100 && disputed.Total.Output == 20 &&
            !disputed.Total.Reasoning.HasValue && !disputed.CurrentTurn.Stats.Usage.Reasoning.HasValue,
            "a contradictory duplicate invalidates the disputed field in cumulative and per-turn measurements");
        Project("Hover", disputedFrame, disputed, target);
        Check(target.Reasoning.Output == 20 && !target.Reasoning.Reasoning.HasValue && !target.Reasoning.LastReasoning.HasValue &&
            target.Reasoning.Requests == 1 && target.Reasoning.ShareUnavailable,
            "contradictory reasoning cannot surface as a previously accepted last value or percentage in the hover");
        object disputedDetail = Project("Details", disputedFrame, disputed, verified);
        object disputedEvents = Field(Field(disputedDetail, "All"), "Events");
        var disputedRow = Items(disputedEvents, "Rows").Single();
        Check(Cell(disputedEvents, disputedRow, "推理 token") == "—" && Cell(disputedEvents, disputedRow, "输出 token") == "20" &&
            Cell(disputedEvents, disputedRow, "推理占比") == "—", "drill-down preserves unaffected fields and suppresses the disputed reasoning measurement");
    }

    private static void IncompleteLineRecovery()
    {
        var f = new ProtocolFixture();
        var first = U(30, 3, 10, 5);
        f.Start(A); f.Direct(A, "before-cut", first, first); f.Legacy(A, first, first);
        string home = Path.Combine(scratch, "tail");
        string path = f.Save(home);
        var added = U(40, 1, 10, 1);
        f.Direct(A, "after-cut", added, U(70, 4, 20, 6));
        string line = f.Lines.Last();
        int cut = line.Length / 2;
        using (var reader = new ReleaseReader(home, Owner))
        {
            reader.Await(Owner, s => s.Total.Reasoning == 5, "initial record before cut");
            File.AppendAllText(path, line.Substring(0, cut), ProtocolFixture.Utf8);
            var partial = reader.Await(Owner, s => s.UsageCompatibility == "log-incomplete-line", "partial line quarantine");
            var frame = new MonitorFrame { Sessions = new[] { partial } };
            var target = new IndicatorSnapshot();
            Project("Hover", frame, partial, target);
            Check(!partial.Total.Reasoning.HasValue && !target.Reasoning.Reasoning.HasValue && !target.Reasoning.Requests.HasValue &&
                Project("Details", frame, partial, ProtocolFixture.Epoch) == null,
                "an incomplete physical line retracts current totals and its previous detail binding");
            File.AppendAllText(path, line.Substring(cut) + "\n", ProtocolFixture.Utf8);
            var resumed = reader.Await(Owner, s => s.Total.Reasoning == 6 && s.Stats.ConfirmedRequests == 2, "completed line recovery");
            Project("Hover", new MonitorFrame { Sessions = new[] { resumed } }, resumed, target);
            Check(resumed.Total.Output == 20 && resumed.Samples.Length == 2 && target.Reasoning.Reasoning == 6 &&
                target.Reasoning.Requests == 2 && target.Reasoning.LastReasoning == 1,
                "completing the line restores the verified increment and current-turn hover once");
        }
    }
}
