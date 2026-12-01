using System;
using System.Collections.Generic;

namespace DesktopMonitor
{
    internal sealed partial class Reducer
    {
        // Metadata belongs to one setting observation or one explicitly identified response.
        // These small immutable frames are shared between samples until their source changes.
        private sealed class Values
        {
            internal string Model, Effort, Tier, ModelSource, EffortSource, TierSource;
            internal bool Paired;
            internal int Conflict;
            internal Values Copy() { return (Values)MemberwiseClone(); }
        }
        private sealed class Fact
        {
            internal Values Selected, Actual;
            internal bool Confirmed, OwnershipConflict;
            internal long EventNumber, LocalEventNumber;
            internal long? ReceiptNumber, LocalReceiptNumber;
            internal UsageFields Invalid;
            internal string Session, Response, Status;
            internal int DisputedBounds;
            internal DateTime? ReceiptAt, Start, End;
        }
        private sealed class TurnBook
        {
            internal Values Selected, Context;
            internal string FirstModel, FirstEffort, FirstTier, LatestSession;
            internal bool SawMatch, SawMismatch, SawUnknownPair, ModelSettingsChanged, EffortSettingsChanged, TierSettingsChanged;
            internal bool Started, Gap, TimelineGap, Rerouted, Dirty = true;
            internal long EndPosition;
            internal long Compressions, NextReceipt, NextEvent;
            internal int DisputedTiming;
            internal TurnPoint Published;
            internal readonly Measures Count = new Measures();
        }
        private sealed class PendingResponse
        {
            internal string Turn, Session;
            internal bool Conflict;
            internal readonly Fact Metadata = new Fact();
        }
        private readonly Dictionary<string,PendingResponse> responseMetadata = new Dictionary<string,PendingResponse>(StringComparer.Ordinal);
        // A sparse histogram is allocated only for metadata that actually exists. Keep counts so
        // an enrichment or conflicting replay can retract just one response, even off the UI page.
        private sealed class Names
        {
            private Dictionary<string,int> frequencies;
            internal int Count { get { return frequencies == null ? 0 : frequencies.Count; } }
            internal string One
            {
                get { if (Count == 1) foreach (string key in frequencies.Keys) return key; return null; }
            }
            internal void Change(string key, int sign)
            {
                if (key == null) return;
                if (frequencies == null) frequencies = new Dictionary<string,int>(StringComparer.Ordinal);
                int n; frequencies.TryGetValue(key, out n);
                if (n + sign == 0) frequencies.Remove(key); else frequencies[key] = n + sign;
            }
        }
        private sealed class Measures
        {
            private readonly Tally amounts = new Tally();
            private readonly ReasoningStats result = new ReasoningStats();
            private readonly Names models = new Names(), efforts = new Names(), tiers = new Names();
            private readonly Names modelSources = new Names(), effortSources = new Names(), tierSources = new Names();
            private Dictionary<long,int> reasoning;

