using System;
using System.Collections.Generic;

namespace DesktopMonitor
{
    internal sealed partial class Reducer
    {
        private const UsageFields AllCounters = UsageFields.Input | UsageFields.Cached | UsageFields.Output |
            UsageFields.Reasoning | UsageFields.Total;
        private string billingGap, contextGapCode;
        private UsageFields blockedCounters;
        private bool legacyDiscontinuous, ownerUnresolved;
        private int billingEpoch;
        private Usage lastThreadTotal;
        private long lastBillingGapPosition = -1, lastContextGapPosition = -1;
        private DateTime? billingFloorTime, contextFloorTime;
        private long? currentOrdinal, greatestOrdinal, billingFloorOrdinal, contextFloorOrdinal;

        // First-party EventMsg variants and their historical wire aliases. A notification is
        // allowed to carry optional tool metadata; only token_count owns the usage projection.
        private static readonly HashSet<string> KnownEvents = new HashSet<string>((
            "agent_message agent_message_content_delta agent_reasoning agent_reasoning_raw_content agent_reasoning_section_break " +
            "apply_patch_approval_request auth_recovery_completed auth_recovery_started collab_agent_interaction_begin collab_agent_interaction_end " +
            "collab_agent_spawn_begin collab_agent_spawn_end collab_close_begin collab_close_end collab_resume_begin collab_resume_end " +
            "collab_waiting_begin collab_waiting_end context_compacted deprecation_notice dynamic_tool_call_request dynamic_tool_call_response " +
            "elicitation_abandoned elicitation_request entered_review_mode environment_connected environment_disconnected error exec_approval_request " +
            "exec_command_begin exec_command_end exec_command_output_delta exited_review_mode guardian_assessment guardian_warning hook_completed " +
            "hook_started image_generation_begin image_generation_end item_completed item_started mcp_startup_complete mcp_startup_update " +
            "mcp_tool_call_begin mcp_tool_call_end model_reroute model_rerouted model_verification network_approval_resolved patch_apply_begin " +
            "patch_apply_end patch_apply_updated plan_delta plan_update raw_response_completed raw_response_item realtime_conversation_closed " +
            "realtime_conversation_list_voices_response realtime_conversation_realtime realtime_conversation_sdp realtime_conversation_started " +
            "reasoning_content_delta reasoning_raw_content_delta request_permissions request_user_input safety_buffering session_configured " +
            "shutdown_complete stream_error sub_agent_activity terminal_interaction thread_goal_updated thread_name_updated thread_queue_changed " +
            "thread_rolled_back thread_settings_applied task_started task_complete turn_aborted turn_complete turn_completed turn_diff " +
            "turn_moderation_metadata turn_started user_message view_image_tool_call warning web_search_begin web_search_end").Split(' '), StringComparer.Ordinal);
        private static readonly HashSet<string> ModelItems = new HashSet<string>((
            "additional_tools message agent_message reasoning local_shell_call function_call tool_search_call function_call_output " +
            "custom_tool_call custom_tool_call_output tool_search_output web_search_call image_generation_call " +
            "compaction compaction_summary configuration_update compaction_trigger context_compaction").Split(' '), StringComparer.Ordinal);
        private static readonly HashSet<string> CompletedItems = new HashSet<string>((
            "usermessage hookprompt agentmessage functioncalloutput plan reasoning commandexecution filechange mcptoolcall " +
            "dynamictoolcall collabagenttoolcall subagentactivity websearch imageview extension imagegeneration " +
            "enteredreviewmode exitedreviewmode contextcompaction").Split(' '), StringComparer.OrdinalIgnoreCase);

        internal void UnreadableRow()
        {
            ownerUnresolved = true; // The undecodable row could itself be an inherited session header.
            RejectUsage("log-row", null, true);
        }

        private void RejectUsage(string code, DateTime? at, bool historyUnknown)
        {
            RejectCounters(code, at);
            if (historyUnknown) LoseSelection();
            RejectContext(code, at, historyUnknown);
        }

