using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using G = DesktopMonitor.Nearby.ReasoningGridData;

namespace DesktopMonitor.Nearby
{
    internal static class ReasoningProjection
    {
        private static readonly ConditionalWeakTable<MonitorFrame, ConditionalWeakTable<SessionData, View>> Views =
            new ConditionalWeakTable<MonitorFrame, ConditionalWeakTable<SessionData, View>>();
        private static readonly ConditionalWeakTable<SessionData,object> ArchiveVersions = new ConditionalWeakTable<SessionData,object>();

        private static object Version(SessionData s)
        { return s == null ? null : ArchiveVersions.GetValue(s,unused => new object()); }
        private static bool Replayable(SessionData s)
        { return Readable(s) && s.UsageCompatibility != "usage-conflict"; }

        internal static void Hover(MonitorFrame frame, SessionData session, IndicatorSnapshot target)
        {
            if (target == null) return;
            View view = GetView(frame, session);
            target.Reasoning = view == null ? new IndicatorReasoning { Scope = "本轮", State = "待核实", Note = "等待可核实的会话用量记录" } : view.HoverData.Value;
        }

        internal static ReasoningDetailsSnapshot Details(MonitorFrame frame, SessionData session, DateTime verifiedUtc)
        {
            View view = GetView(frame,session);
            return view == null ? null : view.Details(verifiedUtc);
        }

        internal static bool CanReadArchive(MonitorFrame frame, SessionData root, string ownerId)
        {
            View view = GetView(frame, root);
            string id = J.Id(ownerId);
            return view != null && id != null && view.ArchiveOwners.Value.Any(o => o.Available && G.SameOwner(o.Id,id));
        }

        // Pages are ordered by the reducer's zero-based window. Visible identifiers and ordinals come from each row.
        internal static ReasoningDetailTable ArchiveRows(RequestPoint[] requests, TurnPoint[] turns, bool requestRows,
                                                         string ownerId, long first, string note)
        {
            string owner = J.Id(ownerId);
            var rows = new List<ReasoningDetailRow>();
            if (owner != null && first >= 0)
            {
                if (requestRows && requests != null)
                    foreach (var p in requests.Take(1024)) if (G.Owned(p,owner)) rows.Add(G.EventRow(p,owner,"所选线程",null));
                if (!requestRows && turns != null)
                    foreach (var t in turns.Take(1024)) if (G.Owned(t,owner)) rows.Add(G.TurnRow(t,owner));
            }
            string order = requestRows ? "所选线程的独立用量事件，按本地记录顺序排列。有响应标识和归属证据的用量回执才计入请求数。" :
                "所选线程的轮次，按首次出现顺序排列。每轮推理计数来自该线程已归属的用量。";
            return new ReasoningDetailTable(String.IsNullOrWhiteSpace(note) ? order : note + "　" + order,
                requestRows ? G.EventColumns : G.TurnColumns, rows);
        }

        private static bool Readable(SessionData s)
        { return AgentReasoning.MeterAvailable(s) && J.Id(s.Id) != null; }

        private static View GetView(MonitorFrame f, SessionData s)
        {
            if (f == null || f.Paused || f.ReaderStopped || !Readable(s)) return null;
            var sessions = Views.GetValue(f, frame => new ConditionalWeakTable<SessionData,View>());
            View existing;
            if (sessions.TryGetValue(s,out existing)) return existing;
            // The binding supplies the exact immutable SessionData from this frame. An older frame may have the same ID.
            bool present = false;
            foreach (var item in f.Sessions ?? new SessionData[0])
            {
                if (Object.ReferenceEquals(item,s)) present = true;
                else if (item != null && G.SameOwner(item.Id,s.Id)) return null;
            }
            if (!present) return null;
            return sessions.GetValue(s, selected => new View(f,selected));
        }

        private sealed class View
        {
            private const int RecentEventLimit = 512;
            private static readonly string[] OverviewColumns = { "指标", "本线程", "已观测子智能体", "合计" };
            private static readonly string[] AgentColumns = { "主体", "层级", "日志状态", "推理 token", "输出 token", "推理占比", "已回报请求", "模型 / 推理档位" };
            private readonly MonitorFrame frame;
            private readonly SessionData owner;
            private readonly string id, selfLabel;
            private readonly TurnPoint[] turns;
            private readonly TurnPoint current, completed, completedUser, focus;
            private readonly Dictionary<string,Lazy<AgentReasoningReport>> reports = new Dictionary<string,Lazy<AgentReasoningReport>>(StringComparer.Ordinal);
            private readonly Lazy<ReasoningDetailTable> history;
            private readonly Lazy<ReasoningDetailsScope[]> scopes;
            private readonly ReasoningDetailsScope all;
            internal readonly Lazy<IndicatorReasoning> HoverData;
            internal readonly Lazy<ReasoningArchiveOwner[]> ArchiveOwners;

            internal View(MonitorFrame f, SessionData s)
            {
                frame = f; owner = s; id = J.Id(s.Id); selfLabel = G.OwnerLabel(s);
                turns = (s.Turns ?? new TurnPoint[0]).Where(t => G.Owned(t,id)).ToArray();
                current = G.Owned(s.CurrentTurn,id) ? s.CurrentTurn : null;
                // An older-created overlapping turn can finish after a later-created one.
                completed = LatestCompleted(s.TurnIndex != null && s.TurnIndex.Length != 0 ? s.TurnIndex : turns);
                completedUser = G.Owned(s.LastCompletedUserTurn,id) && s.LastCompletedUserTurn.UserInitiated && G.State(s.LastCompletedUserTurn.Status) == "已完成"
                    ? s.LastCompletedUserTurn : LatestCompleted(turns.Where(t => t.UserInitiated));
                focus = current != null && G.State(current.Status) == "执行中" ? current :
                    (s.Kind == "root" ? completedUser : null) ?? completed ?? current ?? turns.LastOrDefault();
                history = new Lazy<ReasoningDetailTable>(() => new ReasoningDetailTable(
                    "本线程最近 " + G.Number(turns.Length) + " 轮，已观察到 " + G.Number(owner.TurnCount) + " 轮。空缺的推理计数保留为空。选中一轮可比较子智能体，更早记录可按页查看。",
                    G.TurnColumns, turns.Select(t => G.TurnRow(t,id))));
                scopes = new Lazy<ReasoningDetailsScope[]>(MakeScopes);
                all = MakeScope(null);
                HoverData = new Lazy<IndicatorReasoning>(MakeHover);
                ArchiveOwners = new Lazy<ReasoningArchiveOwner[]>(MakeArchiveOwners);
            }

