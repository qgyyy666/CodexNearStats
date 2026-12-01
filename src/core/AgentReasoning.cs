using System;
using System.Collections.Generic;
using System.Linq;

namespace DesktopMonitor
{
    internal sealed class AgentReasoningMember
    {
        internal string Id, ParentId, Relation, State, ConfiguredAstraMaxState, SpawnConfiguredPair;
        internal int Depth;
        internal bool Created, Participating, Completed, ArchiveEligible, RoundMeterAvailable;
        internal SessionData Session;
        internal ReasoningStats Stats, Lifetime;
        internal TurnPoint[] Turns = new TurnPoint[0];
    }

    internal sealed class AgentReasoningReport
    {
        internal ReasoningStats Self, Children, Combined, SessionSelf, SessionChildren, SessionCombined;
        internal AgentReasoningMember[] Members = new AgentReasoningMember[0];
        internal int Created, Participating, Completed, ObservedActive, Closed, UnknownState, Missing, Disputed;
        internal int? Active;
        internal bool Partial, SessionPartial, HasAgentEvidence, HasRoundEvidence;
        internal int ConfiguredMatch, ConfiguredMismatch, ConfiguredUnknown;
        internal int SessionConfiguredMatch, SessionConfiguredMismatch, SessionConfiguredUnknown;
        internal string Coverage, AstraMaxState, SessionAstraMaxState, ConfiguredAstraMaxState, SessionConfiguredAstraMaxState;
    }

    internal static class AgentReasoning
    {
        private const string Match = "已核实一致", Mismatch = "已核实不一致", Unknown = "待核实";
        private const int MaxIndexedTurns = 65536, MaxCallDepth = 128;
        private static readonly AgentEvidencePoint[] NoEvidence = new AgentEvidencePoint[0];
        private static readonly TurnPoint[] NoTurns = new TurnPoint[0];

        private sealed class LocalTurn
        {
            internal string Id, Owner, Root, Declared, Origin;
            internal TurnPoint Turn;
            internal bool Conflict, InScope;
            internal byte Visit;
        }

        private sealed class Attribution
        {
            internal readonly Dictionary<string,LocalTurn> Map = new Dictionary<string,LocalTurn>(StringComparer.Ordinal);
            internal readonly Dictionary<string,List<LocalTurn>> ByOwner = new Dictionary<string,List<LocalTurn>>(StringComparer.Ordinal);
            internal readonly Dictionary<string,List<AgentEvidencePoint>> States = new Dictionary<string,List<AgentEvidencePoint>>(StringComparer.Ordinal);
            internal readonly HashSet<string> Members = new HashSet<string>(StringComparer.Ordinal);
            internal readonly HashSet<string> StateGaps = new HashSet<string>(StringComparer.Ordinal);
            internal bool Limited;
            internal string Anchor, Wanted, WantedGlobal;
            internal bool Global;

