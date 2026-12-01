using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading;
using DesktopMonitor;

namespace DesktopMonitor.Nearby
{
    internal sealed class Pulse
    {
        internal NearbyState State;
        internal HostProcess Host;
        internal string ObservedVersion;
        internal string Version {get{return Host==null?ObservedVersion:Host.Version;}}
        internal IntPtr Handle;
        internal Rectangle Anchor;
        internal Rectangle Composer;
        internal Rectangle[] ProtectedBounds=new Rectangle[0], VerifiedSideBounds=new Rectangle[0];
        internal int AllowedSides, RetryAfterSeconds;
        internal readonly Dictionary<CompatibilityArea,CompatibilityFinding> Checks=new Dictionary<CompatibilityArea,CompatibilityFinding>();
        internal string TokenEvidence;
        internal UsageFields Fields;
        internal bool ContextInSync;
        internal IndicatorSnapshot Data;
        internal ReasoningBinding Reasoning;
        internal Guid? Bound;
        internal int Retained, NativePercent=-1;
        internal long Began;
        internal bool Ended;
        internal bool Drawable { get {return Host!=null&&Handle!=IntPtr.Zero&&!Anchor.IsEmpty&&Data!=null;} }
    }
    // An exact foreground title is tested against candidates with an explicit open-view event.
    // A missing/ambiguous catalog entry never designates the last active chat.
    internal static class MatchRule
    {
        internal static Guid? Select(Guid[] retained, Func<Guid,TitleProof> lookup, Func<string,bool> exactTitle)
        {
            if(retained==null||retained.Length==0||retained.Length>32)return null;
            Guid? chosen=null;
            foreach(Guid id in retained)
            {
                TitleProof row=lookup(id);
                if(row==null||!row.SnapshotRead||row.ExactNames.Length==0) return null;
                bool match=row.ExactNames.Any(exactTitle);
                if(!match)continue;
                if(!row.UniqueLocal||!row.UniqueNames.Any(exactTitle)||id==Guid.Empty||chosen.HasValue)return null;
                chosen=id;
            }
            return chosen;
        }
    }

