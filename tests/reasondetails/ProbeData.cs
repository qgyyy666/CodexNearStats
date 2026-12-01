using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Web.Script.Serialization;
using System.Windows.Forms;

// The assertion assembly has no compile-time reference to production classes. The same
// scenarios can therefore exercise the exact release binary supplied on the command line.
internal static partial class DetailsProbe
{
    private const BindingFlags Internal = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static Assembly assembly;
    private static int materialized;
    private static Type Model(string name) { return assembly.GetType("DesktopMonitor.Nearby." + name, true); }
    private static object New(string name, params object[] args)
    { return Activator.CreateInstance(Model(name), Internal, null, args, Inv); }
    private static object Call(object obj, string method, params object[] args)
    { return obj.GetType().InvokeMember(method, Internal | BindingFlags.InvokeMethod, null, obj, args, Inv); }
    private static Array Typed(string name, IEnumerable<object> values)
    {
        object[] items = values.ToArray();
        var result = Array.CreateInstance(Model(name), items.Length);
        for (int i = 0; i < items.Length; i++) result.SetValue(items[i], i);
        return result;
    }
    private static object Row(string key, string[] cells, string detail, decimal? trend = null, string turn = null)
    { return New("ReasoningDetailRow", key, cells, detail, trend, turn); }
    private static object Table(string note, string[] columns, IEnumerable<object> rows)
    { return New("ReasoningDetailTable", note, columns, Typed("ReasoningDetailRow", rows)); }
    private static object Scope(string key, string caption, object summary, object events, object agents)
    { return New("ReasoningDetailsScope", key, caption, summary, events, agents); }
    private static object Owner(string id, string label, bool ok) { return New("ReasoningArchiveOwner", id, label, ok); }
    private static readonly Dictionary<string,object> versions = new Dictionary<string,object>();
    private static object VersionedOwner(string id,string label,bool ok,int revision)
    {
        string key = id + "/revision/" + revision; object token;
        if (!versions.TryGetValue(key,out token)) versions[key] = token = new object();
        return New("ReasoningArchiveOwner",id,label,ok,token);
    }
    private static object Snapshot(string id, DateTime date, string note, object history, object all,
        IEnumerable<object> turns, params object[] owners)
    { return New("ReasoningDetailsSnapshot", id, date, note, history, all, Typed("ReasoningDetailsScope", turns), Typed("ReasoningArchiveOwner", owners)); }
    private static Func<T> Lazy<T>(Func<object> build)
    { return delegate { materialized++; return (T)build(); }; }
    private static object Deferred(Func<object> build)
    { return typeof(DetailsProbe).GetMethod("Lazy", Internal).MakeGenericMethod(Model("ReasoningDetailTable")).Invoke(null, new object[] { build }); }
    private static string N(long n) { return n.ToString("N0", Inv); }
    private static string Ratio(long r, long o) { return o == 0 ? "—" : ((decimal)r * 100 / o).ToString("0.##", Inv) + "%"; }
    private static readonly DateTime FirstDate = new DateTime(2026, 11, 20, 10, 42, 18, DateTimeKind.Utc);

    private static object Overview(string label)
    {
        string[] cols = { "指标", "观测值", "来源与口径" };
        string[][] values = {
            new[] {"查看范围", label, "人工样本，用于显示验收"},
            new[] {"请求模型", "gpt-6.2-astra", "本轮请求参数"},
            new[] {"请求推理档位", "max", "本轮请求参数"},
            new[] {"服务侧实际推理档位", "—", "缺少明确标识实际档位的服务端证据"},
            new[] {"推理 token", "2,384", "本地回执中已观测的推理输出"},
            new[] {"输出 token", "6,400", "本地回执中已观测的输出，包含推理 token"},
            new[] {"推理占比", "37.25%", "推理 token 合计 ÷ 输出 token 合计"},
            new[] {"已回报请求", "18", "有已核实响应标识的请求"},
            new[] {"推理用时", "—", "没有可单独核实的推理时间"}
        };
        return Table("本轮设置与服务端证据分别列出。数值来自已观测回执。", cols,
            values.Select((v, i) => Row(label + "/o/" + i, v, v[2])));
    }