            internal Attribution(List<AgentReasoningGraph.Branch> branches, SessionData selected, TurnPoint query)
            {
                Anchor = selected == null ? null : J.Id(selected.Id);
                string queryId = query == null || (query.ThreadId != null && J.Id(query.ThreadId) != Anchor) ? null : LocalId(query.Id);
                Wanted = Anchor == null || queryId == null ? null : Key(Anchor, queryId);
                foreach (var row in branches)
                {
                    string id = row.Node.Id;
                    Members.Add(id);
                    SessionData s = row.Node.Session;
                    if (s == null || row.Node.Duplicate) continue;
                    var records = new List<LocalTurn>(); ByOwner[id] = records;
                    foreach (var t in TurnRows(s))
                    {
                        if (t.ThreadId != null && J.Id(t.ThreadId) != id) { Limited = true; continue; }
                        string local = LocalId(t.Id);
                        if (local == null) { Limited = true; continue; }
                        string key = Key(id, local);
                        LocalTurn before;
                        string declared = LocalId(t.RootTurnId);
                        bool invalid = t.RootTurnId != null && declared == null;
                        if (t.RootTurnId == null && s.Kind == "root" && s.ParentId == null) declared = local;
                        string root = J.Id(declared);
                        if (Map.TryGetValue(key, out before))
                        {
                            before.Conflict |= invalid || t.RootConflict || (declared != null && before.Declared != null && declared != before.Declared);
                            continue;
                        }
                        if (Map.Count >= MaxIndexedTurns) { Limited = true; break; }
                        var record = new LocalTurn { Owner = id, Id = local, Root = root, Declared = declared, Turn = t, Conflict = t.RootConflict || invalid };
                        Map.Add(key, record); records.Add(record);
                    }
                    if (s.TurnCount > records.Count) Limited = true;
                }
                LocalTurn anchor;
                if (Wanted != null && Map.TryGetValue(Wanted, out anchor) && !anchor.Conflict && !query.RootConflict)
                {
                    // Only a top-level selected turn uniquely identifies a global root. Two turns in
                    // the selected child can share the same upstream root_turn_id.
                    Global = selected.Kind == "root" && selected.ParentId == null && AgentReasoningGraph.RootOf(selected) == Anchor;
                    WantedGlobal = Global ? J.Id(anchor.Id) : anchor.Root;
                    if (Global && anchor.Declared != null && anchor.Declared != anchor.Id)
                    { anchor.Conflict = true; Limited = true; Global = false; WantedGlobal = null; }
                    else anchor.InScope = true;
                }
                else if (query != null) Limited = true;
                foreach (var row in branches)
                {
                    var owner = row.Node;
                    if (owner.Session == null || owner.Duplicate) continue;
                    foreach (var e in owner.Session.AgentEvidence ?? NoEvidence)
                    {
                        if (e == null || J.Id(e.ParentId) != owner.Id) continue;
                        string child = J.Id(e.ChildId);
                        if (child == null || child == Anchor || !Members.Contains(child)) continue;
                        if (owner.Session.AgentEvidenceLimited || !owner.Session.Loaded || owner.Session.Skipped > 0)
                            StateGaps.Add(child);
                        if (e.State != null || e.Kind == "interacted")
                        {
                            List<AgentEvidencePoint> events;
                            if (!States.TryGetValue(child, out events)) States[child] = events = new List<AgentEvidencePoint>();
                            events.Add(e);
                        }
                        string childTurn = J.Id(e.ChildTurnId), parentTurn = LocalId(e.ParentTurnId);
                        if (e.Kind != "completed" || childTurn == null || parentTurn == null) continue;
                        LocalTurn record;
                        if (!Map.TryGetValue(Key(child, childTurn), out record)) continue;
                        string origin = Key(owner.Id, parentTurn);
                        if (record.Origin != null && record.Origin != origin) record.Conflict = true;
                        record.Origin = origin;
                    }
                }
                foreach (LocalTurn record in Map.Values) Resolve(record, 0);
            }

            private void Resolve(LocalTurn record, int depth)
            {
                if (record.Visit == 2) return;
                if (record.Visit == 1 || depth > MaxCallDepth) { record.Conflict = true; Limited = true; return; }
                record.Visit = 1;
                LocalTurn source;
                if (record.Origin != null && Map.TryGetValue(record.Origin, out source))
                {
                    Resolve(source, depth + 1);
                    if (source.Conflict || (record.Declared != null && source.Declared != null && record.Declared != source.Declared))
                        record.Conflict = true;
                    else
                    {
                        record.Root = record.Root ?? source.Root;
                        record.Declared = record.Declared ?? source.Declared;
                        if (source.InScope) record.InScope = true;
                    }
                }
                if (record.Owner != Anchor && Global && WantedGlobal != null && record.Root == WantedGlobal) record.InScope = true;
                if (record.Conflict) { record.InScope = false; Limited = true; }
                record.Visit = 2;
            }

            internal bool InScope(string owner, string turn)
            {
                string id = LocalId(turn);
                LocalTurn row;
                return id != null && Map.TryGetValue(Key(owner, id), out row) && row.InScope && !row.Conflict;
            }
        }

