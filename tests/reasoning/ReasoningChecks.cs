using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Web.Script.Serialization;
using DesktopMonitor;

internal static partial class ReasoningChecks
{
    private const string A = ProtocolFixture.First, B = ProtocolFixture.Second, C = ProtocolFixture.Third;
    private const string Owner = ProtocolFixture.Owner, Other = ProtocolFixture.Other, Astra = ProtocolFixture.Astra;
    private static readonly List<string> passed = new List<string>();
    private static readonly List<string> failures = new List<string>();
    private static readonly Dictionary<string, int> cases = new Dictionary<string, int>();
    private static string active, scratch;

    private static Dictionary<string, object> U(long input, long cached, long output, long? reasoning)
    { return ProtocolFixture.Tokens(input, cached, output, reasoning); }
    private static Dictionary<string, object> M(params object[] fields) { return ProtocolFixture.Map(fields); }

    private static void Check(bool ok, string what)
    {
        if (ok) passed.Add(active + ": " + what);
        else failures.Add(active + ": " + what);
    }

    private static void Case(string name, Action run)
    {
        active = name;
        int previous = passed.Count;
        try { run(); }
        catch (Exception ex)
        {
            while (ex is TargetInvocationException && ex.InnerException != null) ex = ex.InnerException;
            failures.Add(name + ": " + ex.GetType().Name + ": " + ex.Message);
        }
        cases.Add(name, passed.Count - previous);
    }

    private static bool Near(double? actual, double expected)
    { return actual.HasValue && Math.Abs(actual.Value - expected) < 0.00000001; }

    private static void SingleAndWeighted()
    {
        var f = new ProtocolFixture();
        f.Start(A);
        var first = U(100, 20, 10, 10);
        var second = U(900, 500, 90, 0);
        var end = U(1000, 520, 100, 10);
        f.Direct(A, "receipt-1", first, first);
        var one = f.State;
        Check(one.TurnCount == 1 && one.UserTurns == 1 && one.CurrentTurn.Id == A &&
            one.CurrentTurn.Status == "执行中" && !one.CurrentTurn.End.HasValue, "live user turn remains open after a receipt");
        Check(one.Stats.ConfirmedRequests == 1 && one.Stats.UsageEvents == 1 && one.Stats.ReasoningRequests == 1 &&
            one.CurrentTurn.Stats.ConfirmedRequests == 1, "one identified receipt in one turn");
        var point = one.Samples.Single();
        Check(point.IsConfirmedRequest && point.ResponseId == "receipt-1" && point.SessionId == Owner &&
            point.ThreadId == Owner && point.TurnId == A && point.OwnerTurnSequence == one.CurrentTurn.Sequence &&
            point.TurnSequence == 1 && point.TurnRequestSequence == 1 && point.ConfirmedSequence == 1 &&
            point.ObservedAt.HasValue, "receipt retains its evidence, owner, turn and observation time");
        Check(point.Model == Astra && point.Effort == "max" && !String.IsNullOrEmpty(point.ModelSource) &&
            !String.IsNullOrEmpty(point.EffortSource) && point.ActualModel == null && point.ActualEffort == null &&
            point.ActualTier == null && one.Stats.ActualPairRequests == 0, "settings do not establish actual model, effort or tier");
        Check(!point.Start.HasValue && !point.DurationMs.HasValue, "record timestamp gives no start or duration");
        f.Legacy(A, first, first);
        f.Direct(A, "receipt-2", second, end);
        f.Legacy(A, second, end);
        f.Event("task_complete", A, "duration_ms", 7900);
        var s = f.State;
        Check(s.Stats.UsageEvents == 2 && s.Stats.ConfirmedRequests == 2 && s.CurrentTurn.Stats.UsageEvents == 2 &&
            s.Stats.LegacyEvents == 0 && s.Samples.Length == 2, "two receipts and their context mirrors count exactly twice");
        Check(s.Total.Input == 1000 && s.Total.Cached == 520 && s.Total.Miss == 480 && s.Total.Output == 100 &&
            s.Total.Reasoning == 10 && s.Total.Total == 1100, "input/cache, output/reasoning and total preserve subsets");
        Check(s.Stats.ReasoningSamples == 2 && s.Stats.ReasoningRequests == 2 && s.Stats.MaxReasoning == 10 &&
            Near(s.Stats.AverageReasoning, 5) && Near(s.Stats.ReasoningShare, 10), "weighted 10/100, per-receipt mean 5 includes real zero");
        Check(s.CurrentTurn.Stats.MaxReasoning == 10 && Near(s.CurrentTurn.Stats.ReasoningShare, 10) &&
            s.CurrentTurn.DurationMs == 7900 && s.CurrentTurn.Status == "已完成", "turn totals and lifecycle independent of receipt times");
        Check(s.Samples.Select(p => p.Sequence).Distinct().Count() == 2 && s.Samples.All(p => p.IsConfirmedRequest),
            "two receipt sequence values exist inside one user turn");
        Check(one.Stats.ConfirmedRequests == 1 && one.CurrentTurn.Stats.UsageEvents == 1 && one.Total.Total == 110,
            "an earlier published snapshot remains immutable after new records");
    }