    private static object Events(string label, int inserted)
    {
        string[] columns = { "用量事件", "归属", "轮次", "事件类型", "推理 token", "输出 token", "推理占比", "模型", "推理档位", "回报时间" };
        var rows = new List<object>();
        for (int i = 0; i < 66 + inserted; i++) {
            long r = Math.Abs(i * 97) % 985, o = 1200 + Math.Abs(i * 29);
            bool missing = i % 11 == 7;
            string seq = "#" + (i + 1);
            rows.Add(Row(label + "/event/" + i, new[] { seq, i % 5 == 0 ? "子智能体 1" : "主智能体", label,
                i % 6 == 0 ? "用量采样" : "请求回执", missing ? "—" : N(r), N(o), missing ? "—" : Ratio(r, o),
                "gpt-6.2-astra", "max", FirstDate.AddSeconds(i * 8).ToLocalTime().ToString("MM-dd HH:mm:ss", Inv) },
                "来源  已观测本地用量事件。缺字段保留未知。\n" +
                "匿名测试序号  " + seq + "\n服务端实际推理档位  未知"));
        }
        rows.Reverse();
        return Table("按已观测时间排列，最近的回执在前。序号对应同一线程内的记录。", columns, rows);
    }

    private static object Agents(string label)
    {
        var rows = new List<object>();
        string[] names = { "主智能体", "子智能体 1", "子智能体 2", "已观测汇总" };
        int[] r = { 2384, 707, 951, 4042 }, o = { 6400, 2180, 2301, 10881 };
        for (int i = 0; i < names.Length; i++)
            rows.Add(Row(label + "/agent/" + i, new[] { names[i], i == 3 ? "混合" : "gpt-6.2-astra",
                i == 3 ? "混合" : i == 1 ? "high" : "max", N(r[i]), N(o[i]), Ratio(r[i], o[i]) },
                "本地已确认归属的同一根轮。" + Environment.NewLine + "推理占比按对应输出 token 加权。"));
        return Table("已观测汇总包含主智能体和能够归入本轮的子智能体。", new[] { "智能体", "请求模型", "推理档位",
            "推理 token", "输出 token", "推理占比" }, rows);
    }

    private static object Fake(string id, int generation, int inserted, bool childAvailable = true,
        int rootVersion = 0, int childVersion = 0, int oldestScope = 1)
    {
        var history = new List<object>();
        var turns = new List<object>();
        for (int i = 0; i < 57; i++) {
            int n = i + 1;
            string label = "第 " + n + " 轮";
            string turn = id + "/turn/" + n;
            bool unknown = i % 11 == 2;
            long r = (i * 611 + i * i * 113) % 5920, o = r + 1327;
            history.Add(Row(turn + "/history", new[] { label, i == 56 ? "进行中" : "已完成", unknown ? "—" : N(r),
                N(o), unknown ? "—" : Ratio(r, o), "max", "gpt-6.2-astra" }, "来源  同一根轮主智能体用量回执。",
                unknown ? (decimal?)null : r, turn));
            if (n >= oldestScope)
                turns.Add(Scope(turn, label + (i == 56 ? " · 当前轮" : " · 已完成"),
                    Deferred(() => Overview(label)), Deferred(() => Events(label, inserted)), Deferred(() => Agents(label))));
        }
        turns.Reverse();
        var all = Scope("*", "整个对话 · " + id, Overview(id), Events(id, inserted), Agents(id));
        return Snapshot(id, FirstDate.AddSeconds(generation), "人工数据  ·  57 轮  ·  主智能体及 2 个已观测子智能体",
            Table("按轮次从早到晚排列。选择记录可以查看该轮的请求、用量和参与智能体。", new[] {
                "轮次", "状态", "推理 token", "输出 token", "推理占比", "请求档位", "模型" }, history),
            all, turns, VersionedOwner(id,"主智能体",true,rootVersion), VersionedOwner(id+"-child","子智能体 1",childAvailable,childVersion),
            VersionedOwner(id+"-missing","子智能体 2 · 日志待核实",false,0));
    }

    private static object Page(long index, long pages, string label)
    {
        object result = New("ReasoningArchivePage");
        result.GetType().GetField("Index", Internal).SetValue(result, index);
        result.GetType().GetField("Pages", Internal).SetValue(result, pages);
        result.GetType().GetField("Table", Internal).SetValue(result,
            Table("所选线程的本地历史页，按记录顺序。", new[] { "记录", "推理 token", "证据" }, new[] {
                Row("archive/" + label, new[] { label, "240", "已核实的历史回执" }, "来自按需读取的单页。")
            }));
        return result;
    }

