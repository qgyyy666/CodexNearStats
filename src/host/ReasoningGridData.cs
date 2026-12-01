using System;
using System.Globalization;

namespace DesktopMonitor.Nearby
{
    // Only protocol identifiers, documented setting fields and measurements enter these display rows.
    internal static class ReasoningGridData
    {
        internal const string Missing = "—";
        private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
        internal static readonly string[] TurnColumns = { "轮次", "状态", "推理 token", "输出 token", "推理占比", "已回报请求", "推理档位", "用时" };
        internal static readonly string[] EventColumns = { "用量事件", "归属", "轮次", "事件类型", "推理 token", "输出 token", "推理占比", "模型", "推理档位", "回报时间" };

        internal static string Number(long? n) { return n >= 0 ? n.Value.ToString("N0", Culture) : Missing; }
        internal static string Mean(double? n)
        {
            if (!(n >= 0) || Double.IsInfinity(n.Value)) return Missing;
            return n > 0 && n < .01 ? "<0.01" : n.Value.ToString("#,0.##", Culture);
        }
        internal static string Percent(double? n)
        {
            if (!(n >= 0 && n <= 100)) return Missing;
            if (n > 0 && n < .01) return "<0.01%";
            if (n < 100 && n > 99.99) return ">99.99%";
            return n.Value.ToString("0.##", Culture) + "%";
        }
        internal static double? Share(Usage u)
        { return u != null && u.Reasoning >= 0 && u.Output > 0 && u.Reasoning <= u.Output ? (double?)(100m * u.Reasoning.Value / u.Output.Value) : null; }
        internal static long? VisibleOutput(Usage u)
        { return u != null && u.Reasoning >= 0 && u.Reasoning <= u.Output ? u.Output - u.Reasoning : null; }
        internal static string Time(DateTime? at)
        { return at.HasValue && at.Value != DateTime.MinValue ? at.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", Culture) : Missing; }

        internal static string Elapsed(long? duration, DateTime? start, DateTime? end)
        {
            bool fromBounds = !duration.HasValue && start.HasValue && end >= start;
            if (fromBounds) duration = (end.Value - start.Value).Ticks / TimeSpan.TicksPerMillisecond;
            if (!(duration >= 0)) return Missing;
            decimal ms = duration.Value;
            string text = ms < 1000m ? Number(duration) + " ms" : ms < 60000m
                ? (ms / 1000m).ToString("#,0.###", Culture) + " 秒"
                : Decimal.Truncate(ms / 60000m).ToString("N0", Culture) + " 分 " + ((ms % 60000m) / 1000m).ToString("0.###", Culture) + " 秒";
            return fromBounds ? text + "（起止差）" : text;
        }

        // Never substitute a title, an agent path, a free-form status/reason or a raw response object.
        internal static string Atom(string value, int limit = 120)
        {
            if (String.IsNullOrEmpty(value) || value.Length > limit) return null;
            foreach (char c in value)
                if (!(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || c == '-' || c == '_' || c == '.')) return null;
            return value;
        }

        internal static string Uuid(string raw) { return J.Id(raw) ?? Missing; }
        internal static string Id(string raw) { return Atom(raw, 240) ?? Missing; }
        internal static string Role(SessionData session)
        {
            if (session == null) return Missing;
            return Atom(session.AgentRole, 64) ?? (session.Kind == "guardian" ? "审查智能体" : Missing);
        }

        internal static string State(string status)
        {
            switch (status)
            {
                case "执行中": case "in_progress": case "running": return "执行中";
                case "已完成": case "completed": case "succeeded": return "已完成";
                case "失败": case "failed": case "error": return "失败";
                case "已中止": case "aborted": case "interrupted": return "已中止";
                case "已取消": case "canceled": case "cancelled": return "已取消";
                case "未完成": case "incomplete": return "未完成";
                case "queued": return "排队中";
                default: return "未记录";
            }
        }

        internal static string Source(string source, bool actual)
        {
            if (Atom(source) == null) return null;
            if (source.StartsWith("thread_settings_applied", StringComparison.Ordinal)) return "线程设置";
            if (source.StartsWith("turn_context", StringComparison.Ordinal)) return actual ? "轮级声明" : "轮设置";
            if (source.StartsWith("response_item.configuration_update", StringComparison.Ordinal)) return "轮内配置更新";
            if (source.IndexOf("rerout", StringComparison.OrdinalIgnoreCase) >= 0) return "路由事件";
            if (source == "response" || source.StartsWith("token_usage_record", StringComparison.Ordinal) || source.StartsWith("raw_response_completed", StringComparison.Ordinal) || source.StartsWith("response.", StringComparison.Ordinal))
                return actual ? "回执声明" : "请求记录";
            return actual ? "本地声明" : "显式记录";
        }

        internal static string Parameter(string value, string source, bool actual = false, bool tier = false)
        {
            value = Atom(value);
            string origin = Source(source, actual);
            if (value == null || origin == null) return Missing;
            return (tier ? Tier(value) : value) + " · " + origin;
        }

        private static string Tier(string value)
        {
            switch (value)
            {
                case "default": case "standard": return "Standard";
                case "fast": case "priority": return "Fast";
                case "ultrafast": return "Ultrafast";
                default: return value;
            }
        }

        internal static string WithSource(string value, string source, bool actual = false, bool tier = false)
        {
            string display = Parameter(value, source, actual, tier);
            return display == Missing ? Missing : display + "（" + source + (tier ? " = " + Atom(value) : "") + "）";
        }

        internal static string TurnKey(TurnPoint turn)
        { return turn == null ? null : turn.Sequence > 0 ? "turn/" + turn.Sequence.ToString(Culture) : "turn/id/" + (turn.Id ?? ""); }
        internal static string TurnLabel(long? sequence)
        { return sequence > 0 ? "第 " + Number(sequence) + " 轮" : "轮序未知"; }
        internal static string TurnLabel(TurnPoint turn) { return turn == null ? Missing : TurnLabel(turn.Sequence); }
        internal static string OwnerLabel(SessionData s)
        { return s.Kind == "root" ? "主智能体" : s.Kind == "subagent" || s.Kind == "guardian" ? "本线程（子智能体）" : "本线程"; }

        internal static long? Requests(ReasoningStats s)
        { return s != null && s.ConfirmedRequests > 0 ? (long?)s.ConfirmedRequests : null; }
        internal static string ReceiptCount(ReasoningStats s) { return Number(Requests(s)); }
        internal static string Compactions(ReasoningStats s)
        {
            if (s == null || !s.CompressionCoverageComplete && s.Compressions == 0) return Missing;
            return Number(s.Compressions) + (s.CompressionCoverageComplete ? "" : "（已观测）");
        }
        internal static string SampleCount(ReasoningStats s)
        { return s == null || s.ConfirmedRequests == 0 ? Missing : Number(s.ReasoningRequests) + " / " + Number(s.ConfirmedRequests); }

        internal static string UsageDetail(Usage usage, double? reasoningShare, bool coverageGap = false)
        {
            var u = usage ?? new Usage();
            return "输入 " + Number(u.Input) + "　缓存命中 " + Number(u.Cached) + "　未命中 " + Number(u.Miss) + "　缓存命中率 " + Percent(coverageGap ? null : u.Hit) +
                "\n输出 " + Number(u.Output) + "　其中推理 " + Number(u.Reasoning) + "　非推理输出 " + Number(VisibleOutput(u)) +
                "　推理占比 " + Percent(reasoningShare) + "　总 token " + Number(u.Total);
        }

        internal static string StatsDetail(ReasoningStats s)
        {
            if (s == null) return "尚无可核实用量。";
            return UsageDetail(s.Usage, s.ReasoningShare, s.CoverageGap) + "\n有用量回执的请求 " + ReceiptCount(s) + "　去重用量事件 " + Number(s.UsageEvents) +
                "　其中无独立回执 " + Number(s.LegacyEvents) + "\n单请求推理均值 " + Mean(s.AverageReasoning) + "　峰值 " + Number(s.MaxReasoning) +
                "　有推理计数的回执 " + SampleCount(s) + "　压缩次数 " + Compactions(s);
        }

        internal static string Switch(bool actual, bool settings, long receipts, long actualCoverage)
        {
            string real = actual ? "回执声明有多个值" : receipts > 1 && actualCoverage == receipts ? "逐回执声明未见变化" : "声明覆盖不足，待核实";
            return real + "（" + Number(actualCoverage) + " / " + Number(receipts) + " 个回执含该字段），设置" + (settings ? "有变更记录" : "未见明确变更") + "。";
        }

        internal static string TurnDetail(TurnPoint t, string owner)
        {
            var s = t.Stats;
            return "线程 " + Uuid(owner) + "　轮标识 " + Id(t.Id) + "　根轮 " + (t.RootConflict ? "归属冲突" : Id(t.RootTurnId)) +
                "\n状态 " + State(t.Status) + "　用户触发 " + (t.UserInitiated ? "已核实" : "未记录") +
                "\n开始 " + Time(t.Start) + "　结束 " + Time(t.End) + "　用时 " + Elapsed(t.DurationMs, t.Start, t.End) +
                "\n" + StatsDetail(s) +
                (t.ReportedUsage == null ? "" : "\n带轮标识的累计端点（" + Time(t.ReportedUsageAt) + "）\n" + UsageDetail(t.ReportedUsage,Share(t.ReportedUsage))) +
                "\n轮上下文选择　模型 " + (Atom(t.ContextModel) ?? Missing) + "　推理档位 " + (Atom(t.ContextEffort) ?? Missing) +
                "　服务速度 " + (Atom(t.ContextTier) ?? Missing) + "　轮内受控档位 " + WithSource(t.ControlEffort,t.ControlEffortSource) +
                "\n轮内所记设置　模型 " + WithSource(t.Model, t.ModelSource) + "　推理档位 " + WithSource(t.Effort, t.EffortSource) + "　服务速度 " + WithSource(t.Tier, t.TierSource, false, true) +
                "\n本地回执声明（同值时汇总）　模型 " + WithSource(t.ActualModel, t.ActualModelSource, true) + "　推理档位 " + WithSource(t.ActualEffort, t.ActualEffortSource, true) + "　服务速度 " + WithSource(t.ActualTier, t.ActualTierSource, true, true) +
                (s != null && s.RoutingObserved ? "\n模型路由　有重路由通告" : "") +
                (s == null ? "" : "\n模型　" + Switch(s.ModelChanged,s.ModelSettingsChanged,s.ConfirmedRequests,s.ActualModelRequests) +
                    "\n推理档位　" + Switch(s.EffortChanged,s.EffortSettingsChanged,s.ConfirmedRequests,s.ActualEffortRequests) +
                    "\n服务速度　" + Switch(s.TierChanged,s.TierSettingsChanged,s.ConfirmedRequests,s.ActualTierRequests));
        }

        internal static ReasoningDetailRow TurnRow(TurnPoint t, string owner)
        {
            var s = t.Stats;
            var u = s == null ? new Usage() : s.Usage;
            string key = TurnKey(t);
            return new ReasoningDetailRow(key, new[] { TurnLabel(t), State(t.Status), Number(u.Reasoning), Number(u.Output),
                Percent(s == null ? null : s.ReasoningShare), ReceiptCount(s), Parameter(t.Effort,t.EffortSource), Elapsed(t.DurationMs,t.Start,t.End) },
                TurnDetail(t, owner), u.Reasoning.HasValue ? (decimal?)u.Reasoning.Value : null, key);
        }

        // A time of observation belongs to the journal. Only paired protocol timestamps describe request duration.
        internal static string EventKind(RequestPoint p)
        {
            if (p.IsConfirmedRequest) return "请求用量回执";
            switch (p.EvidenceKind)
            {
                case "record": return "用量记录（无响应 ID）";
                case "snapshot": return "兼容用量快照";
                case "delta": return "累计用量差值";
                default: return "用量记录";
            }
        }

        internal static string RequestSetting(string chosen, string chosenSource, string actual, string actualSource, bool tier = false)
        {
            string result = Parameter(actual,actualSource,true,tier);
            return result != Missing ? result : Parameter(chosen,chosenSource,false,tier);
        }

        internal static string RequestDetail(RequestPoint p, string owner, string label)
        {
            return "归属 " + label + "　线程 " + Uuid(owner) + "　会话标识 " + Id(p.SessionId) + "　轮标识 " + Id(p.TurnId) + "　根轮 " + Id(p.RootTurnId) +
                "\n响应标识 " + Id(p.ResponseId) + "　全线程回执请求序号 " + Number(p.ConfirmedSequence) + "　轮内回执请求序号 " + Number(p.TurnRequestSequence) +
                "\n用量事件序号 " + Number(p.Sequence) + "　轮内事件序号 " + Number(p.TurnSequence > 0 ? (long?)p.TurnSequence : null) +
                "　回执状态 " + (p.IsConfirmedRequest ? State(p.Status) : "不适用") +
                "\n开始 " + Time(p.Start) + "　结束 " + Time(p.End) + "　用时 " + Elapsed(p.DurationMs,p.Start,p.End) + "　记录时间 " + Time(p.ObservedAt) +
                (p.Start.HasValue || p.End.HasValue ? "\n时间取已记录的请求或响应边界。响应创建至完成的区间不含客户端排队和传输时间。" : "") +
                "\n" + UsageDetail(p.Usage, Share(p.Usage)) +
                "\n请求参数或同期设置　模型 " + WithSource(p.Model,p.ModelSource) + "　推理档位 " + WithSource(p.Effort,p.EffortSource) + "　服务速度 " + WithSource(p.Tier,p.TierSource,false,true) +
                "\n本地回执声明　模型 " + WithSource(p.ActualModel,p.ActualModelSource,true) + "　推理档位 " + WithSource(p.ActualEffort,p.ActualEffortSource,true) + "　服务速度 " + WithSource(p.ActualTier,p.ActualTierSource,true,true) +
                "\n服务端实际模型及内部预算　此日志无法独立验证。";
        }

        internal static ReasoningDetailRow EventRow(RequestPoint p, string owner, string label, string turnKey)
        {
            var u = p.Usage ?? new Usage();
            return new ReasoningDetailRow("event/" + owner + "/" + p.Sequence.ToString(Culture), new[] {
                "#" + Number(p.Sequence), label, TurnLabel(p.OwnerTurnSequence), EventKind(p), Number(u.Reasoning), Number(u.Output), Percent(Share(u)),
                RequestSetting(p.Model,p.ModelSource,p.ActualModel,p.ActualModelSource), RequestSetting(p.Effort,p.EffortSource,p.ActualEffort,p.ActualEffortSource), Time(p.ObservedAt) },
                RequestDetail(p,owner,label), null, turnKey);
        }

        internal static bool SameOwner(string id, string owner)
        { return !String.IsNullOrEmpty(id) && !String.IsNullOrEmpty(owner) && String.Equals(id, owner, StringComparison.OrdinalIgnoreCase); }
        internal static bool Owned(RequestPoint p, string owner)
        { return p != null && SameOwner(p.ThreadId, owner); }
        internal static bool Owned(TurnPoint t, string owner)
        { return t != null && SameOwner(t.ThreadId, owner); }
    }
}