            internal void Change(Fact fact, Usage u, int sign)
            {
                amounts.Change(u, sign);
                result.UsageEvents += sign;
                if (u.Reasoning.HasValue) result.ReasoningSamples += sign;
                if (!fact.Confirmed) return;
                result.ConfirmedRequests += sign;
                if (u.Reasoning.HasValue)
                {
                    long n = u.Reasoning.Value;
                    result.ReasoningRequests += sign; result.ReasoningNumerator += (decimal)n * sign;
                    if (reasoning == null) reasoning = new Dictionary<long,int>();
                    int count; reasoning.TryGetValue(n, out count); count += sign;
                    if (count == 0)
                    {
                        reasoning.Remove(n);
                        if (result.MaxReasoning == n)
                        {
                            result.MaxReasoning = null;
                            foreach (long k in reasoning.Keys)
                                if (!result.MaxReasoning.HasValue || k > result.MaxReasoning) result.MaxReasoning = k;
                        }
                    }
                    else { reasoning[n] = count; if (!result.MaxReasoning.HasValue || n > result.MaxReasoning) result.MaxReasoning = n; }
                }
                Values actual = fact.Actual;
                if (actual != null)
                {
                    if (actual.Model != null) result.ActualModelRequests += sign;
                    if (actual.Effort != null) result.ActualEffortRequests += sign;
                    if (actual.Tier != null) result.ActualTierRequests += sign;
                    if (actual.Model != null && actual.Effort != null) result.ActualPairRequests += sign;
                    if (Matches(actual.Model, actual.Effort)) result.AstraMaxRequests += sign;
                    if (Mismatches(actual.Model, actual.Effort)) result.MismatchAstraMaxRequests += sign;
                    models.Change(actual.Model,sign); efforts.Change(actual.Effort,sign); tiers.Change(actual.Tier,sign);
                    modelSources.Change(actual.ModelSource,sign); effortSources.Change(actual.EffortSource,sign);
                    tierSources.Change(actual.TierSource,sign);
                }
                Values selected = fact.Selected;
                if (selected != null)
                {
                    if (selected.Paired) result.ConfiguredPairRequests += sign;
                    if (selected.Paired && Matches(selected.Model,selected.Effort)) result.ConfiguredAstraMaxRequests += sign;
                    if (Mismatches(selected.Model,selected.Effort)) result.MismatchConfiguredAstraMaxRequests += sign;
                }
            }
            internal ReasoningStats Publish(bool gap, bool compressionCoverage, long compacts, TurnBook book)
            {
                var s = result.Copy();
                s.Usage = s.UsageEvents == 0 ? new Usage() : amounts.Project();
                s.CoverageGap = gap; s.CompressionCoverageComplete = compressionCoverage; s.Compressions = compacts;
                s.Partial = gap || !compressionCoverage || s.UsageEvents > 0 && !IsFull(s.Usage);
                s.OneModel = models.One; s.OneEffort = efforts.One; s.OneTier = tiers.One;
                s.Mixed = models.Count > 1 || efforts.Count > 1 || tiers.Count > 1;
                s.ModelChanged = models.Count > 1; s.EffortChanged = efforts.Count > 1; s.TierChanged = tiers.Count > 1;
                if (book != null)
                {
                    s.RoutingObserved = book.Rerouted;
                    s.ModelSettingsChanged = book.ModelSettingsChanged; s.EffortSettingsChanged = book.EffortSettingsChanged;
                    s.TierSettingsChanged = book.TierSettingsChanged;
                }
                return s;
            }
            internal void Describe(TurnPoint t)
            {
                t.ActualModel = models.One; t.ActualEffort = efforts.One; t.ActualTier = tiers.One;
                t.ActualModelSource = t.ActualModel == null ? null : modelSources.One ?? "response";
                t.ActualEffortSource = t.ActualEffort == null ? null : effortSources.One ?? "response";
                t.ActualTierSource = t.ActualTier == null ? null : tierSources.One ?? "response";
            }
        }
        private readonly Measures sessionMeasures = new Measures();
        private readonly Dictionary<TurnPoint,TurnBook> books = new Dictionary<TurnPoint,TurnBook>();
        private readonly List<TurnPoint> turnOrder = new List<TurnPoint>();
        private bool sessionGap, sessionTimelineGap;
        private bool disputedDuration;
        private long nextReceipt;
        private string recordTurn;
        private static bool Matches(string model, string effort) { return model == "gpt-6.2-astra" && effort == "max"; }
        private static bool Mismatches(string model, string effort)
        { return model != null && model != "gpt-6.2-astra" || effort != null && effort != "max"; }

        private bool MaySelect(string id)
        {
            TurnPoint old = FindTurn(id);
            return old == null || data.CurrentTurn == null || old.Sequence >= data.CurrentTurn.Sequence;
        }