    private static void MissingZeroAndMirrors()
    {
        var f = new ProtocolFixture();
        f.Start(A);
        var incomplete = U(40, 12, 10, null);
        var full = U(40, 12, 10, 4);
        var zero = U(10, 2, 0, 0);
        f.Direct(A, "partial", incomplete, incomplete);
        var missing = f.State;
        Check(!missing.Total.Reasoning.HasValue && missing.Total.Output == 10 && missing.Total.Cached == 12 &&
            missing.Stats.ConfirmedRequests == 1 && missing.Stats.ReasoningRequests == 0, "missing reasoning leaves unrelated fields and receipt available");
        Check(!missing.Stats.ReasoningShare.HasValue && !missing.Stats.AverageReasoning.HasValue && !missing.Stats.MaxReasoning.HasValue,
            "unknown reasoning has no ratio, average or maximum");
        f.Legacy(A, full, full);
        var filled = f.State;
        Check(filled.Stats.ConfirmedRequests == 1 && filled.Stats.UsageEvents == 1 && filled.Stats.ReasoningRequests == 1 &&
            filled.Total.Reasoning == 4 && filled.Samples.Single().Usage.Reasoning == 4 && Near(filled.Stats.ReasoningShare, 40),
            "matching mirror fills the missing field without adding a charge");
        f.Direct(A, "zero-output", zero, U(50, 14, 10, 4));
        Check(Near(f.State.Stats.AverageReasoning, 2) && Near(f.State.Stats.ReasoningShare, 40),
            "explicit zero adds one sampled request and no output to the weighted denominator");
        var z = new ProtocolFixture();
        z.Start(A);
        z.Direct(A, "zero-output", zero, zero);
        Check(z.State.Total.Reasoning == 0 && Near(z.State.Stats.AverageReasoning, 0) && z.State.Stats.MaxReasoning == 0 &&
            !z.State.Stats.ReasoningShare.HasValue, "true zero reasoning with zero output has an undefined percentage");
        var mixed = U(5, 0, 4, null);
        f.Direct(A, "no-reason-field", mixed, U(55, 14, 14, null));
        var partial = f.State;
        Check(partial.Stats.ConfirmedRequests == 3 && partial.Stats.ReasoningRequests == 2 &&
            !partial.Stats.ReasoningShare.HasValue && !partial.Total.Reasoning.HasValue && partial.Total.Output == 14,
            "missing component in one receipt cannot become zero in the weighted ratio or cumulative total");
    }

