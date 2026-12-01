using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace DesktopMonitor
{
    internal static class AgentReasoningChecks
    {
        private static readonly DateTime Stamp = new DateTime(2026, 11, 11, 10, 0, 0, DateTimeKind.Utc);
        private static readonly JavaScriptSerializer JsonOut = new JavaScriptSerializer();
        private static readonly string Root = Id(1), A = Id(2), B = Id(3), C = Id(4), Other = Id(5);
        private static readonly string R1 = Id(101), R2 = Id(102), T1 = Id(201), T2 = Id(202), T3 = Id(203), G1 = Id(301);
        private static int checks;

        private static string Id(int i) { return new Guid(i, 1, 2, 3, 4, 5, 6, 7, 8, 9, 1).ToString("D"); }
        private static void Check(bool ok, string label)
        { if (!ok) throw new InvalidOperationException(label); checks++; }
        private static Dictionary<string,object> D(params object[] fields)
        {
            var d = new Dictionary<string,object>(StringComparer.Ordinal);
            for (int i = 0; i < fields.Length; i += 2) d[(string)fields[i]] = fields[i + 1];
            return d;
        }
        private static ReasoningStats Stats(long count, long reasoning, long output)
        {
            return new ReasoningStats { ConfirmedRequests = count, UsageEvents = count, ReasoningRequests = count,
                ReasoningSamples = count, ReasoningNumerator = reasoning, MaxReasoning = reasoning,
                ActualPairRequests = count, AstraMaxRequests = count, CompressionCoverageComplete = true,
                Usage = new Usage { Reasoning = reasoning, Output = output } };
        }
        private static TurnPoint T(string thread, string id, string root, long n, long reasoning, long output)
        {
            return new TurnPoint { Id = id, ThreadId = thread, RootTurnId = root, Start = Stamp, End = Stamp, Status = "已完成",
                ConfiguredPairState = "match", Stats = Stats(n,reasoning,output), Requests = n };
        }
        private static SessionData S(string id, string parent, params TurnPoint[] turns)
        {
            for (int i = 0; i < turns.Length; i++) turns[i].Sequence = i + 1;
            var last = turns.LastOrDefault();
            return new SessionData { Id = id, ParentId = parent, Kind = parent == null ? "root" : "subagent",
                AgentLineage = new AgentLineage { RootId = parent == null ? id : Root, UserThread = parent == null },
                Loaded = true, CurrentTurn = last, CurrentTurnId = last == null ? null : last.Id,
                Stats = ReasoningStats.Combine(turns.Select(t => t.Stats)), Turns = turns, TurnIndex = turns, TurnCount = turns.Length };
        }
        private static AgentEvidencePoint E(string parent, string pt, string child, string kind, string local = null)
        { return new AgentEvidencePoint { ParentId = parent, ParentTurnId = pt, ChildId = child, Kind = kind, ChildTurnId = local, At = Stamp }; }
        private static MonitorFrame F(params SessionData[] sessions) { return new MonitorFrame { Sessions = sessions }; }
        private static long? Reason(ReasoningStats s) { return s == null ? null : s.Usage.Reasoning; }

        private static void MultipleRounds()
        {
            var root = S(Root,null,T(Root,R1,R1,1,2,10),T(Root,R2,R2,1,7,25));
            var child = S(A,Root,T(A,T1,R1,2,20,40),T(A,T2,R2,4,16,40),T(A,T3,R1,1,10,40));
            var grand = S(B,A,T(B,G1,R1,2,8,20));
            root.AgentEvidence = new[] { E(Root,R1,A,"created"), E(Root,R2,A,"interacted"), E(Root,R1,A,"completed",T1) };
            child.AgentEvidence = new[] { E(A,T1,B,"created") };
            var frame = F(root,child,grand);
            var first = AgentReasoning.Build(frame,root,root.Turns[0]);
            Check(first.Created == 2 && first.Participating == 2 && first.Completed == 2, "recursive unique participants");
            Check(first.Members.Single(m => m.Id == A).Turns.Length == 2 && first.Members.Single(m => m.Id == B).Depth == 2, "two child turns and a grandchild");
            Check(Reason(first.Self) == 2 && Reason(first.Children) == 38 && Reason(first.Combined) == 40, "round disjoint totals");
            Check(first.Combined.ConfirmedRequests == 6 && first.Combined.AverageReasoning == 40d / 6 && first.Combined.ReasoningShare == 100d * 40 / 110, "weighted requests and output");
            Check(first.Members.Length == 2 && first.SessionChildren.ConfirmedRequests == 9 && Reason(first.SessionChildren) == 54, "lifetime includes both roots exactly once");
            Check(first.AstraMaxState == "已核实一致" && first.ConfiguredAstraMaxState == "已核实一致", "independently affirmative evidence");
            var second = AgentReasoning.Build(frame,root,root.CurrentTurn);
            Check(second.Created == 0 && second.Participating == 1 && Reason(second.Children) == 16, "reused child, next user round");
            Check(second.Members.Length == 2 && second.Members.Single(m => m.Id == B).Stats == null, "previously completed child retained");
            var life = AgentReasoning.Build(frame,root,null);
            Check(Reason(life.SessionCombined) == 63 && life.Combined == null && life.Members.Length == 2, "chat-wide selection has no invented current turn");
            Check(first.Active == 0 && first.Closed == 0, "completed is inactive, not shutdown");
            var run = S(C,Root,T(C,Id(801),R1,0,0,0)); run.CurrentTurn.End=null; run.CurrentTurn.Status="执行中";
            var solo=S(Root,null,T(Root,R1,R1,1,2,10));
            var inFlight=AgentReasoning.Build(F(solo,run),solo,solo.CurrentTurn);
            Check(inFlight.Participating==1 && inFlight.AstraMaxState=="待核实" && inFlight.SessionAstraMaxState=="待核实",
                "one actor's receipts do not certify an in-flight second actor");
            Check(inFlight.ConfiguredAstraMaxState=="已核实一致" && inFlight.AstraMaxState=="待核实",
                "atomic selected settings can match before actual child execution is disclosed");
        }

        private static void ReceiptsAndScope()
        {
            var root = S(Root,null,T(Root,R1,R1,1,3,6),T(Root,R2,R2,1,5,8));
            var child = S(A,Root,T(A,T1,null,1,6,8),T(A,T2,null,1,9,11));
            var grand = S(B,A,T(B,G1,null,1,4,7));
            var other = S(Other,null,T(Other,Id(600),R1,20,300,400));
            root.AgentEvidence = new[] { E(Root,R1,A,"completed",T1), E(Root,R2,A,"completed",T2) };
            child.AgentEvidence = new[] { E(A,T1,B,"completed",G1) };
            var frame = F(root,child,grand,other);
            var first = AgentReasoning.Build(frame,root,root.Turns[0]);
            Check(Reason(first.Children) == 10 && first.Participating == 2 && !first.Partial, "typed parent -> child turn receipt resolves two depths");
            Check(Reason(AgentReasoning.Build(frame,root,root.Turns[1]).Children) == 9, "late receipt belongs to initiation turn");
            var sub = AgentReasoning.Build(frame,child,child.Turns[0]);
            Check(sub.Members.Length == 1 && Reason(sub.Self) == 6 && Reason(sub.Children) == 4, "selected child excludes its parent and sibling");
            child.AgentEvidence = new AgentEvidencePoint[0];
            root.AgentEvidence = new[] { E(Root,R1,A,"created"), E(Root,R2,A,"interacted") };
            var noBinding = AgentReasoning.Build(F(root,child,grand),root,root.Turns[0]);
            Check(noBinding.Created == 1 && noBinding.Participating == 0 && noBinding.Children == null && noBinding.Partial, "creation time and same timestamps cannot assign child work");
            root.AgentEvidence = new[] { E(Root,R1,A,"completed",T1), E(Root,R2,A,"completed",T1) };
            var conflict = AgentReasoning.Build(F(root,child),root,root.Turns[0]);
            Check(conflict.Children == null && conflict.Partial, "two initiating turns claimed the same child turn");
            root.AgentEvidence = new[] { E(Root,R1,A,"completed",T1) };
            child.Turns[0].RootTurnId = R2;
            var wrong = AgentReasoning.Build(F(root,child),root,root.Turns[0]);
            Check(wrong.Children == null && wrong.Partial, "child root claim conflicts with initiating parent");
            var wrongOwner = T(Other,R1,R1,9,100,200);
            Check(AgentReasoning.Build(F(root),root,wrongOwner).Self == null, "cross-thread turn UUID collision rejected");
            child.Turns[0].RootTurnId=R1;
            root.Turns[0].RootTurnId="opaque-foreign-root";
            Check(AgentReasoning.Build(F(root,child),root,root.Turns[0]).Children==null,
                "contradictory explicit root declaration cannot anchor any child usage");
        }

        private static void IncompleteAndConflict()
        {
            var root = S(Root,null,T(Root,R1,R1,1,12,15));
            var child = S(A,Root,T(A,T1,R1,2,8,20));
            root.AgentEvidence = new[] { E(Root,R1,A,"created"), E(Root,R1,B,"created") };
            var missing = AgentReasoning.Build(F(root,child),root,root.CurrentTurn);
            Check(missing.Missing == 1 && missing.Members.Single(m => m.Id == B).Session == null && missing.Created == 2, "missing explicit child retained");
            Check(Reason(missing.Children) == 8 && missing.Partial && !missing.Active.HasValue && missing.AstraMaxState == "待核实", "known subtotal and unverified population");
            child.CurrentTurn.ConfiguredPairState = "mismatch"; child.Stats.MismatchAstraMaxRequests = 2; child.CurrentTurn.Stats.MismatchAstraMaxRequests = 2;
            var mismatch = AgentReasoning.Build(F(root,child),root,root.CurrentTurn);
            Check(mismatch.AstraMaxState == "已核实不一致" && mismatch.ConfiguredAstraMaxState == "已核实不一致", "counterexample survives partial coverage");
            child.UsageCompatibility = "log-incomplete-line";
            var withdrawn = AgentReasoning.Build(F(root,child),root,root.CurrentTurn);
            Check(withdrawn.Children == null && withdrawn.SessionChildren == null && Reason(withdrawn.Combined) == 12 &&
                withdrawn.AstraMaxState == "待核实", "withdraw stale per-turn and lifetime counters on incomplete row");
            child.UsageCompatibility = null;
            root.AgentEvidence = new[] { E(Root,R1,A,"created") };
            var duplicate = S(A,Root,T(A,T1,R1,2,8,20)); duplicate.Archived = true;
            var d = AgentReasoning.Build(F(root,child,duplicate),root,root.CurrentTurn);
            Check(d.Members.Length == 1 && d.SessionPartial && d.Children == null && !d.Members[0].ArchiveEligible,
                "unverified repeated physical UUID is listed once, with strict accounting and archive gate");
            duplicate.ParentId = Other;
            var disputed = AgentReasoning.Build(F(root,child,duplicate),root,root.CurrentTurn);
            Check(disputed.Members.Length == 0 && disputed.Disputed > 0 && disputed.SessionPartial, "conflicting duplicate parent withheld");
            var fork = S(B,null,T(B,G1,R1,2,100,180)); fork.ForkedFrom = Root; fork.AgentLineage.RootId = Root;
            var guard = S(C,Root,T(C,Id(701),R1,3,30,50)); guard.Kind = "guardian";
            var clean = AgentReasoning.Build(F(root,child,fork,guard),root,root.CurrentTurn);
            Check(clean.Members.Length == 1 && Reason(clean.Children) == 8, "guardian, same session id, fork alone are not agents");
            child.AgentLineage.RootId = Other;
            Check(AgentReasoning.Build(F(root,child),root,root.CurrentTurn).Members.Length == 0, "conflicting root thread excludes child");
            var x = S(A,B,T(A,T1,R1,1,2,4)); var y = S(B,A,T(B,T2,R1,1,5,6));
            var cycle = AgentReasoning.Build(F(x,y),x,x.CurrentTurn);
            Check(cycle.Members.Length == 0 && cycle.Disputed > 0 && Reason(cycle.Self) == 2, "cyclic parent chain limits tree to selected self");
            var prior=S(Root,null,T(Root,R1,R1,2,4,8),T(Root,R2,R2,1,1,8)); prior.Partial=true; prior.UsageCompatibility="log-row";
            prior.AgentEvidence=new[] {E(Root,R1,A,"created")};
            var oldReport=AgentReasoning.Build(F(prior),prior,prior.Turns[0]);
            Check(Reason(oldReport.Self)==4 && oldReport.SessionSelf==null && oldReport.Partial, "healthy closed earlier turn stays available despite a later gap");
            Check(AgentReasoning.Build(F(prior),prior,prior.CurrentTurn).Self==null, "current turn withdrawn after a bad row");
            prior.Turns[0].Stats.CoverageGap=true;
            Check(AgentReasoning.Build(F(prior),prior,prior.Turns[0]).Self==null, "earlier turn with its own corrupt row stays withheld");
        }

        private static Dictionary<string,object> Event(string owner, string turn, IDictionary<string,object> item)
        { return D("type","item_completed","thread_id",owner,"turn_id",turn,"item",item); }
        private static Dictionary<string,object> Activity(string child, string kind, string childTurn = null)
        {
            return D("type","SubAgentActivity","kind",kind,"agent_thread_id",child,
                "id",childTurn == null ? "some-call" : "subagent-completed-" + childTurn);
        }
        private static Dictionary<string,object> Call(string owner,string child,string tool,string status,object state)
        {
            return D("type","CollabAgentToolCall","tool",tool,"status",status,"sender_thread_id",owner,
                "id",tool,"receiver_thread_ids",new[] { child }, "agents_states",D(child,state));
        }
        private static void ProjectedEvidence()
        {
            var e = new AgentEvidenceProjector();
            e.Observe(Root,Event(Other,R1,Activity(A,"started")),Stamp);
            e.Observe(Root,Event(Root,R1,Call(Other,A,"spawn_agent","completed","running")),Stamp);
            e.Observe(Root,Event(Root,R1,Call(Root,A,"spawn_agent","failed","running")),Stamp);
            Check(e.Snapshot().Length == 0,"foreign and failed creation");
            var spawn = Activity(A,"started"); spawn["model"]="gpt-6.2-astra"; spawn["reasoning_effort"]="max";
            e.Observe(Root,Event(Root,R1,spawn),null);
            e.Observe(Root,Event(Root,R1,Call(Root,A,"spawn_agent","completed","pending_init")),Stamp.AddYears(-2));
            e.Observe(Root,Event(Root,R1,Activity(A,"completed",T1)),Stamp);
            e.Observe(Root,Event(Root,R1,Activity(A,"completed",T2)),Stamp);
            Check(e.Snapshot().Count(p=>p.Kind=="created")==1 && e.Snapshot().Single(p=>p.Kind=="created").ConfiguredPair=="match","typed spawn and activity mirrors");
            Check(e.Snapshot().Count(p=>p.Kind=="completed")==2 && e.Snapshot().Any(p=>p.ChildTurnId==T2),"distinct completion receipts survive dedup");
            var root = S(Root,null,T(Root,R1,R1,1,3,5));
            var child = S(A,Root,T(A,T2,R1,2,6,9));
            e.Observe(Root,Event(Root,R1,Call(Root,A,"close_agent","completed","running")),Stamp.AddYears(-5));
            root.AgentEvidence = e.Snapshot();
            var closed = AgentReasoning.Build(F(root,child),root,root.CurrentTurn);
            Check(closed.Closed == 1 && closed.Active == 0 && closed.Members[0].State=="已关闭" && Reason(closed.SessionChildren)==6,"close state supersedes pre-close status without using clock");
            child.CurrentTurn.Status = "执行中"; child.CurrentTurn.End = null;
            e.Observe(Root,Event(Root,R1,Call(Root,A,"resume_agent","completed","running")),Stamp);
            root.AgentEvidence=e.Snapshot();
            Check(AgentReasoning.Build(F(root,child),root,root.CurrentTurn).Active == 1,"confirmed resumed running child");
            e.Observe(Root,Event(Root,R1,Call(Root,A,"close_agent","completed","running")),Stamp.AddHours(8));
            root.AgentEvidence=e.Snapshot();
            Check(AgentReasoning.Build(F(root,child),root,root.CurrentTurn).Active == 1,"replayed close receipt cannot roll resumed child backward");
            child.CurrentTurn.Status="已完成"; child.CurrentTurn.End=Stamp;
            Check(AgentReasoning.Build(F(root,child),root,root.CurrentTurn).Active == 1,
                "same parent's running report after named completion supersedes that closed turn's stale status");
            e.Observe(Root,Event(Root,R2,spawn),Stamp);
            Check(e.Limited && e.Snapshot().Any(p=>p.Kind=="parent" && p.ParentTurnId==null),"conflicting creation round preserves thread edge only");
            var s = new SessionData { Id = A };
            e.ObserveHeader(s,D("session_id",Root,"parent_thread_id",Root,"source",D("subagent",D("thread_spawn",D("parent_thread_id",C)))));
            Check(s.AgentLineage.ParentConflict && s.AgentLineage.OtherParentId==C,"contradictory nested header retained");
            var badCall=new AgentEvidenceProjector();
            badCall.Observe(Root,Event(Root,R1,Activity(A,"started")),Stamp);
            badCall.Observe(Root,Event(Root,R1,Activity(B,"started")),Stamp);
            badCall.Observe(Root,Event(Root,R1,Activity(A,"started")),Stamp);
            Check(badCall.Limited && badCall.Snapshot().Length==0,"same call cannot create two distinct UUIDs, including on replay");
            var fieldSet = typeof(AgentEvidencePoint).GetFields().Select(f=>f.Name).OrderBy(k=>k,StringComparer.Ordinal);
            Check(String.Join("|",fieldSet)=="At|ChildId|Kind|ParentId|ParentTurnId","published evidence exposes no raw tool input or message");
        }

        private static string Row(string type, object payload, int ordinal)
        { return JsonOut.Serialize(D("timestamp",Stamp.ToString("o"),"ordinal",ordinal,"type",type,"payload",payload)); }
        private static string Header(string thread,string parent)
        {
            var fields = D("id",thread,"thread_source",parent==null?"user":"subagent","source",parent==null?(object)"cli":
                D("subagent",D("thread_spawn",D("parent_thread_id",parent))),"session_id",parent==null?thread:Root);
            if (parent!=null) fields["parent_thread_id"]=parent;
            return Row("session_meta",fields,0);
        }
        private static string Start(string thread,string turn,string root,int at)
        { return Row("event_msg",D("type","task_started","thread_id",thread,"turn_id",turn,"root_turn_id",root),at); }
        private static void InheritedAndShutdown()
        {
            var reducer=new Reducer(A);
            var meta=D("id",A,"session_id",Root,"thread_source","subagent","parent_thread_id",Root,
                "forked_from_id",Root,"subagent_history_start_ordinal",10);
            reducer.Apply(Json.Parse(Row("session_meta",meta,0)));
            reducer.Apply(Json.Parse(Row("event_msg",Event(A,T1,Activity(Other,"started")),1)));
            reducer.Apply(Json.Parse(Start(A,T1,R1,10)));
            reducer.Apply(Json.Parse(Row("event_msg",Event(A,T1,Activity(B,"started")),11)));
            var child=reducer.Snapshot(); child.Loaded=true;
            var root=S(Root,null,T(Root,R1,R1,1,3,5));
            Check(child.AgentEvidence.Length==1 && child.AgentEvidence[0].ChildId==B,
                "rewritten item owner in inherited history cannot create an unrelated child");
            reducer.Apply(Json.Parse(Row("event_msg",D("type","shutdown_complete"),12)));
            var closed=reducer.Snapshot(); closed.Loaded=true;
            Check(AgentReasoning.Build(F(root,closed),root,root.CurrentTurn).Members.Single(m=>m.Id==A).State=="已关闭" &&
                !child.AgentLineage.ShutdownAfterTurnCount.HasValue, "own shutdown evidence and frozen snapshot isolation");
            reducer.Apply(Json.Parse(Start(A,T2,R2,13)));
            var active=reducer.Snapshot(); active.Loaded=true;
            Check(AgentReasoning.Build(F(root,active),root,root.CurrentTurn).Members.Single(m=>m.Id==A).State=="执行中",
                "new owned turn after shutdown is explicitly active");
        }
        private static string UsageRow(string thread,string turn,string root,int code,int r,int at)
        {
            var usage = D("input_tokens",40,"cached_input_tokens",10,"output_tokens",r+2,"reasoning_output_tokens",r,"total_tokens",42+r);
            return Row("token_usage_record",D("response_id","resp-"+code,"session_id",Root,"thread_id",thread,"turn_id",turn,
                "root_turn_id",root,"usage",usage),at);
        }
        private static string Write(string home,string thread,bool archived,params string[] rows)
        {
            string dir=archived?Path.Combine(home,"archived_sessions"):Path.Combine(home,"sessions","2026","11","11");
            Directory.CreateDirectory(dir);
            string file=Path.Combine(dir,"rollout-2026-11-11T10-00-00-"+thread+".jsonl");
            File.WriteAllText(file,String.Join("\n",rows)+"\n",new UTF8Encoding(false)); return file;
        }
        private static void Await(Func<bool> condition,string why)
        {
            var clock=Stopwatch.StartNew();
            while(clock.Elapsed.TotalSeconds<30) { if(condition()) { checks++; return; } Thread.Sleep(45); }
            throw new InvalidOperationException("Timeout "+why);
        }
        private static void Worker(string scratch)
        {
            string home=Path.Combine(scratch,Guid.NewGuid().ToString("N"));
            string rootFile=Write(home,Root,false,Header(Root,null),Start(Root,R1,R1,1),UsageRow(Root,R1,R1,1,5,2),
                Row("event_msg",Event(Root,R1,Activity(A,"started")),3));
            string childFile=Write(home,A,false,Header(A,Root),Start(A,T1,R1,1),UsageRow(A,T1,R1,2,7,2),
                Row("event_msg",Event(A,T1,Activity(B,"started")),3));
            Write(home,B,true,Header(B,A),Start(B,G1,R1,1),UsageRow(B,G1,R1,3,10,2));
            Write(home,Other,false,Header(Other,null),Row("world_state",D("pad",new string('x',800000)),1));
            using(var service=new MonitorService(home))
            {
                service.Request(Root); service.Start();
                Func<AgentReasoningReport> inspect = delegate {
                    var frame=service.Frame; var selected=frame.Sessions.SingleOrDefault(s=>s.Id==Root);
                    return selected==null?null:AgentReasoning.Build(frame,selected,selected.CurrentTurn);
                };
                Await(delegate { var p=inspect(); return p!=null && p.Members.Length==2 && Reason(p.Children)==17 &&
                    p.SessionChildren.ConfirmedRequests==2 && !service.Frame.Scanning; },"incremental nested demand including archived rollout");
                var f=service.Frame; var archived = f.Sessions.Single(s=>s.Id==B);
                Check(archived.Loaded && archived.Archived && archived.TurnIndex.Length==1,"cold archive retains complete per-turn accounting");
                Check(!f.Sessions.Single(s=>s.Id==Other).Loaded && f.BytesRead<40000,"unrelated historical contents never opened");
                Await(delegate { return service.CurrentArchiveStamp(A).HasValue; },"unique verified child archive route");
                long prior=f.BytesRead;
                File.AppendAllText(childFile,UsageRow(A,T1,R1,4,9,4)+"\n",new UTF8Encoding(false));
                Await(delegate { var p=inspect(); return p!=null && Reason(p.Children)==26 && p.SessionChildren.ConfirmedRequests==3; },"child append without root write");
                Check(service.Frame.BytesRead-prior<new FileInfo(childFile).Length,"warm child keeps byte offset");
                File.AppendAllText(rootFile,Start(Root,R2,R2,4)+"\n",new UTF8Encoding(false));
                Await(delegate {var p=inspect();var s=service.Frame.Sessions.Single(x=>x.Id==Root);return p!=null && s.CurrentTurnId==R2 && p.Children==null && Reason(p.SessionChildren)==26;},"new user turn does not inherit earlier children's usage");
                Write(home,A,true,Header(A,Root),Start(A,T1,R1,1),UsageRow(A,T1,R1,5,700,2));
                Await(delegate {
                    var p=inspect();return p!=null && p.Members.Any(m=>m.Id==A && !m.ArchiveEligible && m.Lifetime==null) &&
                        Reason(p.SessionChildren)==10;
                },"conflicting physical copy suppresses the unverified child's usage and archive access");
                Check(!service.CurrentArchiveStamp(A).HasValue,"archive stamp withdrawn for duplicate UUID");
                bool denied=false;
                try { service.ReplaySelectedArchive(A,new Reducer(A),CancellationToken.None); }
                catch(IOException) { denied=true; }
                Check(denied,"explicit page replay cannot choose a duplicate source");
                File.AppendAllText(rootFile,Row("event_msg",Event(Root,R2,Activity(C,"started")),5)+"\n",new UTF8Encoding(false));
                Await(delegate { var p=inspect();return p!=null && p.Members.Any(m=>m.Id==C&&m.Session==null); },"spawned UUID retained while file is absent");
                string late=Write(home,C,true,Header(C,Root),Start(C,Id(702),R2,1),UsageRow(C,Id(702),R2,6,4,2));
                Await(delegate { var p=inspect();return p!=null && Reason(p.Children)==4; },"late matching archive arrives and is loaded");
                File.AppendAllText(late,"{\"type\"",new UTF8Encoding(false));
                Await(delegate { var p=inspect();return p!=null && p.Members.Any(m=>m.Id==C && m.Session!=null &&
                    m.Session.UsageCompatibility=="log-incomplete-line" && m.Lifetime==null) && p.Children==null; },"incomplete cold archive tail withdraws its former totals");
            }
        }

        private static int Main(string[] args)
        {
            try
            {
                MultipleRounds(); ReceiptsAndScope(); IncompleteAndConflict(); ProjectedEvidence(); InheritedAndShutdown(); Worker(args[0]);
                Console.WriteLine("Agent reasoning checks passed: "+checks); return 0;
            }
            catch(Exception e) { Console.Error.WriteLine(e); return 1; }
        }
    }
}
