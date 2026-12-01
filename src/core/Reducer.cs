using System;
using System.Collections.Generic;
using System.Globalization;

namespace DesktopMonitor
{
    // One forward-only projector per physical rollout. Raw rows and message bodies never enter a snapshot.
    internal sealed partial class Reducer
    {
        private const int SampleLimit = 256;
        private const int TurnLimit = 128;
        private const int CompactLimit = 128;
        internal const int IdentityLimit = 65536;
        internal const int TurnIdentityLimit = 8192;
        internal const int HistoryBucketLimit = 8192;
        internal const int CompactIdentityLimit = 4096;
        private const int PageLimit = 1024;
        private readonly SessionData data = new SessionData { Status = "未知", Kind = "unknown" };
        private readonly Composition composition = new Composition();
        private readonly AgentEvidenceProjector agentEvidence = new AgentEvidenceProjector();
        private readonly List<RequestPoint> samples = new List<RequestPoint>();
        private readonly List<TurnPoint> recentTurns = new List<TurnPoint>();
        private readonly List<CompactPoint> compactPoints = new List<CompactPoint>();
        private readonly List<ContextPoint> contextHistory = new List<ContextPoint>();
        private readonly Dictionary<string, TurnPoint> turns = new Dictionary<string, TurnPoint>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> explicitRoots = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, DayPoint> days = new Dictionary<string, DayPoint>(StringComparer.Ordinal);
        private readonly Dictionary<string, ModernEcho> responses = new Dictionary<string, ModernEcho>(StringComparer.Ordinal);
        private readonly HashSet<string> toolsSeen = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> errorsSeen = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> compactsSeen = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> explained = new HashSet<string>(StringComparer.Ordinal);
        private readonly List<string> notices = new List<string>();
        private readonly HashSet<string> provenOwn = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> provenForeign = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, LinkedList<ModernEcho>> modernByTurn =
            new Dictionary<string, LinkedList<ModernEcho>>(StringComparer.Ordinal);
        private readonly Dictionary<long, List<LegacyEcho>> legacyByEndpoint = new Dictionary<long, List<LegacyEcho>>();
        private LegacyEcho latestLegacyEcho;
        private int legacyEndpointCount;
        private readonly Dictionary<object, Tally> aggregates = new Dictionary<object, Tally>();
        private readonly List<RequestPoint> requestPage = new List<RequestPoint>();
        private readonly List<TurnPoint> turnPage = new List<TurnPoint>();
        private long requestPageStart, turnPageStart;
        private int requestPageSize, turnPageSize;

        private bool gotHeader, crossedBoundary, suspectPrefix, frozen;
        private int threadHint; // -1 verified ancestor, 0 unresolved, +1 current thread.
        private long position = -1;
        private long? ownStart;
        private string scopeTurn;
        private PendingTurn pending;
        private Usage legacyTotal, legacyLast;
        private string legacyTurn;
        private DateTime? legacyAt;
        private CompactPoint openCompact;
        private string compactTurn, compactModel;
        private long? compactCapacity;
        private bool compactAfterUnavailable;
        private long compactRequests;
        private int compactForms;
        private long? activeCapacity;
        private string activeCapacityTurn;
        private string contextModel, contextTurn;

        // Keep compact accounting evidence for later mixed-schema mirrors. A chart/page sample can be
        // collected after its bounded display window falls out of scope.
        private class ChargeEvidence
        {
            public Fact Fact;
            public int Epoch;
            public long Position;
            public WeakReference Point;
            public Usage Usage;
            public TurnPoint Turn;
            public DayPoint Day;
            public DateTime? At;
        }

        private sealed class ModernEcho : ChargeEvidence
        {
            public Usage Total;
            public bool PendingMirror;
            public string RecordId;
        }

        private sealed class LegacyEcho : ChargeEvidence
        {
            public Usage Total, Delta;
        }

        // Counts of unknown dimensions permit a later corroborated record to repair just its own
        // contribution. Decimal holds the exact sum even when it cannot be projected into Int64.
        private sealed class Tally
        {
            private readonly decimal[] sums = new decimal[5];
            private readonly long[] missing = new long[5];
            private long missingPair;

            internal void Change(Usage u, int sign)
            {
                Cell(0, u.Input, sign); Cell(1, u.Cached, sign); Cell(2, u.Output, sign);
                Cell(3, u.Reasoning, sign); Cell(4, u.Total, sign);
                if (u.CachePairIncomplete) missingPair += sign;
            }

            private void Cell(int index, long? n, int sign)
            {
                if (n.HasValue) sums[index] += (decimal)n.Value * sign;
                else missing[index] += sign;
            }

            private long? Value(int index)
            {
                return missing[index] != 0 || sums[index] > long.MaxValue ? null : (long?)sums[index];
            }

            internal Usage Project()
            {
                return new Usage { Input = Value(0), Cached = Value(1), Output = Value(2), Reasoning = Value(3),
                    Total = Value(4), CachePairIncomplete = missingPair > 0 };
            }
        }

        // Only numeric timing, protocol identifiers and settings from a possible inherited turn.
        // Ownership can be established several rows later. The prompt itself is never buffered.
        private sealed class PendingTurn
        {
            public string Id, Root, Trigger;
            public string StartSource;
            public Values Settings;
            public DateTime? Start;
            public long? Capacity;
            public bool Started;
        }

        internal Reducer(string expectedId)
        {
            data.Id = Key(expectedId);
        }

        // Used by an explicit history-page replay. Indices are zero based, oldest first.
        internal void RetainPage(long firstRequest, int requestCount, long firstTurn, int turnCount)
        {
            if (position >= 0) throw new InvalidOperationException("Select the page before reading the rollout.");
            requestPageStart = Math.Max(0, firstRequest);
            requestPageSize = Math.Min(PageLimit, Math.Max(0, requestCount));
            turnPageStart = Math.Max(0, firstTurn);
            turnPageSize = Math.Min(PageLimit, Math.Max(0, turnCount));
        }

        internal RequestPoint[] GetRequestPage() { return requestPage.ConvertAll(CloneRequest).ToArray(); }
        internal TurnPoint[] GetTurnPage() { return turnPage.ConvertAll(PublishedTurn).ToArray(); }

        internal void Apply(IDictionary<string, object> row)
        {
            if (frozen) return;
            recordTurn = null;
            // Freeze at a row boundary. Evicting identifiers would allow later replays to add already counted work.
            if (responses.Count >= IdentityLimit || legacyEndpointCount >= IdentityLimit || seenSnapshotOrdinals.Count >= IdentityLimit ||
                toolsSeen.Count >= IdentityLimit || errorsSeen.Count >= IdentityLimit ||
                turns.Count >= TurnIdentityLimit || provenOwn.Count + provenForeign.Count >= TurnIdentityLimit * 2 ||
                compactsSeen.Count >= CompactIdentityLimit || days.Count >= HistoryBucketLimit)
            {
                frozen = true;
                Incomplete("单会话身份或历史分桶达到内存上限，统计停在上一个完整记录。");
                RejectUsage("log-limit", null, true);
                return;
            }
            position++;
            currentOrdinal = J.Num(row, "ordinal");
            if (currentOrdinal.HasValue && greatestOrdinal.HasValue && greatestOrdinal.Value < long.MaxValue &&
                currentOrdinal.Value > greatestOrdinal.Value + 1)
            { MarkCoverageGap(ImplicitTurn()); LoseSelection(); }
            if (currentOrdinal.HasValue && (!greatestOrdinal.HasValue || currentOrdinal > greatestOrdinal))
                greatestOrdinal = currentOrdinal;
            var p = J.Obj(row, "payload");
            string type = J.Str(row, "type");
            DateTime? at = J.Time(J.Str(row, "timestamp"));
            if (p == null || String.IsNullOrEmpty(type))
            {
                if (gotHeader) RejectEnvelope(type, at);
                return;
            }
            if (type == "session_meta")
            {
                Header(row, p, at);
                return;
            }
            if (type == "history_base")
            {
                MarkCoverageGap(ImplicitTurn());
                Incomplete("此分段引用更早的历史。");
                composition.MarkIncomplete();
                return;
            }
            string ev = type == "event_msg" ? J.Str(p, "type") : null;
            string turnId = Key(J.Str(p, "turn_id"));
            recordTurn = turnId;
            // This published child boundary is authoritative, including when item owners
            // were rewritten by a migration inside the copied prefix.
            if (ownStart.HasValue && currentOrdinal.HasValue && currentOrdinal < ownStart) return;
            if (type == "token_usage_record" && J.Get(p, "thread_id") != null && Key(J.Str(p, "thread_id")) == null)
            {
                RejectUsage("usage-shape", at, false);
                return;
            }
            if ((IsStart(ev) || type == "turn_context") && MaySelect(turnId)) scopeTurn = turnId;
            if (!Belongs(row, p, type, ev, turnId))
            {
                if (turnId != null && (IsStart(ev) || type == "turn_context"))
                    BufferTurn(p, ev, turnId, at);
                if (threadHint == 0 && (type == "token_usage_record" || (ev == "token_count" && J.Obj(p, "info") != null)))
                {
                    data.AttributionUncertain = true;
                    Explain("归属不明的继承用量已跳过。");
                }
                return;
            }
            if (type == "token_usage_record" && data.AgentLineage != null && data.AgentLineage.RootId != null &&
                J.Get(p,"session_id") != null && !SameId(data.AgentLineage.RootId,Key(J.Str(p,"session_id"))))
            {
                data.AttributionUncertain = true; MarkCoverageGap(turnId);
                Explain("响应所列会话与文件元数据不一致，未计入该响应。"); return;
            }
            if (pending != null && turnId == pending.Id) RestorePending();
            if (!InspectEnvelope(row, type, p, ev, at)) return;
            composition.Observe(row);
            if (composition.RejectedOnRow) RejectContext("composition-shape", at, false);
            if (type == "event_msg") agentEvidence.Observe(data.Id, p, at);
            if (at.HasValue && (!data.Activity.HasValue || at > data.Activity)) data.Activity = at;
            if (type == "turn_context") ApplyTurnContext(p, turnId, at);
            else if (type == "token_usage_record") ApplyRecord(p, turnId, at);
            else if (type == "compacted") Compact(p, at, 1, turnId);
            else if (type == "event_msg") ApplyEvent(p, ev, turnId, at);
            else if (type == "response_item" && Object.Equals(J.Get(J.Obj(row,"metadata"),"harness_authored_configuration"),true))
                ConfigurationUpdate(p);
            string directRoot = Key(J.Str(p,"root_turn_id")), nestedRoot = Key(J.Str(J.Obj(p,"turn_attribution"),"root_turn_id"));
            if (turnId != null && directRoot != null && nestedRoot != null && directRoot != nestedRoot && FindTurn(turnId) != null)
                Turn(turnId,nestedRoot,false);
        }