    private static void BoundariesAndReplays()
    {
        var u = U(100, 20, 10, 7);
        foreach (bool legacyFirst in new[] { false, true })
        {
            var f = new ProtocolFixture();
            f.Start(A);
            if (legacyFirst) f.Legacy(A, u, u);
            f.Direct(A, "mirror-id", u, u, Astra, "max");
            if (!legacyFirst) f.Legacy(A, u, u);
            f.Legacy(A, u, u);
            f.Direct(A, "mirror-id", u, u, Astra, "max");
            f.Event("token_count", null, "info", null, "rate_limits", M("limit_id", "synthetic"));
            var s = f.State;
            Check(s.Stats.UsageEvents == 1 && s.Stats.ConfirmedRequests == 1 && s.Stats.LegacyEvents == 0 &&
                s.Stats.ReasoningRequests == 1 && s.Stats.AstraMaxRequests == 1 && s.Samples.Single().ResponseId == "mirror-id" &&
                s.Total.Reasoning == 7, "direct/legacy promotion is idempotent with legacy first=" + legacyFirst);
        }
        var old = new ProtocolFixture();
        old.Start(A);
        old.Legacy(A, u, u);
        string replay = old.Lines.Last();
        var v = U(900, 500, 90, 0);
        old.Legacy(A, v, U(1000, 520, 100, 7));
        old.Replay(replay);
        var o = old.State;
        Check(o.Total.Total == 1100 && o.Context == 990 && o.Stats.UsageEvents == 2 &&
            o.Stats.ConfirmedRequests == 0 && o.Stats.LegacyEvents == 2, "exact replay of an older cumulative row cannot add usage or roll back context");
        Check(o.Stats.ReasoningSamples == 2 && o.Stats.ReasoningRequests == 0 &&
            !o.Stats.AverageReasoning.HasValue && !o.Stats.MaxReasoning.HasValue && Near(o.Stats.ReasoningShare, 7) &&
            o.Samples.All(p => !p.IsConfirmedRequest && p.ResponseId == null), "old measurements give spend and a weighted ratio without proving a request boundary");
        var delta = new ProtocolFixture();
        delta.Legacy(null, null, U(0, 0, 0, 0));
        delta.Legacy(null, null, u);
        delta.Legacy(null, null, u);
        var d = delta.State;
        Check(d.Stats.UsageEvents == 1 && d.Stats.ConfirmedRequests == 0 && d.Total.Total == 110 &&
            d.Samples.Single().Derived && d.Samples.Single().TurnId == null && d.TurnCount == 0,
            "pure cumulative growth yields one unassigned observation and no invented turn or request");
        var noId = new ProtocolFixture();
        noId.Start(A);
        noId.Direct(A, null, u, u);
        noId.Direct(A, null, u, u);
        var n = noId.State;
        Check(n.Stats.UsageEvents == 1 && n.Stats.ConfirmedRequests == 0 && n.Total.Total == 110 &&
            !n.Samples.Single().IsConfirmedRequest, "identical scoped endpoints without response ID stay one usage observation");
        foreach (bool weakFirst in new[] { true, false })
        {
            var aliases = new ProtocolFixture();
            aliases.Start(A);
            aliases.Direct(A, weakFirst ? null : "r", u, u);
            aliases.Direct(A, weakFirst ? "r" : null, u, u);
            aliases.Legacy(A, u, u);
            var enriched = aliases.State;
            Check(enriched.Stats.UsageEvents == 1 && enriched.Stats.ConfirmedRequests == 1 && enriched.Total.Total == 110 &&
                enriched.CurrentTurn.Stats.UsageEvents == 1 && enriched.Samples.Length == 1 && enriched.Samples[0].ResponseId == "r",
                "a scoped weak modern endpoint and identified alias charge once with weak first=" + weakFirst);
            aliases.Direct(A, "r2", u, U(200, 40, 20, 14));
            Check(aliases.State.Stats.ConfirmedRequests == 2 && aliases.State.Stats.UsageEvents == 2 && aliases.State.Total.Total == 220,
                "same-sized spending at a genuinely different cumulative endpoint remains distinct with weak first=" + weakFirst);
        }
        var contradiction = new ProtocolFixture();
        contradiction.Start(A);
        contradiction.Direct(A, "id-one", u, u);
        contradiction.Direct(A, "id-two", u, u);
        var invalid = contradiction.State;
        Check(invalid.UsageCompatibility == "usage-conflict" && invalid.Partial && !invalid.Total.Total.HasValue &&
            !invalid.Stats.ReasoningShare.HasValue, "different response IDs claiming a single nonzero cumulative endpoint raise a conflict");
        var noOwner = new ProtocolFixture();
        noOwner.Start(A);
        noOwner.Row("token_usage_record", M("turn_id", A, "response_id", "no-explicit-owner", "usage", u, "thread_token_usage", u));
        Check(noOwner.State.Stats.ConfirmedRequests == 0, "a response ID with no explicit thread cannot prove a scoped request");
        var unpaired = new ProtocolFixture();
        unpaired.Start(A);
        unpaired.Legacy(A, u, null);
        unpaired.Direct(A, "later-receipt", u);
        var gap = unpaired.State;
        Check(gap.Stats.ConfirmedRequests == 1 && gap.Stats.CoverageGap && !gap.Total.Total.HasValue &&
            gap.CurrentTurn.Stats.CoverageGap && !gap.CurrentTurn.Stats.Usage.Total.HasValue &&
            gap.Samples.Single(p => p.IsConfirmedRequest).Usage.Total == 110,
            "equal values on two unanchored timestamps cannot prove two costs or remove the identified receipt");
    }