        private sealed class SnapshotIdentity
        {
            internal string Turn;
            internal Usage Total, Last;
            internal DateTime? At;
            internal long? Capacity;
        }
        private readonly Dictionary<long,SnapshotIdentity> seenSnapshotOrdinals = new Dictionary<long,SnapshotIdentity>();
        private bool SnapshotReplay(string id, Usage total, Usage last, DateTime? at, long? capacity)
        {
            if (currentOrdinal.HasValue)
            {
                SnapshotIdentity old;
                if (seenSnapshotOrdinals.TryGetValue(currentOrdinal.Value,out old))
                {
                    if (old.At == at && Same(old.Total,total) && Same(old.Last,last) && old.Capacity == capacity &&
                        (old.Turn == id || recordTurn == null)) return true;
                    // One physical rollout ordinal must designate one row.
                    RejectUsage("usage-conflict",at,false);
                    return true;
                }
                // Quota heartbeats repeat the preceding billing/context vectors. Store one
                // identity for the measurement, not a new permanent row for every refresh.
                if (!Same(total,legacyTotal) || !Same(last,legacyLast))
                    seenSnapshotOrdinals.Add(currentOrdinal.Value,new SnapshotIdentity { Turn = id, Total = total, Last = last, At = at, Capacity = capacity });
            }
            if (legacyAt.HasValue && at < legacyAt && total != null && Below(total,legacyTotal))
            {
                // A delayed snapshot cannot become the new live baseline. Older legacy files
                // without ordinals can identify an exact replay by endpoint, turn and time.
                List<LegacyEcho> known;
                if (total.Total.HasValue && legacyByEndpoint.TryGetValue(total.Total.Value,out known))
                    foreach (var e in known)
                        if ((e.At == at || currentOrdinal < greatestOrdinal) && CompatibleTurn(e,id) &&
                            Equivalent(e.Total,total) && Equivalent(e.Usage,last)) return true;
                MarkCoverageGap(id);
                return true;
            }
            if (total != null && total.Total.HasValue && Below(total,legacyTotal))
            {
                List<LegacyEcho> prior;
                if (legacyByEndpoint.TryGetValue(total.Total.Value,out prior))
                    foreach (var e in prior)
                        if (CompatibleTurn(e,id) && Same(e.Total,total) && Same(e.Usage,last))
                        { MarkCoverageGap(id); return true; }
            }
            return false;
        }
        private static bool AboveSum(Usage end, Usage before, Usage part)
        {
            return Above(end.Input,before.Input,part.Input) || Above(end.Cached,before.Cached,part.Cached) ||
                Above(end.Output,before.Output,part.Output) || Above(end.Reasoning,before.Reasoning,part.Reasoning) ||
                Above(end.Total,before.Total,part.Total);
        }
        private static bool Above(long? end, long? before, long? part)
        { return end.HasValue && before.HasValue && part.HasValue && end.Value > (decimal)before.Value + part.Value; }
        private void TurnEndpoint(TurnPoint t, IDictionary<string,object> p, Usage increment, DateTime? at, bool scoped)
        {
            if (!scoped || t == null) return;
            var book = books[t];
            string session = Key(J.Str(p,"session_id"));
            bool restart = session != null && book.LatestSession != null && session != book.LatestSession;
            if (session != null) book.LatestSession = session;
            var endpoint = ReadUsage(J.Obj(p,"turn_token_usage"),false,true);
            if (endpoint == null)
            {
                if (restart) MarkCoverageGap(t.Id);
                return;
            }
            if (Below(endpoint,increment) || (!restart && Below(endpoint,t.ReportedUsage)))
            { MarkCoverageGap(t.Id); t.ReportedUsage = null; t.ReportedUsageAt = null; return; }
            if (ComparableChange(endpoint,t.Usage) > 0 || restart && !Equivalent(endpoint,t.Usage)) MarkCoverageGap(t.Id);
            t.ReportedUsage = endpoint; t.ReportedUsageAt = at; book.Dirty = true;
        }
        private void RawCompletion(IDictionary<string,object> p, string id, DateTime? at)
        {
            // The current writer sends this event live without persisting/attributing it. An
            // explicitly scoped export can strengthen the same response by ID in either order.
            string response = Key(J.Str(p,"response_id"));
            if (response == null || id == null || !SameId(Key(J.Str(p,"thread_id")),data.Id)) return;
            if (J.Obj(p,"token_usage") != null)
            {
                var mapped = new Dictionary<string,object>(p,StringComparer.Ordinal);
                mapped["usage"] = J.Obj(p,"token_usage");
                ApplyRecord(mapped,id,at,"raw_response_completed");
                return;
            }
            ModernEcho prior;
            if (!responses.TryGetValue("r:"+response,out prior))
            {
                PendingResponse pendingResponse;
                string session = Key(J.Str(p,"session_id"));
                if (!responseMetadata.TryGetValue(response,out pendingResponse))
                {
                    if (responseMetadata.Count >= IdentityLimit)
                    { Incomplete("未配对的响应元数据达到保留上限。"); return; }
                    pendingResponse = new PendingResponse { Turn = id, Session = session };
                    responseMetadata.Add(response,pendingResponse);
                }
                if (pendingResponse.Turn != id || session != null && pendingResponse.Session != null && pendingResponse.Session != session)
                { pendingResponse.Conflict = true; return; }
                pendingResponse.Session = pendingResponse.Session ?? session;
                var metadata = pendingResponse.Metadata;
                metadata.Actual = EnrichActual(metadata.Actual,p,response,"raw_response_completed");
                Boundaries(metadata,p,response,true);
                return;
            }
            if (!CompatibleTurn(prior,id)) { AmbiguousOwner(prior); MarkCoverageGap(id); return; }
            AssignOwner(prior,p,id);
            Receipt(prior,p,response,id,at,"raw_response_completed");
        }