        private static IEnumerable<TurnPoint> TurnRows(SessionData session)
        {
            var turns = session.TurnIndex != null && session.TurnIndex.Length > 0 ? session.TurnIndex : session.Turns;
            foreach (TurnPoint turn in turns ?? NoTurns) if (turn != null) yield return turn;
            if (session.CurrentTurn != null) yield return session.CurrentTurn;
        }

        private static string LocalId(string id)
        {
            if (String.IsNullOrEmpty(id) || id.Length > 300 || id == "unknown" || id == "null" || id == Guid.Empty.ToString("D")) return null;
            for (int i = 0; i < id.Length; i++)
                if (!Char.IsLetterOrDigit(id[i]) && "-_.:/@+".IndexOf(id[i]) < 0) return null;
            return J.Id(id) ?? id;
        }

        private static string Key(string owner, string turn) { return owner + "|" + turn; }

        private static string Configured(IEnumerable<TurnPoint> turns)
        {
            bool any = false, unknown = false;
            foreach (var turn in turns)
            {
                string pair = turn == null ? null : turn.ConfiguredPairState;
                if (pair == "mismatch" || pair == "mixed") return Mismatch;
                if (pair == "match") any = true;
                else unknown = true;
            }
            return any && !unknown ? Match : Unknown;
        }

        private static void AddConfiguration(string state, ref int yes, ref int no, ref int missing)
        {
            if (state == Match) yes++;
            else if (state == Mismatch) no++;
            else missing++;
        }

        private static string ConfigurationState(int yes, int no, int missing, bool partial)
        { return no > 0 ? Mismatch : yes > 0 && missing == 0 && !partial ? Match : Unknown; }

        private static string Actual(ReasoningStats stats, bool partial)
        {
            if (stats == null) return Unknown;
            if (stats.MismatchAstraMaxRequests > 0) return Mismatch;
            return !partial && !stats.CoverageGap && stats.LegacyEvents == 0 && stats.ConfirmedRequests > 0 &&
                stats.AstraMaxRequests == stats.ConfirmedRequests && stats.ActualPairRequests == stats.ConfirmedRequests ? Match : Unknown;
        }

        private static bool HasActualReceipts(TurnPoint t)
        {
            return t != null && t.Stats != null && t.Stats.ConfirmedRequests > 0;
        }

        internal static bool MeterAvailable(SessionData s)
        {
            if (s == null || !s.Loaded || s.AmbiguousSource) return false;
            switch (s.UsageCompatibility)
            {
                case null: case "usage-fields": case "usage-conflict": case "context-shape": case "composition-shape":
                    return true;
                default: return false;
            }
        }

        internal static bool TurnMeterAvailable(SessionData s, TurnPoint t)
        {
            if (s == null || t == null || !s.Loaded || s.AmbiguousSource) return false;
            if (t.ThreadId != null && J.Id(t.ThreadId) != J.Id(s.Id)) return false;
            if (MeterAvailable(s)) return true;
            // An unreadable later row withdraws the running totals. A different, already ended
            // owned turn can still have an intact receipt ledger; retain only that local scope.
            if (s.UsageCompatibility != "log-row" && s.UsageCompatibility != "usage-shape" &&
                s.UsageCompatibility != "log-incomplete-line" && s.UsageCompatibility != "log-limit") return false;
            return J.Id(t.ThreadId) != null && LocalId(t.Id) != null && LocalId(s.CurrentTurnId) != null &&
                LocalId(t.Id) != LocalId(s.CurrentTurnId) && t.End.HasValue && !t.RootConflict && t.Stats != null &&
                !t.Stats.CoverageGap && t.Stats.ConfirmedRequests > 0;
        }

        private static bool SettingsScopeGap(SessionData s)
        {
            if (s == null || !s.Loaded || s.AmbiguousSource || s.AgentEvidenceLimited || s.Skipped > 0) return true;
            switch (s.UsageCompatibility)
            {
                case null: case "usage-fields": case "usage-conflict": case "context-shape":
                case "composition-shape": case "usage-unobserved": return false;
                default: return true;
            }
        }