    private static void LifecycleAndSettings()
    {
        var f = new ProtocolFixture();
        f.Event("thread_settings_applied", null, "thread_id", Owner, "thread_settings", M("service_tier", "priority"));
        f.Start(A);
        f.Event("reasoning_content_delta", A, "delta", "synthetic reasoning text 9999 / gpt-6.2-astra / max");
        f.Event("stream_error", A, "message", "synthetic retry");
        f.Event("turn_aborted", A);
        var stopped = f.State;
        Check(stopped.CurrentTurn.Status == "已中止" && stopped.CurrentTurn.End.HasValue &&
            stopped.Stats.ConfirmedRequests == 0 && stopped.Stats.UsageEvents == 0, "a cancelled turn and a reasoning stream create no receipts");
        f.Start(B, "gpt-6.2-sol", "medium");
        f.Event("error", B, "message", "synthetic attempt failed");
        f.Event("task_complete", B, "error", M("message", "synthetic failure"));
        var failed = f.State;
        Check(failed.CurrentTurn.Status == "失败" && failed.TurnCount == 2 && failed.Stats.ConfirmedRequests == 0,
            "separate failed turn stays visible without inventing a model request");
        f.Start(C, "gpt-6.2-sol", "medium");
        f.Event("stream_error", C, "message", "synthetic network retry");
        var u = U(19, 2, 9, 3);
        f.Direct(C, "successful-retry", u, u);
        f.Event("task_complete", C, "duration_ms", 600);
        var s = f.State;
        Check(s.TurnCount == 3 && s.CurrentTurn.Id == C && s.Stats.ConfirmedRequests == 1 &&
            s.Turns.Single(t => t.Id == A).Stats.UsageEvents == 0 && s.Turns.Single(t => t.Id == B).Stats.UsageEvents == 0 &&
            s.Turns.Single(t => t.Id == C).Stats.UsageEvents == 1, "retry receipt and cancellation remain in their own turns");
        Check(s.Samples.Single().Model == "gpt-6.2-sol" && s.Samples.Single().Effort == "medium" &&
            s.Stats.ActualPairRequests == 0 && !s.Stats.ConfirmedSwitch, "a configuration switch alone proves no actual request switch");
        var chargedCancel = new ProtocolFixture();
        chargedCancel.Start(A);
        chargedCancel.Direct(A, "before-abort", u, u);
        chargedCancel.Event("turn_aborted", A);
        Check(chargedCancel.State.CurrentTurn.Status == "已中止" && chargedCancel.State.CurrentTurn.Stats.ConfirmedRequests == 1 &&
            chargedCancel.State.Total.Total == 28, "cancelling after a receipt preserves the explicitly recorded cost");
    }

