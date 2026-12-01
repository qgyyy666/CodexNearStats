using System;
using System.Collections;
using System.Collections.Generic;

namespace DesktopMonitor
{
    public sealed class AgentLineage
    {
        public string RootId, OtherParentId;
        public bool ParentConflict, RootConflict, UserThread, InternalThread;
        internal long? ShutdownAfterTurnCount;
        internal AgentLineage Copy() { return (AgentLineage)MemberwiseClone(); }
    }

    // ParentId is the thread which owns the event. Only a created point establishes a parent/child edge.
    public sealed class AgentEvidencePoint
    {
        public string ParentId, ParentTurnId, ChildId, Kind;
        public DateTime At;
        // Only typed status and the UUID in the writer's completion receipt are retained.
        internal string ChildTurnId, State, ConfiguredPair;
        internal long Order;

        internal AgentEvidencePoint Copy() { return (AgentEvidencePoint)MemberwiseClone(); }
    }

    // Receives event_msg payloads after the reducer has checked the physical rollout's inherited prefix.
    // Each entry is one child's evidence for a kind in a turn, not a count of tool calls or messages.
    internal sealed class AgentEvidenceProjector
    {
        internal const int Capacity = 1024;
        private const string EmptyId = "00000000-0000-0000-0000-000000000000";
        private readonly Dictionary<string, AgentEvidencePoint> points =
            new Dictionary<string, AgentEvidencePoint>(StringComparer.Ordinal);
        private readonly Dictionary<string,string> stateReceipts = new Dictionary<string,string>(StringComparer.Ordinal);
        private readonly Dictionary<string,string> creationCalls = new Dictionary<string,string>(StringComparer.Ordinal);
        private readonly HashSet<string> disputedChildren = new HashSet<string>(StringComparer.Ordinal);
        private long order;
        private SessionData session;
        internal int GraphRevision { get; private set; }

        internal bool Limited { get; private set; }

        internal void ObserveHeader(SessionData data, IDictionary<string, object> header)
        {
            session = data;
            var spawn = J.Obj(J.Obj(J.Obj(header, "source"), "subagent"), "thread_spawn");
            object top = J.Get(header, "parent_thread_id"), nested = J.Get(spawn, "parent_thread_id"), root = J.Get(header, "session_id");
            string a = J.Id(top as string), b = J.Id(nested as string), id = J.Id(data.Id);
            string source = J.Str(header, "thread_source");
            data.AgentLineage = new AgentLineage {
                RootId = J.Id(root as string), OtherParentId = a != null && a != b ? b : null,
                ParentConflict = (top != null && a == null) || (nested != null && b == null) ||
                    (a != null && b != null && a != b) || (id != null && (a == id || b == id)),
                RootConflict = root != null && J.Id(root as string) == null,
                UserThread = source == "user" || source == "agent_created_thread" ||
                    (spawn == null && source != "subagent" && Equals(J.Get(header,"attached_thread"), true)),
                InternalThread = source == "guardian_review" || source == "memory_consolidation" || data.Kind == "guardian" ||
                    (source != null && source != "user" && source != "agent_created_thread" && source != "subagent" && spawn == null)
            };
            data.ParentId = a ?? b;
            GraphRevision++;
        }