    internal sealed class Observer:IDisposable
    {
        private static readonly double TicksPerSecond=Stopwatch.Frequency;
        private readonly bool inspectBackground;
        private readonly ObservationInputs inputs;
        private readonly long born;
        private readonly ProbeBackoff retry=new ProbeBackoff();
        private readonly object gate=new object();
        private readonly Thread worker;
        private volatile bool stopping, hot;
        private volatile Pulse latest=new Pulse {State=NearbyState.WaitingForCodex};
        private readonly Dictionary<Guid,TitleProof> titleCache=new Dictionary<Guid,TitleProof>();
        private TitleProof publishedTitle;
        private string cacheView;
        private long cacheTime;
        private HostProcess host;
        private MonitorFrame hoverFrame;
        private SessionData hoverSession;
        private IndicatorReasoning hoverMetrics;
        private long firstMissing=-1,lastUsage;
        private string priorRow, priorLedger, observedRow;
        private Guid? observedThread;
        private IntPtr seenForeground;
        private readonly SelectionFence fence=new SelectionFence();
        private long lastGeneration;
        private Guid? priorId;
        private IntPtr priorWindow;
        private int stable, wakeVersion;
        private long stableSince;
        internal Observer(bool allowSingleWindowDiagnostic)
            :this(allowSingleWindowDiagnostic,new ObservationInputs(ObservationInputs.SourceHome())){}
        internal Observer(bool allowSingleWindowDiagnostic,ObservationInputs sources)
        {
            inspectBackground=allowSingleWindowDiagnostic;
            inputs=sources;born=inputs.Timestamp;
            worker=new Thread(Loop){IsBackground=true,Name="当前输入区只读核对"};worker.SetApartmentState(ApartmentState.MTA);
        }
        internal void Start(){worker.Start();}
        internal Pulse Latest {get{return latest;}}
        internal void Wake(){lock(gate){unchecked{wakeVersion++;}Monitor.PulseAll(gate);}}
        internal void SetHover(bool value){if(hot!=value){hot=value;Wake();}}
        private void Reset()
        {
            priorRow=null;priorId=null;priorWindow=IntPtr.Zero;priorLedger=null;stable=0;
        }
        private void Emit(Pulse p,NearbyState state,string message)
        {
            p.State=state;if(message!=null)p.Data=Projection.Empty(message);latest=p;
        }
        private long Milliseconds {get{return (long)((inputs.Timestamp-born)*1000d/TicksPerSecond);}}
        private void Loop()
        {
            try
            {
                while(!stopping){
                    int serial;lock(gate)serial=wakeVersion;
                    ProbeOnce();
                    if(latest.Ended)break;
                    lock(gate)if(!stopping&&serial==wakeVersion)
                        Monitor.Wait(gate,latest.RetryAfterSeconds>0?Math.Min(1500,latest.RetryAfterSeconds*1000):inspectBackground?300:hot?420:
                            latest.State==NearbyState.ReadingLog||latest.State==NearbyState.ConfirmingView?720:
                            latest.State==NearbyState.InBackground?1050:1320);
                }
            }
            finally {inputs.Dispose();}
        }
        internal void ProbeOnce()
        {
            var packet=new Pulse{Began=inputs.Timestamp,Host=host};
            var area=CompatibilityArea.Host;
            try{Sample(packet,ref area);}
            catch(Exception ex){
                if(ex is OutOfMemoryException)throw;
                Reset();
                var finding=area==CompatibilityArea.SessionLog?CompatibilityFinding.LogUnavailable:CompatibilityFinding.ProviderUnavailable;
                retry.Fail(area,Milliseconds,finding);packet.Checks[area]=finding;packet.RetryAfterSeconds=retry.Remaining(area,Milliseconds);
                packet.Bound=null;
                if(area==CompatibilityArea.Surface){try{inputs.ResetSurface();}catch(Exception resetError){if(resetError is OutOfMemoryException)throw;}}
                if(area==CompatibilityArea.Host||area==CompatibilityArea.Surface){packet.Handle=IntPtr.Zero;packet.Data=null;}
                Emit(packet,NearbyState.Unavailable,packet.Handle==IntPtr.Zero?null:"相应数据源暂不可用");
            }
        }
        private void Sample(Pulse packet,ref CompatibilityArea area)
        {
            long now=Milliseconds;
            if(now-lastUsage>20000)inputs.PauseUsage();
            IntPtr front=inputs.Foreground();
            if(front!=seenForeground){
                seenForeground=front;retry.Success(CompatibilityArea.Surface);retry.Success(CompatibilityArea.Host);
            }
            bool probeHost=host!=null||retry.Allow(area,now);
            HostProcess frontHost=probeHost?inputs.AtWindow(front):null;
            HostProcess candidate=frontHost;
            if(candidate==null && (host==null||!inputs.Alive(host)) && retry.Allow(area,now))candidate=inputs.FindHost();
            if(candidate!=null&&!HostWindows.SameProcess(host,candidate)){
                latest=new Pulse{Began=packet.Began,Host=candidate,State=NearbyState.ConfirmingView};
                inputs.ResetHost();Reset();retry.Reset();titleCache.Clear();publishedTitle=null;cacheView=null;fence.Clear();
                observedRow=null;observedThread=null;lastGeneration=0;host=candidate;firstMissing=-1;
            }
            packet.Host=host;packet.ObservedVersion=inputs.ObservedVersion;
            if(host==null||!inputs.Alive(host)){
                if(firstMissing<0)firstMissing=now;
                bool familyAlive=inputs.FamilyStillAlive();
                if(familyAlive)packet.Host=null;
                packet.Ended=!familyAlive&&(host==null?now>=60000:now-firstMissing>=2500);
                var missing=familyAlive||packet.Ended&&host==null?CompatibilityFinding.Unverified:CompatibilityFinding.Waiting;
                retry.Fail(area,now,missing);packet.Checks[area]=missing;packet.RetryAfterSeconds=retry.Remaining(area,now);
                Reset();Emit(packet,NearbyState.WaitingForCodex,null);return;
            }
            firstMissing=-1;retry.Success(area);packet.Checks[area]=CompatibilityFinding.Available;
            if(!inspectBackground && !HostWindows.SameProcess(host,frontHost)){
                Reset();Emit(packet,NearbyState.InBackground,null);return;
            }
            area=CompatibilityArea.Surface;
            if(WaitingForRetry(packet,area,NearbyState.UnsupportedSurface,null))return;
            SurfaceObservation screen=inputs.ReadSurface(inspectBackground);
            if(screen.ProcessId!=(uint)host.Pid||screen.WindowHandle==IntPtr.Zero||screen.RingBounds.IsEmpty||screen.ComposerBounds.IsEmpty){
                var reason=SurfaceReason(screen.Status);
                if(reason!=CompatibilityFinding.Waiting)retry.Fail(area,now,reason);
                packet.Checks[area]=reason;packet.RetryAfterSeconds=retry.Remaining(area,now);
                Reset();Emit(packet,NearbyState.LookingForInput,null);return;
            }
            if(screen.Status!=SurfaceStatus.Available&&screen.Status!=SurfaceStatus.NoCurrentRow){
                var reason=SurfaceReason(screen.Status);packet.Checks[area]=reason;
                if(reason!=CompatibilityFinding.Waiting)retry.Fail(area,now,reason);
                packet.RetryAfterSeconds=retry.Remaining(area,now);
                Reset();Emit(packet,NearbyState.UnsupportedSurface,null);return;
            }
            retry.Success(area);packet.Checks[area]=CompatibilityFinding.Available;
            packet.Handle=screen.WindowHandle;packet.Anchor=screen.RingBounds;packet.NativePercent=screen.RingPercent??-1;packet.Composer=screen.ComposerBounds;
            packet.ProtectedBounds=screen.ProtectedBounds;packet.AllowedSides=screen.AllowedSides;packet.VerifiedSideBounds=screen.VerifiedSideBounds;
            string currentRow=packet.Handle.ToInt64()+"/"+screen.CurrentRowStamp;
            if(observedRow!=currentRow){
                observedRow=currentRow;observedThread=null;retry.Success(CompatibilityArea.Thread);retry.Success(CompatibilityArea.SessionLog);
            }
            area=CompatibilityArea.Thread;
            if(latest.Bound.HasValue && (priorWindow!=screen.WindowHandle||priorRow!=screen.CurrentRowStamp||
                publishedTitle==null||!publishedTitle.UniqueNames.Any(screen.TitleMatches))){
                latest=new Pulse{State=NearbyState.ConfirmingView,Began=packet.Began,Host=host};
            }
            if(screen.Status==SurfaceStatus.NoCurrentRow||!screen.HasTitle){
                packet.Checks[area]=CompatibilityFinding.Unverified;
                Reset();Emit(packet,NearbyState.Ambiguous,"展开会话列表后可核对当前对话");return;
            }
            if(WaitingForRetry(packet,area,NearbyState.ConfirmingView,"当前对话归属待核实"))return;
            var v=inputs.ReadLedger(host);
            if(latest.Bound.HasValue && (v.WriterGeneration!=lastGeneration || !v.IsRetained(latest.Bound.Value)))
                latest=new Pulse{State=NearbyState.ConfirmingView,Began=packet.Began,Host=host};
            if(v.WriterGeneration!=lastGeneration){
                Reset();fence.Clear();titleCache.Clear();cacheView=null;lastGeneration=v.WriterGeneration;
            }
            var ids=v.RetainedViewIds;
            packet.Retained=ids.Length;
            if(!v.Complete||!v.CheckedUtc.HasValue||inputs.UtcNow-v.CheckedUtc.Value>TimeSpan.FromSeconds(4)){
                var reason=LedgerReason(v);packet.Checks[area]=reason;
                if(reason==CompatibilityFinding.Waiting)retry.Pending(area,now);else retry.Fail(area,now,reason);
                packet.RetryAfterSeconds=retry.Remaining(area,now);
                Reset();Emit(packet,NearbyState.ConfirmingView,"等待可核实的本机视图记录");return;
            }
            var readUtc=inputs.UtcNow;
            fence.Observe(screen.WindowHandle,screen.CurrentRowStamp,v.WriterGeneration,readUtc);
            string signature=String.Join("|",ids);
            string identityContext=screen.WindowHandle.ToInt64()+"/"+screen.CurrentRowStamp+"/"+signature;
            bool refreshed=hot||inspectBackground||cacheView!=identityContext||latest.Bound==null||now-cacheTime>=6500;
            if(refreshed){
                titleCache.Clear();cacheView=identityContext;cacheTime=now;
            }
            Guid? selected=MatchRule.Select(ids,LookupTitle,screen.TitleMatches);
            if(!selected.HasValue){
                var reason=ids.Length==0||titleCache.Values.Any(x=>x==null||!x.SnapshotRead)
                    ?CompatibilityFinding.Unverified:CompatibilityFinding.Ambiguous;
                retry.Fail(area,now,reason);packet.Checks[area]=reason;packet.RetryAfterSeconds=retry.Remaining(area,now);
                Reset();Emit(packet,NearbyState.Ambiguous,"当前窗口的对话尚未唯一核实");return;
            }
            bool currentTitle=refreshed&&titleCache[selected.Value].Current;
            if(!fence.CanBind(screen.WindowHandle,screen.CurrentRowStamp,selected.Value,ids,v.WriterGeneration,
                               v.CheckedUtc.Value,v.LastRetentionStartedUtc,screen.UsedHeaderWithoutRow,currentTitle))
            {packet.Checks[area]=CompatibilityFinding.Waiting;retry.Pending(area,now);Emit(packet,NearbyState.ConfirmingView,"等待当前选中行和线程的独立归属证据");return;}
            string id=selected.Value.ToString("D");
            // The first observation of a different public selection cannot publish old numbers.
            if(priorId!=selected||screen.CurrentRowStamp!=priorRow||priorWindow!=screen.WindowHandle||signature!=priorLedger)
            {
                Reset();priorId=selected;priorRow=screen.CurrentRowStamp;priorWindow=screen.WindowHandle;priorLedger=signature;
                stableSince=inputs.Timestamp;stable=1;packet.Checks[area]=CompatibilityFinding.SourceChanged;
                Emit(packet,NearbyState.ConfirmingView,"正在核对当前输入区");return;
            }
            stable=Math.Min(3,stable+1);
            if(stable<2||(inputs.Timestamp-stableSince)/TicksPerSecond<.24)
            {packet.Checks[area]=CompatibilityFinding.Waiting;Emit(packet,NearbyState.ConfirmingView,"正在核对当前输入区");return;}
            retry.Success(area);packet.Checks[area]=CompatibilityFinding.Available;
            area=CompatibilityArea.SessionLog;
            if(observedThread!=selected){observedThread=selected;retry.Success(area);}
            if(WaitingForRetry(packet,area,NearbyState.ReadingLog,"当前会话日志暂不可用"))return;
            lastUsage=now;
            MonitorFrame frame=inputs.ReadSession(id);
            SessionData value=Array.Find(frame.Sessions,x=>String.Equals(x.Id,id,StringComparison.OrdinalIgnoreCase));
            if(value==null||!value.Loaded||frame.Paused){
                var finding=frame.ReaderStopped?CompatibilityFinding.LogUnavailable:value==null ?
                    (frame.Revision>0&&!frame.Scanning&&!frame.Paused?CompatibilityFinding.LogUnavailable:CompatibilityFinding.Waiting):
                    LogFinding(value.UsageCompatibility);
                packet.Checks[area]=finding;
                if(finding==CompatibilityFinding.Waiting)retry.Pending(area,now);else retry.Fail(area,now,finding);
                packet.RetryAfterSeconds=retry.Remaining(area,now);
                Emit(packet,NearbyState.ReadingLog,"正在读取该对话的本地记录");return;
            }
            retry.Success(area);packet.Checks[area]=CompatibilityFinding.Available;
            if(!screen.RingPercent.HasValue)
            {packet.Handle=IntPtr.Zero;packet.Checks[CompatibilityArea.Surface]=CompatibilityFinding.NoContextRing;Emit(packet,NearbyState.LookingForInput,null);return;}
            bool synced=Projection.Percent(value)==screen.RingPercent;
            if(hot||latest.Bound!=selected||latest.Handle!=screen.WindowHandle){
                area=CompatibilityArea.Surface;
                var again=inputs.ReadSurface(inspectBackground);
                if(again.Status!=SurfaceStatus.Available||again.WindowHandle!=screen.WindowHandle||again.CurrentRowStamp!=screen.CurrentRowStamp||
                    again.RingBounds!=screen.RingBounds||again.ComposerBounds!=screen.ComposerBounds||
                    again.RingPercent!=screen.RingPercent||!titleCache[selected.Value].UniqueNames.Any(again.TitleMatches)){
                    packet.Checks[area]=CompatibilityFinding.SourceChanged;packet.Checks.Remove(CompatibilityArea.Thread);
                    packet.Checks.Remove(CompatibilityArea.SessionLog);
                    Reset();packet.Handle=IntPtr.Zero;Emit(packet,NearbyState.ConfirmingView,null);return;
                }
                packet.ProtectedBounds=again.ProtectedBounds;packet.AllowedSides=again.AllowedSides;packet.VerifiedSideBounds=again.VerifiedSideBounds;
                area=CompatibilityArea.Thread;
                var stillOpen=inputs.ReadLedger(host);
                TitleProof stillNamed=inputs.ReadTitle(selected.Value);
                if(!stillOpen.Complete||stillOpen.WriterGeneration!=v.WriterGeneration||!stillOpen.IsRetained(selected.Value)||
                    stillNamed==null||!stillNamed.Current||!stillNamed.UniqueLocal||!stillNamed.UniqueNames.Any(again.TitleMatches)){
                    packet.Checks[area]=CompatibilityFinding.SourceChanged;packet.Checks.Remove(CompatibilityArea.SessionLog);
                    Reset();Emit(packet,NearbyState.ConfirmingView,"视图或标题正在变化");return;
                }
            }
            if(!inspectBackground && inputs.Foreground()!=screen.WindowHandle){
                Reset();packet.Handle=IntPtr.Zero;Emit(packet,NearbyState.InBackground,null);return;
            }
            fence.Published(screen.WindowHandle,screen.CurrentRowStamp,selected.Value);
            publishedTitle=titleCache[selected.Value];packet.Fields=value.AvailableUsageFields;
            area=CompatibilityArea.TokenFields;
            packet.TokenEvidence=value.UsageCompatibility;
            var metrics=MetricFinding(value.UsageCompatibility);
            packet.Checks[area]=metrics;
            if(value.UsageCompatibility=="log-incomplete-line")packet.Checks[CompatibilityArea.SessionLog]=CompatibilityFinding.Waiting;
            else if(value.UsageCompatibility=="log-row"||value.UsageCompatibility=="log-limit")packet.Checks[CompatibilityArea.SessionLog]=CompatibilityFinding.UnrecognizedFormat;
            const UsageFields billing=UsageFields.Input|UsageFields.Cached|UsageFields.Output|UsageFields.Reasoning|UsageFields.Total;
            if(metrics==CompatibilityFinding.Available&&(value.AvailableUsageFields&billing)==UsageFields.None){
                metrics=CompatibilityFinding.Waiting;packet.Checks[area]=metrics;
            }
            packet.ContextInSync=synced;
            packet.Data=synced?Projection.From(value):Projection.FromAsynchronousSample(value,screen.RingPercent.Value);
            try {
                if (hoverFrame != frame || hoverSession != value || hoverMetrics == null) {
                    ReasoningProjection.Hover(frame, value, packet.Data);
                    hoverFrame=frame; hoverSession=value; hoverMetrics=packet.Data.Reasoning;
                } else packet.Data.Reasoning=hoverMetrics;
                packet.Reasoning=new ReasoningBinding(frame,value,inputs.UtcNow,host,screen.WindowHandle,screen.CurrentRowStamp,
                    v.WriterGeneration,inputs.ArchiveReader,inputs.ArchiveStamp);
                var reasoningMetrics=metrics;
                if(value.UsageCompatibility=="context-shape" || value.UsageCompatibility=="composition-shape")
                    reasoningMetrics=CompatibilityFinding.Available;
                if(reasoningMetrics==CompatibilityFinding.Available){
                    if(value.Stats==null || value.Stats.UsageEvents==0)reasoningMetrics=CompatibilityFinding.Waiting;
                    else if(value.Stats.ReasoningSamples<value.Stats.UsageEvents)reasoningMetrics=CompatibilityFinding.MissingFields;
                }
                packet.Checks[CompatibilityArea.Reasoning]=reasoningMetrics;
            } catch(Exception error) {
                if(error is OutOfMemoryException)throw;
                hoverMetrics=null;hoverSession=null;hoverFrame=null;
                packet.Data.Reasoning=null;packet.Reasoning=null;
                packet.Checks[CompatibilityArea.Reasoning]=CompatibilityFinding.UnrecognizedFormat;
            }
            packet.Bound=selected;Emit(packet,metrics==CompatibilityFinding.Waiting?NearbyState.AwaitingUsage:metrics!=CompatibilityFinding.Available?NearbyState.PartialMetrics:
                synced?NearbyState.Ready:NearbyState.OldSample,null);
        }
        private bool WaitingForRetry(Pulse packet,CompatibilityArea area,NearbyState state,string message)
        {
            long now=Milliseconds;
            if(retry.Allow(area,now))return false;
            packet.Checks[area]=retry.Last(area);packet.RetryAfterSeconds=retry.Remaining(area,now);
            if(area!=CompatibilityArea.SessionLog)Reset();
            Emit(packet,state,message);return true;
        }
        private static CompatibilityFinding SurfaceReason(SurfaceStatus s)
        {
            switch(s){
                case SurfaceStatus.NoComposer:return CompatibilityFinding.NoComposer;
                case SurfaceStatus.NoContextRing:return CompatibilityFinding.NoContextRing;
                case SurfaceStatus.ProviderUnavailable:return CompatibilityFinding.ProviderUnavailable;
                case SurfaceStatus.TimedOut:return CompatibilityFinding.TimedOut;
                case SurfaceStatus.SourceChanged:return CompatibilityFinding.SourceChanged;
                case SurfaceStatus.NoSafePlacement:return CompatibilityFinding.PlacementUnavailable;
                case SurfaceStatus.ConflictingGeometry:return CompatibilityFinding.GeometryMismatch;
                case SurfaceStatus.Modal:case SurfaceStatus.InactiveWindow:case SurfaceStatus.NoForegroundHost:return CompatibilityFinding.Waiting;
                default:return CompatibilityFinding.Ambiguous;
            }
        }
        private static CompatibilityFinding LedgerReason(ViewLedgerSnapshot v)
        {
            if(v.Pending||v.Complete)return CompatibilityFinding.Waiting;
            return v.Status=="event-schema-or-time-unknown"||v.Status=="log-history-gap"
                ?CompatibilityFinding.UnrecognizedFormat:CompatibilityFinding.Unverified;
        }
        private static CompatibilityFinding LogFinding(string code)
        {
            switch(code){
                case "log-unreadable":return CompatibilityFinding.LogUnavailable;
                case "log-format":case "log-row":case "log-limit":return CompatibilityFinding.UnrecognizedFormat;
                default:return CompatibilityFinding.Waiting;
            }
        }
        private static CompatibilityFinding MetricFinding(string code)
        {
            switch(code){
                case null:return CompatibilityFinding.Available;
                case "usage-unobserved":case "log-incomplete-line":return CompatibilityFinding.Waiting;
                case "usage-fields":return CompatibilityFinding.MissingFields;
                case "usage-conflict":return CompatibilityFinding.InvalidFields;
                default:return CompatibilityFinding.UnrecognizedFormat;
            }
        }
        private TitleProof LookupTitle(Guid id)
        {
            TitleProof value;
            if(!titleCache.TryGetValue(id,out value)){value=inputs.ReadTitle(id);titleCache[id]=value;}
            return value;
        }
        public void Dispose()
        {
            stopping=true;Wake();if(worker.IsAlive&&worker!=Thread.CurrentThread)worker.Join(1800);
            else if((worker.ThreadState&System.Threading.ThreadState.Unstarted)!=0)inputs.Dispose();
        }
    }
}