        private void RejectCounters(string code, DateTime? at)
        {
            MarkCoverageGap(recordTurn ?? ImplicitTurn());
            billingGap = code;
            blockedCounters = AllCounters;
            lastBillingGapPosition = position;
            billingFloorTime = Later(billingFloorTime, Later(at, data.Activity));
            billingFloorOrdinal = greatestOrdinal;
            data.Partial = true;
            legacyDiscontinuous = true;
        }

        private void ConflictingDuplicate(UsageFields fields, DateTime? at)
        {
            if (fields == 0) return;
            billingGap = "usage-conflict";
            blockedCounters |= fields;
            lastBillingGapPosition = position;
            billingFloorTime = Later(billingFloorTime, Later(at, data.Activity));
            billingFloorOrdinal = greatestOrdinal;
            data.Partial = true;
            if ((fields & UsageFields.Total) != 0)
            {
                legacyDiscontinuous = true;
                RejectContext(billingGap, at, false);
            }
        }

        private static UsageFields DifferingFields(Usage a, Usage b)
        {
            if (a == null || b == null) return 0;
            return (a.Rejected & b.Fields) |
                (Differs(a.Input, b.Input) ? UsageFields.Input : 0) | (Differs(a.Cached, b.Cached) ? UsageFields.Cached : 0) |
                (Differs(a.Output, b.Output) ? UsageFields.Output : 0) | (Differs(a.Reasoning, b.Reasoning) ? UsageFields.Reasoning : 0) |
                (Differs(a.Total, b.Total) ? UsageFields.Total : 0);
        }

        private void HideUnprovenCounters(SessionData s)
        {
            if ((blockedCounters & UsageFields.Input) != 0) s.Total.Input = null;
            if ((blockedCounters & UsageFields.Cached) != 0) s.Total.Cached = null;
            if ((blockedCounters & UsageFields.Output) != 0) s.Total.Output = null;
            if ((blockedCounters & UsageFields.Reasoning) != 0) s.Total.Reasoning = null;
            if ((blockedCounters & UsageFields.Total) != 0) s.Total.Total = null;
            if (!s.Total.Any) s.UsageAt = null;
        }

        private void RejectContext(string code, DateTime? at, bool historyUnknown)
        {
            contextGapCode = code;
            lastContextGapPosition = position;
            contextFloorTime = Later(contextFloorTime, Later(at, data.Activity));
            contextFloorOrdinal = greatestOrdinal;
            ContextGap(at);
            activeCapacity = null;
            openCompact = null;
            if (historyUnknown) composition.RejectHistory();
        }

        // Inspect only protocol discriminators and envelope keys. Message text, tool arguments,
        // credentials and arbitrary nested objects are never searched for usage numbers.
        private void RejectEnvelope(string type, DateTime? at)
        {
            if (type == "world_state" || type == "inter_agent_communication_metadata" || type == "security_risk_score") return;
            if (type == "response_item" || type == "compacted" || type == "turn_context" || ContextHint(type))
                RejectContext("context-shape", at, true);
            else if (type == "token_usage_record" || SpendingHint(type))
                RejectUsage("usage-shape", at, false);
            else UnreadableRow();
        }