        private void MarkCoverageGap(string id)
        {
            sessionGap = true;
            var t = FindTurn(id);
            if (t != null) { books[t].Gap = true; books[t].Dirty = true; }
        }
        private void LoseSelection()
        {
            TurnPoint t = FindTurn(ImplicitTurn());
            if (t == null) return;
            TurnBook b = books[t]; b.Selected = b.Context = null; b.Dirty = b.SawUnknownPair = true;
            t.Model = t.Effort = t.Tier = t.ModelSource = t.EffortSource = t.TierSource = null;
            t.ControlEffort = t.ControlEffortSource = null;
            if (t.ConfiguredPairState == "match") t.ConfiguredPairState = null;
        }
        private void LifecycleTime(TurnPoint t, bool start, DateTime? explicitTime, string source, DateTime? observed)
        {
            TurnBook b = books[t]; int bit = start ? 1 : 2;
            if ((b.DisputedTiming & bit) != 0) return;
            DateTime? old = start ? t.Start : t.End;
            string oldSource = start ? t.StartSource : t.EndSource;
            bool priorExplicit = old.HasValue && oldSource != null && oldSource != "rollout.timestamp";
            if (priorExplicit && explicitTime.HasValue && explicitTime != old)
            {
                b.DisputedTiming |= bit;
                if (start) { t.Start = null; t.StartSource = null; } else { t.End = null; t.EndSource = null; }
                return;
            }
            if (!explicitTime.HasValue && old.HasValue) return;
            var value = explicitTime ?? observed;
            string label = explicitTime.HasValue ? source : observed.HasValue ? "rollout.timestamp" : null;
            if (start) { t.Start = value; t.StartSource = label; } else { t.End = value; t.EndSource = label; }
        }
        private string ImplicitTurn()
        {
            var t = FindTurn(scopeTurn);
            if (t == null || t != data.CurrentTurn || t.End.HasValue || t.TerminalConflict || t.Status == "已完成" ||
                t.Status == "已中止" || t.Status == "失败") return null;
            TurnBook b = books[t];
            return b.Started || b.Context != null ? t.Id : null;
        }
        private static Values ReadSelected(IDictionary<string,object> p)
        {
            var nested = J.Obj(J.Obj(p,"collaboration_mode"),"settings");
            var v = new Values { Model = Key(J.Str(p,"model")), Effort = Key(J.Str(p,"effort")), Tier = Key(J.Str(p,"service_tier")) };
            v.ModelSource = v.Model != null ? "turn_context.model" : null;
            v.EffortSource = v.Effort != null ? "turn_context.effort" : null;
            v.TierSource = v.Tier != null ? "turn_context.service_tier" : null;
            v.Paired = v.Model != null && v.Effort != null;
            bool useNestedPair = v.Model == null && v.Effort == null;
            if (v.Model == null && (v.Model = Key(J.Str(nested,"model"))) != null)
                v.ModelSource = "turn_context.collaboration_mode.settings.model";
            if (v.Effort == null && (v.Effort = Key(J.Str(nested,"reasoning_effort"))) != null)
                v.EffortSource = "turn_context.collaboration_mode.settings.reasoning_effort";
            v.Paired |= useNestedPair && v.Model != null && v.Effort != null;
            return v;
        }
        private void SelectValues(TurnPoint t, Values v)
        {
            TurnBook b = books[t];
            b.Dirty = true; b.Selected = v;
            if (v.EffortSource != "response_item.configuration_update.reasoning.effort")
            {
                b.Context = v; t.ContextModel = v.Model; t.ContextEffort = v.Effort; t.ContextTier = v.Tier;
                t.ControlEffort = t.ControlEffortSource = null;
            }
            else { t.ControlEffort = v.Effort; t.ControlEffortSource = v.EffortSource; }
            t.Model = v.Model; t.Effort = v.Effort; t.Tier = v.Tier;
            t.ModelSource = v.ModelSource; t.EffortSource = v.EffortSource; t.TierSource = v.TierSource;
            b.ModelSettingsChanged |= ReasoningStats.Different(ref b.FirstModel,v.Model);
            b.EffortSettingsChanged |= ReasoningStats.Different(ref b.FirstEffort,v.Effort);
            b.TierSettingsChanged |= ReasoningStats.Different(ref b.FirstTier,v.Tier);
            b.SawMatch |= v.Paired && Matches(v.Model,v.Effort);
            b.SawMismatch |= Mismatches(v.Model,v.Effort);
            b.SawUnknownPair |= !v.Paired && !Mismatches(v.Model,v.Effort);
            t.ConfiguredPairState = b.SawMatch && b.SawMismatch ? "mixed" : b.SawMismatch ? "mismatch" :
                b.SawMatch && !b.SawUnknownPair ? "match" : null;
        }
        private void ConfigurationUpdate(IDictionary<string,object> p)
        {
            var turn = FindTurn(ImplicitTurn());
            if (turn == null || J.Str(p,"type") != "configuration_update") return;
            string effort = Key(J.Str(J.Obj(p,"reasoning"),"effort"));
            if (effort == null) return;
            Values old = books[turn].Selected;
            var v = old == null ? new Values() : old.Copy();
            v.Paired = old != null && old.Paired && old.Effort == effort;
            v.Effort = effort; v.EffortSource = "response_item.configuration_update.reasoning.effort";
            SelectValues(turn,v);
        }
        private void RetireControl(TurnPoint turn)
        {
            TurnBook b = books[turn];
            if (turn.ControlEffort == null) return;
            SelectValues(turn,b.Context ?? new Values());
        }