    private static void ActualEvidence()
    {
        var f = new ProtocolFixture();
        f.Start(A);
        var u = U(10, 2, 5, 3);
        f.Row("token_usage_record", M("thread_id", Owner, "turn_id", A, "response_id", "settings-only",
            "model", Astra, "reasoning_effort", "max", "service_tier", "priority",
            "metadata", M("actual_model", Astra, "actual_reasoning_effort", "max"), "usage", u));
        var only = f.State;
        Check(only.Stats.ConfirmedRequests == 1 && only.Stats.ActualModelRequests == 0 && only.Stats.ActualEffortRequests == 0 &&
            only.Stats.ActualTierRequests == 0 && only.Stats.ActualPairRequests == 0, "settings and arbitrary nested metadata cannot verify actual request fields");
        f.Event("model_rerouted", A, "from_model", Astra, "to_model", "gpt-6.2-sol");
        var routing = f.State.CurrentTurn.Stats;
        Check(routing.RoutingObserved && !routing.ModelChanged && !routing.ConfirmedSwitch && routing.ActualModelRequests == 0,
            "an explicit routing event is observable without manufacturing two different model receipts");
        f.Direct(A, "verified-astra", u, null, Astra, "max", "priority");
        var both = f.State;
        var actual = both.Samples.Single(x => x.ResponseId == "verified-astra");
        Check(both.Stats.ActualPairRequests == 1 && both.Stats.AstraMaxRequests == 1 && both.Stats.ActualTierRequests == 1 &&
            actual.ActualModel == Astra && actual.ActualEffort == "max" && actual.ActualTier == "priority" &&
            !String.IsNullOrEmpty(actual.ActualModelSource) && !String.IsNullOrEmpty(actual.ActualEffortSource) &&
            !String.IsNullOrEmpty(actual.ActualTierSource), "same scoped receipt preserves explicit actual fields and provenance");
        f.Direct(A, "model-only", u, null, Astra);
        f.Direct(A, "effort-only", u, null, null, "max");
        var unmatched = f.State;
        Check(unmatched.Stats.ActualModelRequests == 2 && unmatched.Stats.ActualEffortRequests == 2 &&
            unmatched.Stats.ActualPairRequests == 1 && unmatched.Stats.AstraMaxRequests == 1 &&
            unmatched.Samples.Single(x => x.ResponseId == "effort-only").ActualModel == null, "model and effort from distinct receipts cannot compose an actual pair");
        f.Direct(A, "different", u, null, "gpt-6.2-sol", "high", "default");
        var mixed = f.State;
        Check(mixed.Stats.ConfirmedRequests == 5 && mixed.Stats.ActualPairRequests == 2 &&
            mixed.Stats.AstraMaxRequests == 1 && mixed.Stats.MismatchAstraMaxRequests > 0 && mixed.Stats.Mixed &&
            mixed.CurrentTurn.Stats.ModelChanged && mixed.CurrentTurn.Stats.EffortChanged && mixed.CurrentTurn.Stats.TierChanged,
            "mixed actual model, effort and tier are distinct from a single selected setting");
        f.Event("task_complete", A);
        f.Start(B, "gpt-6.2-sol", "medium");
        f.Direct(B, "current-unproven", u);
        f.Direct(A, "late-prior", u, null, Astra, "max");
        var late = f.State;
        Check(late.CurrentTurn.Id == B && late.CurrentTurn.Stats.ConfirmedRequests == 1 && late.CurrentTurn.Stats.ActualPairRequests == 0 &&
            late.Samples.Single(x => x.ResponseId == "current-unproven").ActualModel == null &&
            late.Turns.Single(t => t.Id == A).Stats.ConfirmedRequests == 6,
            "late identified prior-turn receipt leaves the current turn and its actual coverage alone");
        var wrong = new ProtocolFixture();
        wrong.Start(A);
        wrong.Row("token_usage_record", M("thread_id", Owner, "turn_id", A, "response_id", "wanted",
            "response", M("object", "response", "id", "different-id", "model", Astra, "service_tier", "priority",
                "reasoning", M("effort", "max")), "usage", u));
        Check(wrong.State.Stats.ActualModelRequests == 0 && wrong.State.Stats.ActualTierRequests == 0 &&
            wrong.State.Stats.ActualPairRequests == 0, "a typed response with another ID cannot contribute actual fields");
        var matched = new ProtocolFixture();
        matched.Start(A);
        matched.Row("token_usage_record", M("thread_id", Owner, "turn_id", A, "response_id", "incomplete-receipt",
            "session_id", Other, "response", M("object", "response", "id", "incomplete-receipt", "status", "incomplete",
                "created_at", 1760000000, "completed_at", 1760000009, "model", Astra, "service_tier", "priority",
                "reasoning", M("effort", "max")), "usage", u));
        var incomplete = matched.State;
        var receipt = incomplete.Samples.Single();
        Check(incomplete.Stats.ConfirmedRequests == 1 && receipt.Status == "incomplete" && receipt.DurationMs == 9000 &&
            receipt.SessionId == Other && receipt.ThreadId == Owner && receipt.ActualModel == Astra &&
            receipt.ActualTier == "priority" && receipt.ActualEffort == null && incomplete.Stats.ActualPairRequests == 0,
            "an incomplete response with reported usage retains matched bounds, distinct session and thread, and only evidenced receipt fields");
        foreach (bool metadataFirst in new[] { true, false })
        {
            var raw = new ProtocolFixture();
            raw.Start(A);
            if (!metadataFirst) raw.Direct(A, "raw-id", u);
            raw.Event("raw_response_completed", A, "thread_id", Owner, "session_id", Owner, "response_id", "raw-id",
                "actual_reasoning_effort", "max", "response", M("object", "response", "id", "raw-id", "status", "incomplete",
                "model", Astra, "service_tier", "priority", "created_at", 1760000000, "completed_at", 1760000009));
            if (metadataFirst)
            {
                Check(raw.State.Stats.ConfirmedRequests == 0 && raw.State.Stats.UsageEvents == 0,
                    "metadata-only completion cannot count a receipt before any measured usage");
                raw.Direct(A, "raw-id", u);
            }
            var r = raw.State;
            var rawReceipt = r.Samples.Single();
            Check(r.Stats.ConfirmedRequests == 1 && r.Stats.UsageEvents == 1 && r.Stats.ActualPairRequests == 1 &&
                r.Total.Total == 15 && rawReceipt.ActualModel == Astra && rawReceipt.ActualEffort == "max" &&
                rawReceipt.ActualTier == "priority" && rawReceipt.Status == "incomplete" && rawReceipt.DurationMs == 9000,
                "strongly identified completion metadata joins exactly its one measured receipt with metadata first=" + metadataFirst);
        }
        var conflict = new ProtocolFixture();
        conflict.Start(A);
        conflict.Direct(A, "conflict", u, null, Astra, "max");
        conflict.Direct(A, "conflict", u, null, "gpt-6.2-sol", "high");
        var disputed = conflict.State;
        Check(disputed.Stats.ConfirmedRequests == 1 && disputed.Total.Total == 15 && disputed.Stats.AstraMaxRequests == 0 &&
            disputed.Stats.ActualPairRequests == 0, "contradictory metadata on a duplicate receipt revokes the disputed model pair");
    }