    private static Dictionary<string,object> Map(object o) { return (Dictionary<string,object>)o; }
    private static long? Count(Dictionary<string,object> data, string n)
    { return data[n] == null ? (long?)null : Convert.ToInt64(data[n], Inv); }
    private static string CountText(Dictionary<string,object> data, string n)
    { long? value=Count(data,n); return value.HasValue ? N(value.Value) : "—"; }
    private static string Pair(Dictionary<string,object> data)
    { long? r=Count(data,"reasoning"), o=Count(data,"output"); return r.HasValue && o > 0 ? Ratio(r.Value,o.Value) : "—"; }
    private static string Setting(Dictionary<string,object> data, string n)
    { return data.ContainsKey(n) && data[n] != null ? (string)data[n] : "—"; }

    private static object ActualAggregate(string file)
    {
        var json = Map(new JavaScriptSerializer().DeserializeObject(File.ReadAllText(file)));
        var turn = Map(json["turn"]); var latest = Map(json["latest"]); var combined = Map(json["combined"]);
        const string source = "已确认归属的本地响应回执";
        var rows = new List<object>();
        Action<string,string,string> metric = (k,v,d) => rows.Add(Row(k,new[]{k,v,d},d));
        metric("请求模型",Setting(json,"model"),"所选已结束根轮的本地设置");
        metric("请求推理档位",Setting(json,"effort"),"所选已结束根轮的本地设置");
        metric("服务端实际推理档位","—","回执未独立披露服务端采用的推理档位");
        metric("请求服务档",Setting(json,"tier"),"缺少该轮请求级别的明确证据");
        metric("主智能体推理 token",CountText(turn,"reasoning"),source);
        metric("主智能体输出 token",CountText(turn,"output"),source);
        metric("主智能体推理占比",Pair(turn),"该轮推理 token 合计 ÷ 输出 token 合计");
        metric("主智能体有回执的请求",CountText(turn,"requests"),source);
        metric("最后回执的推理 token",CountText(latest,"reasoning"),"该轮最后一次已观测用量回执");
        metric("主及子智能体推理 token",CountText(combined,"reasoning"),"已证实关联的同一根轮");
        metric("主及子智能体推理占比",Pair(combined),"主及子智能体推理 token 之和 ÷ 对应输出 token 之和");
        object overview = Table("所选历史轮的匿名已观测计量。推理 token 已包含在输出 token 中。",
            new[] { "指标", "观测值", "证据与计量口径" },rows);
        object events = Table("此匿名输入只保留所选根轮主智能体最后一次回执。",new[] { "记录","输入 token","缓存输入","推理 token","输出 token","推理占比" },
            new[]{Row("last",new[]{"最后回执",CountText(latest,"input"),CountText(latest,"cached_input"),CountText(latest,"reasoning"),
                CountText(latest,"output"),Pair(latest)},source)});
        var agents = new List<object>();
        Action<string,Dictionary<string,object>,string,string> contribution = (name,data,model,effort) =>
            agents.Add(Row(name,new[]{name,model,effort,CountText(data,"requests"),CountText(data,"reasoning"),CountText(data,"output"),Pair(data)},source));
        contribution("主智能体",turn,Setting(json,"model"),Setting(json,"effort"));
        int i=0;
        foreach(object child in (object[])json["agent_rows"]){
            var m=Map(child); contribution("子智能体 "+(++i),m,Setting(m,"model"),Setting(m,"effort"));
        }
        contribution("已观测汇总",combined,"各项见上","各项见上");
        var agentsTable=Table("同一根轮的参与者，推理占比按输出 token 加权。",new[] {"参与者","请求模型","推理档位","有回执的请求","推理 token","输出 token","推理占比"},agents);
        var history=Table("匿名样本仅保留这一轮。",new[] {"轮次","状态","推理 token","输出 token","推理占比"},new[]{
            Row("only",new[]{"历史根轮","已完成",CountText(turn,"reasoning"),CountText(turn,"output"),Pair(turn)},source,
                (decimal?)Count(turn,"reasoning"),"turn")});
        return Snapshot("anonymous",DateTime.Parse((string)json["verified_utc"],Inv,DateTimeStyles.AdjustToUniversal|DateTimeStyles.AssumeUniversal),
            "真实匿名聚合  ·  已结束历史根轮  ·  主智能体及 "+CountText(Map(json["agents"]),"count")+" 个子智能体", history,
            Scope("*","匿名样本 · 已完成根轮",overview,events,agentsTable),
            new[]{Scope("turn","已完成根轮",overview,events,agentsTable)},Owner("anonymous","主智能体",false));
    }
}