        private void Header(IDictionary<string, object> row, IDictionary<string, object> p, DateTime? at)
        {
            string id = Key(J.Str(p, "id"));
            if (id == null) { if (gotHeader) UnreadableRow(); return; }
            if (gotHeader)
            {
                if (!SameId(id, data.Id))
                {
                    suspectPrefix = true;
                    threadHint = -1;
                    scopeTurn = null;
                    pending = null;
                }
                else if (ownerUnresolved) { threadHint = suspectPrefix ? 0 : 1; ownerUnresolved = false; }
                return;
            }
            // Revert rollouts can have a different physical UUID. The first stable session_meta.id owns this stream.
            gotHeader = true;
            data.Id = id;
            data.Created = J.Time(J.Str(p, "timestamp")) ?? at;
            data.Activity = data.Created;
            data.CliVersion = Key(J.Str(p, "cli_version"));
            data.Project = PathField(p, "cwd");
            data.ForkedFrom = Key(J.Str(p, "forked_from_id"));
            var source = J.Obj(p, "source");
            var sub = J.Obj(source, "subagent");
            var spawn = J.Obj(sub, "thread_spawn");
            string subkind = J.Str(sub, "other") ?? J.Str(source, "subagent");
            string declared = J.Str(p, "thread_source");
            data.ParentId = Key(J.Str(p, "parent_thread_id") ?? J.Str(spawn, "parent_thread_id"));
            data.AgentPath = Field(J.Str(p, "agent_path") ?? J.Str(spawn, "agent_path"), 180);
            data.AgentRole = Key(J.Str(spawn, "agent_role") ?? J.Str(p, "agent_role"));
            if (declared == "guardian_review" || subkind == "guardian" || subkind == "guardian_review")
                data.Kind = "guardian";
            else if (spawn != null || J.Get(source, "subagent") != null || declared == "subagent")
                data.Kind = "subagent";
            else if (J.Str(p, "source") != null || declared == "user" || declared == "agent_created_thread")
                data.Kind = "root";
            agentEvidence.ObserveHeader(data,p);
            ownStart = J.Num(p, "subagent_history_start_ordinal");
            suspectPrefix = ownStart > 0 || data.ForkedFrom != null || J.Obj(p, "history_base") != null;
            threadHint = suspectPrefix ? 0 : 1;
            if (J.Obj(p, "history_base") != null)
            {
                MarkCoverageGap(null);
                Incomplete("此分段引用更早的历史。");
                composition.MarkIncomplete();
            }
            if (suspectPrefix) composition.MarkIncomplete();
            composition.Observe(row);
        }

        private bool Belongs(IDictionary<string, object> row, IDictionary<string, object> p, string type, string ev, string turnId)
        {
            long? ordinal = J.Num(row, "ordinal");
            if (ordinal.HasValue && ownStart.HasValue && ordinal >= ownStart && !crossedBoundary)
            {
                crossedBoundary = true;
                threadHint = 1;
                pending = null;
                scopeTurn = (IsStart(ev) || type == "turn_context") ? turnId : null;
            }
            string threadId = Key(J.Str(p, "thread_id"));
            bool strong = type == "token_usage_record" || ev == "thread_settings_applied";
            if (ownerUnresolved)
            {
                if (!strong || threadId == null || !SameId(threadId, data.Id)) return false;
                ownerUnresolved = false;
            }
            if (threadId != null)
            {
                if (!SameId(threadId, data.Id))
                {
                    if (strong)
                    {
                        threadHint = -1;
                        if (turnId != null) provenForeign.Add(turnId);
                    }
                    return false;
                }
                if (strong)
                {
                    threadHint = 1;
                    if (turnId != null)
                    {
                        provenOwn.Add(turnId);
                        // A late receipt belongs to its explicit turn. It must not reselect that
                        // turn for anonymous settings, spending snapshots or completion events.
                        if (scopeTurn == null && (data.CurrentTurnId == null || data.CurrentTurnId == turnId))
                            scopeTurn = turnId;
                    }
                    return true;
                }
                // Migrations may rewrite item_completed.thread_id to the receiving child even in a copied prefix.
                if (!suspectPrefix || (crossedBoundary && threadHint >= 0)) return true;
            }
            string associated = turnId ?? scopeTurn;
            if (associated != null)
            {
                if (provenOwn.Contains(associated)) return true;
                if (provenForeign.Contains(associated)) return false;
            }
            if (type == "token_usage_record" && threadId == null && suspectPrefix && !crossedBoundary)
                return false;
            return threadHint > 0 || (!gotHeader && data.Id != null && !suspectPrefix);
        }

        private void BufferTurn(IDictionary<string, object> p, string ev, string id, DateTime? at)
        {
            if (provenForeign.Contains(id)) { pending = null; return; }
            if (pending == null || pending.Id != id) pending = new PendingTurn { Id = id };
            pending.Root = RootId(p) ?? pending.Root;
            if (IsStart(ev))
            {
                pending.Started = true;
                pending.Start = ProtocolTime(p,"started_at");
                pending.StartSource = pending.Start.HasValue ? ev+".started_at" : at.HasValue ? "rollout.timestamp" : null;
                pending.Start = pending.Start ?? at;
                pending.Capacity = Positive(J.Num(p, "model_context_window"));
                pending.Trigger = Key(J.Str(J.Obj(p, "turn_attribution"), "turn_trigger"));
            }
            else
            {
                pending.Settings = ReadSelected(p);
            }
        }

        private void RestorePending()
        {
            var q = pending;
            pending = null;
            TurnPoint turn = Turn(q.Id, q.Root, true);
            if (q.Started)
            {
                books[turn].Started = true;
                turn.Start = q.Start;
                turn.StartSource = q.StartSource;
                turn.Status = "执行中";
                turn.Trigger = q.Trigger;
                MarkUser(turn, q.Trigger);
                SetCapacity(q.Capacity, q.Id);
            }
            if (q.Settings != null) { SelectValues(turn,q.Settings); SetSessionSelection(q.Settings); }
            SetCurrent(turn);
        }

        private void ApplyEvent(IDictionary<string, object> p, string ev, string turnId, DateTime? at)
        {
            if (IsStart(ev))
            {
                string id = turnId ?? NewTurnId();
                bool select = MaySelect(id);
                if (select && data.CurrentTurn != null && data.CurrentTurnId != id && data.CurrentTurn.Status == "执行中")
                {
                    data.CurrentTurn.Status = "缺少结束记录";
                    books[data.CurrentTurn].Dirty = books[data.CurrentTurn].TimelineGap = sessionTimelineGap = true;
                }
                if (select) scopeTurn = id;
                var turn = Turn(id, RootId(p), select);
                books[turn].Started = true;
                turn.InferredId = turnId == null;
                if (turn.InferredId && RootId(p) == null) turn.RootTurnId = null;
                if (turn.End == null && turn.Status != "已中止" && turn.Status != "已完成" && turn.Status != "失败")
                    turn.Status = "执行中";
                LifecycleTime(turn,true,ProtocolTime(p,"started_at"),ev+".started_at",at);
                string trigger = Key(J.Str(J.Obj(p, "turn_attribution"), "turn_trigger"));
                if (trigger != null)
                {
                    turn.Trigger = trigger;
                    if (turn.UserInitiated && !UserTrigger(trigger)) { turn.UserInitiated = false; data.UserTurns--; }
                }
                MarkUser(turn,trigger);
                if (select) { SetCapacity(Positive(J.Num(p, "model_context_window")), id); SetCurrent(turn); }
            }
            else if (ev == "turn_aborted" || ev == "task_complete" || ev == "turn_complete" || ev == "turn_completed")
                EndTurn(p, ev, turnId, at);
            else if (ev == "thread_settings_applied")
                Settings(J.Obj(p, "thread_settings"), at);
            else if (ev == "model_reroute" || ev == "model_rerouted")
            {
                var t = FindTurn(turnId ?? ImplicitTurn());
                string from = Key(J.Str(p,"from_model")), to = Key(J.Str(p,"to_model"));
                if (t != null && from != null && to != null && from != to)
                { books[t].Rerouted = true; books[t].Dirty = true; }
            }
            else if (ev == "raw_response_completed") RawCompletion(p,turnId,at);
            else if (ev == "token_count") ApplyLegacy(p, at);
            else if (ev == "item_completed") Item(p, turnId, at);
            else if (ev == "context_compacted") Compact(p, at, 4, turnId);
            else if (ev == "user_message")
            {
                var turn = FindTurn(turnId ?? scopeTurn);
                if (turn != null && data.Kind == "root") MarkUser(turn, "composer");
            }
            else if (ev == "error")
                Error("error:" + (turnId ?? scopeTurn ?? "") + ":" + Stamp(at));
            else if (ev == "thread_rolled_back")
            {
                ContextGap(at);
                openCompact = null;
                Explain("回滚后等待新的上下文采样。");
            }
            else if (ev == "exec_command_end" || ev == "mcp_tool_call_end" || ev == "patch_apply_end" ||
                     ev == "web_search_end" || ev == "dynamic_tool_call_response")
                CompletedTool(p, p, turnId, at);
        }