            private TurnPoint LatestCompleted(IEnumerable<TurnPoint> items)
            {
                TurnPoint result = null;
                foreach (var t in items)
                {
                    if (!G.Owned(t,id) || G.State(t.Status) != "已完成") continue;
                    if (result == null || Nullable.Compare(t.End,result.End) > 0 || t.End == result.End && t.Sequence > result.Sequence) result = t;
                }
                return result;
            }

            private static bool SameTurn(TurnPoint a, TurnPoint b)
            { return a != null && b != null && a.Id != null && String.Equals(a.Id,b.Id,StringComparison.Ordinal); }
            private string FocusLabel()
            {
                if (focus == null) return "本轮";
                string status = G.State(focus.Status);
                if (status == "执行中") return "本轮";
                if (SameTurn(focus,completedUser)) return "最近已完成用户轮";
                if (SameTurn(focus,completed)) return owner.Kind == "subagent" || owner.Kind == "guardian" ? "最近已完成子轮" : "最近已完成轮";
                return focus.End.HasValue || status == "失败" || status == "已中止" || status == "已取消" ? "最近结束轮" : "最近记录轮";
            }

            // All callers use the same report for the selected turn, including the session-wide columns in that report.
            private AgentReasoningReport Report(TurnPoint t)
            {
                var target = t ?? focus;
                string key = G.TurnKey(target) ?? "*";
                Lazy<AgentReasoningReport> result;
                lock (reports)
                {
                    if (!reports.TryGetValue(key,out result)) reports.Add(key,result = new Lazy<AgentReasoningReport>(() => AgentReasoning.Build(frame,owner,target)));
                }
                return result.Value;
            }

            private static string ChildLabel(int index) { return "子智能体 " + G.Number(index + 1); }
            private ReasoningArchiveOwner[] MakeArchiveOwners()
            {
                // A repeated UUID may refer to multiple physical rollouts. Explicit replay requires one verified source.
                var count = new Dictionary<string,int>(StringComparer.Ordinal);
                foreach (var s in frame.Sessions.Distinct())
                {
                    string key = s == null ? null : J.Id(s.Id);
                    if (key == null) continue;
                    int n; count.TryGetValue(key,out n); count[key] = n + 1;
                }
                bool rootAvailable = count[id] == 1 && Replayable(owner);
                var result = new List<ReasoningArchiveOwner> { new ReasoningArchiveOwner(id,selfLabel + (rootAvailable ? "" : " · 日志待核实"),rootAvailable,Version(owner)) };
                var members = Report(null).Members;
                for (int i = 0; i < members.Length; i++)
                {
                    var m = members[i];
                    string key = J.Id(m.Id);
                    if (key == null || key == id) continue;
                    int n;
                    bool available = m.ArchiveEligible && Replayable(m.Session) && G.SameOwner(m.Session.Id,key) && count.TryGetValue(key,out n) && n == 1;
                    result.Add(new ReasoningArchiveOwner(key,ChildLabel(i) + (available ? "" : " · 日志待核实"),available,Version(m.Session)));
                }
                return result.ToArray();
            }

            private ReasoningDetailsScope[] MakeScopes()
            {
                var visible = new List<TurnPoint>(turns);
                if (focus != null && !visible.Any(t => SameTurn(focus,t))) visible.Add(focus);
                if (completed != null && !visible.Any(t => SameTurn(completed,t))) visible.Add(completed);
                if (completedUser != null && !visible.Any(t => SameTurn(completedUser,t))) visible.Add(completedUser);
                return visible.OrderByDescending(t => t.Sequence).Select(MakeScope).ToArray();
            }

            private ReasoningDetailsScope MakeScope(TurnPoint t)
            {
                string caption = t == null ? "会话累计" : G.TurnLabel(t) + " · " + G.State(t.Status);
                if (SameTurn(t,current) && G.State(t.Status) == "执行中") caption += "（当前）";
                else if (SameTurn(t,completedUser)) caption += "（最近已完成用户轮）";
                else if (SameTurn(t,completed)) caption += "（最近已完成）";
                return new ReasoningDetailsScope(G.TurnKey(t) ?? "*", caption, () => Overview(t), () => Events(t), () => Agents(t));
            }

            internal ReasoningDetailsSnapshot Details(DateTime verifiedUtc)
            {
                string coverage = CoverageNote(owner);
                return new ReasoningDetailsSnapshot(id,verifiedUtc,coverage,history.Value,all,scopes.Value,ArchiveOwners.Value);
            }

            private static string CoverageNote(SessionData s)
            {
                if (s.UsageCompatibility == "usage-conflict") return "部分计量字段存在冲突，受影响的数值和派生比率已撤下。";
                if (s.UsageCompatibility == "usage-fields") return "部分用量字段缺失，均值与峰值只用含推理计数的请求回执。";
                if (s.Partial || s.AttributionUncertain || s.Stats != null && s.Stats.CoverageGap) return "当前显示可归属的已观测用量，日志覆盖有缺口。";
                return "按本地协议记录计量，缓存属于输入，推理属于输出。";
            }