        private bool InspectEnvelope(IDictionary<string, object> row, string record, IDictionary<string, object> payload, string ev, DateTime? at)
        {
            if (record == "response_item" || record == "item_completed" || ev == "item_completed")
            {
                var item = record == "response_item" ? payload : J.Obj(payload, "item");
                string itemKind = J.Str(item, "type");
                if (SpendingHint(itemKind) && !ContextHint(itemKind))
                {
                    RejectUsage("usage-shape", at, true);
                    return false;
                }
                if (record != "response_item" && ContextHint(itemKind) && itemKind != "ContextCompaction" &&
                    itemKind != "contextCompaction" && itemKind != "context_compaction")
                {
                    RejectContext("context-shape", at, true);
                    return false;
                }
                if (String.IsNullOrEmpty(itemKind)) { RejectContext("composition-shape", at, true); return false; }
                if (record == "response_item" ? !ModelItems.Contains(itemKind) : !CompletedItems.Contains(itemKind.Replace("_", "")))
                {
                    OpaqueEnvelope(record, at);
                    return false;
                }
            }
            switch (record)
            {
                case "turn_context":
                    if (!payload.ContainsKey("turn_id") && !payload.ContainsKey("model") && !payload.ContainsKey("cwd") &&
                        !payload.ContainsKey("model_context_window") && !payload.ContainsKey("collaboration_mode"))
                    { RejectContext("context-shape", at, true); return false; }
                    return true;
                case "token_usage_record": case "compacted": case "response_item":
                case "item_completed": case "thread_rolled_back": return true;
                case "world_state": case "inter_agent_communication_metadata": case "security_risk_score":
                    return false;
                case "inter_agent_communication": case "realtime_item": case "retained_context": case "dynamic_tools_updated":
                    // Rollout reconstruction can mutate model-facing history from these forms.
                    RejectContext("composition-shape", at, true);
                    return false;
                case "event_msg":
                    if (String.IsNullOrEmpty(ev)) { RejectUsage("log-row", at, true); return false; }
                    if (ev == "token_count")
                    {
                        object info = J.Get(payload, "info");
                        if (info == null && (payload.ContainsKey("info") || payload.ContainsKey("rate_limits")) &&
                            !ContainsHint(payload, true))
                        {
                            if (ContainsHint(payload, false)) RejectContext("context-shape", at, true);
                            else if (HasOpaqueQuotaExtra(payload)) { RejectUsage("usage-shape", at, true); return false; }
                            return true; // Optional info; ordinary quota heartbeats have no context fields.
                        }
                        if (J.Map(info) == null) { RejectUsage("usage-shape", at, false); return false; }
                        return true;
                    }
                    if (KnownEvents.Contains(ev)) return true;
                    break;
            }
            string discriminator = ev ?? record;
            string inner = ev == null ? J.Str(payload, "type") : null;
            var details = J.Obj(payload, "info");
            if ((ContextHint(discriminator) || ContextHint(inner)) && !HasBillingEnvelope(payload))
            {
                RejectContext("context-shape", at, true);
                return false;
            }
            if (SpendingHint(discriminator) || SpendingHint(inner) || ContainsHint(row, true) || ContainsHint(payload, true) || ContainsHint(details, true))
            {
                RejectUsage("usage-shape", at, true);
                return false;
            }
            if (ContextHint(discriminator) || ContainsHint(row, false) || ContainsHint(payload, false) || ContainsHint(details, false))
            {
                RejectContext("context-shape", at, true);
                return false;
            }
            if (!PresentationOnly(discriminator, row, payload)) OpaqueEnvelope(record, at);
            return false;
        }

        private void OpaqueEnvelope(string record, DateTime? at)
        {
            // An unknown outer record can also be a relocated session boundary. A newly scoped
            // response can establish ownership again. A familiar wrapper still identifies its stream.
            if (record != "event_msg" && record != "response_item" && record != "item_completed") ownerUnresolved = true;
            RejectUsage(data.Requests == 0 && !data.Context.HasValue ? "usage-unobserved" : "usage-shape", at, true);
        }

        private static bool PresentationOnly(string kind, IDictionary<string, object> row, IDictionary<string, object> p)
        {
            string id = Discriminator(kind);
            bool disk = id == "diskstatus";
            if (!disk && !id.EndsWith("badge", StringComparison.Ordinal) && !id.EndsWith("badgechanged", StringComparison.Ordinal) &&
                !id.EndsWith("colorchanged", StringComparison.Ordinal) && !id.EndsWith("themechanged", StringComparison.Ordinal) &&
                !id.EndsWith("contextmenuchanged", StringComparison.Ordinal)) return false;
            foreach (string key in row.Keys)
                if (key != "type" && key != "payload" && key != "timestamp" && key != "ordinal") return false;
            foreach (var pair in p)
            {
                switch (pair.Key)
                {
                    case "type": case "caption": case "label": case "status": case "color": case "theme":
                        if (!(pair.Value is string)) return false;
                        break;
                    case "open": case "visible":
                        if (!(pair.Value is bool)) return false;
                        break;
                    case "disk_usage": case "free_bytes": case "total_bytes":
                        if (!disk || !J.Real(p,pair.Key).HasValue) return false;
                        break;
                    default: return false;
                }
            }
            return true;
        }