        private static string CurrentState(AgentReasoningMember member, Attribution a)
        {
            var session = member.Session;
            var current = session == null ? null : session.CurrentTurn;
            string own = null;
            bool complete = !SettingsScopeGap(session);
            bool localShutdown = complete && session.AgentLineage != null && session.AgentLineage.ShutdownAfterTurnCount.HasValue &&
                session.AgentLineage.ShutdownAfterTurnCount >= session.TurnCount;
            if (complete && current != null && !current.RootConflict)
            {
                switch (current.Status)
                {
                    case "执行中": if (current.Start.HasValue && !current.End.HasValue) own = "running"; break;
                    case "已完成": own = "idle"; break;
                    case "已中止": own = "interrupted"; break;
                    case "失败": own = "failed"; break;
                }
            }
            List<AgentEvidencePoint> events;
            AgentEvidencePoint last = null;
            long correlatedCompletion = 0;
            if (a.States.TryGetValue(member.Id, out events) && !a.StateGaps.Contains(member.Id))
            {
                // Event order is meaningful only within one writer. Interactions routed via a
                // sibling can prove participation but cannot order the owner's close or restart.
                foreach (var e in events)
                {
                    if (J.Id(e.ParentId) != member.ParentId) continue;
                    if (e.Kind == "completed" && e.ChildTurnId != null && current != null && e.ChildTurnId == J.Id(current.Id))
                        correlatedCompletion = Math.Max(correlatedCompletion, e.Order);
                    if (last != null && e.Kind == "created" && last.Kind != "created") continue;
                    if (last == null || last.Kind == "created" && e.Kind != "created" || e.Order > last.Order) last = e;
                }
            }
            if (last != null && last.State == "closed") return "已关闭";
            if (localShutdown) return last != null && last.Kind != "created" && last.State == "running" ? "未知" : "已关闭";
            string state = own;
            if (state == null && last != null) state = last.State;
            // A completion names the exact child turn. A later running/follow-up report by
            // that same parent writer supersedes its receipt for this completed child turn.
            // Without such ordering, incompatible terminal/running reports remain unresolved.
            if (last != null && correlatedCompletion > 0 && last.Order > correlatedCompletion) state = last.State;
            else if (last != null && own != null && own != "running" && last.State == "running" && last.Kind != "created") state = null;
            else if (own == "running" && last != null && last.State == "idle")
            {
                if (last.ChildTurnId == J.Id(current.Id)) state = "idle";
                else if (last.ChildTurnId == null) state = null;
            }
            if (!complete && state == "running") state = null;
            switch (state)
            {
                case "running": return "执行中";
                case "idle": return "已完成";
                case "closed": return "已关闭";
                case "interrupted": return "已中止";
                case "failed": return "失败";
                case "pending": return "等待启动";
                default: return "未知";
            }
        }