            private static string TurnValue(string value, string source, string actual, string actualSource, bool changed, bool settingsChanged,
                                            long actualCount,long receipts,bool tier = false)
            {
                if (changed) return "回执声明混合";
                string v = G.RequestSetting(value,source,actual,actualSource,tier);
                if (actualCount > 0 && actualCount < receipts && G.Parameter(actual,actualSource,true,tier) != G.Missing) v += "（部分）";
                if (settingsChanged) return v == G.Missing ? "设置有变更" : v + " · 设置有变更";
                return v == G.Missing ? null : v;
            }

            private static string Optional(string value) { return value == G.Missing ? null : value; }
            private RequestPoint LastReceipt(TurnPoint turn)
            {
                var saved = turn == null ? owner.LastConfirmed : turn.LastConfirmed;
                if (G.Owned(saved,id) && saved.IsConfirmedRequest && (turn == null || saved.TurnId == turn.Id)) return saved;
                // A later correction can withdraw the cached last receipt without invalidating an earlier independent response.
                return (owner.Samples ?? new RequestPoint[0]).Where(p => G.Owned(p,id) && p.IsConfirmedRequest &&
                    (turn == null || p.TurnId == turn.Id)).OrderByDescending(p => p.ConfirmedSequence).FirstOrDefault();
            }

            private long? SessionCompressions()
            {
                var stats = owner.Stats;
                return stats != null && (stats.CompressionCoverageComplete || stats.Compressions > 0) ? (long?)stats.Compressions :
                    owner.Compressions > 0 ? (long?)owner.Compressions : null;
            }

            private IndicatorReasoning MakeHover()
            {
                var t = focus;
                if (t == null) return new IndicatorReasoning { Scope = "对话", State = "待核实", Note = "尚无可归属的轮次", Compressions = SessionCompressions(),
                    Model = Optional(G.Parameter(owner.Model,owner.ModelSource)), Effort = Optional(G.Parameter(owner.Effort,owner.EffortSource)),
                    Speed = Optional(G.Parameter(owner.Tier,owner.TierSource,false,true)) };
                var s = t.Stats ?? new ReasoningStats();
                var u = s.Usage ?? new Usage();
                var r = Report(t);
                var last = LastReceipt(t);
                var h = new IndicatorReasoning {
                    Scope = FocusLabel(), State = G.State(t.Status),
                    Model = TurnValue(t.Model,t.ModelSource,t.ActualModel,t.ActualModelSource,s.ModelChanged,s.ModelSettingsChanged,s.ActualModelRequests,s.ConfirmedRequests),
                    Effort = TurnValue(t.Effort,t.EffortSource,t.ActualEffort,t.ActualEffortSource,s.EffortChanged,s.EffortSettingsChanged,s.ActualEffortRequests,s.ConfirmedRequests),
                    Speed = TurnValue(t.Tier,t.TierSource,t.ActualTier,t.ActualTierSource,s.TierChanged,s.TierSettingsChanged,s.ActualTierRequests,s.ConfirmedRequests,true),
                    Compressions = SessionCompressions(),
                    Reasoning = u.Reasoning, Output = u.Output, ShareUnavailable = !s.ReasoningShare.HasValue,
                    Requests = G.Requests(s), MeanReasoning = s.ReasoningRequests > 0 ? (decimal?)(s.ReasoningNumerator / s.ReasoningRequests) : null,
                    PeakReasoning = s.MaxReasoning,
                    LastReasoning = last == null || last.Usage == null ? null : last.Usage.Reasoning, LastOutput = last == null || last.Usage == null ? null : last.Usage.Output,
                    LastModel = last == null ? null : Optional(G.RequestSetting(last.Model,last.ModelSource,last.ActualModel,last.ActualModelSource)),
                    LastEffort = last == null ? null : Optional(G.RequestSetting(last.Effort,last.EffortSource,last.ActualEffort,last.ActualEffortSource))
                };
                if (SameTurn(t,current) && G.State(t.Status) == "执行中")
                {
                    if (h.Model == null && G.Source(owner.ModelSource,false) == "线程设置") h.Model = Optional(G.Parameter(owner.Model,owner.ModelSource));
                    if (h.Effort == null && G.Source(owner.EffortSource,false) == "线程设置") h.Effort = Optional(G.Parameter(owner.Effort,owner.EffortSource));
                    if (h.Speed == null && G.Source(owner.TierSource,false) == "线程设置") h.Speed = Optional(G.Parameter(owner.Tier,owner.TierSource,false,true));
                }
                if (r.HasAgentEvidence && (r.Participating > 0 || r.Created > 0 || r.Completed > 0))
                {
                    var a = new List<IndicatorAgent>();
                    AddAgent(a,selfLabel,r.Self); AddAgent(a,"已观测子智能体",r.Children); AddAgent(a,"主子合计",r.Combined);
                    h.Agents = a.ToArray();
                }
                if (s.CoverageGap || owner.AttributionUncertain) h.Note = "覆盖有缺口，显示已观测值";
                else if (s.LegacyEvents > 0 && s.ConfirmedRequests == 0) h.Note = "仅见用量记录，请求次数待核实";
                else if (last != null && s.ReasoningRequests < s.ConfirmedRequests) h.Note = "均值和峰值取有推理计数的回执";
                else if (r.HasRoundEvidence && r.Partial) h.Note = "子智能体用量为已观测小计";
                else if (owner.Stats != null && !owner.Stats.CompressionCoverageComplete && h.Compressions > 0) h.Note = "会话压缩次数为已观测小计";
                else if (r.AstraMaxState == "已核实不一致") h.Note = "本地回执声明与 Astra / Max 期望不符";
                else if (r.ConfiguredAstraMaxState == "已核实不一致") h.Note = "有轮设置与 Astra / Max 期望不符";
                else if (owner.Kind == "root" && SameTurn(focus,completed) && !focus.UserInitiated) h.Note = "该完成轮的用户触发来源未核实";
                if (s.RoutingObserved) h.Note = String.IsNullOrEmpty(h.Note) ? "有重路由通告" : "有重路由通告 · " + h.Note;
                return h;
            }