    private static void ConfigurationProvenance()
    {
        var f = new ProtocolFixture();
        f.Event("thread_settings_applied", null, "thread_id", Owner, "thread_settings", M("service_tier", "priority"));
        f.Start(A);
        var u = U(22, 2, 5, 1);
        var update = M("type", "configuration_update", "reasoning", M("effort", "medium"),
            "metadata", M("harness_authored_configuration", true));
        f.Row("response_item", update); // Marker supplied by the item itself cannot authenticate it.
        f.Direct(A, "before-control", u);
        var original = f.State;
        Check(original.CurrentTurn.ContextEffort == "max" && original.CurrentTurn.ControlEffort == null &&
            original.Samples.Single().Effort == "max" && original.Stats.ActualEffortRequests == 0,
            "an item-supplied metadata claim cannot replace the turn's selected effort");
        f.Row("response_item", update, M("harness_authored_configuration", true));
        f.Direct(A, "after-control", u);
        var changed = f.State;
        var changedRequest = changed.Samples.Single(p => p.ResponseId == "after-control");
        Check(changed.CurrentTurn.ContextEffort == "max" && changed.CurrentTurn.ControlEffort == "medium" &&
            changedRequest.Effort == "medium" && changedRequest.EffortSource.Contains("configuration_update") &&
            changedRequest.ActualEffort == null && changed.CurrentTurn.Stats.EffortSettingsChanged &&
            !changed.CurrentTurn.Stats.ConfirmedSwitch, "a harness-authored control changes the recorded setting without proving the actual response effort");
        f.Row("compacted", M("id", "config-replacement", "turn_id", A, "replacement_history", new object[0]));
        f.Direct(A, "after-compaction", u);
        Check(f.State.CurrentTurn.ControlEffort == null && f.State.Samples.Single(p => p.ResponseId == "after-compaction").Effort == "max",
            "history replacement retires the transient effort control and preserves the original turn setting");
        f.Event("task_complete", A);
        f.Event("thread_settings_applied", null, "thread_id", Owner, "thread_settings", M());
        f.Start(B, null, null); f.Direct(B, "missing-settings", u);
        var unseen = f.State.Samples.Single(p => p.ResponseId == "missing-settings");
        Check(unseen.Model == null && unseen.Effort == null && unseen.Tier == null && unseen.ActualModel == null &&
            unseen.ActualEffort == null && unseen.ActualTier == null, "a new turn with missing settings and cleared tier cannot inherit the preceding request's labels");
    }

    private static void CompactionAndUnknown()
    {
        var f = new ProtocolFixture();
        f.Start(A);
        var u = U(400, 70, 100, 40);
        f.Direct(A, "before", u, u);
        f.Legacy(A, u, u);
        f.Row("compacted", M("id", "compact-1", "turn_id", A, "trigger", "manual",
            "replacement_history", new object[0]));
        f.Event("context_compacted", A, "id", "ui-id-1");
        var gap = f.State;
        Check(gap.Compressions == 1 && gap.Stats.Compressions == 1 && gap.CurrentTurn.Stats.Compressions == 1 &&
            gap.Stats.ConfirmedRequests == 1 && gap.Total.Total == 500 && !gap.Context.HasValue,
            "two representations of one compression leave lifetime spend intact and clear current context");
        var v = U(60, 20, 10, 1);
        var total = U(460, 90, 110, 41);
        f.Direct(A, "after", v, total);
        f.Legacy(A, v, total);
        var after = f.State;
        Check(after.Context == 70 && after.Capacity == 10000 && after.Compacts.Single().Before == 500 &&
            after.Compacts.Single().After == 70 && after.Total.Total == 570 && after.Total.Reasoning == 41 &&
            after.Stats.ConfirmedRequests == 2 && Near(after.Stats.ReasoningShare, 4100d / 110),
            "post-compression context and accumulated reasoning use independent denominators");
        f.Row("future_writer_event", M("a", 99, "b", M("c", 100)));
        var unknown = f.State;
        Check(unknown.UsageCompatibility != null && unknown.Partial && !unknown.Total.Output.HasValue &&
            !unknown.Total.Reasoning.HasValue && !unknown.Context.HasValue && unknown.Stats.Partial &&
            !unknown.Stats.ReasoningShare.HasValue, "an unrecognized measurement shape withdraws stale totals and weighted reasoning");
    }