        private void ChangeFact(Fact f, Usage u, TurnPoint t, int sign)
        {
            sessionMeasures.Change(f,u,sign);
            if (t != null) { TurnBook b = books[t]; b.Count.Change(f,u,sign); b.Dirty = true; }
        }
        private void AssignOwner(ChargeEvidence e, IDictionary<string,object> p, string id)
        {
            if (e.Turn != null || e.Fact.OwnershipConflict || id == null || !SameId(Key(J.Str(p,"thread_id")),data.Id)) return;
            TurnPoint t = Turn(id,RootId(p),data.CurrentTurn == null);
            e.Turn = t;
            e.Fact.LocalEventNumber = ++books[t].NextEvent;
            AddToTurn(t,e.Usage); books[t].Count.Change(e.Fact,e.Usage,1);
            ModernEcho modern = e as ModernEcho;
            LinkedList<ModernEcho> unassigned;
            if (modern != null && modern.PendingMirror && modernByTurn.TryGetValue("",out unassigned) && unassigned.Remove(modern))
            {
                if (unassigned.Count == 0) modernByTurn.Remove("");
                LinkedList<ModernEcho> assigned;
                if (!modernByTurn.TryGetValue(id,out assigned)) { assigned = new LinkedList<ModernEcho>(); modernByTurn.Add(id,assigned); }
                // The previously unassigned response is older than receipts already in this queue.
                var after = assigned.Last;
                while (after != null && after.Value.Position > modern.Position) after = after.Previous;
                if (after == null) assigned.AddFirst(modern); else assigned.AddAfter(after,modern);
            }
            var point = e.Point.Target as RequestPoint;
            if (point != null)
            {
                point.ThreadId = data.Id; point.TurnId = id; point.RootTurnId = t.RootTurnId;
                point.TurnSequence = e.Fact.LocalEventNumber; point.OwnerTurnSequence = t.Sequence;
            }
        }
        private static void SetSelected(RequestPoint p, Values v)
        {
            p.Model = v == null ? null : v.Model; p.Effort = v == null ? null : v.Effort; p.Tier = v == null ? null : v.Tier;
            p.ModelSource = v == null ? null : v.ModelSource; p.EffortSource = v == null ? null : v.EffortSource;
            p.TierSource = v == null ? null : v.TierSource;
        }
        private static void SetActual(RequestPoint p, Values v)
        {
            p.ActualModel = v == null ? null : v.Model; p.ActualEffort = v == null ? null : v.Effort;
            p.ActualTier = v == null ? null : v.Tier; p.ActualModelSource = v == null ? null : v.ModelSource;
            p.ActualEffortSource = v == null ? null : v.EffortSource; p.ActualTierSource = v == null ? null : v.TierSource;
        }

