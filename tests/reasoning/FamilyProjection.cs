using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using DesktopMonitor;

internal static partial class ReasoningChecks
{
    private static object Field(object instance, string name)
    {
        const BindingFlags flags = ProtocolFixture.Members;
        Type type = instance.GetType();
        var field = type.GetField(name, flags);
        if (field != null) return field.GetValue(instance);
        return type.GetProperty(name, flags).GetValue(instance, null);
    }

    private static object Family(MonitorFrame frame, SessionData root, string turn)
    {
        var entry = ProtocolFixture.Release.GetType("DesktopMonitor.AgentReasoning", true).GetMethod(
            "Build", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null,
            new[] { typeof(MonitorFrame), typeof(SessionData), typeof(TurnPoint) }, null);
        return entry.Invoke(null, new object[] { frame, root, root.Turns.Single(t => t.Id == turn) });
    }

    private static void AgentEvent(ProtocolFixture stream, string owner, string turn, string child, string kind)
    {
        stream.Event("item_completed", turn, "thread_id", owner, "item",
            M("type", "SubAgentActivity", "kind", kind, "sender_thread_id", owner, "agent_thread_id", child));
    }

    private static void FamilyProjection()
    {
        const string childId = "91817161-5141-4131-8121-110101010103";
        const string secondChildId = "91817161-5141-4131-8121-110101010104";
        const string grandchildId = "91817161-5141-4131-8121-110101010105";
        var main = new ProtocolFixture();
        main.Start(A);
        main.Direct(A, "main-round-1", U(100, 2, 10, 6), null, Astra, "max");
        AgentEvent(main, Owner, A, childId, "started");
        AgentEvent(main, Owner, A, childId, "started");
        AgentEvent(main, Owner, A, secondChildId, "started");
        AgentEvent(main, Owner, A, secondChildId, "completed");
        main.Event("task_complete", A);
        main.Start(B);
        main.Direct(B, "main-round-2", U(8, 1, 6, 2), null, Astra, "max");
        AgentEvent(main, Owner, B, childId, "interacted");

        var child = new ProtocolFixture(childId, Owner);
        child.Start("child-one", Astra, "max", A);
        child.Direct("child-one", "child-receipt-1", U(91, 17, 90, 9), null, Astra, "max");
        AgentEvent(child, childId, "child-one", grandchildId, "started");
        child.Event("task_complete", "child-one");
        child.Start("child-two", Astra, "max", B);
        child.Direct("child-two", "child-receipt-2", U(10, 0, 9, 5), null, Astra, "max");
        var child2 = new ProtocolFixture(secondChildId, Owner);
        child2.Start("second-child", Astra, "max", A);
        child2.Direct("second-child", "second-receipt", U(20, 3, 40, 14), null, Astra, "max");
        var grand = new ProtocolFixture(grandchildId, childId);
        grand.Start("grand-one", "gpt-6.2-sol", "high", A);
        grand.Direct("grand-one", "grand-receipt", U(9, 0, 5, 5), null, "gpt-6.2-sol", "high");
        var foreign = new ProtocolFixture(Other);
        foreign.Start(A);
        foreign.Direct(A, "separate-chat", U(10000, 0, 4000, 3999), null, Astra, "max");

        SessionData root = main.State, c1 = child.State, c2 = child2.State, gc = grand.State, other = foreign.State;
        var frame = new MonitorFrame { Sessions = new[] { c1, other, c2, root, gc, c1 } };
        foreach (SessionData session in frame.Sessions) session.Loaded = true;
        object first = Family(frame, root, A);
        var self = (ReasoningStats)Field(first, "Self");
        var children = (ReasoningStats)Field(first, "Children");
        var all = (ReasoningStats)Field(first, "Combined");
        Check(self.ConfirmedRequests == 1 && self.Usage.Reasoning == 6 && children.ConfirmedRequests == 3 &&
            children.Usage.Reasoning == 28 && children.Usage.Output == 135,
            "root and three owned descendants have disjoint first-round subtotals");
        Check(all.ConfirmedRequests == 4 && all.Usage.Reasoning == 34 && all.Usage.Output == 145 &&
            all.Usage.Total == 365 && all.Usage.Cached == 22 && Near(all.ReasoningShare, 3400d / 145) &&
            Near(all.AverageReasoning, 8.5) && all.MaxReasoning == 14,
            "family sum deduplicates repeated edges and computes a weighted percentage from all owned tokens");
        Check(all.Mixed && !all.ConfirmedSwitch && all.ActualPairRequests == 4 && all.AstraMaxRequests == 3 &&
            all.MismatchAstraMaxRequests == 1 && (string)Field(first, "AstraMaxState") == "已核实不一致",
            "different verified agents produce mixed family evidence without inventing an intraturn switch");
        var members = ((IEnumerable)Field(first, "Members")).Cast<object>().ToArray();
        Check(members.Count(m => (string)Field(m, "Id") == childId) == 1 &&
            members.Any(m => (string)Field(m, "Id") == grandchildId && (int)Field(m, "Depth") == 2) &&
            !members.Any(m => (string)Field(m, "Id") == Other), "nested grandchild depth, repeated UUID and unrelated same-turn chat are handled independently");
        object second = Family(frame, root, B);
        var thisTurn = (ReasoningStats)Field(second, "Combined");
        var lifetime = (ReasoningStats)Field(second, "SessionCombined");
        Check(thisTurn.ConfirmedRequests == 2 && thisTurn.Usage.Reasoning == 7 && thisTurn.Usage.Output == 15 &&
            lifetime.ConfirmedRequests == 6 && lifetime.Usage.Reasoning == 41 && lifetime.Usage.Output == 160 &&
            Near(lifetime.ReasoningShare, 4100d / 160), "a reused child contributes the matching root turn and its complete valid lifetime exactly once");
        object unrelated = Family(frame, other, A);
        var alone = (ReasoningStats)Field(unrelated, "Combined");
        Check(alone.ConfirmedRequests == 1 && alone.Usage.Reasoning == 3999 && alone.ActualPairRequests == 1,
            "independent chat remains its own single-agent family despite sharing a turn identifier");
        var defaultOnly = new ProtocolFixture();
        defaultOnly.Start(A); defaultOnly.Direct(A, "configured-only", U(1, 0, 3, 0));
        var selected = defaultOnly.State;
        selected.Loaded = true;
        object expected = Family(new MonitorFrame { Sessions = new[] { selected } }, selected, A);
        Check((string)Field(expected, "AstraMaxState") == "待核实" &&
            (string)Field(expected, "ConfiguredAstraMaxState") == "已核实一致",
            "complete matching configuration stays separate from unobserved actual model/effort coverage");
    }
}
