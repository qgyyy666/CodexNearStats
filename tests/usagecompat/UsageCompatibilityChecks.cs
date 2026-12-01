using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using DesktopMonitor;

internal static class UsageCompatibilityChecks
{
    private const string Owner = "00000000-0000-4000-8000-000000000201";
    private const string Foreign = "00000000-0000-4000-8000-000000000202";
    private const string Turn = "turn-one";
    private const UsageFields Counters = UsageFields.Input | UsageFields.Cached | UsageFields.Output | UsageFields.Reasoning | UsageFields.Total;
    private const UsageFields All = Counters | UsageFields.Context | UsageFields.Capacity | UsageFields.Composition;
    private static readonly DateTime Start = new DateTime(2026, 11, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
    private static int count;

    private static Dictionary<string, object> Map(params object[] entries)
    {
        var row = new Dictionary<string, object>(StringComparer.Ordinal);
        for (int i = 0; i < entries.Length; i += 2) row.Add((string)entries[i], entries[i + 1]);
        return row;
    }

    private static Dictionary<string, object> Vector(int n)
    { return Map("input_tokens", 100*n, "cached_input_tokens", 60*n, "output_tokens", 20*n, "reasoning_output_tokens", 3*n, "total_tokens", 120*n); }

    private static object Message(string text)
    { return Map("type", "message", "role", "user", "content", new[] { Map("type", "input_text", "text", text) }); }

    private sealed class StreamFixture
    {
        internal readonly Reducer Reader = new Reducer(Owner);
        internal readonly List<string> Lines = new List<string>();
        private readonly JavaScriptSerializer encoder = new JavaScriptSerializer();
        internal StreamFixture(bool measured)
        {
            Row("session_meta", Map("id", Owner, "source", "cli"));
            if (!measured) return;
            Row("event_msg", Map("type", "task_started", "turn_id", Turn, "model_context_window", 600));
            Row("response_item", Message("abcd"));
            Direct("first", Vector(1), Vector(1));
            Snapshot(Vector(1), Vector(1), 600);
        }
        internal void Row(string type, object payload)
        {
            var row = Map("type", type, "payload", payload, "ordinal", Lines.Count,
                "timestamp", Start.AddSeconds(Lines.Count).ToString("o", CultureInfo.InvariantCulture));
            Lines.Add(encoder.Serialize(row)); Reader.Apply(row);
        }
        internal void Direct(string id, object delta, object cumulative, string owner = Owner)
        {
            var p = Map("thread_id",owner,"turn_id",Turn,"response_id",id,"usage",delta);
            if (cumulative != null) p.Add("thread_token_usage", cumulative);
            Row("token_usage_record", p);
        }
        internal void Snapshot(object last, object cumulative, object capacity)
        {
            var info = Map();
            if (last != null) info.Add("last_token_usage", last);
            if (cumulative != null) info.Add("total_token_usage", cumulative);
            if (capacity != null) info.Add("model_context_window", capacity);
            Row("event_msg", Map("type", "token_count", "info", info));
        }
        internal SessionData State { get { return Reader.Snapshot(); } }
    }

    private static void Expect(bool condition, string assertion)
    { if (!condition) throw new InvalidOperationException(assertion); count++; }

    private static void HealthyAndBenign()
    {
        var f = new StreamFixture(true);
        var before = f.State;
        Expect(before.UsageCompatibility == null && before.AvailableUsageFields == All, "both formats and measured composition");
        f.Row("event_msg", Map("type", "token_count", "info", null, "rate_limits", Map("limit_id", "synthetic")));
        f.Row("event_msg", Map("type", "token_count", "rate_limits", null));
        f.Row("world_state", Map("description", "synthetic text about total_tokens"));
        f.Row("inter_agent_communication_metadata", Map("state", "delivered"));
        f.Row("event_msg", Map("type", "exec_command_end", "original_token_count", 899));
        f.Row("future_badge_changed", Map("caption", "token_count", "status", "new"));
        f.Row("event_msg", Map("type","future_color_changed","label","token usage in user text"));
        f.Row("context_menu_changed", Map("open", true));
        f.Row("disk_status", Map("disk_usage", 99));
        f.Direct("first", Vector(1), Vector(1));
        f.Snapshot(Vector(1), Vector(1), 600);
        var now = f.State;
        Expect(now.Requests == 1 && now.Total.Total == 120 && now.Context == 120, "neutral, quota and mirrored rows are not charged");
        Expect(now.UsageCompatibility == null && now.AvailableUsageFields == All, "benign rows leave proof intact");
        var reverse = new StreamFixture(false);
        reverse.Snapshot(Vector(1), Vector(1), 600);
        reverse.Direct("early-mirror", Vector(1), Vector(1));
        Expect(reverse.State.Requests == 1 && reverse.State.Total.Total == 120, "reversed compatibility mirror");
        var fresh = new StreamFixture(false);
        fresh.Row("opaque_future_schema", Map("color", "blue"));
        Expect(fresh.State.AvailableUsageFields == 0 && fresh.State.UsageCompatibility == "usage-unobserved", "no billing schema in file");
    }

    private static void FieldIsolation()
    {
        var f = new StreamFixture(true);
        var sparse = Map("input_tokens",50,"output_tokens",10,"total_tokens",60);
        f.Direct("sparse", sparse, null);
        var s = f.State;
        Expect(s.Total.Input == 150 && s.Total.Output == 30 && s.Total.Total == 180, "independent valid dimensions accumulate");
        Expect(!s.Total.Cached.HasValue && !s.Total.Reasoning.HasValue && !s.Total.Miss.HasValue, "absent dimensions never become zero");
        Expect(s.UsageCompatibility == "usage-fields" && s.Context == 120, "missing optional billing fields leave a measured context intact");
        f.Direct("normal-after-sparse", Vector(1), null);
        Expect(f.State.Total.Input == 250 && !f.State.Total.Cached.HasValue, "a later delta cannot fill a previous field gap");
        f.Direct("verified-after-sparse", Vector(1), Vector(5));
        Expect(f.State.Total.Input == 500 && f.State.Total.Cached == 300, "an explicit complete thread counter can repair a past field gap");

        var bad = new StreamFixture(false);
        bad.Direct("bad", Map("input_tokens",100,"cached_input_tokens",101,"output_tokens",20,
            "reasoning_output_tokens",21,"total_tokens",120), null);
        s = bad.State;
        Expect(s.Total.Input == 100 && s.Total.Output == 20 && s.Total.Total == 120, "parent counters survive impossible subsets");
        Expect(s.Total.Cached == null && s.Total.Reasoning == null && s.Total.Miss == null, "impossible subsets never enter public counters");
        var alias = new StreamFixture(false);
        alias.Direct("alias", Map("input_tokens",100,"cached_input_tokens",60,"input_tokens_details",Map("cached_tokens",30),
            "output_tokens",20,"output_tokens_details",Map("reasoning_tokens",3),"total_tokens",120), null);
        Expect(alias.State.Total.Cached == null && alias.State.Total.Reasoning == 3, "conflicting and agreeing nested aliases");
        var negative = new StreamFixture(false);
        negative.Direct("signed", Map("input_tokens",-1,"output_tokens",20,"total_tokens",120,"cached_input_tokens","60"), null);
        Expect(negative.State.Total.Input == null && negative.State.Total.Cached == null && negative.State.Total.Output == 20, "strict integer field types");
        var sum = new StreamFixture(true);
        sum.Direct("sum", Map("input_tokens",100,"cached_input_tokens",60,"output_tokens",20,"reasoning_output_tokens",3,"total_tokens",999),null);
        Expect(sum.State.Total.Input == null && sum.State.Total.Total == null && sum.State.Total.Output == null &&
            sum.State.Total.Cached == 120 && sum.State.Total.Reasoning == 6, "nonadditive raw billing vector retires conflicting values");
        var context = new StreamFixture(true);
        context.Snapshot(Map("input_tokens",100,"output_tokens",20), Vector(2), 600);
        Expect(context.State.Context == null && context.State.Capacity == 600 &&
            (context.State.AvailableUsageFields & UsageFields.Composition) == 0, "absent last total retires previous context only");
        var limit = new StreamFixture(true);
        limit.Snapshot(Vector(2), Vector(3), -50);
        Expect(limit.State.Context == 240 && limit.State.Capacity == null && limit.State.Total.Input == 300, "invalid capacity is independent");
        var empty = new StreamFixture(true);
        empty.Snapshot(Vector(0), Vector(0), 600);
        Expect(empty.State.Context == 0 && empty.State.Total.Total == 120, "an explicitly measured zero context is not a missing value or a charge");
        var units = new StreamFixture(true);
        var billed = Vector(1); billed["unit"]="credits";
        units.Direct("units-changed",billed,null);
        Expect(units.State.Total.Total==null && units.State.Requests==1, "old numeric keys with a different explicit unit are insufficient");
        var oldNames = new StreamFixture(true);
        var hasExtras = Vector(1);hasExtras["is_cumulative"]=false;hasExtras["future_latency_units"]=99999;
        oldNames.Direct("new-extra",hasExtras,null);
        Expect(oldNames.State.Total.Total==240,"an additive, unrelated field preserves a known response contract");
        oldNames.Snapshot(Vector(2),Map("new_meter",9999),600);
        Expect(oldNames.State.Total.Total==null && oldNames.State.Context==240,"undecodable cumulative with a known independent context");
    }

    private static void GapAndRecovery()
    {
        var f = new StreamFixture(true);
        var before = f.State;
        f.Row("event_msg", Map("type","usageChangedV2","usage",Map("arbitrary_units",88000)));
        Expect(f.State.UsageCompatibility == "usage-shape" && f.State.AvailableUsageFields == 0, "unverified token event retires current figures");
        Expect(before.AvailableUsageFields == All && before.Total.Input == 100, "published snapshot is immutable");
        f.Snapshot(Vector(1), Vector(1), 600);
        Expect(f.State.AvailableUsageFields == 0, "pre-gap quota mirror cannot recover context, capacity or billing");
        f.Direct("delta-only", Vector(1), null);
        Expect(f.State.Total.Total == null && f.State.Requests == 2, "post-gap delta cannot silently close a missing interval");
        f.Direct("foreign", Vector(1), Vector(6), Foreign);
        Expect(f.State.Total.Total == null, "another thread cannot set a recovery baseline");
        f.Direct("baseline", Vector(1), Vector(6));
        Expect(f.State.Total.Input == 600 && f.State.Total.Cached == 360 && f.State.Total.Total == 720, "absolute owned thread endpoint bridges the gap");
        f.Snapshot(Vector(1), Vector(6), 600);
        Expect(f.State.Total.Total == 720 && f.State.Context == 120 && f.State.Requests == 3, "fresh mirrored context does not add spending");
        Expect(f.State.UsageCompatibility == "composition-shape" && (f.State.AvailableUsageFields & UsageFields.Composition) == 0,
            "new context count does not reconstruct unknown history");
        f.Row("compacted", Map("window_id","window-two","replacement_history",new[] { Message("abcdefgh") }));
        f.Direct("next", Vector(1), Vector(7));
        f.Snapshot(Vector(1), Vector(7), 600);
        Expect(f.State.Total.Total == 840 && f.State.Context == 120 && f.State.AvailableUsageFields == All &&
            f.State.UsageCompatibility == null, "complete replacement and fresh context independently restore composition");
        Expect(f.State.Composition.Single(x=>x.Key=="user").Tokens==2,"replacement starts from the new window");
    }

    private static void ConflictsAndHistory()
    {
        var id = new StreamFixture(true);
        id.Direct("first", Vector(2), Vector(2));
        Expect(id.State.UsageCompatibility == "usage-conflict" && id.State.AvailableUsageFields == 0 && id.State.Requests == 1,
            "duplicate response identifier with conflicting values");
        id.Direct("first", Vector(1), Vector(1));
        Expect(id.State.Total.Total == null, "replayed old endpoint cannot recover billing");
        var local = new StreamFixture(true);
        var altered = Vector(1); altered["cached_input_tokens"] = 3;
        local.Direct("first", altered, Vector(1));
        Expect(local.State.Total.Input == 100 && local.State.Total.Output == 20 && local.State.Total.Total == 120 &&
            local.State.Total.Cached == null && local.State.Context == 120 &&
            local.State.UsageCompatibility == "usage-conflict", "duplicate with only an inconsistent cache value degrades that field");
        var forward = new StreamFixture(false);
        forward.Direct("one", Vector(1), Vector(1)); forward.Snapshot(Vector(1), altered, 600);
        Expect(forward.State.Total.Total == null && forward.State.Requests == 1, "conflicting cumulative breakdown in a forward mirror");
        var reverse = new StreamFixture(false);
        reverse.Snapshot(altered, altered, 600); reverse.Direct("one", Vector(1), Vector(1));
        Expect(reverse.State.Total.Total == null && reverse.State.Requests == 1, "conflicting cumulative breakdown in a reverse mirror");
        var weak = new StreamFixture(true);
        weak.Row("token_usage_record", Map("thread_id",Owner,"usage",Vector(2)));
        Expect(weak.State.Total.Total == null && weak.State.Requests == 1, "no charge without response identity or unambiguous endpoint");
        var nested = new StreamFixture(true);
        nested.Row("event_msg", Map("type","item_completed","item",Map("type","TokenUsageV2","new_units",99999)));
        Expect(nested.State.Total.Total == null && nested.State.UsageCompatibility == "usage-shape", "unknown typed item can affect usage");
        var cumulative = new StreamFixture(true);
        cumulative.Direct("new-id", Vector(1), Vector(1));
        Expect(cumulative.State.UsageCompatibility == "usage-conflict" && cumulative.State.Total.Total == null &&
            cumulative.State.Requests == 1, "new response cannot have an unchanged thread endpoint");
        var legacy = new StreamFixture(true);
        legacy.Snapshot(Vector(4), Vector(2), 600);
        Expect(legacy.State.Total.Total == null && legacy.State.UsageCompatibility == "usage-conflict", "last usage exceeds cumulative");
        var foreign = new StreamFixture(true);
        foreign.Row("future_accounting", Map("thread_id",Foreign,"usage",Vector(7)));
        Expect(foreign.State.Total.Total == 120 && foreign.State.UsageCompatibility == null, "clearly foreign unknown event");
        var ctx = new StreamFixture(true);
        ctx.Row("contextWindowV2", Map("usedTokens", 500));
        Expect(ctx.State.Total.Total == 120 && ctx.State.Context == null && ctx.State.AvailableUsageFields == Counters,
            "context-only unknown form does not erase billing");
        ctx.Row("response_item", Map("type","message","role","user","content",new[]{ Map("type","future_part","value","unclassified") }));
        ctx.Snapshot(Vector(2), Vector(3), 600);
        Expect(ctx.State.Context == 240 && ctx.State.Total.Total == 360 && (ctx.State.AvailableUsageFields & UsageFields.Composition) == 0,
            "recognized fresh numeric context with unsupported content");
        var sentinel = new StreamFixture(true);
        var filled = Vector(0); filled["total_tokens"] = 600;
        var remainder = Vector(0); remainder["total_tokens"] = 480;
        sentinel.Snapshot(remainder, filled, 600);
        Expect(sentinel.State.Total.Total == 120 && sentinel.State.Context == 600 && sentinel.State.ContextEstimated,
            "documented full-window sentinel never becomes billable");
        var older = new StreamFixture(true);
        older.Row("token_usage_v2", Map("tokens",Map("units",77)));
        older.Reader.Apply(Map("type","token_usage_record","timestamp",Start.ToString("o"),"ordinal",0L,
            "payload",Map("thread_id",Owner,"turn_id",Turn,"response_id","late-delivery","usage",Vector(1),"thread_token_usage",Vector(7))));
        older.Reader.Apply(Map("type","event_msg","timestamp",Start.ToString("o"),"ordinal",1L,
            "payload",Map("type","token_count","info",Map("last_token_usage",Vector(1),"total_token_usage",Vector(7),"model_context_window",600))));
        Expect(older.State.AvailableUsageFields == 0, "delayed pre-gap measurements cannot reestablish the current state");
    }

    private static void OpaqueSchemas()
    {
        var outer = new StreamFixture(true);
        outer.Row("event_block_v9",Map("metrics",Map("a",40,"b",10)));
        Expect(outer.State.UsageCompatibility=="usage-shape" && outer.State.AvailableUsageFields==0 &&
            outer.State.Requests==1,"new opaque record withdraws all possibly affected values without charging its numbers");
        outer.Direct("delta-after-opaque",Vector(1),null);
        Expect(outer.State.Total.Total==null,"normal increment cannot reconstruct an opaque record");
        outer.Direct("absolute-after-opaque",Vector(1),Vector(5));
        outer.Snapshot(Vector(1),Vector(5),600);
        Expect(outer.State.Total.Total==600 && outer.State.Context==120 && outer.State.UsageCompatibility=="composition-shape",
            "fresh independent numeric baselines recover without inventing history");

        var nested = new StreamFixture(true);
        nested.Row("event_msg",Map("type","phase_v9","detail",Map("frame",new[] {Map("a",40,"b",10)})));
        Expect(nested.State.UsageCompatibility=="usage-shape" && nested.State.AvailableUsageFields==0,
            "relocated numeric structure under an unknown event discriminator");
        var disguised = new StreamFixture(true);
        disguised.Row("future_badge_changed",Map("caption","changed","metrics",Map("a",40)));
        Expect(disguised.State.AvailableUsageFields==0,"a display-like name cannot vouch for opaque nested data");
        var quota = new StreamFixture(true);
        quota.Row("event_msg",Map("type","token_count","info",null,"rate_limits",null,"envelope",Map("a",40,"b",10)));
        Expect(quota.State.UsageCompatibility=="usage-shape" && quota.State.AvailableUsageFields==0,
            "relocated meters cannot masquerade as a documented quota-only heartbeat");
        var item = new StreamFixture(true);
        item.Row("response_item",Map("type","block_v9","frame",Map("a",40,"b",10)));
        Expect(item.State.UsageCompatibility=="usage-shape" && item.State.AvailableUsageFields==0,
            "new item discriminator does not acquire known semantics from the outer wrapper");
    }

    private static SessionData Wait(MonitorService service, Func<SessionData, bool> ready, string assertion)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(18))
        {
            var session = Array.Find(service.Frame.Sessions, candidate => candidate.Id == Owner);
            if (session != null && ready(session)) { count++; return session; }
            Thread.Sleep(50);
        }
        throw new InvalidOperationException(assertion);
    }

    private static void Files(string scratch)
    {
        var f = new StreamFixture(true);
        string home = Path.Combine(scratch, "invented-home-" + Guid.NewGuid().ToString("N"));
        string day = Path.Combine(home, "sessions", "2026","11","10");
        Directory.CreateDirectory(day);
        string file = Path.Combine(day, "rollout-2026-11-10T12-00-00-" + Owner + ".jsonl");
        string healthy = String.Join("\n", f.Lines) + "\n";
        File.WriteAllText(file, healthy, Utf8);
        using (var service = new MonitorService(home))
        {
            service.Start(); service.Request(Owner);
            Wait(service, s => s.Loaded && s.AvailableUsageFields == All, "read synthetic rollout");
            long priorRead=service.Frame.BytesRead;
            string large=new JavaScriptSerializer { MaxJsonLength=JsonLines.RolloutLimit }.Serialize(Map(
                "type","event_msg","payload",Map("type","item_completed","item",Map("type","CommandExecution","id","large",
                    "aggregated_output",new string('x',2*1024*1024)))))+"\n";
            File.AppendAllText(file,large,Utf8);
            Wait(service,s=>service.Frame.BytesRead>=priorRead+Utf8.GetByteCount(large) && s.Loaded && s.Skipped==0 &&
                s.AvailableUsageFields==All && s.Total.Total==120, "known multi-MiB completed-item mirror keeps session counters");
            File.AppendAllText(file, "{\"type\":\"future_badge\",\"payload\":", Utf8);
            Wait(service, s => s.UsageCompatibility == "log-incomplete-line" && s.AvailableUsageFields == 0, "withhold during partial write");
            File.AppendAllText(file, "{}}\n", Utf8);
            Wait(service, s => s.Loaded && s.AvailableUsageFields == All && s.Total.Total == 120, "line completion restores safe prefix");
            File.AppendAllText(file, "}unreadable{\n", Utf8);
            Wait(service, s => s.UsageCompatibility == "log-row" && s.AvailableUsageFields == 0, "malformed completed tail retires old values");
            f.Direct("after-malformed",Vector(1),Vector(6)); f.Snapshot(Vector(1),Vector(6),600);
            File.AppendAllText(file,String.Join("\n",f.Lines.Skip(f.Lines.Count-2))+"\n",Utf8);
            Wait(service,s=>s.Loaded && s.Total.Total==720 && s.Context==120 && s.UsageCompatibility=="composition-shape",
                "explicitly scoped full counter after an opaque malformed row");
            File.WriteAllText(file, "{\"type\":\"new_header\",\"payload\":{}}\n", Utf8);
            Wait(service, s => !s.Loaded && s.UsageCompatibility == "log-format" && s.AvailableUsageFields == 0, "unknown initial format");
            File.WriteAllText(file, healthy, Utf8);
            Wait(service, s => s.Loaded && s.AvailableUsageFields == All && s.UsageCompatibility == null, "repaired file reverified automatically");
            using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Wait(service, s => !s.Loaded && s.UsageCompatibility == "log-unreadable" && s.AvailableUsageFields == 0, "unreadable file with a cached value");
            Wait(service, s => s.Loaded && s.Total.Total == 120 && s.AvailableUsageFields == All, "file access recovered automatically");
        }
    }

    private static void IdentityLimits()
    {
        var f = new StreamFixture(true);
        for (int i = 0; i <= Composition.IdentifierLimit; i++)
            f.Reader.Apply(Map("type","response_item","payload",Map("type","message","role","user",
                "id","item-" + i.ToString(CultureInfo.InvariantCulture),"content","text")));
        var limited = f.State;
        Expect(limited.UsageCompatibility == "log-limit" && (limited.AvailableUsageFields & UsageFields.Composition) == 0 &&
            limited.Context == 120 && limited.Total.Total == 120, "composition identity cap isolates only bounded estimates");
    }

    private static void LineLimits()
    {
        byte[] average=new byte[JsonLines.Limit+2], oversized=new byte[JsonLines.RolloutLimit+2];
        average[average.Length-1]=oversized[oversized.Length-1]=10;
        int acceptedIndex=0,rejectedIndex=0,acceptedRollout=0,rejectedRollout=0;
        using(var index=new JsonLines(s=>acceptedIndex++,()=>rejectedIndex++))
        using(var rollout=new JsonLines(s=>acceptedRollout++,()=>rejectedRollout++,JsonLines.RolloutLimit))
        {
            index.Push(average,average.Length); rollout.Push(average,average.Length);
            rollout.Push(oversized,oversized.Length);
        }
        Expect(acceptedIndex==0 && rejectedIndex==1,"title index retains its 1 MiB line limit");
        Expect(acceptedRollout==1 && rejectedRollout==1,"rollout accepts the supported larger envelope and rejects rows above 4 MiB");
    }

    private static int Main(string[] args)
    {
        try
        {
            HealthyAndBenign(); FieldIsolation(); GapAndRecovery(); ConflictsAndHistory(); OpaqueSchemas(); IdentityLimits(); LineLimits(); Files(args[0]);
            Console.WriteLine("PASS {0} rollout compatibility assertions", count);
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine("FAIL " + e.Message); return 1; }
    }
}