        private static bool HasBillingEnvelope(IDictionary<string, object> p)
        { return p.ContainsKey("thread_token_usage") || p.ContainsKey("turn_token_usage") || p.ContainsKey("total_token_usage"); }

        private static bool HasOpaqueQuotaExtra(IDictionary<string, object> payload)
        {
            foreach (var field in payload)
                if (field.Key != "type" && field.Key != "info" && field.Key != "rate_limits" && field.Key != "turn_id" &&
                    field.Key != "root_turn_id" && field.Key != "thread_id" && field.Key != "session_id" &&
                    field.Value != null && !(field.Value is string) && !(field.Value is bool)) return true;
            return false;
        }

        private static bool ContainsHint(IDictionary<string, object> fields, bool spending)
        {
            if (fields == null) return false;
            foreach (string key in fields.Keys)
                if (spending ? SpendingHint(key) : ContextHint(key)) return true;
            return false;
        }

        private static string Discriminator(string name)
        {
            return String.IsNullOrEmpty(name) || name.Length > 160 ? "" :
                name.Replace("_", "").Replace("-", "").Replace("/", "").Replace(".", "").ToLowerInvariant();
        }

        private static bool SpendingHint(string name)
        {
            string id = Discriminator(name);
            return id == "tokens" || id == "meter" || id.StartsWith("usage", StringComparison.Ordinal) || id.Contains("usageenvelope") ||
                id.Contains("tokenusage") || id.Contains("modelusage") || id.Contains("responseusage") ||
                id.Contains("threadusage") || id.Contains("turnusage") || id.Contains("usagerecord") ||
                id.Contains("tokencount") || id.Contains("tokenstat") || (id.Contains("token") &&
                (id.Contains("accounting") || id.Contains("summary") || id.Contains("metric") || id.Contains("consum") ||
                id.Contains("meter") || id.Contains("count") || id.Contains("spent") || id.Contains("spend"))) ||
                id.Contains("tokenspent") || id.Contains("tokensused") || id.Contains("tokenbudget") ||
                id.Contains("inputtokens") || id.Contains("outputtokens") || id.Contains("totaltokens") ||
                id.Contains("cachedtokens") || id.Contains("reasoningtokens") || id.Contains("billing") ||
                id.Contains("metering");
        }

        private static bool ContextHint(string name)
        {
            string id = Discriminator(name);
            return id.Contains("compact") || id.Contains("rollback") || id.Contains("historyreplace") ||
                id.Contains("historyrewrite") || id.Contains("historyreset") || id.Contains("historyappend") ||
                id.Contains("historydelta") || id.Contains("historysnapshot") || (id.Contains("context") && !id.Contains("contextmenu") &&
                (id.Contains("window") || id.Contains("usage") || id.Contains("token") || id.Contains("history") ||
                id.Contains("size") || id.Contains("limit") || id.Contains("capacity") || id.Contains("snapshot") ||
                id.Contains("rewrit") || id.Contains("replac") || id.Contains("reset") || id.Contains("changed") ||
                id.Contains("update") || id.Contains("delta")));
        }

        private static long? Counter(IDictionary<string, object> p, string key, Usage u, UsageFields field)
        {
            long? value = J.Num(p, key);
            if (J.Get(p, key) != null && !value.HasValue) u.Rejected |= field;
            return value;
        }

        private static long? Detail(IDictionary<string, object> p, string key, string detail, string alias,
            Usage u, UsageFields field)
        {
            long? direct = Counter(p, key, u, field);
            var nested = J.Obj(p, detail);
            if (J.Get(p, detail) != null && nested == null) u.Rejected |= field;
            long? alternate = Counter(nested, alias, u, field);
            if (Differs(direct, alternate)) u.Rejected |= field;
            return (u.Rejected & field) == 0 ? direct ?? alternate : null;
        }

        private static bool UnsupportedUnit(IDictionary<string, object> p)
        {
            object unit = J.Get(p, "unit");
            return unit != null && !Object.Equals(unit, "token") && !Object.Equals(unit, "tokens");
        }