            private static void AddAgent(ICollection<IndicatorAgent> rows,string label,ReasoningStats s)
            {
                var u = s == null ? null : s.Usage;
                rows.Add(new IndicatorAgent(label,u == null ? null : u.Reasoning,u == null ? null : u.Output));
            }

            private static void Field(List<ReasoningDetailRow> rows,string key,string caption,string self,string detail)
            { rows.Add(new ReasoningDetailRow(key,new[] { caption, self ?? G.Missing, G.Missing, G.Missing },detail)); }

            private static void Metric(List<ReasoningDetailRow> rows,string key,string caption,ReasoningStats[] subjects,
                                       Func<ReasoningStats,string> display,string detail)
            {
                var cells = new[] { caption, G.Missing, G.Missing, G.Missing };
                for (int i = 0; i < subjects.Length; i++) if (subjects[i] != null) cells[i + 1] = display(subjects[i]);
                rows.Add(new ReasoningDetailRow(key,cells,detail));
            }

            private static string Summary(TurnPoint t)
            {
                if (t == null) return "未观察到";
                var u = t.Stats == null ? null : t.Stats.Usage;
                return G.TurnLabel(t) + " · " + G.State(t.Status) + " · 推理 " + G.Number(u == null ? null : u.Reasoning);
            }

            private static string KnownCount(int count,bool observed,bool incomplete)
            { return count > 0 ? G.Number(count) + (incomplete ? "（已观测）" : "") : observed && !incomplete ? "0" : G.Missing; }

            private static long? ThreadSum(IList<SessionData> sources,Func<Usage,long?> field)
            {
                if (sources.Count == 0) return null;
                decimal sum = 0;
                foreach (var session in sources)
                {
                    if (!Readable(session) || session.Total == null) return null;
                    long? n = field(session.Total);
                    if (!n.HasValue || n < 0) return null;
                    sum += n.Value;
                }
                return sum <= long.MaxValue ? (long?)sum : null;
            }

            private static string ThreadPair(IList<SessionData> sources)
            {
                if (sources.Count == 0) return G.Missing;
                return G.Number(ThreadSum(sources,u => u.Reasoning)) + " / " + G.Number(ThreadSum(sources,u => u.Output));
            }

            private void AddThreadTotals(List<ReasoningDetailRow> rows,AgentReasoningReport r)
            {
                var children = r.Members.Select(m => m.ArchiveEligible ? m.Session : null).ToList();
                string childTotals = ThreadPair(children);
                children.Add(owner);
                var u = owner.Total ?? new Usage();
                rows.Add(new ReasoningDetailRow("thread-total",new[] {"关联会话累计推理 / 输出", G.Number(u.Reasoning) + " / " + G.Number(u.Output), childTotals, ThreadPair(children)},
                    "每个已核实线程的累计读数可来自独立用量累加，也可由明确的线程累计端点恢复。范围跨轮，总计不与本轮小计相加。某个已知成员的该项计量不可用时，对应的合计留空。\n本线程累计记录 " + G.Time(owner.UsageAt) + "\n" + G.UsageDetail(u,G.Share(u))));
            }