        private void ApplyTurnContext(IDictionary<string, object> p, string id, DateTime? at)
        {
            var v = ReadSelected(p);
            bool select = MaySelect(id);
            if (id != null)
            {
                var turn = Turn(id,RootId(p),select);
                SelectValues(turn,v);
                if (select) SetCurrent(turn);
            }
            if (!select) return;
            SetSessionSelection(v);
            CheckContextModel(v.Model, at);
            if ((v.Model != null || v.Effort != null || v.Tier != null) && at.HasValue) data.SettingsAt = at;
            var project = PathField(p, "cwd");
            if (project != null) data.Project = project;
            CapacityMetadata(p);
            if (id == null) return;
            SetCapacity(Positive(J.Num(p, "model_context_window")), id);
        }

        private void SetSessionSelection(Values v)
        {
            data.Model = v.Model; data.ModelSource = v.ModelSource; data.Effort = v.Effort; data.EffortSource = v.EffortSource;
            if (v.Tier != null || data.TierSource == "turn_context.service_tier") { data.Tier = v.Tier; data.TierSource = v.TierSource; }
        }

        private void Settings(IDictionary<string, object> settings, DateTime? at)
        {
            if (settings == null) return;
            string model = Key(J.Str(settings, "model"));
            string effort = Key(J.Str(settings, "reasoning_effort"));
            string tier = Key(J.Str(settings, "service_tier"));
            data.ThreadModel = model; data.ThreadEffort = effort; data.ThreadTier = tier; data.ThreadSettingsAt = at;
            CheckContextModel(model, at);
            data.Model = model; data.ModelSource = model == null ? null : "thread_settings_applied.model";
            data.Effort = effort; data.EffortSource = effort == null ? null : "thread_settings_applied.reasoning_effort";
            // The writer omits an unset optional tier from this full thread settings snapshot.
            data.Tier = tier;
            data.TierSource = tier == null ? null : "thread_settings_applied.service_tier";
            if (at.HasValue) data.SettingsAt = at;
            CapacityMetadata(settings);
        }

        private void CapacityMetadata(IDictionary<string, object> p)
        {
            data.Theoretical = Positive(J.Num(J.Obj(p, "model_info"), "context_window")) ?? data.Theoretical;
            data.Threshold = Positive(J.Num(p, "model_auto_compact_token_limit")) ?? data.Threshold;
        }

        private void EndTurn(IDictionary<string, object> p, string ev, string id, DateTime? at)
        {
            id = id ?? ImplicitTurn();
            if (id == null) { Explain("有一条结束事件缺少可归属的轮次。"); return; }
            var t = Turn(id, RootId(p), false);
            LifecycleTime(t,true,ProtocolTime(p,"started_at"),ev+".started_at",null);
            LifecycleTime(t,false,ProtocolTime(p,"completed_at"),ev+".completed_at",at);
            if (books[t].EndPosition == 0) books[t].EndPosition = position;
            var dur = J.Num(p, "duration_ms");
            TurnBook book = books[t];
            if (Differs(t.DurationMs,dur)) { book.DisputedTiming |= 4; t.DurationMs = null; disputedDuration = true; }
            if ((book.DisputedTiming & 4) == 0 && !t.DurationMs.HasValue && dur.HasValue)
            {
                t.DurationMs = dur;
                data.TotalTurnDurationMs = Add(data.TotalTurnDurationMs ?? 0, dur);
            }
            long? firstToken = J.Num(p,"time_to_first_token_ms");
            if (Differs(t.FirstTokenMs,firstToken)) { book.DisputedTiming |= 8; t.FirstTokenMs = null; }
            if ((book.DisputedTiming & 8) == 0) t.FirstTokenMs = firstToken ?? t.FirstTokenMs;
            bool failed = J.Get(p, "error") != null;
            string terminal = ev == "turn_aborted" ? "已中止" : (failed ? "失败" : "已完成");
            if ((t.Status == "已完成" || t.Status == "已中止" || t.Status == "失败") && t.Status != terminal)
                t.TerminalConflict = true;
            t.Status = t.TerminalConflict ? "终态冲突" : terminal;
            if (ev == "turn_aborted") t.AbortReason = Key(J.Str(p,"reason"));
            if (failed) Error("turn:" + id);
            if (data.CurrentTurnId == null || data.CurrentTurnId == id) SetCurrent(t);
        }

        private void ApplyRecord(IDictionary<string, object> p, string turnId, DateTime? at, string source = "token_usage_record")
        {
            if (UnsupportedUnit(p)) { RejectUsage("usage-shape", at, false); return; }
            var u = ReadUsage(J.Obj(p, "usage"));
            if (u == null || !u.Any) { RejectUsage(u == null ? "usage-shape" : "usage-conflict", at, false); return; }
            var total = ReadUsage(J.Obj(p, "thread_token_usage"), false, true);
            string response = Key(J.Str(p, "response_id"));
            if (response == null && (turnId == null || total == null || !total.Total.HasValue))
            {
                RejectUsage("usage-shape", at, false); // No stable identity can distinguish the next copy.
                return;
            }
            // Cumulative vectors can share a value across threads. This reducer already checked the owner.
            string identity = response != null ? "r:" + response : "t:" + turnId + ":" + total.Total.Value.ToString(CultureInfo.InvariantCulture);
            ModernEcho existing;
            if (!responses.TryGetValue(identity,out existing))
            {
                existing = EndpointAlias(p,turnId,response,u,total);
                if (existing != null) responses.Add(identity,existing);
            }
            if (existing != null)
            {
                if (response != null && existing.RecordId == null) existing.RecordId = response;
                UsageFields conflict = DifferingFields(u, existing.Usage) | DifferingFields(total, existing.Total);
                if (!CompatibleTurn(existing, turnId))
                {
                    AmbiguousOwner(existing); MarkCoverageGap(turnId); RejectUsage("usage-conflict", at, false);
                    return;
                }
                AssignOwner(existing,p,turnId);
                if (conflict != 0) { Invalidate(existing,DifferingFields(u,existing.Usage)); ConflictingDuplicate(conflict, at); }
                else if (!Conflicts(existing.Usage,u)) Supplement(existing,u);
                if (existing.Turn != null && RootId(p) != null) Turn(existing.Turn.Id,RootId(p),false);
                if (existing.Total == null && total != null) { existing.Total = total; IndexEndpoint(existing); }
                Receipt(existing,p,response,turnId,at,source);
                return;
            }
            string root = RootId(p);
            var turn = turnId != null ? Turn(turnId, root, data.CurrentTurnId == null) : null;
            if (turn != null && data.CurrentTurnId == null) SetCurrent(turn);
            // Current writers generally emit record, tool/output items, then token_count. A replay/export may
            // put the compatibility snapshot first. Matching its endpoint prevents charging both copies.
            bool endpointConflict;
            var prior = MatchEarlierLegacy(u, total, turnId, at, out endpointConflict);
            bool scoped = response != null && SameId(Key(J.Str(p, "thread_id")), data.Id);
            if (prior == null && scoped && latestLegacyEcho != null && latestLegacyEcho.Total == null && total == null &&
                latestLegacyEcho.Turn != null && latestLegacyEcho.Turn.Id == turnId &&
                Equivalent(latestLegacyEcho.Usage,u) && Nonzero(u))
            {
                // With neither meter endpoint the earlier last-only observation can be a
                // mirror or an independent charge. Preserve the identified receipt and its
                // numbers; the separate contribution of the old row cannot be determined.
                var uncertain = latestLegacyEcho;
                latestLegacyEcho = null;
                Invalidate(uncertain,AllCounters);
                var previous = uncertain.Point.Target as RequestPoint;
                if (previous != null) previous.EvidenceKind = "unresolved";
                RejectCounters("usage-shape",at);
                Explain("同轮两项同值观测均缺少累计端点，旧快照是否另有消费无法核实。");
            }
            if (endpointConflict || total != null && (Below(total, u) ||
                scoped && prior == null && lastThreadTotal != null && BelowSum(total, lastThreadTotal, u)))
            {
                RejectUsage("usage-conflict", at, false);
                return;
            }
            if (scoped && total != null && !Below(total, lastThreadTotal))
            {
                if (prior == null && (data.Requests == 0 ? ComparableChange(total,u) > 0 :
                    AboveSum(total,data.Total,u))) MarkCoverageGap(null);
                lastThreadTotal = total;
            }
            RequestPoint point;
            DayPoint day;
            Fact fact;
            if (prior == null)
            {
                if (data.Requests == 0 && total != null && ComparableChange(total, u) > 0)
                    Incomplete("首条响应之前已有累计用量，仅计入可见响应。");
                point = Charge(u, turn, root, at, false, false, out day, out fact);
                point.EvidenceKind = "record"; point.ResponseId = response; point.SessionId = Key(J.Str(p,"session_id"));
            }
            else
            {
                u = Supplement(prior, u);
                point = prior.Point.Target as RequestPoint;
                day = prior.Day;
                if (point != null)
                {
                    point.Derived = false;
                    if (point.RootTurnId == null && (turn == null || !turn.RootConflict)) point.RootTurnId = root;
                    if (point.TurnId == null && turn != null)
                    { point.TurnId = turn.Id; point.OwnerTurnSequence = turn.Sequence; }
                }
                if (prior.Turn == null && turn != null)
                {
                    prior.Fact.LocalEventNumber = ++books[turn].NextEvent;
                    if (point != null) point.TurnSequence = prior.Fact.LocalEventNumber;
                    books[turn].Count.Change(prior.Fact,u,1); books[turn].Dirty = true; AddToTurn(turn,u);
                    prior.Turn = turn;
                }
                var enriched = new ModernEcho { Usage = u, Total = total, Point = prior.Point, Turn = prior.Turn,
                    Day = prior.Day, At = prior.At, Epoch = prior.Epoch, Position = prior.Position, Fact = prior.Fact, RecordId = response };
                responses.Add(identity,enriched);
                IndexEndpoint(enriched);
                Receipt(enriched,p,response,turnId,at,source);
                TurnEndpoint(turn,p,u,at,scoped);
                if (prior.Position > lastBillingGapPosition) TryRebase(scoped, turnId, at, u, total);
                return; // This authoritative response already has its compatibility observation.
            }
            string queueKey = turnId ?? "";
            LinkedList<ModernEcho> queue;
            if (!modernByTurn.TryGetValue(queueKey, out queue))
            {
                queue = new LinkedList<ModernEcho>();
                modernByTurn.Add(queueKey, queue);
            }
            var evidence = new ModernEcho { Turn = turn, Usage = u, Total = total, Point = new WeakReference(point),
                Day = day, At = at, Epoch = billingEpoch, Position = position, Fact = fact, PendingMirror = true, RecordId = response };
            queue.AddLast(evidence);
            responses.Add(identity, evidence);
            IndexEndpoint(evidence);
            Receipt(evidence,p,response,turnId,at,source);
            TurnEndpoint(turn,p,u,at,scoped);
            TryRebase(scoped, turnId, at, u, total);
        }