        internal void Observe(string ownerId, IDictionary<string, object> eventPayload, DateTime? observedAt)
        {
            string ev = J.Str(eventPayload, "type");
            if (ev == "shutdown_complete" && session != null && session.AgentLineage != null)
            {
                // Reducer.Belongs has already checked inherited history and any explicit thread id.
                var next = session.AgentLineage.Copy();
                next.ShutdownAfterTurnCount = session.TurnCount;
                session.AgentLineage = next;
            }
            if (ev != "item_completed") return;
            var item = J.Obj(eventPayload, "item");
            string itemType = J.Str(item, "type");
            if (itemType != "SubAgentActivity" && itemType != "CollabAgentToolCall") return;

            string parent = ThreadId(ownerId);
            string turn = TurnId(J.Str(eventPayload, "turn_id"));
            if (parent == null || parent != ThreadId(J.Str(eventPayload, "thread_id")) || turn == null) return;

            long? completed = J.Num(eventPayload, "completed_at_ms");
            DateTime? at = (completed > 0 ? J.Unix(completed, true) : null) ?? observedAt;
            DateTime utc = !at.HasValue ? DateTime.MinValue : at.Value.Kind == DateTimeKind.Local ? at.Value.ToUniversalTime() : DateTime.SpecifyKind(at.Value, DateTimeKind.Utc);
            string child, kind, local = null, state = null, configured = null;
            // Ignore item mirrors reappearing after a later close or resume. The local item's
            // bounded protocol ID is used only in this writer for state order.
            string eventId = TurnId(J.Str(item, "id"));
            if (itemType == "SubAgentActivity")
            {
                if (J.Get(item, "sender_thread_id") != null && ThreadId(J.Str(item, "sender_thread_id")) != parent) return;
                child = ThreadId(J.Str(item, "agent_thread_id"));
                // In the checked writer, started is emitted only after spawn returns the new thread ID.
                switch (J.Str(item, "kind"))
                {
                    case "started": kind = "created"; configured = Configuration(item); break;
                    case "completed":
                        kind = "completed"; state = "idle";
                        string receipt = J.Str(item, "id");
                        const string prefix = "subagent-completed-";
                        if (receipt != null && receipt.StartsWith(prefix, StringComparison.Ordinal))
                            local = J.Id(receipt.Substring(prefix.Length));
                        break;
                    case "interacted": kind = "interacted"; break;
                    case "interrupted": kind = "interrupted"; state = "interrupted"; break;
                    default: return;
                }
            }
            else
            {
                if (J.Str(item, "status") != "completed" ||
                    ThreadId(J.Str(item, "sender_thread_id")) != parent) return;
                var receivers = J.Get(item, "receiver_thread_ids") as IList;
                if (receivers == null || receivers.Count == 0 || receivers.Count > Capacity) return;
                string tool = J.Str(item, "tool");
                if (tool != "spawn_agent")
                {
                    bool interaction = tool == "send_input" || tool == "send_message" || tool == "followup_task";
                    if (!interaction && tool != "resume_agent" && tool != "interrupt_agent" && tool != "close_agent" &&
                        tool != "wait" && tool != "list_agents") return;
                    if (tool != "list_agents" && tool != "wait" && receivers.Count != 1) return;
                    foreach (object receiver in receivers)
                    {
                        child = ThreadId(receiver as string);
                        if (child == null || child == parent) continue;
                        var states = J.Obj(item, "agents_states");
                        string reported = Status(J.Get(states, receiver as string) ?? J.Get(states, child));
                        if (tool == "close_agent") reported = "closed"; // reported state in that item is the pre-close state.
                        if (tool == "resume_agent" && (reported == null || reported == "closed")) reported = "unknown";
                        if (tool == "interrupt_agent") reported = "interrupted";
                        if (interaction || tool == "interrupt_agent" || reported != null)
                            Record(parent, turn, child, interaction ? "interacted" : tool == "interrupt_agent" ? "interrupted" : "status",
                                utc, null, reported, null, eventId == null ? null : tool + "|" + eventId);
                    }
                    return;
                }
                if (receivers.Count != 1) return;
                child = ThreadId(receivers[0] as string);
                kind = "created";
                if (child != null)
                {
                    var states = J.Obj(item, "agents_states");
                    state = Status(J.Get(states, receivers[0] as string) ?? J.Get(states, child));
                }
                configured = Configuration(item);
            }
            if (child == null || child == parent) return;
            if (kind == "created" && !CreationAgrees(parent, turn, child, eventId)) return;
            Record(parent, turn, child, kind, utc, local, state, configured,
                eventId == null ? null : itemType + "|" + eventId);
        }

