using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using DesktopMonitor;
using DesktopMonitor.Nearby;

internal static class HostChecks
{
    static int passed;
    static void Must(bool value,string name){if(!value)throw new InvalidOperationException(name);passed++;}
    static readonly Guid A=new Guid("00000000-0000-7000-8000-000000000001"), B=new Guid("00000000-0000-7000-8000-000000000002");
    static Func<string,bool> Match(string label){return name=>String.Equals(name,label,StringComparison.Ordinal);}
    static void Binding()
    {
        Func<Guid,TitleProof> lookup=id=>new TitleProof(true,true,true,id==A?"Alpha":"Beta",true);
        Guid[] both={A,B};
        Must(MatchRule.Select(both,lookup,Match("Alpha"))==A,"two retained views, A selected");
        Must(MatchRule.Select(both,lookup,Match("Beta"))==B,"two retained views, B selected");
        Must(MatchRule.Select(new[]{B,A},lookup,Match("Alpha"))==A,"order independent");
        Must(!MatchRule.Select(both,lookup,Match("alpha")).HasValue,"case mismatch");
        Must(!MatchRule.Select(both,lookup,Match("Alp")).HasValue,"substring");
        Must(!MatchRule.Select(both,lookup,Match("Alpha ")).HasValue,"display text mismatch");
        Must(!MatchRule.Select(new Guid[0],lookup,Match("Alpha")).HasValue,"no retained views");
        Must(!MatchRule.Select(new Guid[33],lookup,Match("Alpha")).HasValue,"memory bound");
        Must(!MatchRule.Select(both,id=>new TitleProof(true,true,true,"same",false),Match("same")).HasValue,"catalog name collision");
        Must(!MatchRule.Select(both,id=>new TitleProof(true,true,true,"same",true),Match("same")).HasValue,"conflicting retained identity");
        Must(!MatchRule.Select(both,id=>new TitleProof(true,false,true,id==A?"Remote":"Beta",true),Match("Remote")).HasValue,"remote");
        Must(!MatchRule.Select(both,id=>id==A?lookup(A):new TitleProof(false,false,null,null),Match("Alpha")).HasValue,"missing metadata");
        Must(!MatchRule.Select(new[]{Guid.Empty},lookup,Match("Beta")).HasValue,"empty identity");
    }
    static void ProjectionCases()
    {
        var s=new SessionData{Id=A.ToString(),Loaded=true,Context=240000,Capacity=828000,ContextEstimated=true,
            Total=new Usage{Input=600000,Cached=510000,Output=28000,Reasoning=9000,Total=628000},
            Composition=new[]{new CompositionRow{Key="assistant",Label="助手消息",Tokens=2000},new CompositionRow{Key="missing",Label="未知",Tokens=null},new CompositionRow{Key="user",Label="用户消息",Tokens=4000}}};
        var p=Projection.From(s);
        Must(Projection.Percent(s)==29,"native 29% rounding");
        Must(p.ContextEstimated&&p.ContextUsed==240000&&p.ContextLimit==828000,"context retained");
        Must(p.CacheHit==510000&&p.CacheMiss==90000&&p.CacheFraction==.85m,"cache denominator");
        Must(p.TotalOutput==28000&&p.TotalReasoning==9000,"reasoning included");
        Must(p.ContextSegments.Length==2&&p.ContextSegments[0].Tokens==4000,"missing classes excluded");
        var late=Projection.FromAsynchronousSample(s,62);
        Must(late.ContextFraction==.62m&&!late.ContextUsed.HasValue&&!late.ContextLimit.HasValue,"native-only percentage cannot fabricate a token count");
        Must(late.PartsFromLastSample&&late.ContextSegments.Length==2&&late.TotalInput==600000&&late.CacheFraction==.85m,"different native occupancy keeps last local estimates explicitly labelled with their own scope");
        s.Context=990000;Must(Projection.Percent(s)==100,"native occupancy cap");
        s.Context=0;s.Total=new Usage{Input=0,Cached=0};p=Projection.From(s);Must(Projection.Percent(s)==0&&!p.CacheFraction.HasValue,"real zero vs unknown ratio");
        s.Context=null;Must(!Projection.Percent(s).HasValue,"missing context");
        s.Loaded=false;Must(!Projection.From(s).TotalInput.HasValue,"partial replay hides totals");
    }
    static void WindowFences()
    {
        DateTime t=new DateTime(2026,11,29,4,0,0,DateTimeKind.Utc);
        var window=new IntPtr(7);var other=new IntPtr(8);var f=new SelectionFence();long e=999;
        Func<Guid,DateTime?> old=id=>t.AddMinutes(-12);
        f.Observe(window,"row-A",e,t);
        Must(!f.CanBind(window,"row-A",A,new[]{A},e,t,old,false,false),"ledger must postdate first observed row");
        Must(f.CanBind(window,"row-A",A,new[]{A},e,t.AddSeconds(1),old,false,false),"sole initial view after stable recheck");
        f.Published(window,"row-A",A);
        f.Observe(window,"row-C",e,t.AddSeconds(2));
        Must(!f.CanBind(window,"row-C",A,new[]{A,B},e,t.AddSeconds(3),old,false,false),"a previously retained stale title cannot move to a new row");
        Func<Guid,DateTime?> onlyB=id=>id==B?t.AddSeconds(2.2):t.AddMinutes(-12);
        Must(!f.CanBind(window,"row-C",A,new[]{A,B},e,t.AddSeconds(3),onlyB,false,false),"fresh B cannot authenticate old A");
        Must(f.CanBind(window,"row-C",B,new[]{A,B},e,t.AddSeconds(3),onlyB,false,false),"new independent edge for the candidate");
        f.Published(window,"row-C",B);
        f.Observe(window,"row-A",e,t.AddSeconds(4));
        Must(f.CanBind(window,"row-A",A,new[]{A,B},e,t.AddSeconds(5),old,false,false),"known row can return without a new edge");
        f.Observe(window,"remounted-A",e,t.AddSeconds(6));
        Must(!f.CanBind(window,"remounted-A",A,new[]{A,B},e,t.AddSeconds(7),old,false,false),"remount without identity proof");
        Must(f.CanBind(window,"remounted-A",A,new[]{A,B},e,t.AddSeconds(7),id=>id==A?t.AddSeconds(6.1):t.AddMinutes(-1),false,false),"later A edge releases remount fence");
        Must(!f.CanBind(window,"remounted-A",A,new[]{A,B},e,t.AddSeconds(7),id=>t.AddSeconds(6.1),false,false),"simultaneous opens ambiguous");
        f.Observe(other,"row-A",e,t.AddSeconds(8));
        Must(!f.CanBind(other,"row-A",A,new[]{A,B},e,t.AddSeconds(9),old,false,false),"window stamp is not global identity");
        Must(f.CanBind(other,"row-A",A,new[]{A,B},e,t.AddSeconds(9),old,false,true),"confirmed live unique title");
        f.Observe(window,"row-A",e+1,t.AddSeconds(10));
        Must(!f.CanBind(window,"row-A",A,new[]{A,B},e+1,t.AddSeconds(11),old,false,false),"utility restart invalidates established rows");
    }
    static void Await(Func<bool> yes,string name)
    {var timer=Stopwatch.StartNew();while(!yes()&&timer.ElapsedMilliseconds<12000)Thread.Sleep(30);Must(yes(),name);}
    static void Source(StreamWriter w,string owner,string turn,int last,int cached,int outp)
    {
        string at=DateTime.UtcNow.ToString("o",CultureInfo.InvariantCulture);
        w.WriteLine("{\"timestamp\":\""+at+"\",\"type\":\"session_meta\",\"payload\":{\"id\":\""+owner+"\",\"thread_source\":\"user\",\"cwd\":\"D:/synthetic\"}}");
        w.WriteLine("{\"timestamp\":\""+at+"\",\"type\":\"event_msg\",\"payload\":{\"type\":\"task_started\",\"turn_id\":\""+turn+"\",\"model_context_window\":828000}}");
        string u="{\"input_tokens\":"+last+",\"cached_input_tokens\":"+cached+",\"output_tokens\":"+outp+",\"reasoning_output_tokens\":1,\"total_tokens\":"+(last+outp)+"}";
        w.WriteLine("{\"timestamp\":\""+at+"\",\"type\":\"token_usage_record\",\"payload\":{\"thread_id\":\""+owner+"\",\"turn_id\":\""+turn+"\",\"response_id\":\"r-1\",\"usage\":"+u+",\"thread_token_usage\":"+u+"}}");
        w.WriteLine("{\"timestamp\":\""+at+"\",\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"last_token_usage\":"+u+",\"total_token_usage\":"+u+",\"model_context_window\":828000}}}");
    }
    static void SelectedOnly()
    {
        string root=Path.Combine(Environment.CurrentDirectory,"fixture-"+Guid.NewGuid().ToString("N"));
        string day=Path.Combine(root,"sessions","2026","11","29");Directory.CreateDirectory(day);
        foreach(Guid id in new[]{A,B}){string f=Path.Combine(day,"rollout-2026-11-29T12-34-56-"+id+".jsonl");
            using(var writer=new StreamWriter(f,false,new UTF8Encoding(false)))Source(writer,id.ToString(),Guid.NewGuid().ToString(),id==A?100:200,id==A?70:40,12);}
        using(var svc=new MonitorService(root)){
            svc.Start();Await(()=>svc.Frame.Sessions.Length==2&&!svc.Frame.Scanning,"candidate inventory");
            Must(svc.Frame.Sessions.All(x=>!x.Loaded),"no rollout eagerly replayed");
            svc.Request(A.ToString());Await(()=>svc.Frame.Sessions.Any(x=>x.Id==A.ToString()&&x.Loaded),"selected A loaded");
            Must(svc.Frame.Sessions.Single(x=>x.Id==A.ToString()).Total.Cached==70,"A cache");
            Must(!svc.Frame.Sessions.Single(x=>x.Id==B.ToString()).Loaded,"background B not parsed");
            svc.Request(B.ToString());Await(()=>svc.Frame.Sessions.Any(x=>x.Id==B.ToString()&&x.Loaded),"selected B loaded");
            Must(svc.Frame.Sessions.Single(x=>x.Id==B.ToString()).Total.Cached==40,"B cache");
        }
    }
    static void CompatibilityIndications()
    {
        var host=new HostProcess{Version="37.4.66.0"};
        var p=new Pulse{Host=host,State=NearbyState.Ready};
        p.Checks[CompatibilityArea.Host]=CompatibilityFinding.Available;
        var info=CompatibilityReadout.Describe(p,null,null);
        Must(info["Host"]=="Available"&&info["Overlay"]=="NotProbed"&&info["Interaction"]=="NotProbed","unexecuted safety checks stay untested");
        Must(CompatibilityNotice.Issue(p,false,null)==null,"an unfamiliar version alone produces no notice");
        p.Checks[CompatibilityArea.Surface]=CompatibilityFinding.NoComposer;
        Must(CompatibilityNotice.Issue(p,false,null)==null,"ordinary pages do not alert");
        p.Checks[CompatibilityArea.TokenFields]=CompatibilityFinding.UnrecognizedFormat;
        Must(CompatibilityNotice.Issue(p,false,null)!=null,"an unexplained token format has a nonmodal indication");
        p.Checks[CompatibilityArea.TokenFields]=CompatibilityFinding.Available;
        Must(CompatibilityNotice.Issue(p,true,null)!=null,"interaction risk can be explained while overlay is hidden");
        Must(CompatibilityReadout.Safety(IndicatorSafetyState.UnsafeFocus)==CompatibilityFinding.FocusRisk&&
             CompatibilityReadout.Safety(IndicatorSafetyState.HitTestIntercepted)==CompatibilityFinding.HitTestFailed,"distinct focus and pointer evidence");
        var b=new ProbeBackoff();
        b.Fail(CompatibilityArea.Thread,0,CompatibilityFinding.Unverified);
        Must(!b.Allow(CompatibilityArea.Thread,1999)&&b.Allow(CompatibilityArea.Surface,10),"separate retry budgets");
        b.Fail(CompatibilityArea.Thread,1200,CompatibilityFinding.Unverified);
        Must(b.Allow(CompatibilityArea.Thread,2000),"repeated wake cannot extend or bypass outstanding budget");
        b.Fail(CompatibilityArea.Thread,2000,CompatibilityFinding.Ambiguous);
        Must(b.Remaining(CompatibilityArea.Thread,2010)==5,"second attempt");
        b.Success(CompatibilityArea.Thread);
        Must(b.Allow(CompatibilityArea.Thread,2011),"evidence recovery restores immediate observation");
    }
    [STAThread] static int Main(){
        try{Binding();ProjectionCases();WindowFences();CompatibilityIndications();SelectedOnly();Console.WriteLine("PASS {0} host integration assertions",passed);return 0;}
        catch(Exception ex){Console.WriteLine("FAIL "+ex);return 1;}
    }
}