        private LegacyEcho MatchEarlierLegacy(Usage u, Usage total, string id, DateTime? at, out bool conflict)
        {
            conflict = false;
            List<LegacyEcho> candidates;
            if (total != null && total.Total.HasValue && legacyByEndpoint.TryGetValue(total.Total.Value, out candidates))
            {
                for (int i = candidates.Count - 1; i >= 0; i--)
                {
                    var e = candidates[i];
                    if (!CompatibleTurn(e, id)) continue;
                    if (!Equivalent(e.Usage, u) || !Equivalent(e.Total, total))
                    {
                        if (Nonzero(u) && (Conflicts(e.Usage, u) || Conflicts(e.Total, total))) conflict = true;
                        continue;
                    }
                    conflict = false;
                    candidates.RemoveAt(i);
                    legacyEndpointCount--;
                    if (candidates.Count == 0) legacyByEndpoint.Remove(total.Total.Value);
                    if (latestLegacyEcho == e) latestLegacyEcho = null;
                    return e;
                }
            }
            var latest = latestLegacyEcho;
            if (latest != null && latest.Delta != null && IsFull(u) && Same(latest.Delta,u) && Same(latest.Usage,u) &&
                latest.Turn != null && latest.Turn.Id == id && (at == null || latest.At <= at) &&
                total != null && lastThreadTotal != null && Same(Difference(total,lastThreadTotal),u))
            {
                latestLegacyEcho = null;
                if (latest.Total != null && latest.Total.Total.HasValue &&
                    legacyByEndpoint.TryGetValue(latest.Total.Total.Value, out candidates))
                {
                    candidates.Remove(latest);
                    legacyEndpointCount--;
                    if (candidates.Count == 0) legacyByEndpoint.Remove(latest.Total.Total.Value);
                }
                return latest;
            }
            return null;
        }

        private static bool CompatibleTurn(ChargeEvidence e, string id)
        { return e.Turn == null || id == null || e.Turn.Id == id; }

        private readonly Dictionary<long,List<ModernEcho>> recordedEndpoints = new Dictionary<long,List<ModernEcho>>();
        private ModernEcho EndpointAlias(IDictionary<string,object> p, string turnId, string response, Usage u, Usage total)
        {
            if (turnId == null || total == null || !total.Total.HasValue || !Nonzero(u) ||
                !SameId(Key(J.Str(p,"thread_id")),data.Id)) return null;
            List<ModernEcho> list;
            if (!recordedEndpoints.TryGetValue(total.Total.Value,out list)) return null;
            ModernEcho found = null;
            foreach (var e in list)
            {
                if (e.Turn == null || e.Turn.Id != turnId || e.Fact.OwnershipConflict || !Nonzero(e.Usage) ||
                    response != null && e.RecordId != null || response == null && e.RecordId == null) continue;
                if (found != null) return null;
                found = e;
            }
            // A nonzero charge in one thread/turn cannot end twice at the same cumulative total.
            // The caller still compares all overlapping usage fields and withdraws conflicts.
            return found;
        }
        private Usage meterOffset;
        private static Usage MeterOffset(Usage legacy, Usage recorded)
        {
            if (!IsFull(legacy) || !IsFull(recorded)) return null;
            return new Usage { Input = legacy.Input-recorded.Input, Cached = legacy.Cached-recorded.Cached,
                Output = legacy.Output-recorded.Output, Reasoning = legacy.Reasoning-recorded.Reasoning, Total = legacy.Total-recorded.Total };
        }
        private void IndexEndpoint(ModernEcho e)
        {
            if (e.Total == null || !e.Total.Total.HasValue) return;
            List<ModernEcho> list;
            if (!recordedEndpoints.TryGetValue(e.Total.Total.Value,out list))
            { list = new List<ModernEcho>(); recordedEndpoints.Add(e.Total.Total.Value,list); }
            list.Add(e);
        }
        private ModernEcho MatchModern(Usage last, Usage total, Usage oldTotal, string id, bool explicitTurn, out bool conflict)
        {
            var delta = oldTotal != null && total != null && ComparableChange(total, oldTotal) > 0 ? Difference(total, oldTotal) : null;
            if (!explicitTurn && total != null && total.Total.HasValue)
            {
                List<ModernEcho> candidates;
                if (recordedEndpoints.TryGetValue(total.Total.Value,out candidates))
                {
                    ModernEcho cross = null;
                    foreach (var candidate in candidates)
                    {
                        if (!candidate.Fact.Confirmed || candidate.Turn == null || !Equivalent(total,candidate.Total)) continue;
                        if (cross != null) { cross = null; break; }
                        cross = candidate;
                    }
                    if (cross != null && cross.Turn.Id != id)
                    {
                        LinkedList<ModernEcho> other;
                        if (cross.PendingMirror && modernByTurn.TryGetValue(cross.Turn.Id,out other))
                        {
                            other.Remove(cross); cross.PendingMirror = false;
                            if (other.Count == 0) modernByTurn.Remove(cross.Turn.Id);
                        }
                        conflict = false; return cross;
                    }
                }
            }
            var echo = MatchInQueue(id ?? "", last, total, delta, out conflict);
            return echo != null || conflict || id == null ? echo : MatchInQueue("", last, total, delta, out conflict);
        }