        internal static AgentReasoningReport Build(MonitorFrame frame, SessionData selected, TurnPoint turn)
        {
            var graph = AgentReasoningGraph.For(frame, selected);
            var family = graph.Descendants(selected == null ? null : selected.Id);
            var attribution = new Attribution(family.Branches, selected, turn);
            var report = new AgentReasoningReport { Disputed = family.Disputed, SessionSelf = MeterAvailable(selected) ? selected.Stats : null };
            report.SessionPartial = family.Limited || selected == null || frame == null || frame.ReaderStopped;
            bool settingsScopeGap = report.SessionPartial;
            bool actualLifeGap = false, actualRoundGap = false;
            bool ambiguousSelf = false;
            var rows = new List<AgentReasoningMember>();
            var byId = new Dictionary<string,AgentReasoningMember>(StringComparer.Ordinal);
            bool unknownRound = false;
            foreach (var branch in family.Branches)
            {
                var node = branch.Node;
                SessionData s = node.Session;
                bool verified = s != null && (s.Loaded || s.AgentLineage != null || s.Kind == "subagent" || s.Kind == "root");
                if (s == null || !s.Loaded) report.Missing++;
                report.SessionPartial |= !MeterAvailable(s) || s.Partial || s.AttributionUncertain || s.AgentEvidenceLimited;
                settingsScopeGap |= node.Duplicate || SettingsScopeGap(s);
                List<LocalTurn> represented;
                if (!attribution.ByOwner.TryGetValue(node.Id, out represented) || represented.Count == 0 ||
                    represented.Any(t => !HasActualReceipts(t.Turn)) || (s != null && s.TurnCount > represented.Count))
                    actualLifeGap = true;
                if (branch.Depth == 0)
                {
                    ambiguousSelf = node.Duplicate;
                    if (ambiguousSelf) report.SessionSelf = null;
                    continue;
                }
                var member = new AgentReasoningMember { Id = node.Id, ParentId = node.Parent, Depth = branch.Depth,
                    Session = verified ? s : null, Lifetime = !node.Duplicate && MeterAvailable(s) ? s.Stats : null,
                    ArchiveEligible = !node.Duplicate && s != null && s.Loaded && !s.AmbiguousSource,
                    Relation = node.HeaderParent ? "直接父线程标识" : "明确创建回执" };
                List<LocalTurn> locals;
                if (attribution.ByOwner.TryGetValue(node.Id, out locals))
                {
                    member.Turns = locals.Where(t => t.InScope).Select(t => t.Turn).ToArray();
                    foreach (var t in locals)
                    {
                        bool knownOther = attribution.WantedGlobal != null && t.Root != null && t.Root != attribution.WantedGlobal;
                        if (turn != null && !t.InScope && !knownOther && (!attribution.Global || t.Root == null || t.Conflict))
                            unknownRound = true;
                    }
                }
                member.Participating = member.Turns.Length != 0;
                member.Completed = member.Turns.Any(t => t.Status == "已完成");
                if (!node.Duplicate)
                    member.Stats = Combine(member.Turns.Where(t => TurnMeterAvailable(s, t)).Select(t => t.Stats));
                member.RoundMeterAvailable = member.Stats != null;
                member.State = CurrentState(member, attribution);
                if (member.State == "执行中") report.ObservedActive++;
                if (member.State == "已关闭") report.Closed++;
                if (member.State == "未知") report.UnknownState++;
                byId.Add(node.Id, member); rows.Add(member);
            }
            foreach (var branch in family.Branches)
            {
                var owner = branch.Node;
                if (owner.Session == null || owner.Duplicate) continue;
                foreach (var e in owner.Session.AgentEvidence ?? NoEvidence)
                {
                    if (e == null || J.Id(e.ParentId) != owner.Id || e.Kind == "status") continue;
                    string id = J.Id(e.ChildId);
                    if (id == null || id == attribution.Anchor) continue;
                    AgentReasoningMember member;
                    if (!byId.TryGetValue(id, out member))
                    {
                        // A directed call can reach a sibling or an ancestor. It must first have a
                        // proven place under this selection before it contributes a row or usage.
                        if (selected != null && selected.Kind == "root" && selected.ParentId == null)
                        {
                            report.SessionPartial = true;
                            settingsScopeGap = true;
                            if (attribution.InScope(owner.Id, e.ParentTurnId)) unknownRound = true;
                        }
                        continue;
                    }
                    if (e.Kind == "created" && owner.Id == member.ParentId) member.SpawnConfiguredPair = e.ConfiguredPair;
                    if (!attribution.InScope(owner.Id, e.ParentTurnId)) continue;
                    if (e.Kind == "created" && owner.Id == member.ParentId) member.Created = true;
                    if (e.Kind == "interacted" || e.Kind == "completed" || e.Kind == "interrupted") member.Participating = true;
                    if (e.Kind == "completed") member.Completed = true;
                }
            }
            report.Members = rows.ToArray();
            report.HasAgentEvidence = rows.Count > 0;
            foreach (var m in rows)
            {
                if (m.Created) report.Created++;
                if (m.Participating) report.Participating++;
                if (m.Completed) report.Completed++;
                m.ConfiguredAstraMaxState = m.Session != null && !m.Session.AmbiguousSource && m.ArchiveEligible ? Configured(m.Turns) : Unknown;
                if (m.Created || m.Participating)
                {
                    AddConfiguration(m.ConfiguredAstraMaxState, ref report.ConfiguredMatch, ref report.ConfiguredMismatch, ref report.ConfiguredUnknown);
                    if (m.Turns.Length == 0) unknownRound = true;
                    if (m.Turns.Length == 0 || !m.RoundMeterAvailable || m.Turns.Any(t => !HasActualReceipts(t))) actualRoundGap = true;
                }
                var current = m.Session == null ? null : m.Session.CurrentTurn;
                AddConfiguration(m.ArchiveEligible ? Configured(new[] { current }) : Unknown, ref report.SessionConfiguredMatch,
                    ref report.SessionConfiguredMismatch, ref report.SessionConfiguredUnknown);
            }
            LocalTurn self;
            if (!ambiguousSelf && attribution.Wanted != null && attribution.Map.TryGetValue(attribution.Wanted, out self))
            {
                // Scope conflicts only prevent attribution to other threads. This turn's own usage
                // remains available under its owner's local id.
                if (TurnMeterAvailable(selected, self.Turn)) report.Self = self.Turn.Stats;
                AddConfiguration(Configured(new[] { self.Turn }), ref report.ConfiguredMatch, ref report.ConfiguredMismatch, ref report.ConfiguredUnknown);
            }
            AddConfiguration(!ambiguousSelf ? Configured(new[] { selected == null ? null : selected.CurrentTurn }) : Unknown, ref report.SessionConfiguredMatch,
                ref report.SessionConfiguredMismatch, ref report.SessionConfiguredUnknown);
            report.HasRoundEvidence = report.Created > 0 || report.Participating > 0;
            report.Partial = report.SessionPartial || attribution.Limited || unknownRound || turn == null;
            report.Children = Combine(rows.Select(m => m.Stats));
            report.Combined = Combine(new[] { report.Self, report.Children });
            report.SessionChildren = Combine(rows.Select(m => m.Lifetime));
            report.SessionCombined = Combine(new[] { report.SessionSelf, report.SessionChildren });
            report.AstraMaxState = Actual(report.Combined, report.Partial || actualRoundGap || report.Self == null || report.Self.ConfirmedRequests == 0);
            report.SessionAstraMaxState = Actual(report.SessionCombined, report.SessionPartial || actualLifeGap);
            report.ConfiguredAstraMaxState = ConfigurationState(report.ConfiguredMatch, report.ConfiguredMismatch, report.ConfiguredUnknown,
                settingsScopeGap || attribution.Limited || unknownRound || turn == null);
            report.SessionConfiguredAstraMaxState = ConfigurationState(report.SessionConfiguredMatch, report.SessionConfiguredMismatch,
                report.SessionConfiguredUnknown, settingsScopeGap);
            if (report.HasAgentEvidence && !settingsScopeGap && report.UnknownState == 0 && frame != null && !frame.Paused)
                report.Active = report.ObservedActive;
            report.Coverage = "已核实关联 " + rows.Count + " 个子智能体";
            if (report.Missing > 0) report.Coverage += "，" + report.Missing + " 份日志未读完或缺失";
            if (report.Disputed > 0) report.Coverage += "，" + report.Disputed + " 处父链或根线程冲突";
            if (turn != null && (attribution.Limited || unknownRound)) report.Coverage += "，部分子轮归属待核实";
            if (report.SessionPartial) report.Coverage += "，会话仅含已观测小计";
            return report;
        }

        private static ReasoningStats Combine(IEnumerable<ReasoningStats> parts)
        {
            var available = parts.Where(s => s != null).ToArray();
            return available.Length == 0 ? null : ReasoningStats.Combine(available);
        }
    }
}