        private static void AddValue(ref string value, ref string source, string next, string sourceName, int bit, Values v)
        {
            if (next == null || (v.Conflict & bit) != 0) return;
            if (value != null && value != next) { v.Conflict |= bit; value = source = null; }
            else if (value == null) { value = next; source = sourceName; }
        }
        private static Values EnrichActual(Values prior, IDictionary<string,object> p, string responseId, string prefix)
        {
            var obj = MatchedResponse(p,responseId);
            if (prior == null && obj == null && !p.ContainsKey("actual_model") && !p.ContainsKey("effective_model") &&
                !p.ContainsKey("actual_reasoning_effort") && !p.ContainsKey("actual_service_tier")) return null;
            Values v = prior == null ? new Values() : prior.Copy();
            AddValue(ref v.Model,ref v.ModelSource,Key(J.Str(p,"actual_model")),prefix+".actual_model",1,v);
            AddValue(ref v.Model,ref v.ModelSource,Key(J.Str(p,"effective_model")),prefix+".effective_model",1,v);
            AddValue(ref v.Effort,ref v.EffortSource,Key(J.Str(p,"actual_reasoning_effort")),prefix+".actual_reasoning_effort",2,v);
            AddValue(ref v.Tier,ref v.TierSource,Key(J.Str(p,"actual_service_tier")),prefix+".actual_service_tier",4,v);
            if (obj != null)
            {
                AddValue(ref v.Model,ref v.ModelSource,Key(J.Str(obj,"model")),prefix+".response.model",1,v);
                AddValue(ref v.Tier,ref v.TierSource,Key(J.Str(obj,"service_tier")),prefix+".response.service_tier",4,v);
            }
            return v;
        }
        private static IDictionary<string,object> MatchedResponse(IDictionary<string,object> p, string responseId)
        {
            var obj = J.Obj(p,"response");
            return responseId != null && J.Str(obj,"object") == "response" && Key(J.Str(obj,"id")) == responseId ? obj : null;
        }
        private void Receipt(ChargeEvidence e, IDictionary<string,object> p, string response, string turnId,
            DateTime? at, string source)
        {
            Fact f = e.Fact;
            if (response == null || f.OwnershipConflict || e.Turn == null || turnId != e.Turn.Id ||
                !SameId(Key(J.Str(p,"thread_id")),data.Id)) return;
            string session = Key(J.Str(p,"session_id"));
            if (f.Session != null && session != null && f.Session != session)
            { AmbiguousOwner(e); return; }
            ChangeFact(f,e.Usage,e.Turn,-1);
            TurnBook book = books[e.Turn];
            if (!f.Confirmed)
            {
                f.Confirmed = true; f.ReceiptNumber = ++nextReceipt; f.LocalReceiptNumber = ++book.NextReceipt;
                f.Response = response; f.ReceiptAt = at;
                PendingResponse extra;
                if (responseMetadata.TryGetValue(response,out extra))
                {
                    responseMetadata.Remove(response);
                    if (!extra.Conflict && extra.Turn == turnId && (extra.Session == null || session == null || extra.Session == session))
                    {
                        f.Actual = extra.Metadata.Actual; f.Start = extra.Metadata.Start; f.End = extra.Metadata.End;
                        f.Status = extra.Metadata.Status; f.DisputedBounds = extra.Metadata.DisputedBounds;
                    }
                }
            }
            f.Session = f.Session ?? session;
            f.Actual = EnrichActual(f.Actual,p,response,source);
            Boundaries(f,p,response,source == "raw_response_completed");
            ChangeFact(f,e.Usage,e.Turn,1);
            RequestPoint sample = ReceiptSample(e);
            if (e.Turn.LastConfirmed == null || sample.ConfirmedSequence >= e.Turn.LastConfirmed.ConfirmedSequence) e.Turn.LastConfirmed = sample;
            if (data.LastConfirmed == null || sample.ConfirmedSequence >= data.LastConfirmed.ConfirmedSequence) data.LastConfirmed = sample;
            book.Dirty = true;
        }
        private RequestPoint ReceiptSample(ChargeEvidence e)
        {
            Fact f = e.Fact;
            var sample = e.Point.Target as RequestPoint;
            if (sample == null)
            {
                sample = new RequestPoint { At = e.At.GetValueOrDefault(), ThreadId = data.Id, TurnId = e.Turn.Id,
                    RootTurnId = e.Turn.RootTurnId, Sequence = f.EventNumber, TurnSequence = f.LocalEventNumber,
                    OwnerTurnSequence = e.Turn.Sequence, Usage = e.Usage.Copy() };
                SetSelected(sample,f.Selected); e.Point.Target = sample;
            }
            sample.ResponseId = f.Response; sample.SessionId = f.Session; sample.IsConfirmedRequest = true; sample.EvidenceKind = "response";
            sample.ConfirmedSequence = f.ReceiptNumber; sample.TurnRequestSequence = f.LocalReceiptNumber;
            sample.ObservedAt = f.ReceiptAt; sample.Start = f.Start; sample.End = f.End; sample.Status = f.Status;
            sample.DurationMs = sample.Start.HasValue && sample.End >= sample.Start ?
                (long?)((sample.End.Value.Ticks - sample.Start.Value.Ticks) / TimeSpan.TicksPerMillisecond) : null;
            SetActual(sample,f.Actual);
            return sample;
        }
        private static void Boundaries(Fact f, IDictionary<string,object> p, string response, bool completed)
        {
            var obj = MatchedResponse(p,response);
            string status = Key(J.Str(obj,"status")) ?? Key(J.Str(p,"response_status")) ?? (completed ? "completed" : null);
            if (status == "completed" || status == "failed" || status == "incomplete" || status == "cancelled" || status == "in_progress")
            {
                if (f.Status != null && f.Status != status) { f.DisputedBounds |= 4; f.Status = null; }
                if ((f.DisputedBounds & 4) == 0) f.Status = status;
            }
            DateTime? start = J.Unix(J.Num(p,"request_started_at_ms"),true) ?? ProtocolTime(p,"request_started_at") ?? ProtocolTime(obj,"created_at");
            DateTime? end = J.Unix(J.Num(p,"response_completed_at_ms"),true) ?? ProtocolTime(p,"response_completed_at") ?? ProtocolTime(obj,"completed_at");
            if (start.HasValue && f.Start.HasValue && start != f.Start) { f.DisputedBounds |= 1; f.Start = null; }
            if ((f.DisputedBounds & 1) == 0) f.Start = start ?? f.Start;
            if (end.HasValue && f.End.HasValue && end != f.End) { f.DisputedBounds |= 2; f.End = null; }
            if ((f.DisputedBounds & 2) == 0) f.End = end ?? f.End;
        }