        private ModernEcho MatchInQueue(string queueKey, Usage last, Usage total, Usage delta, out bool conflict)
        {
            conflict = false;
            LinkedList<ModernEcho> queue;
            if (!modernByTurn.TryGetValue(queueKey, out queue)) return null;
            LinkedListNode<ModernEcho> single = null, endpoint = null;
            bool manySingles = false, ambiguous = false;
            Usage sum = new Usage();
            long count = 0;
            for (var node = queue.First; node != null; node = node.Next)
            {
                var echo = node.Value;
                if (total != null && echo.Total != null && total.Total.HasValue && total.Total == echo.Total.Total &&
                    Conflicts(total, echo.Total)) { conflict = true; return null; }
                sum = Combine(sum, echo.Usage, count++);
                // SpendingOnly increases the cumulative counters but can leave last at the previous
                // context-bearing response. Endpoint/delta therefore take priority over the last vector.
                if (total != null && Equivalent(total, echo.Total) || delta != null && Equivalent(delta, sum))
                { endpoint = node; break; }
                // A complete pair on an earlier charge established all five coordinate offsets.
                // After a damaged row the adjacent legacy delta is unavailable. A new scoped
                // receipt, matching last plus the same complete offset still identifies its mirror.
                if (meterOffset != null && Same(last,echo.Usage) && IsFull(last) && Same(meterOffset,MeterOffset(total,echo.Total)))
                { endpoint = node; break; }
                // Compaction can produce a durable receipt while the context meter omits
                // its spending. The meters then have different origins. A complete increment
                // and independently reported last vector can still identify one pending receipt.
                if (IsFull(delta) && Same(delta,last) && Same(last,echo.Usage))
                { if (single != null) manySingles = true; single = node; }
                else if ((total == null || echo.Total == null) && Equivalent(last,echo.Usage)) ambiguous = true;
            }
            var match = endpoint ?? (manySingles ? null : single);
            if (match == null) { conflict = manySingles || ambiguous; return null; }
            while (queue.First != match) { queue.First.Value.PendingMirror = false; queue.RemoveFirst(); }
            match.Value.PendingMirror = false;
            queue.Remove(match);
            if (queue.Count == 0) modernByTurn.Remove(queueKey);
            return match.Value;
        }

        private void ApplyLegacy(IDictionary<string, object> p, DateTime? at)
        {
            Quota(J.Obj(p, "rate_limits"), at);
            var info = J.Obj(p, "info");
            if (info == null) return;
            if (UnsupportedUnit(info) || UnsupportedUnit(p)) { RejectUsage("usage-shape", at, false); return; }
            var total = ReadUsage(J.Obj(info, "total_token_usage"), true, true);
            var last = ReadUsage(J.Obj(info, "last_token_usage"), true);
            if (total != null && !total.Any) total = null;
            if (last != null && !last.Any) last = null;
            long? capacity = Positive(J.Num(info, "model_context_window"));
            string id = Key(J.Str(p, "turn_id")) ?? ImplicitTurn();
            if (total == null && last == null) { RejectUsage("usage-shape", at, false); return; }
            if (SnapshotReplay(id,total,last,at,capacity)) return;
            if (total == null && J.Get(info, "total_token_usage") != null) RejectCounters("usage-shape", at);
            var oldTotal = legacyTotal;
            var oldLast = legacyLast;
            string legacyPreviousTurn = legacyTurn;
            bool repeatTotal = total != null && Equivalent(oldTotal, total);
            bool repeatLast = last != null && Equivalent(oldLast, last);
            bool sameTurn = legacyTurn == id;
            bool sameTime = at.HasValue && legacyAt == at;
            if (repeatTotal && repeatLast && (legacyDiscontinuous || contextGapCode != null && !data.Context.HasValue))
                return;
            bool olderContext = at.HasValue && !Fresh(at.Value, contextFloorTime, contextFloorOrdinal);
            if (last == null || !last.Total.HasValue || !at.HasValue)
                RejectContext("context-shape", at, false);
            if (olderContext) capacity = null;
            if (!capacity.HasValue) { activeCapacity = null; data.Capacity = null; contextGapCode = "context-shape"; }
            SetCapacity(capacity, id);
            // Snapshots without a cumulative envelope must break the chain used for deriving deltas.
            legacyTotal = total;
            legacyLast = last;
            legacyAt = at;
            legacyTurn = id;
            // A repeat can be a quota heartbeat posted after the malformed row. Preserve its
            // identity for deduplication without treating it as a new context observation.
            if (legacyDiscontinuous)
            {
                oldTotal = null;
                legacyDiscontinuous = false;
            }

            bool fill = capacity.HasValue && ZeroComponents(total) && total.Total == capacity &&
                ZeroComponents(last) && (oldTotal == null || !oldTotal.Total.HasValue ||
                    last.Total == Math.Max(0L, capacity.Value - oldTotal.Total.Value) || repeatTotal && repeatLast);
            if (fill || (ZeroComponents(last) && last.Total > 0))
            {
                // Core's fill_to_context_window stores the remaining *difference* in last.total_tokens.
                // Ordinary context recomputation stores an estimate there with the cumulative counters unchanged.
                long? context = fill ? capacity : last.Total;
                if (!repeatTotal || !repeatLast || data.Context != context)
                    CaptureContext(context, at, capacity, true, id);
                return;
            }
            if (Below(total, last) || (oldTotal != null && total != null && !ZeroComponents(oldTotal) &&
                Below(total, oldTotal) && Below(oldTotal, total)))
            {
                RejectUsage("usage-conflict", at, false);
                return;
            }
            if (repeatTotal)
            {
                // A quota refresh often repeats both usage vectors. No request, turn or time credit follows.
                if (!repeatLast && last != null && last.Total.HasValue)
                    CaptureContext(last.Total, at, capacity, false, id);
                else if (capacity.HasValue && last != null && last.Total == data.Context && sameTurn)
                    data.Capacity = capacity;
                return;
            }
            bool endpointConflict;
            var mirrored = MatchModern(last, total, oldTotal, id, recordTurn != null, out endpointConflict);
            if (endpointConflict) { RejectUsage("usage-conflict", at, false); return; }
            if (mirrored != null)
            {
                string mirrorTurn = mirrored.Turn == null ? id : mirrored.Turn.Id;
                var offset = MeterOffset(total,mirrored.Total);
                if (offset != null && IsFull(last) && Same(last,mirrored.Usage)) meterOffset = offset;
                if (last != null)
                {
                    if (!repeatLast && Conflicts(mirrored.Usage, last) && Equivalent(mirrored.Total, total))
                    {
                        RejectContext("context-shape", at, false);
                        return;
                    }
                    if (Equivalent(mirrored.Usage, last))
                    {
                        Supplement(mirrored, last);
                        var point = mirrored.Point.Target as RequestPoint;
                        if (point != null)
                        {
                            point.Context = last.Total;
                            point.EstimatedContext = false;
                            point.Capacity = capacity ?? CapacityFor(id);
                        }
                    }
                    if (mirrored.Position > lastContextGapPosition &&
                        (Equivalent(mirrored.Usage, last) || !repeatLast && Nonzero(last)))
                        CaptureContext(last.Total, at, capacity ?? CapacityFor(mirrorTurn), false, mirrorTurn);
                }
                return;
            }
            if (total == null && repeatLast && sameTurn)
            {
                if (!sameTime)
                {
                    RejectCounters("usage-shape", at);
                    composition.AwaitSample();
                    Explain("缺少累计值的同值快照无法区分重复和独立响应。");
                }
                return;
            }
            Usage block = last;
            bool derived = false;
            if (total != null && oldTotal == null)
            {
                if (last == null)
                {
                    if (Nonzero(total)) Incomplete("仅有首条累计值，后续按相邻快照求差。");
                    return;
                }
                if (!Same(total, last) && ComparableChange(total, last) != 0)
                { MarkCoverageGap(null); Incomplete("首个累计快照含更早用量，仅计入最后一次可见用量。"); }
            }
            else if (total != null)
            {
                int change = ComparableChange(total, oldTotal);
                if (change < 0)
                {
                    MarkCoverageGap(id);
                    Incomplete("累计计数回落后重新建立基线。");
                    if (last == null) return;
                }
                else if (change > 0)
                {
                    var delta = Difference(total, oldTotal);
                    if (last == null)
                    {
                        block = delta;
                        derived = true;
                        if (!sameTurn) { MarkCoverageGap(legacyPreviousTurn); MarkCoverageGap(id); id = null; }
                    }
                    else if (delta != null && Conflicts(last, delta))
                    {
                        if (repeatLast || ComparableChange(delta, last) < 0)
                        {
                            // Old writers can increase spending while retaining an earlier response's last
                            // vector. Charging that vector again duplicates tokens and the previous request.
                            if (!sameTurn)
                            {
                                Incomplete("跨轮累计增长与最近上下文记录不一致，无法分配该区间。");
                                if (!repeatLast) CaptureContext(last.Total, at, capacity ?? CapacityFor(id), false, id);
                                return;
                            }
                            block = delta;
                            derived = true;
                            if (!repeatLast) CaptureContext(last.Total, at, capacity ?? CapacityFor(id), false, id);
                            Explain("部分用量来自相邻累计快照，只能确认区间增量。");
                        }
                        else Incomplete("相邻累计增量与最后一次用量不同，仅计入有证据的最后一次用量。");
                    }
                }
                else if (last == null || (repeatLast && sameTurn))
                    return; // A schema gained an optional field without measurable growth.
            }
            if (block == null || !Nonzero(block))
            {
                if (last != null && last.Total == 0 && !Nonzero(last) && data.Context != 0)
                    CaptureContext(0, at, capacity, false, id);
                return;
            }
            var turn = id != null ? Turn(id, RootId(p), data.CurrentTurnId == null) : null;
            DayPoint day;
            Fact fact;
            var charge = Charge(block, turn, id == null ? null : RootId(p), at, derived, !derived, out day, out fact);
            var legacy = new LegacyEcho { Total = total, Delta = oldTotal != null && total != null && ComparableChange(total,oldTotal) > 0 ?
                Difference(total,oldTotal) : null, Point = new WeakReference(charge), Position = position, Epoch = billingEpoch,
                Usage = block, Turn = turn, Day = day, At = at, Fact = fact };
            latestLegacyEcho = legacy;
            if (total != null && total.Total.HasValue)
            {
                List<LegacyEcho> bucket;
                if (!legacyByEndpoint.TryGetValue(total.Total.Value, out bucket))
                {
                    bucket = new List<LegacyEcho>();
                    legacyByEndpoint.Add(total.Total.Value, bucket);
                }
                bucket.Add(legacy);
                legacyEndpointCount++;
            }
        }