            private ReasoningDetailTable Overview(TurnPoint t)
            {
                var r = Report(t);
                bool round = t != null;
                var related = round ? r.Children : r.SessionChildren;
                var self = round ? t.Stats : r.SessionSelf;
                var total = round ? r.Combined : r.SessionCombined;
                var stats = new[] { self, related, total };
                var rows = new List<ReasoningDetailRow>();
                if (round)
                {
                    Field(rows,"state","轮次",Summary(t),G.TurnDetail(t,id));
                    Field(rows,"time","开始 / 结束",G.Time(t.Start) + "  /  " + G.Time(t.End),"本地轮事件时间。轮耗时 " + G.Elapsed(t.DurationMs,t.Start,t.End) + "。");
                }
                else
                {
                    var active = current != null && G.State(current.Status) == "执行中" ? current : null;
                    Field(rows,"current","正在执行轮",Summary(active),active == null ? "尚未观察到可识别的执行中轮次。" : G.TurnDetail(active,id));
                    if (owner.Kind == "root") Field(rows,"recent-user","最近已完成用户轮",Summary(completedUser),completedUser == null ? "尚未观察到有用户触发证据的已完成轮。" : G.TurnDetail(completedUser,id));
                    if (owner.Kind != "root" || !SameTurn(completed,completedUser))
                        Field(rows,"recent-complete","最近已完成轮",Summary(completed),completed == null ? "尚未观察到明确完成的轮次。" : G.TurnDetail(completed,id));
                }
                Metric(rows,"reasoning","推理 token",stats,s => G.Number(s.Usage.Reasoning),"输出中计作推理的 token。同一线程的镜像记录先按协议去重。");
                Metric(rows,"output","输出 token",stats,s => G.Number(s.Usage.Output),"总输出包含推理输出。");
                Metric(rows,"nonreasoning","非推理输出 token",stats,s => G.Number(G.VisibleOutput(s.Usage)),"输出减去其中的推理输出。两个量须在同一范围内都可核实。");
                Metric(rows,"share","推理占输出比例",stats,s => G.Percent(s.ReasoningShare),"本列推理 token 之和除以输出 token 之和。输出为零或覆盖不足时留空。");
                Metric(rows,"input","输入 token",stats,s => G.Number(s.Usage.Input),"输入已包含缓存命中部分。");
                Metric(rows,"cached","缓存命中输入",stats,s => G.Number(s.Usage.Cached),"逐次独立用量中已计入输入的缓存 token。");
                Metric(rows,"uncached","缓存未命中输入",stats,s => G.Number(s.Usage.Miss),"本列输入减去缓存命中输入。任一输入字段未知时留空。");
                Metric(rows,"cache-rate","缓存命中率",stats,s => G.Percent(s.CoverageGap ? null : s.Usage.Hit),"缓存命中输入之和除以输入之和。零分母和覆盖缺口均留空。");
                Metric(rows,"total","总 token",stats,s => G.Number(s.Usage.Total),"使用日志中的总 token。缓存和推理分别已包含在输入和输出中。");
                Metric(rows,"requests","已回报请求",stats,G.ReceiptCount,"具有独立响应标识、可核实线程和轮归属的用量回执。已回报的未完成响应也可能有用量。无回执的尝试数未知。");
                Metric(rows,"events","其他用量记录",stats,s => s.UsageEvents > 0 ? G.Number(s.LegacyEvents) : G.Missing,"已去重的无独立请求回执记录，包括可核实的兼容快照或累计差值。");
                Metric(rows,"request-mean","单次请求平均推理",stats,s => G.Mean(s.AverageReasoning),"有推理计数的回执推理 token 总和除以这些回执的个数，含显式零值。");
                Metric(rows,"request-peak","单次请求推理峰值",stats,s => G.Number(s.MaxReasoning),"有推理计数的已回报请求中的最大值。");
                Metric(rows,"request-samples","有推理值 / 已回报请求",stats,G.SampleCount,"均值和峰值都只使用分子所示的回执。缺少推理计数的回执仍计入分母。");
                Metric(rows,"compressions","已记录压缩次数",stats,G.Compactions,"可归属的压缩事件按同次压缩的不同日志形式去重。缺少连续覆盖且未见压缩时留空。");
                AddThreadTotals(rows,r);
                if (round && t.ReportedUsage != null)
                    Field(rows,"turn-endpoint","轮累计端点推理 / 输出",G.Number(t.ReportedUsage.Reasoning) + " / " + G.Number(t.ReportedUsage.Output),
                        "带明确线程和轮归属的 turn_token_usage 在 " + G.Time(t.ReportedUsageAt) + " 的端点。可包含未独立回报的用量。\n" + G.UsageDetail(t.ReportedUsage,G.Share(t.ReportedUsage)));
                AddSettings(rows,t);
                RequestPoint last = LastReceipt(t);
                bool known = last != null;
                Field(rows,"last-request","最近有回执请求",known ? "#" + G.Number(last.ConfirmedSequence) + " · " + G.TurnLabel(last.OwnerTurnSequence) : G.Missing,
                    known ? G.RequestDetail(last,id,selfLabel) : "最近请求的独立回执身份尚待核实。");
                Field(rows,"last-model","最近请求模型",known ? G.RequestSetting(last.Model,last.ModelSource,last.ActualModel,last.ActualModelSource) : G.Missing,
                    known ? "本地回执声明　" + G.WithSource(last.ActualModel,last.ActualModelSource,true) + "\n请求参数或当轮配置　" + G.WithSource(last.Model,last.ModelSource) : "等待有模型字段的请求回执。");
                Field(rows,"last-effort","最近请求推理档位",known ? G.RequestSetting(last.Effort,last.EffortSource,last.ActualEffort,last.ActualEffortSource) : G.Missing,
                    known ? "本地回执声明　" + G.WithSource(last.ActualEffort,last.ActualEffortSource,true) + "\n请求参数或当轮配置　" + G.WithSource(last.Effort,last.EffortSource) : "等待有推理档位字段的请求回执。");
                if (round)
                {
                    AddFamilyValue(rows,"child-created","本轮创建子智能体",KnownCount(r.Created,r.HasRoundEvidence,r.Partial),"具有本轮明确创建事件的不同子线程数。");
                    AddFamilyValue(rows,"child-participating","本轮参与子智能体",KnownCount(r.Participating,r.HasRoundEvidence,r.Partial),"有本轮用量归属、明确互动或完成事件的不同子线程数。");
                    AddFamilyValue(rows,"child-completed","本轮完成子智能体",KnownCount(r.Completed,r.HasRoundEvidence,r.Partial),"本轮发生明确完成事件的不同子线程数。完成后仍保留在明细中。");
                }
                AddFamilyValue(rows,"child-active","最近日志显示活动",r.Active.HasValue ? G.Number(r.Active) : r.ObservedActive > 0 ? "至少 " + G.Number(r.ObservedActive) : G.Missing,
                    "按各子线程的最新可证状态统计活动数，独立于某轮的创建数与完成数。" + r.Coverage + "。");
                int match = round ? r.ConfiguredMatch : r.SessionConfiguredMatch;
                int mismatch = round ? r.ConfiguredMismatch : r.SessionConfiguredMismatch;
                int missing = round ? r.ConfiguredUnknown : r.SessionConfiguredUnknown;
                rows.Add(new ReasoningDetailRow("configured-check",new[] {"Astra / Max 设置核对",G.Missing,G.Missing,round ? r.ConfiguredAstraMaxState : r.SessionConfiguredAstraMaxState},
                    (round ? "本轮所选线程与已证实参与的子智能体。" : "本线程及关联子智能体各自最近一轮的可证设置。") +
                    "期望 gpt-6.2-astra / max。主体一致 " + G.Number(match) + "，不一致 " + G.Number(mismatch) + "，待核实 " + G.Number(missing) + "。依据同轮配置字段。"));
                rows.Add(new ReasoningDetailRow("actual-check",new[] {"Astra / Max 本地回执声明核对",G.Missing,G.Missing,round ? r.AstraMaxState : r.SessionAstraMaxState},
                    "期望 gpt-6.2-astra / max。" + ActualDetail(total) + "本地回执出现明确反例时可判断声明存在偏差。全部声明一致需要逐请求成对的模型和档位字段以及覆盖证据。可在请求行查看字段来源。"));
                return new ReasoningDetailTable((round ? "本轮已归属用量。" : "本线程与关联子智能体的会话累计用量。") + r.Coverage + "。选择行查看依据。",OverviewColumns,rows);
            }