    private static void BeyondLiveWindow()
    {
        var f = new ProtocolFixture(keepFirstRequests: 3);
        f.Start(A);
        var p = U(1, 0, 30, null);
        f.Direct(A, "oldest", p);
        var normal = U(1, 0, 1, 1);
        const int more = 270;
        for (int i = 0; i < more; i++) f.Direct(A, "long-" + i.ToString(CultureInfo.InvariantCulture), normal);
        var first = f.State;
        Check(first.Samples.Length < more && first.Samples.All(x => x.ResponseId != "oldest") &&
            first.Stats.ConfirmedRequests == more + 1 && first.Stats.ReasoningRequests == more,
            "lifetime counters include receipts older than the bounded live tail");
        f.Direct(A, "oldest", U(1, 0, 30, 27));
        var s = f.State;
        Check(s.Stats.ConfirmedRequests == more + 1 && s.Stats.ReasoningRequests == more + 1 &&
            s.Stats.MaxReasoning == 27 && s.Total.Reasoning == more + 27 &&
            Near(s.Stats.AverageReasoning, (more + 27d) / (more + 1)),
            "late follow-up supplements a confirmed receipt outside the live tail in lifetime totals");
        var page = f.RequestPage();
        Check(page.Length == 3 && page[0].ResponseId == "oldest" && page[0].Usage.Reasoning == 27 &&
            page[1].Sequence == page[0].Sequence + 1, "explicit history page preserves stable sequence and corrected evidence");
        var turns = new ProtocolFixture();
        for (int i = 0; i < 138; i++)
        {
            string id = "turn-" + i.ToString(CultureInfo.InvariantCulture);
            turns.Start(id); turns.Direct(id, "response-" + id, normal); turns.Event("task_complete", id);
        }
        var t = turns.State;
        Check(t.TurnCount == 138 && t.Turns.Length < 138 && t.Stats.ConfirmedRequests == 138 && t.Total.Reasoning == 138 &&
            t.CurrentTurn.Id == "turn-137" && t.CurrentTurn.Stats.ConfirmedRequests == 1,
            "turn history can exceed the live window without losing original counts or current scope");
    }

    private static void RepeatedQuotaHeartbeats()
    {
        const int repeat = 66000;
        const BindingFlags flags = ProtocolFixture.Members;
        var reducerType = ProtocolFixture.Release.GetType("DesktopMonitor.Reducer", true);
        var reducer = Activator.CreateInstance(reducerType, flags, null, new object[] { Owner }, null);
        var apply = (Action<IDictionary<string, object>>)Delegate.CreateDelegate(typeof(Action<IDictionary<string, object>>),
            reducer, reducerType.GetMethod("Apply", flags));
        var time = ProtocolFixture.Epoch;
        apply(M("type", "session_meta", "timestamp", time.ToString("o"), "ordinal", 0,
            "payload", M("id", Owner, "thread_source", "user")));
        var u = U(24, 2, 6, 3);
        var heartbeat = M("type", "event_msg", "payload", M("type", "token_count", "turn_id", A,
            "info", M("last_token_usage", u, "total_token_usage", u, "model_context_window", 10000)));
        for (int i = 1; i <= repeat; i++)
        {
            heartbeat["ordinal"] = i;
            heartbeat["timestamp"] = time.AddSeconds(i).ToString("o", CultureInfo.InvariantCulture);
            apply(heartbeat);
        }
        var next = U(5, 0, 1, 0);
        apply(M("type", "token_usage_record", "timestamp", time.AddSeconds(repeat + 1).ToString("o"), "ordinal", repeat + 1,
            "payload", M("thread_id", Owner, "turn_id", A, "response_id", "after-heartbeats", "usage", next,
            "thread_token_usage", U(29, 2, 7, 3))));
        var s = (SessionData)reducerType.GetMethod("Snapshot", flags).Invoke(reducer, null);
        Check(s.UsageCompatibility == null && s.Total.Total == 36 && s.Stats.UsageEvents == 2 &&
            s.Stats.ConfirmedRequests == 1 && s.Stats.LegacyEvents == 1 && s.Stats.ReasoningSamples == 2,
            "66000 regular quota heartbeats retain one measured endpoint and leave the reader available for a new receipt");
    }

    private static string Fingerprint(byte[] bytes)
    {
        using (var hash = SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "");
    }