        private RequestPoint Charge(Usage u, TurnPoint turn, string root, DateTime? at, bool derived, bool hasContext,
            out DayPoint day, out Fact fact)
        {
            string id = turn != null ? turn.Id : null;
            var p = new RequestPoint {
                At = at.GetValueOrDefault(), TurnId = id, RootTurnId = turn != null && turn.RootConflict ? null :
                    root ?? (turn == null ? null : turn.RootTurnId),
                ThreadId = data.Id, Sequence = data.Requests+1, TurnSequence = turn == null ? 0 : ++books[turn].NextEvent,
                OwnerTurnSequence = turn == null ? (long?)null : turn.Sequence, ObservedAt = at,
                EvidenceKind = derived ? "delta" : "snapshot", Usage = u.Copy(), Derived = derived, EstimatedContext = false,
                Context = hasContext ? u.Total : null, Capacity = CapacityFor(id)
            };
            fact = new Fact { Selected = turn == null ? null : books[turn].Selected,
                EventNumber = p.Sequence, LocalEventNumber = p.TurnSequence };
            SetSelected(p,fact.Selected); ChangeFact(fact,u,turn,1);
            long index = data.Requests;
            data.Total = Account(data, u, null);
            data.Requests++;
            if (turn != null) AddToTurn(turn, u);
            if (at.HasValue)
            {
                day = AddDay(p);
                data.UsageAt = at;
            }
            else { day = null; Incomplete("部分用量缺少时间戳，无法计入日汇总。"); }
            if (!at.HasValue) data.UsageAt = null;
            data.Last = p;
            Push(samples, p, SampleLimit);
            if (InPage(index, requestPageStart, requestPageSize)) requestPage.Add(p);
            if (hasContext) CaptureContext(u.Total, at, p.Capacity, false, id);
            return p;
        }

        private static bool InPage(long index, long start, int size)
        { return size > 0 && index >= start && index - start < size; }

        private void AddToTurn(TurnPoint turn, Usage u)
        {
            turn.Usage = Account(turn, u, null);
            turn.Requests++;
        }

        private DayPoint AddDay(RequestPoint p)
        {
            var day = DateTime.SpecifyKind(p.At.ToLocalTime().Date, DateTimeKind.Unspecified);
            string key = day.Ticks.ToString(CultureInfo.InvariantCulture) + "\n" + p.Model + "\n" + p.Effort + "\n" + data.Project;
            DayPoint d;
            if (!days.TryGetValue(key, out d))
            {
                d = new DayPoint { Day = day, Model = p.Model, Effort = p.Effort, Project = data.Project };
                days.Add(key, d);
            }
            d.Usage = Account(d, p.Usage, null);
            d.Requests++;
            return d;
        }

        private Usage Account(object owner, Usage add, Usage replace)
        {
            Tally tally;
            if (!aggregates.TryGetValue(owner, out tally))
            {
                tally = new Tally();
                aggregates.Add(owner, tally);
            }
            if (replace != null) tally.Change(replace, -1);
            tally.Change(add, 1);
            return tally.Project();
        }

        private Usage Supplement(ChargeEvidence e, Usage additional)
        {
            var old = e.Usage;
            if (Same(old, additional)) return old;
            var u = new Usage { Input = old.Input ?? additional.Input, Cached = old.Cached ?? additional.Cached,
                Output = old.Output ?? additional.Output, Reasoning = old.Reasoning ?? additional.Reasoning,
                Total = old.Total ?? additional.Total };
            CheckVector(u, false);
            Clear(u,e.Fact.Invalid);
            if (Same(old, u)) return old;
            ReplaceCharge(e,u);
            return u;
        }

        private void ReplaceCharge(ChargeEvidence e, Usage u)
        {
            Usage old = e.Usage;
            ChangeFact(e.Fact,old,e.Turn,-1);
            ChangeFact(e.Fact,u,e.Turn,1);
            e.Usage = u;
            var point = e.Point.Target as RequestPoint;
            if (point != null) point.Usage = u.Copy();
            if (e.Epoch == billingEpoch) data.Total = Account(data, u, old);
            if (e.Turn != null) e.Turn.Usage = Account(e.Turn, u, old);
            if (e.Day != null) e.Day.Usage = Account(e.Day, u, old);
        }

        private void CaptureContext(long? context, DateTime? at, long? capacity, bool estimated, string id)
        {
            if (!context.HasValue || !at.HasValue || !Fresh(at.Value, contextFloorTime, contextFloorOrdinal)) return;
            if (data.ContextAt.HasValue && at < data.ContextAt || id != null && !MaySelect(id)) return;
            data.Context = context;
            data.ContextAt = at;
            data.ContextEstimated = estimated;
            data.Capacity = capacity ?? CapacityFor(id);
            contextGapCode = data.Capacity.HasValue ? null : "context-shape";
            contextFloorTime = null;
            contextFloorOrdinal = null;
            contextModel = data.Model;
            contextTurn = id;
            Push(contextHistory, new ContextPoint { At = at.Value, Tokens = context,
                Capacity = data.Capacity, Estimated = estimated }, SampleLimit);
            composition.CaptureSample();
            if (openCompact != null && !compactAfterUnavailable && !openCompact.After.HasValue && at >= openCompact.At)
            {
                if (compactTurn != id || compactModel != null && data.Model != null && compactModel != data.Model ||
                    compactCapacity.HasValue && data.Capacity.HasValue && compactCapacity != data.Capacity)
                {
                    compactAfterUnavailable = true;
                    return;
                }
                openCompact.After = context;
                openCompact.AfterAt = at;
                openCompact.AfterEstimated = estimated;
            }
        }

        private void CheckContextModel(string model, DateTime? at)
        {
            if (model == null || contextModel == null || model == contextModel || !data.Context.HasValue) return;
            if (activeCapacityTurn == contextTurn) activeCapacity = null;
            ContextGap(at);
        }

        private void ContextGap(DateTime? at)
        {
            if (at.HasValue && (contextHistory.Count == 0 || contextHistory[contextHistory.Count - 1].Tokens.HasValue))
                Push(contextHistory, new ContextPoint { At = at.Value }, SampleLimit);
            contextModel = null;
            contextTurn = null;
            data.Context = null;
            data.ContextAt = null;
            data.ContextEstimated = false;
            data.Capacity = null;
            composition.AwaitSample();
        }

        private void SetCapacity(long? value, string turnId)
        {
            if (turnId != activeCapacityTurn)
            {
                activeCapacity = null;
                activeCapacityTurn = turnId;
            }
            if (!value.HasValue) return;
            activeCapacity = value;
            if (!data.Context.HasValue) data.Capacity = value;
        }

        private long? CapacityFor(string turnId)
        {
            return activeCapacityTurn == turnId ? activeCapacity : null;
        }

        private void Quota(IDictionary<string, object> rate, DateTime? at)
        {
            if (rate == null || !at.HasValue) return;
            var a = Window(J.Obj(rate, "primary"));
            var b = Window(J.Obj(rate, "secondary"));
            if (a == null && b == null) return;
            data.Limits = new LimitPoint { Id = Key(J.Str(rate, "limit_id")), At = at.Value, Primary = a, Secondary = b };
        }

        private static LimitWindow Window(IDictionary<string, object> p)
        {
            if (p == null) return null;
            double? used = J.Real(p, "used_percent");
            long? minutes = J.Num(p, "window_minutes");
            DateTime? reset = J.Unix(J.Num(p, "resets_at"), false);
            if (used < 0) used = null;
            return !used.HasValue && !minutes.HasValue && !reset.HasValue ? null :
                new LimitWindow { Used = used, Minutes = minutes, Reset = reset };
        }