        private void AmbiguousOwner(ChargeEvidence e)
        {
            if (e.Fact.OwnershipConflict) return;
            TurnPoint t = e.Turn;
            ChangeFact(e.Fact,e.Usage,t,-1);
            e.Fact.OwnershipConflict = true; e.Fact.Confirmed = false; e.Fact.Selected = null; e.Fact.Actual = null;
            var point = e.Point.Target as RequestPoint;
            if (point != null)
            {
                point.IsConfirmedRequest = false; point.ConfirmedSequence = point.TurnRequestSequence = null;
                point.SessionId = point.Status = null; point.Start = point.End = null; point.DurationMs = null;
                point.EvidenceKind = "record"; point.TurnId = point.RootTurnId = null; point.OwnerTurnSequence = null;
                point.TurnSequence = 0; SetSelected(point,null); SetActual(point,null);
            }
            if (t != null)
            {
                MarkCoverageGap(t.Id); t.Requests--;
                Tally tally;
                if (aggregates.TryGetValue(t,out tally)) { tally.Change(e.Usage,-1); t.Usage = t.Requests == 0 ? new Usage() : tally.Project(); }
                if (point != null && t.LastConfirmed == point) t.LastConfirmed = FindLastReceipt(t);
            }
            if (point != null && data.LastConfirmed == point) data.LastConfirmed = FindLastReceipt(null);
            e.Turn = null;
            ChangeFact(e.Fact,e.Usage,null,1);
            data.AttributionUncertain = true;
        }
        private RequestPoint FindLastReceipt(TurnPoint turn)
        {
            ModernEcho last = null;
            foreach (var e in responses.Values)
                if (e.Fact.Confirmed && e.Turn != null && (turn == null || e.Turn == turn) &&
                    (last == null || e.Fact.ReceiptNumber > last.Fact.ReceiptNumber)) last = e;
            return last == null ? null : ReceiptSample(last);
        }
        private static void Clear(Usage u, UsageFields fields)
        {
            if ((fields & UsageFields.Input) != 0) u.Input = null;
            if ((fields & UsageFields.Cached) != 0) u.Cached = null;
            if ((fields & UsageFields.Output) != 0) u.Output = null;
            if ((fields & UsageFields.Reasoning) != 0) u.Reasoning = null;
            if ((fields & UsageFields.Total) != 0) u.Total = null;
            u.CachePairIncomplete = !u.Input.HasValue || !u.Cached.HasValue;
        }
        private void Invalidate(ChargeEvidence e, UsageFields fields)
        {
            if (fields == 0) return;
            e.Fact.Invalid |= fields;
            Usage u = e.Usage.Copy(); Clear(u,fields); ReplaceCharge(e,u);
        }
        private TurnPoint PublishedTurn(TurnPoint t)
        {
            TurnBook b = books[t];
            if (b.Published != null && !b.Dirty) return b.Published;
            TurnPoint c = t.Copy();
            c.Stats = b.Count.Publish(b.Gap, b.Started && !b.Gap && !b.TimelineGap, b.Compressions, b);
            if (c.ConfiguredPairState == "match" && c.Stats.ConfiguredPairRequests != c.Stats.ConfirmedRequests)
                c.ConfiguredPairState = null;
            b.Count.Describe(c);
            c.LastConfirmed = t.LastConfirmed == null ? null : t.LastConfirmed.Copy();
            b.Dirty = false; b.Published = c;
            return c;
        }
    }
}