    private static void RestartAndIsolation()
    {
        var f = new ProtocolFixture();
        var neighbor = new ProtocolFixture(Other);
        var f1 = U(185, 110, 15, 4);
        var n1 = U(165, 0, 35, 20);
        f.Start(A); f.Direct(A, "same-response-id", f1, f1); f.Legacy(A, f1, f1);
        neighbor.Start(A); neighbor.Direct(A, "same-response-id", n1, n1); neighbor.Legacy(A, n1, n1);
        string home = Path.Combine(scratch, "home");
        string path = f.Save(home);
        string otherPath = neighbor.Save(home);
        string neighborHash = Fingerprint(File.ReadAllBytes(otherPath));
        DateTime neighborTime = File.GetLastWriteTimeUtc(otherPath);
        using (var svc = new ReleaseReader(home, Owner))
        {
            var a = svc.Await(Owner, s => s.Total.Reasoning == 4, "initial selected owner");
            svc.Select(Other);
            var b = svc.Await(Other, s => s.Total.Reasoning == 20 && s.Samples.Length == 1, "second owner");
            Check(a.Context == 200 && b.Context == 200 && a.CurrentTurn.Stats.ConfirmedRequests == 1 &&
                b.CurrentTurn.Stats.ConfirmedRequests == 1 && b.Samples.Single().SessionId == Other &&
                a.Samples.Single().ThreadId == Owner, "identical native occupancy, receipt and turn IDs stay isolated by session");
            svc.Select(Owner);
            svc.Await(Owner, s => s.Samples.Length == 1 && s.Total.Input == 185, "switch back to first owner");
            string duplicate = f.Lines.Single(l => l.Contains("\"token_usage_record\""));
            File.AppendAllText(path, duplicate + "\n", ProtocolFixture.Utf8);
            int start = f.Lines.Count;
            f.Event("turn_aborted", A); f.Start(B);
            var f2 = U(20, 4, 6, 2);
            f.Direct(B, "new-turn", f2, U(205, 114, 21, 6));
            File.AppendAllText(path, String.Join("\n", f.Lines.Skip(start)) + "\n", ProtocolFixture.Utf8);
            var appended = svc.Await(Owner, s => s.CurrentTurnId == B && s.Total.Reasoning == 6, "live append after cancellation");
            Check(appended.Stats.ConfirmedRequests == 2 && appended.Stats.UsageEvents == 2 &&
                appended.Turns.Single(t => t.Id == A).Status == "已中止" && appended.CurrentTurn.Stats.ConfirmedRequests == 1,
                "live tail applies an append and a duplicate without double-counting on recovery");
        }
        string finalHash = Fingerprint(File.ReadAllBytes(path));
        DateTime finalTime = File.GetLastWriteTimeUtc(path);
        using (var reopened = new ReleaseReader(home, Owner))
        {
            var restarted = reopened.Await(Owner, s => s.CurrentTurnId == B && s.Total.Total == 226, "fresh reader replay");
            Check(restarted.Stats.ConfirmedRequests == 2 && restarted.Stats.UsageEvents == 2 &&
                restarted.Samples.Select(p => p.ResponseId).OrderBy(v => v).SequenceEqual(new[] { "new-turn", "same-response-id" }) &&
                Near(restarted.Stats.ReasoningShare, 600d / 21), "cold restart reconstructs the two receipts and weighted reasoning from synthetic disk input");
        }
        Check(finalTime == File.GetLastWriteTimeUtc(path) && neighborTime == File.GetLastWriteTimeUtc(otherPath) &&
            Fingerprint(File.ReadAllBytes(path)) == finalHash && Fingerprint(File.ReadAllBytes(otherPath)) == neighborHash,
            "selection, append observation and cold restart preserve logged bytes and timestamps");
    }

    private static int Main(string[] args)
    {
        if (args.Length != 1) throw new ArgumentException("Supply a private scratch directory.");
        scratch = args[0];
        Case("single-and-weighted", SingleAndWeighted);
        Case("missing-zero-mirror", MissingZeroAndMirrors);
        Case("weak-boundaries-replay", BoundariesAndReplays);
        Case("cancel-fail-retry", LifecycleAndSettings);
        Case("actual-and-selected-scope", ActualEvidence);
        Case("configuration-provenance", ConfigurationProvenance);
        Case("owned-family-and-weighted-aggregation", FamilyProjection);
        Case("hover-and-details-ownership", HoverAndDetails);
        Case("compression-and-unknown", CompactionAndUnknown);
        Case("bounded-history", BeyondLiveWindow);
        Case("repeated-quota-heartbeats", RepeatedQuotaHeartbeats);
        Case("normal-reader-restart", RestartAndIsolation);
        Case("incomplete-physical-line", IncompleteLineRecovery);
        string releaseHash = Fingerprint(File.ReadAllBytes(ProtocolFixture.Release.Location));
        var report = new { exeSha256 = releaseHash, groups = cases, passed = passed, failures = failures };
        File.WriteAllText(Path.Combine(scratch, "reasoning-checks.json"), new JavaScriptSerializer().Serialize(report), ProtocolFixture.Utf8);
        foreach (string failure in failures) Console.Error.WriteLine("FAIL " + failure);
        Console.WriteLine("{0} reasoning release assertions passed, {1} failed, {2} groups; EXE SHA256 {3}.",
            passed.Count, failures.Count, cases.Count, releaseHash);
        return failures.Count == 0 ? 0 : 1;
    }
}