            private static void AddFamilyValue(List<ReasoningDetailRow> rows,string key,string label,string value,string detail)
            { rows.Add(new ReasoningDetailRow(key,new[] {label,G.Missing,value,G.Missing},detail)); }

            private static string ActualDetail(ReasoningStats stats)
            {
                if (stats == null) return "尚无可核实请求。";
                return "已回报请求 " + G.Number(stats.ConfirmedRequests) + "，同时声明模型和档位 " + G.Number(stats.ActualPairRequests) +
                    "，声明符合 " + G.Number(stats.AstraMaxRequests) + "，声明中至少一项不符 " + G.Number(stats.MismatchAstraMaxRequests) + "。";
            }

            private void AddSettings(List<ReasoningDetailRow> rows,TurnPoint t)
            {
                Field(rows,"server-execution","服务器实际模型 / 内部推理预算","本日志无法独立验证",
                    "服务端最终模型、内部推理预算及实际服务优先级需要独立的服务端证据。本地回执声明保留其来源字段。推理 token 表示已经回报的用量。");
                if (t == null)
                {
                    Field(rows,"global-default","全局默认","未采集","当前数据来自本地会话协议，未采集全局配置文件。");
                    string at = "\n线程设置记录时间 " + G.Time(owner.ThreadSettingsAt);
                    Field(rows,"thread-model","线程设置模型",G.Parameter(owner.ThreadModel,"thread_settings_applied.model"),G.WithSource(owner.ThreadModel,"thread_settings_applied.model") + at);
                    Field(rows,"thread-effort","线程设置推理档位",G.Parameter(owner.ThreadEffort,"thread_settings_applied.reasoning_effort"),G.WithSource(owner.ThreadEffort,"thread_settings_applied.reasoning_effort") + at);
                    Field(rows,"thread-tier","线程设置服务速度",G.Parameter(owner.ThreadTier,"thread_settings_applied.service_tier",false,true),G.WithSource(owner.ThreadTier,"thread_settings_applied.service_tier",false,true) + at);
                    Field(rows,"model","对话最近模型设置",G.Parameter(owner.Model,owner.ModelSource),G.WithSource(owner.Model,owner.ModelSource));
                    Field(rows,"effort","对话最近推理设置",G.Parameter(owner.Effort,owner.EffortSource),G.WithSource(owner.Effort,owner.EffortSource));
                    Field(rows,"tier","对话最近速度设置",G.Parameter(owner.Tier,owner.TierSource,false,true),G.WithSource(owner.Tier,owner.TierSource,false,true));
                    return;
                }
                var s = t.Stats ?? new ReasoningStats();
                Field(rows,"context-choice","轮上下文所选模型 / 档位",SelectionPair(t),"turn_context 顶层或其协作模式设置记录的轮次选择。\n上下文中的服务速度　" + (G.Atom(t.ContextTier) ?? G.Missing));
                Field(rows,"request-control","轮内请求控制档位",G.Parameter(t.ControlEffort,t.ControlEffortSource),
                    "宿主标记的 configuration_update 当前控制字段。\n" + G.WithSource(t.ControlEffort,t.ControlEffortSource));
                Setting(rows,"model","模型",t.Model,t.ModelSource,t.ActualModel,t.ActualModelSource,s.ModelSettingsChanged,s.ModelChanged,s.ConfirmedRequests,s.ActualModelRequests,false);
                Setting(rows,"effort","推理档位",t.Effort,t.EffortSource,t.ActualEffort,t.ActualEffortSource,s.EffortSettingsChanged,s.EffortChanged,s.ConfirmedRequests,s.ActualEffortRequests,false);
                Setting(rows,"tier","服务速度",t.Tier,t.TierSource,t.ActualTier,t.ActualTierSource,s.TierSettingsChanged,s.TierChanged,s.ConfirmedRequests,s.ActualTierRequests,true);
                if (s.RoutingObserved) Field(rows,"routing","本轮模型路由","有重路由通告","本地事件记录了请求模型与路由目标。跨请求的模型变化按各次回执声明分别核对。");
                bool covered = !s.CoverageGap && s.LegacyEvents == 0 && s.ConfirmedRequests > 1 && s.ActualModelRequests == s.ConfirmedRequests &&
                    s.ActualEffortRequests == s.ConfirmedRequests && s.ActualTierRequests == s.ConfirmedRequests;
                string mixed = s.Mixed || s.ConfirmedSwitch ? "回执声明有多种取值" : s.SettingsChanged ? "已见设置变更" : covered ? "回执声明未见混合" : "待核实";
                Field(rows,"mixed","本轮是否混合",mixed,"本地回执声明的模型、档位或速度出现多个不同值时显示混合。另列轮上下文设置变更与明确的本地路由事件。");
            }

            private static void Setting(List<ReasoningDetailRow> rows,string key,string name,string value,string source,string actual,string actualSource,
                                        bool settingsChanged,bool changed,long receipts,long actualCount,bool tier)
            {
                Field(rows,key,"本轮" + name + "设置",G.Parameter(value,source,false,tier),G.WithSource(value,source,false,tier));
                string result = changed ? "回执声明有多个值" : G.Parameter(actual,actualSource,true,tier);
                if (result != G.Missing && actualCount < receipts) result += "（部分回执）";
                Field(rows,key + "-actual","回执声明" + name,result,
                    G.WithSource(actual,actualSource,true,tier) + "\n" + G.Switch(changed,settingsChanged,receipts,actualCount));
                string change = changed ? "回执声明有变更" : settingsChanged ? "设置有变更" : receipts > 1 && actualCount == receipts ? "回执声明未见变化" : "待核实";
                Field(rows,key + "-change","本轮" + name + "切换",change,G.Switch(changed,settingsChanged,receipts,actualCount));
            }

