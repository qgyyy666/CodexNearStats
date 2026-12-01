using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace DesktopMonitor
{
    // One instance per rollout. The reducer supplies only records attributable to the session.
    internal sealed class Composition
    {
        internal const int IdentifierLimit = 16384;
        private enum Part
        {
            SystemText, McpDeclarations, HostDeclarations, OtherDeclarations, DeferredDeclarations,
            ToolCatalog, GlobalRules, ProjectRules, Workspace, Environment, Skills, SkillBody,
            AgentRules, Workflow, Developer, User, Assistant, ReasoningSummary, ToolCall,
            ToolOutput, AgentMessage, CompactSummary, Count
        }

        // A single projection is used throughout a window. Completion events can describe
        // commands nested inside one model tool call, and user message IDs can differ.
        private enum Projection { None, LegacyEvent, CompletedItem, ModelHistory }

        [Flags]
        private enum Gap
        {
            None = 0, Attribution = 1, MissingHistory = 2, Rollback = 4, Opaque = 8,
            Media = 16, UnknownShape = 32, UiTools = 64, IdentityLimit = 128
        }

        private static readonly string[] Keys = {
            "system-text", "mcp-declarations", "host-declarations", "other-declarations", "deferred-declarations",
            "tool-catalog", "global-rules", "project-rules", "workspace", "environment", "skills", "skill-body",
            "agent-rules", "workflow", "developer", "user", "assistant", "reasoning-summary", "tool-call",
            "tool-output", "agent-message", "compact-summary"
        };
        private static readonly string[] Labels = {
            "已记录的系统角色文本", "MCP 工具声明（明示来源）", "内置类型 / 已知宿主的工具声明",
            "其他可见工具声明", "延迟或检索返回的工具声明", "可见工具目录（带标记）",
            "全局规则（带来源标记）", "项目规则（带来源标记）", "AGENTS.md 规则块（层级未标明）",
            "环境块", "技能清单 / 说明（带标记）", "技能内容（带标记）", "智能体定义 / 协作说明（带标记）",
            "扩展 / 工作流说明（带标记）", "开发者角色文本", "用户角色文本", "助手消息",
            "可见推理摘要", "工具调用", "工具结果", "智能体间消息", "可辨认的压缩摘要"
        };

        internal static string ExportKey(string candidate)
        {
            int index = Array.IndexOf(Keys, candidate);
            return index < 0 ? null : Keys[index];
        }

        private readonly long[] bytes = new long[(int)Part.Count];
        private readonly bool[] observed = new bool[(int)Part.Count];
        private readonly HashSet<string> identifiers = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> replacementIds = new HashSet<string>(StringComparer.Ordinal);
        private long? highestWindow;
        private readonly long[] sampleBytes = new long[(int)Part.Count];
        private readonly bool[] sampleObserved = new bool[(int)Part.Count];
        private CompositionRow[] published;
        private Projection level, sampleLevel;
        private Gap boundaryGap, contentGap, sampleGap;
        private bool hasSample, awaitingCompactionNotice, sawUiOnlyTools, afterCompaction, sampleAfterCompaction;
        private string currentTurn, noticeTurn, lastWindow, lastOpaqueId, lastCompletedNoticeId, lastEventNoticeId;
        private int noticeForms;
        private bool contentAfterNotice, projectionFull;
        internal bool Incompatible { get; private set; }
        internal bool RejectedOnRow { get; private set; }
        internal bool IdentityLimited { get { return projectionFull; } }

        internal void AwaitSample()
        {
            hasSample = false;
            published = null;
        }

        internal void RejectHistory()
        {
            Incompatible = true;
            AwaitSample();
        }

        public void MarkIncomplete()
        {
            boundaryGap |= Gap.Attribution;
            if (!hasSample) published = null;
        }

        public void Observe(IDictionary<string, object> row)
        {
            RejectedOnRow = false;
            ObserveRow(row);
            if (RejectedOnRow) RejectHistory();
        }

        private void UnknownContent()
        {
            contentGap |= Gap.UnknownShape;
            RejectedOnRow = true;
        }

        private void ObserveRow(IDictionary<string, object> row)
        {
            string record = J.Str(row, "type");
            IDictionary<string, object> data = J.Obj(row, "payload");
            if (data == null) return;
            string kind = J.Str(data, "type");
            switch (record)
            {
                case "compacted":
                    ApplyReplacement(data);
                    return;
                case "turn_context":
                    RememberTurn(J.Str(data, "turn_id"));
                    return;
                case "response_item":
                    var metadata = J.Obj(row, "metadata");
                    if (kind == "compaction" || kind == "compaction_summary" || kind == "context_compaction")
                    {
                        string id = SafeId(ResponseId(data, metadata));
                        // Some writers also record an opaque item already present in replacement_history.
                        if (id != null && (id == lastOpaqueId || identifiers.Contains("compact/" + id))) return;
                        BeginWindow(Gap.MissingHistory);
                        lastOpaqueId = id;
                        ReadModelItem(data, null, metadata);
                        ExpectNotice();
                    }
                    else
                    {
                        ReadModelItem(data, null, metadata);
                    }
                    return;
                case "event_msg":
                    ReadEvent(data, kind);
                    return;
                case "item_completed":
                    ReadCompleted(J.Obj(data, "item"), J.Str(data, "turn_id"));
                    return;
                case "thread_rolled_back":
                    BeginWindow(Gap.Rollback);
                    return;
            }
        }

        // Called only after the reducer accepts a new context sample. Subsequent rows do
        // not change the displayed estimates until the next sample or a context rewrite.
        public void CaptureSample()
        {
            if (Incompatible) return;
            Array.Copy(bytes, sampleBytes, bytes.Length);
            Array.Copy(observed, sampleObserved, observed.Length);
            sampleLevel = level;
            sampleGap = boundaryGap | contentGap;
            if (sawUiOnlyTools && level != Projection.ModelHistory) sampleGap |= Gap.UiTools;
            sampleAfterCompaction = afterCompaction;
            hasSample = true;
            published = null;
        }

        public CompositionRow[] Snapshot()
        {
            if (published != null) return published;
            var rows = new List<CompositionRow>();
            if (hasSample)
            {
                string source = Source(sampleLevel);
                for (int i = 0; i < sampleObserved.Length; i++)
                {
                    if (!sampleObserved[i]) continue;
                    long size = sampleBytes[i];
                    long tokens = size / 4 + (size % 4 == 0 ? 0 : 1);
                    rows.Add(Row(Keys[i], Labels[i], tokens, source));
                }
                if (rows.Count == 0)
                    rows.Add(Row("no-text", "可见内容估算", null, "采样前没有可量化的文本"));
                if (sampleGap != Gap.None)
                    rows.Add(Row("coverage", "本次估算的覆盖缺口", null, Describe(sampleGap)));
            }
            else
            {
                rows.Add(Row("pending", "可见内容估算", null, "等待当前历史窗口的用量采样"));
                Gap pendingGap = boundaryGap | (Incompatible ? contentGap | Gap.UnknownShape : Gap.None);
                if (pendingGap != Gap.None)
                    rows.Add(Row("coverage", "历史记录的覆盖缺口", null, Describe(pendingGap)));
            }
            rows.Add(Row("unknown-system", "完整系统提示的占用", null, "日志未报告分项 token 数"));
            rows.Add(Row("unknown-tools", "完整内置工具定义的占用", null, "未报告全量内置 schema 的实际注入量"));
            rows.Add(Row("unknown-mcp", "完整 MCP 工具定义的占用", null, "未报告该请求实际载入的全部 MCP schema"));
            if (!Has(Part.GlobalRules)) rows.Add(Row("unknown-global", "全局规则占用", null, "缺少独立的全局来源标记"));
            if (!Has(Part.ProjectRules)) rows.Add(Row("unknown-project", "项目规则占用", null, "合并的 AGENTS.md 块未按文件拆分"));
            if (!Has(Part.Skills)) rows.Add(Row("unknown-skills", "技能清单 / 定义", null, "未观察到可单独识别的技能说明块"));
            if (!Has(Part.SkillBody)) rows.Add(Row("unknown-skill-body", "技能内容", null, "普通文件或工具返回中的来源无法独立核定"));
            if (!Has(Part.AgentRules)) rows.Add(Row("unknown-agents", "智能体定义", null, "未观察到可单独识别的定义或角色块"));
            if (!Has(Part.Workflow)) rows.Add(Row("unknown-workflow", "扩展 / 工作流说明", null, "未观察到可单独识别的扩展或工作流块"));
            if (!Has(Part.CompactSummary))
                rows.Add(Row("unknown-summary", "压缩摘要", null, (hasSample ? sampleAfterCompaction : afterCompaction)
                    ? "压缩后未取得可独立归属的摘要文本" : "当前窗口未观察到可独立归属的压缩摘要"));
            rows.Add(Row("unknown-other", "其他不可观测内容", null, "服务端补充、格式开销和未分项内容缺少独立计数"));
            published = rows.ToArray();
            return published;
        }

        private bool Has(Part part) { return hasSample && sampleObserved[(int)part]; }

        private static CompositionRow Row(string key, string label, long? value, string source)
        {
            return new CompositionRow { Key = key, Label = label, Tokens = value, Source = source };
        }

        private static string Source(Projection value)
        {
            if (value == Projection.ModelHistory) return "模型历史可见内容 · UTF-8 字节估算";
            if (value == Projection.CompletedItem) return "完成事件可见文本 · UTF-8 字节估算";
            return "旧版消息事件可见文本 · UTF-8 字节估算";
        }

        private static string Describe(Gap gap)
        {
            var parts = new List<string>(6);
            if ((gap & Gap.Attribution) != 0) parts.Add("部分日志缺失或归属不明");
            if ((gap & Gap.MissingHistory) != 0) parts.Add("压缩后的完整保留历史不可见");
            if ((gap & Gap.Rollback) != 0) parts.Add("回滚后保留的历史不可确认");
            if ((gap & Gap.Opaque) != 0) parts.Add("含不透明或加密内容");
            if ((gap & Gap.Media) != 0) parts.Add("含图片、音频或文件引用");
            if ((gap & Gap.UnknownShape) != 0) parts.Add("有无法换算的条目或字段");
            if ((gap & Gap.UiTools) != 0) parts.Add("界面工具活动与模型调用缺少一一对应关系");
            if ((gap & Gap.IdentityLimit) != 0) parts.Add("去重标识达到上限，仅估算此前可见内容");
            return string.Join("、", parts.ToArray());
        }

        private void BeginWindow(Gap reason)
        {
            ClearProjection();
            boundaryGap = reason;
            hasSample = false;
            published = null;
            awaitingCompactionNotice = false;
            afterCompaction = false;
            sawUiOnlyTools = false;
            lastWindow = null;
            lastOpaqueId = null;
            lastCompletedNoticeId = lastEventNoticeId = null;
            noticeForms = 0;
            contentAfterNotice = false;
        }

        private void ClearProjection()
        {
            Array.Clear(bytes, 0, bytes.Length);
            Array.Clear(observed, 0, observed.Length);
            identifiers.Clear();
            level = Projection.None;
            contentGap = Gap.None;
            projectionFull = false;
        }

        private bool Select(Projection incoming)
        {
            if (incoming < level) return false;
            if (incoming > level)
            {
                ClearProjection();
                level = incoming;
            }
            return true;
        }

        private void ApplyReplacement(IDictionary<string, object> data)
        {
            string window = SafeId(J.Str(data, "window_id")) ?? SafeId(J.Str(data, "compaction_response_id"));
            IList replacement = J.Get(data, "replacement_history") as IList;
            if (window != null && window == lastWindow &&
                (replacement == null || (boundaryGap & Gap.MissingHistory) == 0))
                return;
            BeginWindow(replacement == null ? Gap.MissingHistory : Gap.None);
            lastWindow = window;
            long? number = J.Num(data, "window_number");
            bool newNumber = number.HasValue && (!highestWindow.HasValue || number > highestWindow);
            bool replay = window != null && replacementIds.Contains(window);
            bool newId = window != null && !replay && replacementIds.Count < IdentifierLimit;
            if (newId) replacementIds.Add(window);
            if (newNumber) highestWindow = number;
            if (replacement == null && J.Get(data, "replacement_history") != null) UnknownContent();
            if (replacement != null)
            {
                // A known complete replacement gives this window an independent history.
                // Observe rechecks every decoded part before this window can be sampled.
                if (!replay && (newId && !number.HasValue || newNumber)) Incompatible = false;
                string summary = UniqueReplacementSummary(replacement, J.Str(data, "message"));
                IList annotations = J.Get(data, "replacement_history_metadata") as IList;
                if (annotations != null && annotations.Count != replacement.Count)
                {
                    boundaryGap |= Gap.UnknownShape;
                    RejectedOnRow = true;
                    annotations = null;
                }
                for (int i = 0; i < replacement.Count; i++)
                {
                    var item = J.Map(replacement[i]);
                    if (item == null) { UnknownContent(); continue; }
                    ReadModelItem(item, summary, annotations == null ? null : J.Map(annotations[i]));
                }
            }
            ExpectNotice();
        }

        private void ExpectNotice()
        {
            afterCompaction = true;
            awaitingCompactionNotice = true;
            noticeTurn = currentTurn;
            contentAfterNotice = false;
        }

        private void RememberTurn(string raw)
        {
            string turn = SafeId(raw);
            if (turn == null) return;
            if (awaitingCompactionNotice && noticeTurn != null && turn != noticeTurn)
                awaitingCompactionNotice = false;
            else if (awaitingCompactionNotice && noticeTurn == null)
                noticeTurn = turn;
            currentTurn = turn;
        }

        private void CompactionNotice(string rawTurn, int form, string rawId)
        {
            string turn = SafeId(rawTurn) ?? currentTurn;
            string id = SafeId(rawId);
            string priorId = form == 1 ? lastEventNoticeId : lastCompletedNoticeId;
            bool sameId = id != null && id == priorId;
            bool adjacentEcho = !contentAfterNotice && ((noticeForms & form) == 0 || id == null || priorId == null);
            // The UI completion can follow a durable replacement and its first token sample.
            if (awaitingCompactionNotice && (turn == null || noticeTurn == null || turn == noticeTurn) &&
                (sameId || adjacentEcho))
            {
                RememberNotice(form, id);
                return;
            }
            BeginWindow(Gap.MissingHistory);
            ExpectNotice();
            RememberNotice(form, id);
        }

        private void RememberNotice(int form, string id)
        {
            noticeForms |= form;
            if (id != null)
            {
                if (form == 1) lastEventNoticeId = id;
                else lastCompletedNoticeId = id;
            }
        }

        private void ReadEvent(IDictionary<string, object> data, string kind)
        {
            switch (kind)
            {
                case "task_started":
                case "turn_started":
                    RememberTurn(J.Str(data, "turn_id"));
                    return;
                case "context_compacted":
                    CompactionNotice(J.Str(data, "turn_id"), 1, J.Str(data, "id"));
                    return;
                case "thread_rolled_back":
                    BeginWindow(Gap.Rollback);
                    return;
                case "item_completed":
                    ReadCompleted(J.Obj(data, "item"), J.Str(data, "turn_id"));
                    return;
                case "user_message":
                case "agent_message":
                case "agent_reasoning":
                    if (!Select(Projection.LegacyEvent) || !First(kind, J.Str(data, "id"))) return;
                    Part part = kind == "user_message" ? Part.User :
                                kind == "agent_message" ? Part.Assistant : Part.ReasoningSummary;
                    string visible = J.Str(data, kind == "agent_reasoning" ? "text" : "message");
                    if (visible == null) UnknownContent(); else AddRoleText(part, visible);
                    return;
            }
        }

        private void ReadCompleted(IDictionary<string, object> item, string turn)
        {
            string kind = J.Str(item, "type");
            if (kind == "ContextCompaction" || kind == "contextCompaction")
            {
                CompactionNotice(turn, 2, J.Str(item, "id"));
                return;
            }
            if (level == Projection.ModelHistory || item == null) return;
            switch (kind)
            {
                case "UserMessage": case "userMessage":
                case "AgentMessage": case "agentMessage":
                    Part part = (kind == "UserMessage" || kind == "userMessage") ? Part.User : Part.Assistant;
                    if (!Select(Projection.CompletedItem) || !First(part.ToString(), J.Str(item, "id"))) return;
                    if (J.Get(item, "content") != null) ReadContent(part, J.Get(item, "content"));
                    else if (J.Str(item, "text") != null) AddRoleText(part, J.Str(item, "text"));
                    else UnknownContent();
                    break;
                case "Reasoning": case "reasoning":
                    if (!Select(Projection.CompletedItem) || !First("reasoning", J.Str(item, "id"))) return;
                    IList summary = (J.Get(item, "summary_text") ?? J.Get(item, "summary")) as IList;
                    if (summary != null)
                        foreach (object text in summary)
                        {
                            if (text is string) AddRoleText(Part.ReasoningSummary, (string)text);
                            else if (J.Str(J.Map(text), "type") == "summary_text")
                                AddRoleText(Part.ReasoningSummary, J.Str(J.Map(text), "text"));
                            else UnknownContent();
                        }
                    break;
                case "FunctionCallOutput": case "functionCallOutput":
                    if (!Select(Projection.CompletedItem) || !First("output", ToolId(item))) return;
                    ReadContent(Part.ToolOutput, J.Get(item, "output"));
                    break;
                case "CommandExecution": case "commandExecution": case "FileChange": case "fileChange":
                case "McpToolCall": case "mcpToolCall": case "CollabAgentToolCall": case "collabAgentToolCall":
                    // A UI command can be one of many subprocesses inside one tool invocation.
                    sawUiOnlyTools = true;
                    break;
                case "Plan": case "plan": case "HookPrompt": case "hookPrompt":
                case "DynamicToolCall": case "dynamicToolCall": case "SubAgentActivity": case "subAgentActivity":
                case "WebSearch": case "webSearch": case "ImageGeneration": case "imageGeneration":
                case "ImageView": case "imageView": case "Extension": case "extension":
                case "EnteredReviewMode": case "enteredReviewMode": case "ExitedReviewMode": case "exitedReviewMode":
                    break;
                default: UnknownContent(); break;
            }
        }

        private void ReadModelItem(IDictionary<string, object> item, string replacementSummary, IDictionary<string, object> metadata)
        {
            string kind = J.Str(item, "type");
            if (kind == "configuration_update" || kind == "compaction_trigger") return;
            Select(Projection.ModelHistory);
            string id = ResponseId(item, metadata);
            switch (kind)
            {
                case "message":
                    string role = J.Str(item, "role");
                    Part part;
                    switch (role)
                    {
                        case "user": part = Part.User; break;
                        case "assistant": part = Part.Assistant; break;
                        case "developer": part = Part.Developer; break;
                        case "system": part = Part.SystemText; break;
                        case "tool": part = Part.ToolOutput; break;
                        default: UnknownContent(); return;
                    }
                    if (!First(role, id)) return;
                    MarkOpaque(item);
                    if (part == Part.Assistant && object.Equals(J.Get(metadata, "compaction_output"), true))
                        part = Part.CompactSummary;
                    ReadContent(part, J.Get(item, "content"), replacementSummary);
                    break;
                case "agent_message":
                    if (!First("agent-message", id)) return;
                    MarkOpaque(item);
                    ReadContent(Part.AgentMessage, J.Get(item, "content"));
                    break;
                case "reasoning":
                    if (!First("reasoning", id)) return;
                    MarkOpaque(item);
                    if (J.Get(item, "summary") != null)
                        ReadContent(Part.ReasoningSummary, J.Get(item, "summary"));
                    if (J.Get(item, "content") != null) contentGap |= Gap.Opaque;
                    break;
                case "additional_tools": case "tool_search_output":
                    if (!First("tool-declarations", id ?? ToolId(item))) return;
                    ReadDeclarations(J.Get(item, "tools") as IList, kind == "tool_search_output");
                    break;
                case "function_call": case "custom_tool_call":
                    if (!First("call", ToolId(item) ?? id)) return;
                    MarkOpaque(item);
                    AddRoleText(Part.ToolCall, J.Str(item, "namespace"));
                    AddRoleText(Part.ToolCall, J.Str(item, "name"));
                    object arguments = J.Get(item, kind == "function_call" ? "arguments" : "input");
                    if (arguments is string) AddRoleText(Part.ToolCall, (string)arguments);
                    else if (arguments != null) UnknownContent();
                    break;
                case "tool_search_call": case "local_shell_call": case "web_search_call":
                    if (!First("call", ToolId(item) ?? id)) return;
                    object action = J.Get(item, kind == "tool_search_call" ? "arguments" : "action");
                    long actionBytes;
                    if (action != null && JsonBytes(action, 0, out actionBytes)) AddBytes(Part.ToolCall, actionBytes);
                    else UnknownContent();
                    break;
                case "image_generation_call":
                    if (!First("call", ToolId(item) ?? id)) return;
                    AddRoleText(Part.ToolCall, J.Str(item, "revised_prompt"));
                    if (!string.IsNullOrEmpty(J.Str(item, "result"))) contentGap |= Gap.Media;
                    break;
                case "function_call_output": case "custom_tool_call_output":
                    if (!First("output", ToolId(item) ?? id)) return;
                    MarkOpaque(item);
                    ReadContent(Part.ToolOutput, J.Get(item, "output"));
                    break;
                case "compaction": case "compaction_summary": case "context_compaction":
                    // In replacement_history an opaque summary can sit between retained items.
                    if (!First("compact", id)) return;
                    MarkOpaque(item);
                    object compactText = J.Get(item, "summary");
                    if (compactText != null) ReadContent(Part.CompactSummary, compactText);
                    else contentGap |= Gap.Opaque;
                    break;
                default:
                    UnknownContent();
                    break;
            }
        }

        private static string ToolId(IDictionary<string, object> item)
        {
            return SafeId(J.Str(item, "call_id")) ?? SafeId(J.Str(item, "id"));
        }

        private static string ResponseId(IDictionary<string, object> item, IDictionary<string, object> metadata)
        {
            string id = SafeId(J.Str(item, "id"));
            if (id != null) return id;
            long? sequence = J.Num(metadata, "history_sequence");
            return sequence.HasValue ? "history-sequence:" + sequence.Value.ToString(CultureInfo.InvariantCulture) : null;
        }

        private static string SafeId(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 256) return null;
            foreach (char c in value)
                if (!(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' ||
                      c == '_' || c == '-' || c == '.' || c == ':'))
                    return null;
            return value;
        }

        private bool First(string family, string rawId)
        {
            if (projectionFull) return false;
            string id = SafeId(rawId);
            // Equal text can be two legitimate messages. Without an ID, preserve record order.
            if (id != null)
            {
                string key = family + "/" + id;
                if (identifiers.Count >= IdentifierLimit)
                {
                    if (!identifiers.Contains(key))
                    {
                        projectionFull = true;
                        contentGap |= Gap.IdentityLimit;
                    }
                    return false;
                }
                if (!identifiers.Add(key)) return false;
            }
            contentAfterNotice = true;
            return true;
        }

        private void MarkOpaque(IDictionary<string, object> item)
        {
            if (J.Get(item, "encrypted_content") != null) contentGap |= Gap.Opaque;
        }

        private static string UniqueReplacementSummary(IList replacement, string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return null;
            int matches = 0;
            foreach (object entry in replacement)
            {
                var item = J.Map(entry);
                if (J.Str(item, "type") != "message") continue;
                object content = J.Get(item, "content");
                if (content is string && (string)content == candidate) matches++;
                IList parts = content as IList;
                if (parts == null) continue;
                foreach (object value in parts)
                {
                    var segment = J.Map(value);
                    if (J.Str(segment, "text") == candidate) matches++;
                }
            }
            return matches == 1 ? candidate : null;
        }

        private void ReadContent(Part part, object content, string replacementSummary = null)
        {
            // Older result wrappers store the model-facing string/parts under content.
            var wrapper = J.Map(content);
            if (part == Part.ToolOutput && wrapper != null) content = J.Get(wrapper, "content");
            if (content is string)
            {
                string text = (string)content;
                AddRoleText(text == replacementSummary ? Part.CompactSummary : part, text);
                return;
            }
            IList list = content as IList;
            if (list == null) { UnknownContent(); return; }
            foreach (object entry in list)
            {
                var item = J.Map(entry);
                switch (J.Str(item, "type"))
                {
                    case "input_text": case "output_text": case "summary_text": case "text": case "Text":
                        string text = J.Str(item, "text");
                        if (text == null) UnknownContent();
                        else AddRoleText(text == replacementSummary ? Part.CompactSummary : part, text);
                        break;
                    case "encrypted_content": contentGap |= Gap.Opaque; break;
                    case "input_image": case "output_image": case "image": case "Image": case "localImage":
                    case "input_audio": case "output_audio": case "audio": case "input_file": case "file":
                        contentGap |= Gap.Media;
                        break;
                    default: UnknownContent(); break;
                }
            }
        }

        private void ReadDeclarations(IList declarations, bool lookup)
        {
            if (declarations == null) { UnknownContent(); return; }
            foreach (object entry in declarations)
            {
                var definition = J.Map(entry);
                long size;
                if (definition == null || !JsonBytes(definition, 0, out size))
                {
                    UnknownContent();
                    continue;
                }
                // A namespace is one member. Nested definitions are already in this byte count.
                AddBytes(DeclarationPart(definition, lookup), size);
            }
        }

        private static Part DeclarationPart(IDictionary<string, object> definition, bool lookup)
        {
            if (lookup || object.Equals(J.Get(definition, "defer_loading"), true))
                return Part.DeferredDeclarations;
            string type = J.Str(definition, "type"), name = J.Str(definition, "name") ?? "";
            if (type == "mcp" || type == "mcp_tool" || name.StartsWith("mcp__", StringComparison.Ordinal))
                return Part.McpDeclarations;
            switch (type)
            {
                case "web_search": case "web_search_preview": case "file_search": case "computer":
                case "computer_use_preview": case "code_interpreter": case "image_generation":
                case "local_shell": case "tool_search":
                    return Part.HostDeclarations;
                case "namespace":
                    // A host namespace can also wrap MCP functions. Keep mixed or ambiguous
                    // namespaces intact in the unattributed group to avoid double counting.
                    if (name != "functions" && name != "clock" && name != "collaboration" &&
                        name != "web" && name != "image_gen" && name != "multi_tool_use")
                        return Part.OtherDeclarations;
                    IList children = J.Get(definition, "tools") as IList;
                    if (children == null) return Part.OtherDeclarations;
                    foreach (object entry in children)
                    {
                        var child = J.Map(entry);
                        string childName = J.Str(child, "name") ?? "";
                        string childType = J.Str(child, "type");
                        if (child == null || childName.StartsWith("mcp__", StringComparison.Ordinal) ||
                            childType == "mcp" || childType == "mcp_tool" || childType == "namespace" ||
                            object.Equals(J.Get(child, "defer_loading"), true))
                            return Part.OtherDeclarations;
                    }
                    return Part.HostDeclarations;
                default: return Part.OtherDeclarations;
            }
        }

        // Size a compact UTF-8 JSON representation without creating a copy of the schema text.
        // Objects preserve their field names. Property order does not affect this byte count.
        private static bool JsonBytes(object value, int depth, out long size)
        {
            size = 0;
            if (depth > 128) return false;
            if (value == null) { size = 4; return true; }
            if (value is string) { size = QuotedBytes((string)value); return true; }
            if (value is bool) { size = (bool)value ? 4 : 5; return true; }
            var map = J.Map(value);
            if (map != null)
            {
                size = 2 + Math.Max(0, map.Count - 1);
                foreach (var pair in map)
                {
                    long child;
                    if (!JsonBytes(pair.Value, depth + 1, out child)) return false;
                    size += QuotedBytes(pair.Key) + 1 + child;
                }
                return true;
            }
            IList array = value as IList;
            if (array != null)
            {
                size = 2 + Math.Max(0, array.Count - 1);
                foreach (object item in array)
                {
                    long child;
                    if (!JsonBytes(item, depth + 1, out child)) return false;
                    size += child;
                }
                return true;
            }
            if (value is double || value is float)
            {
                double real = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                if (double.IsNaN(real) || double.IsInfinity(real)) return false;
                size = real.ToString("R", CultureInfo.InvariantCulture).Length;
                return true;
            }
            if (value is int || value is long || value is decimal || value is short ||
                value is byte || value is uint || value is ulong || value is sbyte || value is ushort)
            {
                size = Convert.ToString(value, CultureInfo.InvariantCulture).Length;
                return true;
            }
            return false;
        }

        private static long QuotedBytes(string value)
        {
            long size = 2L + Encoding.UTF8.GetByteCount(value);
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c == '"' || c == '\\' || c == '\b' || c == '\f' || c == '\t' || c == '\r' || c == '\n') size++;
                else if (c < 0x20) size += 5;
                else if (char.IsSurrogate(c))
                {
                    if (i + 1 < value.Length && char.IsSurrogatePair(value, i)) i++;
                    else size += 3; // Six JSON escape bytes in place of a three-byte UTF-8 fallback.
                }
            }
            return size;
        }

        private sealed class Block
        {
            public readonly string Open, Close;
            public readonly Part Category;
            public readonly bool User, Developer;
            public Block(string name, Part category, bool user, bool developer)
            {
                Open = "<" + name + ">"; Close = "</" + name + ">";
                Category = category; User = user; Developer = developer;
            }
        }

        private static readonly Block[] Blocks = {
            new Block("environment_context", Part.Environment, true, true),
            new Block("global_instructions", Part.GlobalRules, true, true),
            new Block("project_instructions", Part.ProjectRules, true, true),
            new Block("skills_instructions", Part.Skills, false, true),
            new Block("skill", Part.SkillBody, true, true),
            new Block("skill_content", Part.SkillBody, true, true),
            new Block("agent_definitions", Part.AgentRules, false, true),
            new Block("multi_agent_role", Part.AgentRules, false, true),
            new Block("multi_agent_mode", Part.AgentRules, false, true),
            new Block("extension_instructions", Part.Workflow, false, true),
            new Block("workflow_instructions", Part.Workflow, false, true),
            new Block("plugins", Part.Workflow, false, true),
            new Block("recommended_plugins", Part.Workflow, false, true),
            new Block("tools", Part.ToolCatalog, false, true),
            new Block("app-context", Part.Developer, false, true),
            new Block("collaboration_mode", Part.Developer, false, true),
            new Block("permissions instructions", Part.Developer, false, true)
        };

        private void AddRoleText(Part role, string text)
        {
            if (text == null) return;
            if (text.Length == 0 || role != Part.User && role != Part.Developer)
            {
                AddSpan(role, text, 0, text.Length);
                return;
            }
            // Recognize complete outer blocks only. A tool result or a quoted marker in ordinary
            // prose stays in its original category. Trailing prose keeps the message role.
            int position = 0;
            while (position < text.Length)
            {
                int head = SkipSpace(text, position);
                Part part = role;
                string close = null;
                if (role == Part.User && Starts(text, head, "# AGENTS.md instructions"))
                {
                    int newline = text.IndexOf('\n', head);
                    if (newline >= 0 && newline - head < 4096 &&
                        Starts(text, SkipSpace(text, newline + 1), "<INSTRUCTIONS>"))
                    {
                        part = Part.Workspace; close = "</INSTRUCTIONS>";
                    }
                }
                else if (head < text.Length && text[head] == '<')
                {
                    foreach (Block block in Blocks)
                    {
                        bool allowed = role == Part.User ? block.User : block.Developer;
                        if (!allowed || !Starts(text, head, block.Open)) continue;
                        part = block.Category; close = block.Close; break;
                    }
                }
                if (close == null) { AddSpan(role, text, position, text.Length - position); return; }
                int end = text.IndexOf(close, head, StringComparison.Ordinal);
                if (end < 0) { AddSpan(role, text, position, text.Length - position); return; }
                end += close.Length;
                // Attribute separating whitespace to the block it follows.
                end = SkipSpace(text, end);
                AddSpan(part, text, position, end - position);
                position = end;
            }
        }

        private static bool Starts(string text, int at, string prefix)
        {
            return text.Length - at >= prefix.Length &&
                   string.CompareOrdinal(text, at, prefix, 0, prefix.Length) == 0;
        }

        private static int SkipSpace(string text, int at)
        {
            while (at < text.Length && char.IsWhiteSpace(text[at])) at++;
            return at;
        }

        private void AddSpan(Part part, string text, int start, int length)
        {
            int count = start == 0 && length == text.Length
                ? Encoding.UTF8.GetByteCount(text) : Encoding.UTF8.GetByteCount(text.Substring(start, length));
            AddBytes(part, count);
        }

        private void AddBytes(Part part, long count)
        {
            int index = (int)part;
            bytes[index] = bytes[index] > long.MaxValue - count ? long.MaxValue : bytes[index] + count;
            observed[index] = true;
        }
    }
}