        private bool CreationAgrees(string parent, string turn, string child, string call)
        {
            if (disputedChildren.Contains(child)) return false;
            if (call == null) return true;
            string key = parent + "|" + turn + "|" + call;
            string previous;
            if (creationCalls.TryGetValue(key, out previous))
            {
                if (previous == child) return true;
                // Both typed mirrors of a successful spawn must identify the same new thread.
                // Child-header ancestry remains independently usable by the graph.
                if (disputedChildren.Count >= Capacity) { Limited = true; return false; }
                disputedChildren.Add(previous); disputedChildren.Add(child);
                points.Remove(parent + "|" + previous + "|created");
                points.Remove(parent + "|" + child + "|created");
                Limited = true; GraphRevision++; return false;
            }
            if (creationCalls.Count >= Capacity * 2) { Limited = true; return false; }
            creationCalls.Add(key,child);
            return true;
        }

        private static string Configuration(IDictionary<string,object> item)
        {
            string model = J.Str(item, "model"), effort = J.Str(item, "reasoning_effort");
            if (String.IsNullOrEmpty(model) || String.IsNullOrEmpty(effort)) return null;
            return model == "gpt-6.2-astra" && effort == "max" ? "match" : "mismatch";
        }

        private static string Status(object value)
        {
            var fields = J.Map(value);
            if (fields != null && fields.Count == 1)
            {
                if (fields.ContainsKey("completed") && (fields["completed"] == null || fields["completed"] is string)) return "idle";
                if (fields.ContainsKey("errored") && fields["errored"] is string) return "failed";
            }
            switch (value as string)
            {
                case "running": return "running";
                case "pending_init": return "pending";
                case "interrupted": return "interrupted";
                case "shutdown": return "closed";
                case "not_found": return "unknown";
                default: return null;
            }
        }

        private static string ThreadId(string value)
        {
            string id = J.Id(value);
            return id == EmptyId ? null : id;
        }

        private static string TurnId(string value)
        {
            // ThreadId is a UUID in the protocol. A turn ID is an opaque string, including in older files.
            if (string.IsNullOrEmpty(value) || value.Length > 300 || value == EmptyId) return null;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (!char.IsLetterOrDigit(c) && c != '-' && c != '_' && c != '.' && c != ':' && c != '/' && c != '@' && c != '+')
                    return null;
            }
            return J.Id(value) ?? value;
        }

        private void Record(string parent, string turn, string child, string kind, DateTime at, string local, string state, string configured, string eventId)
        {
            bool created = kind == "created";
            string key = parent + "|" + child + "|" + kind + (created ? "" : "|" + turn) + (local == null ? "" : "|" + local);
            if (state != null || kind == "interacted")
            {
                string receipt = eventId == null ? null : key + "|" + turn + "|" + eventId;
                string priorState;
                if (receipt != null && stateReceipts.TryGetValue(receipt, out priorState))
                { if (priorState != state) Limited = true; return; }
                if (receipt != null && stateReceipts.Count < Capacity * 4) stateReceipts.Add(receipt, state);
                else if (receipt != null) { Limited = true; state = null; }
            }
            AgentEvidencePoint previous;
            if (points.TryGetValue(key, out previous))
            {
                // A child can be created once. Conflicting turns disqualify both attributions across later replays.
                if (created && previous.ParentTurnId != turn)
                {
                    if (previous.ParentTurnId != null)
                    {
                        previous.ParentTurnId = null; previous.Kind = "parent"; previous.State = previous.ConfiguredPair = null;
                        Limited = true; GraphRevision++;
                    }
                    return;
                }
                if (at != DateTime.MinValue && (previous.At == DateTime.MinValue || (created ? at < previous.At : at > previous.At))) previous.At = at;
                if (configured != null) previous.ConfiguredPair = previous.ConfiguredPair == null || previous.ConfiguredPair == configured ? configured : "mixed";
                if (state != null || kind == "interacted") { previous.State = state; previous.Order = ++order; }
                return;
            }
            if (points.Count >= Capacity) { Limited = true; return; }
            points.Add(key, new AgentEvidencePoint { ParentId = parent, ParentTurnId = turn, ChildId = child,
                Kind = kind, At = at, ChildTurnId = local, State = state, ConfiguredPair = configured, Order = ++order });
            if (created) GraphRevision++;
        }

        internal AgentEvidencePoint[] Snapshot()
        {
            var copy = new List<AgentEvidencePoint>(points.Count);
            foreach (var point in points.Values) if (point != null) copy.Add(point.Copy());
            return copy.ToArray();
        }
    }
}