        private void Compact(IDictionary<string, object> p, DateTime? at, int form, string turnId)
        {
            if (!at.HasValue) { MarkCoverageGap(turnId ?? ImplicitTurn()); Incomplete("部分压缩记录缺少时间。"); return; }
            var item = J.Obj(p, "item");
            string ident = Key(J.Str(p, "window_id") ?? J.Str(p, "compaction_response_id") ??
                J.Str(item, "id") ?? J.Str(p, "id"));
            string id = turnId ?? ImplicitTurn();
            string key = form.ToString(CultureInfo.InvariantCulture) + ":" + (ident ?? ((id ?? "") + ":" + Stamp(at)));
            if (!compactsSeen.Add(key)) return;
            // Durable replacement and UI completion use different IDs. In the same turn, before the next
            // model charge, complementary representations refer to the open compaction operation.
            if (openCompact != null && compactTurn == id && compactRequests == data.Requests && (compactForms & form) == 0)
            {
                compactForms |= form;
                var existingTurn = FindTurn(id);
                if (form == 1 && existingTurn != null) RetireControl(existingTurn);
                return;
            }
            string trigger = Key(J.Str(p, "trigger") ?? J.Str(p, "reason") ?? J.Str(item, "trigger"));
            if (trigger != "auto" && trigger != "automatic" && trigger != "manual" && trigger != "token_limit" &&
                trigger != "context_limit" && trigger != "context_length_exceeded") trigger = null;
            var t = id == null ? null : Turn(id,RootId(p),data.CurrentTurnId == null);
            if (t != null) { books[t].Compressions++; books[t].Dirty = true; }
            var point = new CompactPoint { At = at.Value, ThreadId = data.Id, TurnId = id, RootTurnId = t == null ? null : t.RootTurnId,
                Before = data.Context, BeforeAt = data.ContextAt, Trigger = trigger,
                BeforeEstimated = data.ContextEstimated };
            data.Compressions++;
            Push(compactPoints, point, CompactLimit);
            compactTurn = id;
            compactModel = contextModel;
            compactCapacity = data.Capacity;
            compactAfterUnavailable = false;
            compactForms = form;
            compactRequests = data.Requests;
            openCompact = point;
            // Successful replacement retires request-level configuration overrides in the
            // old context window. Await a new durable baseline for this turn.
            if (form == 1 && t != null) RetireControl(t);
            ContextGap(at);
        }

        private void Item(IDictionary<string, object> p, string turnId, DateTime? at)
        {
            var item = J.Obj(p, "item");
            string type = J.Str(item, "type");
            if (type == "ContextCompaction" || type == "contextCompaction" || type == "context_compaction")
            {
                Compact(p, at, 2, turnId);
                return;
            }
            if (type == "UserMessage" || type == "userMessage" || type == "user_message")
            {
                // Unlike a child agent's injected goal, this is evidence of a user turn on a user thread.
                if (data.Kind == "root" && turnId != null) MarkUser(Turn(turnId, null, false), "composer");
                return;
            }
            if (type == "CommandExecution" || type == "commandExecution" || type == "command_execution" ||
                type == "McpToolCall" || type == "mcpToolCall" || type == "mcp_tool_call" ||
                type == "FileChange" || type == "fileChange" || type == "file_change" ||
                type == "WebSearch" || type == "webSearch" || type == "web_search" ||
                type == "CollabAgentToolCall" || type == "collabAgentToolCall" ||
                type == "DynamicToolCall" || type == "dynamicToolCall" ||
                type == "ImageView" || type == "imageView" || type == "Extension")
                CompletedTool(p, item, turnId, at);
        }

        private void CompletedTool(IDictionary<string, object> p, IDictionary<string, object> item, string turnId, DateTime? at)
        {
            string itemId = Key(J.Str(item, "id") ?? J.Str(item, "call_id") ?? J.Str(p, "call_id"));
            string id = (turnId ?? scopeTurn ?? "") + ":" +
                (itemId ?? ((J.Str(item, "type") ?? "tool") + ":" + Stamp(at) + ":" + position.ToString(CultureInfo.InvariantCulture)));
            if (!toolsSeen.Add(id)) return;
            data.ToolCount++;
            long? duration = J.Num(item, "duration_ms") ?? J.Num(item, "durationMs");
            if (!duration.HasValue)
            {
                var d = J.Obj(item, "duration");
                long? secs = J.Num(d, "secs"), nanos = J.Num(d, "nanos");
                if (secs >= 0 && secs <= (long.MaxValue - 999L) / 1000L && nanos >= 0 && nanos < 1000000000)
                    duration = secs.Value * 1000L + nanos.Value / 1000000L;
            }
            if (!duration.HasValue)
            {
                long? started = J.Num(p, "started_at_ms"), finished = J.Num(p, "completed_at_ms");
                if (started.HasValue && finished >= started) duration = finished - started;
            }
            if (duration.HasValue) data.ToolDurationMs = Add(data.ToolDurationMs ?? 0, duration);
            if (J.Str(item, "status") == "failed" || J.Str(item, "status") == "error" ||
                J.Real(item, "exit_code") != null && J.Real(item, "exit_code") != 0 ||
                Equals(J.Get(J.Obj(item, "result"), "isError"), true))
                Error("tool:" + id);
        }

        private void Error(string id)
        { if (errorsSeen.Add(id)) data.Errors++; }

        private TurnPoint Turn(string id, string root, bool select)
        {
            TurnPoint t;
            if (!turns.TryGetValue(id, out t))
            {
                t = new TurnPoint { Id = id, ThreadId = data.Id, Sequence = data.TurnCount+1,
                    RootTurnId = root ?? (data.Kind == "root" ? id : null), Status = "未知" };
                turns.Add(id, t);
                turnOrder.Add(t); books.Add(t,new TurnBook());
                if (InPage(data.TurnCount, turnPageStart, turnPageSize)) turnPage.Add(t);
                data.TurnCount++;
                Push(recentTurns, t, TurnLimit);
            }
            books[t].Dirty = true;
            if (root != null && !t.RootConflict)
            {
                string earlier;
                if (explicitRoots.TryGetValue(id, out earlier) && earlier != root)
                {
                    t.RootConflict = true;
                    t.RootTurnId = null;
                    if (data.CurrentTurnId == id) data.RootTurnId = null;
                    foreach (var p in samples) if (p.TurnId == id) p.RootTurnId = null;
                    foreach (var p in requestPage) if (p.TurnId == id) p.RootTurnId = null;
                    if (t.LastConfirmed != null) t.LastConfirmed.RootTurnId = null;
                    foreach (var c in compactPoints) if (c.TurnId == id) c.RootTurnId = null;
                    Explain("同一轮记录了冲突的根轮次，其根轮次归属不可确定。");
                }
                else
                {
                    explicitRoots[id] = root;
                    if (t.RootTurnId != root)
                    {
                        foreach (var p in samples) if (p.TurnId == id) p.RootTurnId = root;
                        foreach (var p in requestPage) if (p.TurnId == id) p.RootTurnId = root;
                        if (t.LastConfirmed != null) t.LastConfirmed.RootTurnId = root;
                        foreach (var c in compactPoints) if (c.TurnId == id) c.RootTurnId = root;
                    }
                    t.RootTurnId = root;
                }
            }
            if (select && data.CurrentTurnId != id)
            {
                data.ActualModel = null;
                data.ActualEffort = null;
                data.ActualTier = null;
                SetCurrent(t);
            }
            return t;
        }

        private TurnPoint FindTurn(string id)
        {
            TurnPoint turn;
            return id != null && turns.TryGetValue(id, out turn) ? turn : null;
        }

        private void SetCurrent(TurnPoint t)
        {
            data.CurrentTurn = t;
            data.CurrentTurnId = t.Id;
            data.RootTurnId = t.RootTurnId;
            data.Status = t.Status;
        }

        private void MarkUser(TurnPoint t, string trigger)
        {
            if (t.UserInitiated || data.Kind != "root" || t.Trigger != null && !UserTrigger(t.Trigger)) return;
            if (UserTrigger(trigger))
            {
                t.UserInitiated = true;
                books[t].Dirty = true;
                data.UserTurns++;
            }
        }
        private static bool UserTrigger(string trigger)
        { return trigger == "composer" || trigger == "edit_user_message" || trigger == "plan_implementation" ||
            trigger == "plan_feedback" || trigger == "user_message" || trigger == "user"; }

        internal long RequestCount { get { return data.Requests; } }
        internal long TurnCount { get { return data.TurnCount; } }
        internal bool Partial { get { return data.Partial; } }
        internal bool LimitReached { get { return frozen; } }
        internal bool AttributionUncertain { get { return data.AttributionUncertain; } }
        internal string OwnerId { get { return data.Id; } }