        private static Usage ReadUsage(IDictionary<string, object> p, bool allowContextEstimate = false, bool cumulative = false)
        {
            if (p == null || UnsupportedUnit(p) ||
                (p.ContainsKey("is_cumulative") && !Object.Equals(J.Get(p, "is_cumulative"), cumulative))) return null;
            var u = new Usage();
            u.Input = Counter(p, "input_tokens", u, UsageFields.Input);
            u.Output = Counter(p, "output_tokens", u, UsageFields.Output);
            u.Total = Counter(p, "total_tokens", u, UsageFields.Total);
            u.Cached = Detail(p, "cached_input_tokens", "input_tokens_details", "cached_tokens", u, UsageFields.Cached);
            u.Reasoning = Detail(p, "reasoning_output_tokens", "output_tokens_details", "reasoning_tokens", u, UsageFields.Reasoning);
            CheckVector(u, allowContextEstimate);
            return u.Any || u.Rejected != 0 ? u : null;
        }

        private static void CheckVector(Usage u, bool allowContextEstimate)
        {
            if (u.Cached > u.Input) { u.Cached = null; u.Rejected |= UsageFields.Cached; }
            if (u.Reasoning > u.Output) { u.Reasoning = null; u.Rejected |= UsageFields.Reasoning; }
            if (!(allowContextEstimate && ZeroComponents(u)) && (u.Total < u.Input || u.Total < u.Output ||
                (u.Input.HasValue && u.Output.HasValue && u.Total.HasValue && (decimal)u.Input.Value + u.Output.Value != u.Total.Value)))
            {
                // These three counters disagree. The independent cache and reasoning counters
                // may still be supported, but none of the three can identify which one is wrong.
                u.Input = u.Output = u.Total = null;
                u.Rejected |= UsageFields.Input | UsageFields.Output | UsageFields.Total;
            }
            u.CachePairIncomplete = !u.Input.HasValue || !u.Cached.HasValue;
        }

        private static bool IsFull(Usage u) { return u != null && u.Rejected == 0 && u.Fields == AllCounters; }

        private static DateTime? Later(DateTime? a, DateTime? b)
        { return !a.HasValue || a < b ? b : a; }

        private bool Fresh(DateTime at, DateTime? floorTime, long? floorOrdinal)
        {
            if (floorTime.HasValue && at < floorTime || currentOrdinal.HasValue && currentOrdinal < floorOrdinal) return false;
            return (!floorTime.HasValue && !floorOrdinal.HasValue) || at > floorTime || currentOrdinal > floorOrdinal;
        }

        private void TryRebase(bool scoped, string turn, DateTime? at, Usage increment, Usage endpoint)
        {
            if ((billingGap == null && data.Total.Fields == AllCounters) || !scoped || turn == null || !at.HasValue || !IsFull(increment) ||
                !IsFull(endpoint) || Below(endpoint, data.Total) || at < data.Activity ||
                !Fresh(at.Value, billingFloorTime, billingFloorOrdinal)) return;
            // This absolute thread counter includes the newly identified response. A later
            // compatibility echo can repair historical buckets without changing this baseline.
            aggregates.Remove(data);
            data.Total = Account(data, endpoint, null);
            data.UsageAt = at;
            billingEpoch++;
            if (contextGapCode == billingGap && contextGapCode != null) contextGapCode = "context-shape";
            billingGap = null;
            blockedCounters = 0;
            billingFloorTime = null;
            billingFloorOrdinal = null;
        }

        private static bool Below(Usage a, Usage b)
        { return a != null && b != null && (a.Input < b.Input || a.Cached < b.Cached || a.Output < b.Output ||
                a.Reasoning < b.Reasoning || a.Total < b.Total); }

        private static bool BelowSum(Usage endpoint, Usage previous, Usage increment)
        {
            return TooSmall(endpoint.Input, previous.Input, increment.Input) ||
                TooSmall(endpoint.Cached, previous.Cached, increment.Cached) ||
                TooSmall(endpoint.Output, previous.Output, increment.Output) ||
                TooSmall(endpoint.Reasoning, previous.Reasoning, increment.Reasoning) ||
                TooSmall(endpoint.Total, previous.Total, increment.Total);
        }

        private static bool TooSmall(long? value, long? a, long? b)
        { return value.HasValue && a.HasValue && b.HasValue && (decimal)value.Value < (decimal)a.Value + b.Value; }
    }
}