            private sealed class VisibleEvent : IComparable<VisibleEvent>
            {
                internal RequestPoint Point;
                internal string Owner, Label, TurnKey;
                public int CompareTo(VisibleEvent other)
                {
                    int n = Nullable.Compare(Point.ObservedAt,other.Point.ObservedAt);
                    if (n == 0) n = String.CompareOrdinal(Owner,other.Owner);
                    return n == 0 ? Point.Sequence.CompareTo(other.Point.Sequence) : n;
                }
            }

            private static void CollectEvents(SortedSet<VisibleEvent> kept,SessionData source,string label,HashSet<string> turnsInScope,
                                              string scopeKey,ref long observed)
            {
                // With a meter gap only closed local turns separately approved by TurnMeterAvailable can reach this path.
                if (source == null || !Readable(source) && (turnsInScope == null || turnsInScope.Count == 0)) return;
                string sourceId = J.Id(source.Id);
                foreach (var p in source.Samples ?? new RequestPoint[0])
                {
                    if (!G.Owned(p,sourceId) || turnsInScope != null && !turnsInScope.Contains(p.TurnId)) continue;
                    observed++;
                    if (kept.Count == RecentEventLimit && Nullable.Compare(p.ObservedAt,kept.Min.Point.ObservedAt) < 0) continue;
                    kept.Add(new VisibleEvent { Point = p, Owner = sourceId, Label = label, TurnKey = scopeKey });
                    if (kept.Count > RecentEventLimit) kept.Remove(kept.Min);
                }
            }

            private ReasoningDetailTable Events(TurnPoint t)
            {
                var kept = new SortedSet<VisibleEvent>();
                long observed = 0;
                string key = G.TurnKey(t);
                var r = Report(t);
                var ownersTurns = t == null ? null : new HashSet<string>(new[] {t.Id},StringComparer.Ordinal);
                CollectEvents(kept,owner,selfLabel,ownersTurns,key,ref observed);
                for (int i = 0; i < r.Members.Length; i++)
                {
                    var m = r.Members[i];
                    if (t == null ? !m.ArchiveEligible || !Readable(m.Session) : !m.RoundMeterAvailable) continue;
                    var childTurns = t == null ? null : new HashSet<string>(m.Turns.Where(child => AgentReasoning.TurnMeterAvailable(m.Session,child)).Select(child => child.Id),StringComparer.Ordinal);
                    CollectEvents(kept,m.Session,ChildLabel(i),childTurns,key,ref observed);
                }
                string note = "每线程保留最近 256 条去重用量，合并列出 " + G.Number(kept.Count) + " 条，最近记录在前。";
                if (observed > kept.Count) note += "本视图最多显示 " + G.Number(RecentEventLimit) + " 条。";
                note += "更早用量可在完整历史选择相应线程。回报时间是日志记录时间。";
                return new ReasoningDetailTable(note,G.EventColumns,kept.Reverse().Select(e => G.EventRow(e.Point,e.Owner,e.Label,e.TurnKey)));
            }

            private static string Pair(TurnPoint t)
            {
                if (t == null) return G.Missing;
                var s = t.Stats ?? new ReasoningStats();
                string model = TurnValue(t.Model,t.ModelSource,t.ActualModel,t.ActualModelSource,s.ModelChanged,s.ModelSettingsChanged,s.ActualModelRequests,s.ConfirmedRequests);
                string effort = TurnValue(t.Effort,t.EffortSource,t.ActualEffort,t.ActualEffortSource,s.EffortChanged,s.EffortSettingsChanged,s.ActualEffortRequests,s.ConfirmedRequests);
                return model == null && effort == null ? G.Missing : (model ?? G.Missing) + " / " + (effort ?? G.Missing);
            }

            private static string MemberState(string value)
            {
                // The family reducer maps an explicit idle/completed state to 已完成, distinct from an explicit close.
                return value == "已完成" ? "空闲（已完成）" : value == "未知" || value == null ? "待核实" : value;
            }

            private static string[] AgentCells(string name,string depth,string state,ReasoningStats stats,string settings)
            {
                var u = stats == null ? null : stats.Usage;
                return new[] {name,depth,state,G.Number(u == null ? null : u.Reasoning),G.Number(u == null ? null : u.Output),
                    G.Percent(stats == null ? null : stats.ReasoningShare),G.ReceiptCount(stats),settings ?? G.Missing};
            }

            private static string RelatedTurns(AgentReasoningMember m)
            {
                var visible = m.Turns.Where(t => AgentReasoning.TurnMeterAvailable(m.Session,t)).OrderByDescending(t => t.Sequence).ToArray();
                if (visible.Length == 0) return "尚无可计量的已归属子轮。";
                const int displayed = 12;
                var lines = new List<string>();
                foreach (var t in visible.Take(displayed))
                {
                    var s = t.Stats;
                    lines.Add(G.TurnLabel(t) + "　" + G.State(t.Status) + "　" + G.Time(t.Start) + " 至 " + G.Time(t.End) +
                        "　推理 " + G.Number(s == null ? null : s.Usage.Reasoning) + "　输出 " + G.Number(s == null ? null : s.Usage.Output) +
                        "　" + Pair(t) + "　速度 " + G.RequestSetting(t.Tier,t.TierSource,t.ActualTier,t.ActualTierSource,true));
                }
                if (visible.Length > displayed) lines.Add("另有 " + G.Number(visible.Length-displayed) + " 个已核实子轮。");
                return String.Join("\n",lines);
            }