        internal SessionData Snapshot()
        {
            var s = data.ShallowCopy();
            if (disputedDuration) s.TotalTurnDurationMs = null;
            s.Total = data.Total.Copy();
            s.Last = data.Last == null ? null : CloneRequest(data.Last);
            s.LastConfirmed = data.LastConfirmed == null ? null : CloneRequest(data.LastConfirmed);
            s.CurrentTurn = data.CurrentTurn == null ? null : PublishedTurn(data.CurrentTurn);
            s.ActualModel = s.CurrentTurn == null ? null : s.CurrentTurn.ActualModel;
            s.ActualEffort = s.CurrentTurn == null ? null : s.CurrentTurn.ActualEffort;
            s.ActualTier = s.CurrentTurn == null ? null : s.CurrentTurn.ActualTier;
            s.Limits = data.Limits == null ? null : new LimitPoint { At = data.Limits.At, Id = data.Limits.Id,
                Primary = CloneWindow(data.Limits.Primary), Secondary = CloneWindow(data.Limits.Secondary) };
            s.Samples = samples.ConvertAll(CloneRequest).ToArray();
            s.Turns = recentTurns.ConvertAll(PublishedTurn).ToArray();
            s.TurnIndex = turnOrder.ConvertAll(PublishedTurn).ToArray();
            s.Stats = sessionMeasures.Publish(sessionGap, gotHeader && !sessionGap && !sessionTimelineGap && !data.AttributionUncertain && !frozen,
                data.Compressions,null);
            decimal endedUserTokens = 0;
            foreach (var t in turns.Values)
            {
                var ts = PublishedTurn(t).Stats;
                s.Stats.ModelChanged |= ts.ModelChanged; s.Stats.EffortChanged |= ts.EffortChanged; s.Stats.TierChanged |= ts.TierChanged;
                s.Stats.RoutingObserved |= ts.RoutingObserved;
                s.Stats.ModelSettingsChanged |= ts.ModelSettingsChanged; s.Stats.EffortSettingsChanged |= ts.EffortSettingsChanged;
                s.Stats.TierSettingsChanged |= ts.TierSettingsChanged;
                if (t.UserInitiated && t.Status == "已完成" && (s.LastCompletedUserTurn == null ||
                    (t.End.HasValue && s.LastCompletedUserTurn.End.HasValue && t.End != s.LastCompletedUserTurn.End ?
                    t.End > s.LastCompletedUserTurn.End : books[t].EndPosition > books[turns[s.LastCompletedUserTurn.Id]].EndPosition)))
                    s.LastCompletedUserTurn = PublishedTurn(t);
                if (!t.UserInitiated || !t.End.HasValue || t.Requests == 0 || !t.Usage.Total.HasValue) continue;
                s.EndedUserTurnsWithUsage++;
                endedUserTokens += t.Usage.Total.Value;
            }
            s.EndedUserTurnTokens = s.EndedUserTurnsWithUsage > 0 && endedUserTokens <= long.MaxValue ?
                (long?)endedUserTokens : null;
            s.ContextHistory = contextHistory.ConvertAll(delegate(ContextPoint p)
            { return new ContextPoint { At = p.At, Tokens = p.Tokens, Capacity = p.Capacity, Estimated = p.Estimated }; }).ToArray();
            s.Compacts = compactPoints.ConvertAll(delegate(CompactPoint p)
            {
                return new CompactPoint { At = p.At, ThreadId = p.ThreadId, TurnId = p.TurnId, RootTurnId = p.RootTurnId, Before = p.Before, After = p.After,
                    BeforeAt = p.BeforeAt, AfterAt = p.AfterAt, Trigger = p.Trigger,
                    BeforeEstimated = p.BeforeEstimated, AfterEstimated = p.AfterEstimated };
            }).ToArray();
            s.Composition = composition.IdentityLimited ? new CompositionRow[0] : composition.Snapshot();
            s.AgentEvidence = agentEvidence.Snapshot();
            s.AgentEvidenceLimited = agentEvidence.Limited;
            var history = new List<DayPoint>(days.Count);
            foreach (var d in days.Values)
                history.Add(new DayPoint { Day = d.Day, Model = d.Model, Effort = d.Effort, Project = d.Project,
                    Requests = d.Requests, Usage = d.Usage.Copy() });
            history.Sort(delegate(DayPoint a, DayPoint b) {
                int cmp = a.Day.CompareTo(b.Day);
                if (cmp == 0) cmp = string.CompareOrdinal(a.Model, b.Model);
                if (cmp == 0) cmp = string.CompareOrdinal(a.Effort, b.Effort);
                return cmp == 0 ? string.CompareOrdinal(a.Project, b.Project) : cmp;
            });
            s.Days = history.ToArray();
            s.Notice = notices.Count > 0 ? string.Join(" ", notices.ToArray()) : null;
            s.UsageCompatibility = billingGap ?? contextGapCode ?? (composition.IdentityLimited ? "log-limit" :
                composition.Incompatible ? "composition-shape" : data.Requests > 0 && !IsFull(s.Total) ? "usage-fields" : null);
            if (s.UsageCompatibility == "usage-unobserved" && (data.Requests > 0 || data.Context.HasValue))
                s.UsageCompatibility = "usage-shape";
            if (billingGap != null)
            {
                HideUnprovenCounters(s);
                s.Partial = true;
            }
            return s;
        }

        private static RequestPoint CloneRequest(RequestPoint p)
        {
            return p.Copy();
        }

        private static LimitWindow CloneWindow(LimitWindow w)
        { return w == null ? null : new LimitWindow { Used = w.Used, Minutes = w.Minutes, Reset = w.Reset }; }


        private static Usage Combine(Usage a, Usage b, long existing)
        {
            if (existing == 0) return b.Copy();
            return new Usage { Input = Add(a.Input, b.Input), Cached = Add(a.Cached, b.Cached),
                Output = Add(a.Output, b.Output), Reasoning = Add(a.Reasoning, b.Reasoning), Total = Add(a.Total, b.Total),
                CachePairIncomplete = a.CachePairIncomplete || b.CachePairIncomplete };
        }

        private static long? Add(long? a, long? b)
        {
            if (!a.HasValue || !b.HasValue || a.Value > long.MaxValue - b.Value) return null;
            return a.Value + b.Value;
        }

        private static bool Same(Usage a, Usage b)
        {
            return a == null || b == null ? a == b : a.Input == b.Input && a.Cached == b.Cached &&
                a.Output == b.Output && a.Reasoning == b.Reasoning && a.Total == b.Total;
        }

        private static bool Differs(long? a, long? b)
        { return a.HasValue && b.HasValue && a != b; }

        private static bool Equivalent(Usage a, Usage b)
        {
            if (a == null || b == null) return false;
            if (Same(a, b)) return true;
            bool enough = a.Total.HasValue && b.Total.HasValue ||
                a.Input.HasValue && b.Input.HasValue && a.Output.HasValue && b.Output.HasValue;
            return enough && !Conflicts(a, b);
        }

        private static bool Conflicts(Usage a, Usage b)
        {
            return Differs(a.Input, b.Input) || Differs(a.Cached, b.Cached) || Differs(a.Output, b.Output) ||
                Differs(a.Reasoning, b.Reasoning) || Differs(a.Total, b.Total);
        }

        // Compare only like-for-like fields. A negative transition invalidates the entire delta.
        private static int ComparableChange(Usage a, Usage b)
        {
            if (a == null || b == null) return 0;
            if (a.Input < b.Input || a.Cached < b.Cached || a.Output < b.Output ||
                a.Reasoning < b.Reasoning || a.Total < b.Total) return -1;
            return Conflicts(a, b) ? 1 : 0;
        }

        private static Usage Difference(Usage a, Usage b)
        {
            var d = new Usage { Input = a.Input - b.Input, Cached = a.Cached - b.Cached, Output = a.Output - b.Output,
                Reasoning = a.Reasoning - b.Reasoning, Total = a.Total - b.Total };
            CheckVector(d, false);
            return d.Any ? d : null;
        }

        private static bool Nonzero(Usage u)
        { return u != null && (u.Input > 0 || u.Cached > 0 || u.Output > 0 || u.Reasoning > 0 || u.Total > 0); }

        private static bool ZeroComponents(Usage u)
        {
            return u != null && u.Rejected == 0 && u.Input == 0 && u.Output == 0 && (!u.Cached.HasValue || u.Cached == 0) &&
                (!u.Reasoning.HasValue || u.Reasoning == 0) && u.Total.HasValue;
        }

        private static string RootId(IDictionary<string, object> p)
        { return Key(J.Str(p, "root_turn_id") ?? J.Str(J.Obj(p, "turn_attribution"), "root_turn_id")); }

        private static bool IsStart(string ev)
        { return ev == "task_started" || ev == "turn_started"; }

        private static DateTime? ProtocolTime(IDictionary<string, object> p, string key)
        {
            long? n = J.Num(p, key);
            return J.Unix(n, n >= 100000000000L) ?? J.Time(J.Str(p, key));
        }

        private static string Field(string s, int limit)
        {
            if (string.IsNullOrWhiteSpace(s) || s.Length > limit) return null;
            for (int i = 0; i < s.Length; i++) if (char.IsControl(s[i])) return null;
            return s;
        }

        private static string PathField(IDictionary<string, object> p, string key)
        { return Field(J.Str(p, key), 2048); }

        private static string Key(string s)
        {
            if (string.IsNullOrWhiteSpace(s) || s.Length > 300 || s == "00000000-0000-0000-0000-000000000000") return null;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (!char.IsLetterOrDigit(c) && c != '-' && c != '_' && c != '.' && c != '/' && c != ':' && c != '@' && c != '+')
                    return null;
            }
            return s;
        }

        private static bool SameId(string a, string b)
        { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
        private static long? Positive(long? n) { return n > 0 ? n : null; }
        private static string Stamp(DateTime? at)
        { return at.HasValue ? at.Value.Ticks.ToString(CultureInfo.InvariantCulture) : "?"; }
        private string NewTurnId() { return "local-" + position.ToString(CultureInfo.InvariantCulture); }
        private void Incomplete(string message) { data.Partial = true; Explain(message); }
        private void Explain(string message) { if (explained.Add(message)) notices.Add(message); }

        private static void Push<T>(List<T> list, T value, int max)
        {
            if (list.Count == max) list.RemoveAt(0);
            list.Add(value);
        }
    }
}
