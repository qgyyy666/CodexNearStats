using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
using DesktopMonitor;
using DesktopMonitor.Nearby;

internal static class ReasoningAccessChecks
{
    private const string A="10000000-0000-4000-8000-000000000001", B="20000000-0000-4000-8000-000000000002";
    private static readonly IntPtr H=new IntPtr(0x71717171), Other=new IntPtr(0x72727272);
    private static readonly DateTime Time=new DateTime(2026,11,25,3,0,0,DateTimeKind.Utc);
    private static int count;

    private static void Ok(bool value,string name) {if(!value)throw new InvalidOperationException(name);count++;}
    private static IDictionary<string,object> Obj(params object[] pairs)
    {
        var d=new Dictionary<string,object>();for(int i=0;i<pairs.Length;i+=2)d.Add((string)pairs[i],pairs[i+1]);return d;
    }
    private static IDictionary<string,object> Usage(int n){return Obj("input_tokens",8*n,"cached_input_tokens",2*n,"output_tokens",4*n,"reasoning_output_tokens",3*n,"total_tokens",12*n);}
    private static void Row(Reducer r,string type,object payload,int index){r.Apply(Obj("timestamp",Time.AddSeconds(index).ToString("o"),"type",type,"payload",payload));}
    private static SessionData Data(string id){return new SessionData {Id=id,Loaded=true,Total=new Usage{Input=8,Output=4,Reasoning=3,Total=12}};}
    private static HostProcess Host(int pid){return new HostProcess{Pid=pid,Started=Time,Package="private-test-host"};}
    private static ReasoningBinding Bind(SessionData s,long writer,Func<string,Reducer,CancellationToken,long> replay)
    {return new ReasoningBinding(new MonitorFrame {Sessions=new[]{s}},s,Time,Host(39123),H,"same-local-row",writer,replay);}
    private static Pulse Packet(ReasoningBinding b)
    {return new Pulse{Host=b.Host,Handle=b.Handle,Bound=Guid.Parse(b.SessionId),Reasoning=b,State=NearbyState.Ready};}
    private static ReasoningBinding Current(ReasoningAccess a)
    {return (ReasoningBinding)typeof(ReasoningAccess).GetField("bound",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(a);}

    private static void Selection()
    {
        var a=Bind(Data(A),2,null);var b=Bind(Data(B),2,null);
        using(var ui=new ReasoningAccess()){
            ui.Observe(Packet(a),H,true);Ok(Current(ui)==a,"only a fresh foreground confirmation establishes the binding");
            ui.Observe(new Pulse{Host=a.Host,State=NearbyState.InBackground},Other,true);
            Ok(Current(ui)==a,"tray foreground retains the labelled prior snapshot");
            ui.Observe(new Pulse{Host=a.Host,State=NearbyState.Ambiguous},H,true);
            Ok(Current(ui)==null,"ambiguity in Codex immediately withdraws the snapshot even with a previous confirmation");
            ui.Observe(Packet(a),H,false);Ok(Current(ui)==null,"expired observation cannot establish identity");
            ui.Observe(Packet(b),H,true);Ok(Current(ui)==b&&!a.SameView(b),"same UI row in a different thread is a new view");
            ui.Observe(new Pulse{Host=Host(99123),State=NearbyState.InBackground},Other,true);
            Ok(Current(ui)==null,"a new desktop process cannot reuse the old archived snapshot");
            ui.Observe(Packet(a),H,true);ui.Observe(new Pulse{Host=a.Host,Ended=true,State=NearbyState.InBackground},Other,true);
            Ok(Current(ui)==null,"host exit clears the last snapshot");
            var switched=Bind(Data(A),3,null);Ok(!a.SameView(switched),"writer replacement invalidates a same-thread cache");
            var mismatch=Packet(b);mismatch.Bound=Guid.Parse(A);ui.Observe(mismatch,H,true);
            Ok(Current(ui)==null,"snapshot and verified UUID must agree");
            ui.Observe(Packet(a),Other,true);Ok(Current(ui)==null,"a background diagnostic cannot seed historical details");
        }
    }

    private static void Archive()
    {
        int reads=0;
        var s=Data(A);var child=Data(B);
        Func<string,Reducer,CancellationToken,long> replay=delegate(string id,Reducer r,CancellationToken stop){
            reads++;Row(r,"session_meta",Obj("id",id,"thread_source","user"),0);
            Row(r,"event_msg",Obj("type","task_started","turn_id","turn-one"),1);
            for(int i=1;i<=90;i++){
                stop.ThrowIfCancellationRequested();
                Row(r,"token_usage_record",Obj("thread_id",id,"turn_id","turn-one","response_id","resp-"+i.ToString(CultureInfo.InvariantCulture),
                    "usage",Usage(1),"thread_token_usage",Usage(i)),i+1);
            }return 0;
        };
        var b=Bind(s,1,replay);var cache=new ReasoningArchive();var token=CancellationToken.None;
        var first=cache.Read(b,s,true,0,token);
        Ok(first.Index==0&&first.Pages==3&&first.Table!=null&&reads==1,"first verified page");
        var second=cache.Read(b,s,true,1,token);var third=cache.Read(b,s,true,2,token);
        Ok(second.Index==1&&third.Index==2&&reads==1,"adjacent old pages share one validated forward pass");
        Ok(cache.Read(b,s,false,0,token).Pages==1 && reads==2,"turn pages use an independent count and range");
        Ok(cache.Read(b,child,true,0,token).Pages==3&&reads==3,"child source cannot reuse the previous owner's block");
        var other=Data(A);Ok(cache.Read(b,other,true,0,token).Pages==3&&reads==4,"a new source snapshot is revalidated");
        var bad=Bind(s,1,delegate(string id,Reducer r,CancellationToken stop){replay(B,r,stop);return 0;});
        bool rejected=false;try{new ReasoningArchive().Read(bad,s,true,0,token);}catch(IOException){rejected=true;}
        Ok(rejected,"a replaced source with a different internal thread ID cannot publish a page");
        var partial=Bind(s,1,delegate(string id,Reducer r,CancellationToken stop){replay(id,r,stop);return 1;});
        Ok(new ReasoningArchive().Read(partial,s,true,0,token).Pages==1,"a corrupt prefix suppresses prior numeric material");
        bool cancelled=false;
        using(var c=new CancellationTokenSource()){c.Cancel();
            try{cache.Read(b,s,true,0,c.Token);}catch(OperationCanceledException){cancelled=true;}}
        Ok(cancelled,"cancellation withdraws even a cached page");
        var stamp=new ReadFileStamp{Volume=3,Index=14,Created=95,Length=100,Written=5000};
        s.ArchiveIdentity=stamp;
        b=new ReasoningBinding(new MonitorFrame{Sessions=new[]{s}},s,Time,Host(39123),H,"row",7,replay,delegate {return stamp;});
        cache=new ReasoningArchive();int baseReads=reads;
        cache.Read(b,s,true,0,token);cache.Read(b,s,true,1,token);
        Ok(reads==baseReads+1,"an unchanged physical prefix reuses its adjacent block");
        stamp.Length=112;stamp.Written++;cache.Read(b,s,true,1,token);
        Ok(reads==baseReads+2,"an append invalidates the cached block without changing active thread");
        stamp=s.ArchiveIdentity.Value;stamp.Index++;rejected=false;
        try{cache.Read(b,s,true,0,token);}catch(IOException){rejected=true;}
        Ok(rejected,"same UUID in a different physical object cannot use the old confirmed source");
        stamp=s.ArchiveIdentity.Value;stamp.Written++;rejected=false;
        try{cache.Read(b,s,true,0,token);}catch(IOException){rejected=true;}
        Ok(rejected,"a same-sized rewrite cannot reuse the former page");
        stamp=s.ArchiveIdentity.Value;stamp.Length--;rejected=false;
        try{cache.Read(b,s,true,0,token);}catch(IOException){rejected=true;}
        Ok(rejected,"truncated historical source must be verified again");
    }
    [STAThread] static int Main()
    {
        try{Selection();Archive();Console.WriteLine("PASS {0} reasoning archive and identity assertions",count);return 0;}
        catch(Exception e){Console.Error.WriteLine(e);return 1;}
    }
}