            private static string SelectionPair(TurnPoint t)
            {
                if (t == null) return G.Missing;
                string m = G.Atom(t.ContextModel), e = G.Atom(t.ContextEffort);
                return m == null && e == null ? G.Missing : (m ?? G.Missing) + " / " + (e ?? G.Missing) + " · 轮设置";
            }

            private string MemberDetail(AgentReasoningMember m,ReasoningStats stats,bool round,TurnPoint latest)
            {
                var session = m.Session;
                string relation = "线程 " + G.Uuid(m.Id) + "　父线程 " + G.Uuid(m.ParentId) + "　来源 " + m.Relation +
                    "\n角色 " + G.Role(session) + "　相对所选线程的层级 " + G.Number(m.Depth) + "　最新可证状态 " + MemberState(m.State);
                if (session != null)
                    relation += "\n建档 " + G.Time(session.Created) + "　最近记录 " + G.Time(session.Activity);
                if (!Readable(session))
                {
                    if (!round || !m.RoundMeterAvailable) return relation + "\n该线程日志尚待核实。";
                    relation += "\n该线程近期日志有缺口，本轮只含此前已结束且归属完整的子轮。";
                }
                if (round)
                    relation += "\n本轮明确事件　" + Observations(m) + "\n可归属的子轮 " + G.Number(m.Turns.Length);
                relation += "\n" + G.StatsDetail(stats);
                if (m.ArchiveEligible && Readable(session) && session.Total != null)
                    relation += "\n该线程会话累计　推理 " + G.Number(session.Total.Reasoning) + "　输出 " + G.Number(session.Total.Output) + "　记录 " + G.Time(session.UsageAt);
                if (latest != null)
                    relation += "\n" + (round ? "最近归属子轮" : "该线程最近轮") + "　" + G.TurnLabel(latest) + "　轮上下文选择 " + SelectionPair(latest) +
                        "\n最近轮设置　模型 " + G.WithSource(latest.Model,latest.ModelSource) + "　档位 " + G.WithSource(latest.Effort,latest.EffortSource) +
                        "　速度 " + G.WithSource(latest.Tier,latest.TierSource,false,true) +
                        "\n本地回执声明　模型 " + G.WithSource(latest.ActualModel,latest.ActualModelSource,true) + "　档位 " + G.WithSource(latest.ActualEffort,latest.ActualEffortSource,true) +
                        "　速度 " + G.WithSource(latest.ActualTier,latest.ActualTierSource,true,true);
                if (round)
                    relation += "\n本轮配置核对 " + m.ConfiguredAstraMaxState + "。" + ActualDetail(stats) + "\n" + RelatedTurns(m);
                else if (latest != null)
                    relation += "\n最近轮开始 " + G.Time(latest.Start) + "　结束 " + G.Time(latest.End) + "　用时 " + G.Elapsed(latest.DurationMs,latest.Start,latest.End);
                return relation;
            }

            private static string Observations(AgentReasoningMember m)
            {
                var labels = new List<string>();
                if (m.Created) labels.Add("已创建");
                if (m.Participating) labels.Add("已参与");
                if (m.Completed) labels.Add("已完成");
                return labels.Count == 0 ? "未见该轮的明确事件" : String.Join("、",labels);
            }

            private ReasoningDetailTable Agents(TurnPoint t)
            {
                var rows = new List<ReasoningDetailRow>();
                var r = Report(t);
                bool round = t != null;
                var self = round ? t.Stats : r.SessionSelf;
                var latest = round ? t : current;
                string info = "线程 " + G.Uuid(id) + "　父线程 " + G.Uuid(owner.ParentId) + "　角色 " + G.Role(owner) + "\n" + G.StatsDetail(self);
                if (latest != null) info += "\n" + G.TurnDetail(latest,id);
                rows.Add(new ReasoningDetailRow("self",AgentCells(selfLabel,"0",current == null ? "待核实" : MemberState(G.State(current.Status)),self,Pair(latest)),info));
                for (int i = 0; i < r.Members.Length; i++)
                {
                    var m = r.Members[i];
                    if (round && !m.Participating && !m.Created && !m.Completed && m.Turns.Length == 0) continue;
                    bool available = round ? m.RoundMeterAvailable : m.ArchiveEligible && Readable(m.Session);
                    var stats = !available ? null : round ? m.Stats : m.Lifetime;
                    TurnPoint child = !available ? null : round ? m.Turns.Where(local => AgentReasoning.TurnMeterAvailable(m.Session,local)).OrderByDescending(x => x.Sequence).FirstOrDefault() : m.Session.CurrentTurn;
                    rows.Add(new ReasoningDetailRow("agent/" + m.Id,AgentCells(ChildLabel(i),G.Number(m.Depth),MemberState(m.State),stats,Pair(child)),MemberDetail(m,stats,round,child)));
                }
                var children = round ? r.Children : r.SessionChildren;
                var combined = round ? r.Combined : r.SessionCombined;
                rows.Add(new ReasoningDetailRow("children",AgentCells("已观测子智能体",G.Missing,G.Missing,children,null),r.Coverage + "。\n" + G.StatsDetail(children)));
                rows.Add(new ReasoningDetailRow("combined",AgentCells("合计",G.Missing,G.Missing,combined,null),
                    (round ? "所选线程本轮与明确归属的各子轮。" : "所选线程和具明确关系的子线程各自会话累计。") + "\n" + G.StatsDetail(combined) + "\n" + ActualDetail(combined)));
                return new ReasoningDetailTable(r.Coverage + "。每个线程只计一次。状态按最新可证日志显示，选择主体可查看父线程、角色、时间、设置及缓存明细。",AgentColumns,rows);
            }
        }
    }
}
