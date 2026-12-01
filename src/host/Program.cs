using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;
using System.Web.Script.Serialization;

[assembly:AssemblyTitle("Codex Near Stats")]
[assembly:AssemblyDescription("Codex 输入区旁的本地只读统计")]
[assembly:AssemblyVersion("1.2.0.0")]
[assembly:AssemblyFileVersion("1.2.0.0")]

namespace DesktopMonitor.Nearby
{
    internal sealed class NearContext:ApplicationContext
    {
        private readonly Observer observer=new Observer(false);
        private readonly NearbyIndicator indicator=new NearbyIndicator();
        private readonly LiveStatus status=new LiveStatus();
        private readonly CompatibilityJournal journal=new CompatibilityJournal(CompatibilityReadout.LogDirectory());
        private readonly CompatibilityNotice notice;
        private readonly ReasoningAccess reasoning=new ReasoningAccess();
        private readonly ProbeBackoff renderRetry=new ProbeBackoff();
        private readonly System.Windows.Forms.Timer timer=new System.Windows.Forms.Timer{Interval=140};
        private readonly EventWaitHandle stop,showDetails;
        private bool over;
        private long hoverRequest, lastHealth;
        private int lastStatus=-1;
        private Pulse recorded;
        private string recordedVersion;
        private HostProcess renderHost;
        private readonly IndicatorSnapshot refreshing=Projection.Empty("正在核对当前窗口的读数");
        internal NearContext()
        {
            bool created;
            var sid=WindowsIdentity.GetCurrent().User;var acl=new EventWaitHandleSecurity();
            acl.SetAccessRuleProtection(true,false);
            acl.AddAccessRule(new EventWaitHandleAccessRule(sid,EventWaitHandleRights.FullControl,AccessControlType.Allow));
            stop=new EventWaitHandle(false,EventResetMode.ManualReset,@"Local\CodexNearStats.Stop."+LiveStatus.Suffix,out created,acl);
            showDetails=new EventWaitHandle(false,EventResetMode.AutoReset,@"Local\CodexNearStats.Details."+LiveStatus.Suffix,out created,acl);
            notice=new CompatibilityNotice(OpenDetails);
            timer.Tick+=Tick;observer.Start();timer.Start();
        }
        private void OpenDetails()
        {
            try{reasoning.Open();}
            catch(Exception error){if(error is OutOfMemoryException)throw;var p=observer.Latest;
                if(p.Host!=null)journal.Record(p.Version,CompatibilityArea.Reasoning,CompatibilityFinding.RenderFailed);}
        }
        private void Tick(object sender,EventArgs args)
        {
            try
            {
                var now=Stopwatch.GetTimestamp();Pulse data=observer.Latest;
                RecordObservation(data);
                if(stop.WaitOne(0)||data.Ended){timer.Stop();ExitThread();return;}
                bool fresh=(now-data.Began)/(double)Stopwatch.Frequency<=2.6;
                IntPtr foreground=HostWindows.GetForegroundWindow();
                reasoning.Observe(data,foreground,fresh);
                if(showDetails.WaitOne(0))OpenDetails();
                bool front=data.Drawable&&fresh&&HostWindows.GetForegroundWindow()==data.Handle;
                bool currentlyOver=front&&indicator.IsIconVisible&&indicator.PointerOverIcon;
                if(currentlyOver!=over){
                    if(currentlyOver)hoverRequest=now;
                    observer.SetHover(currentlyOver);
                }
                over=currentlyOver;
                bool wait=currentlyOver&&(data.Began<hoverRequest||(now-data.Began)/(double)Stopwatch.Frequency>1.6);
                var shown=wait?refreshing:data.Data;
                long millis=(long)(now*1000d/Stopwatch.Frequency);
                CompatibilityFinding? placement=null,interaction=null;
                if(front&&renderRetry.Allow(CompatibilityArea.Overlay,millis)){
                    indicator.Update(data.Handle,data.Anchor,IndicatorSide.Left,shown,true,data.Composer,data.Began,
                        data.ProtectedBounds,data.AllowedSides,data.VerifiedSideBounds);
                    if(indicator.SafetyBlocked){
                        interaction=CompatibilityReadout.Safety(indicator.SafetyState);
                        placement=indicator.SafetyState==IndicatorSafetyState.GeometryMismatch?CompatibilityFinding.GeometryMismatch:
                            indicator.SafetyState==IndicatorSafetyState.ProbeUnavailable?CompatibilityFinding.ProviderUnavailable:CompatibilityFinding.PlacementUnavailable;
                    }
                    else if(indicator.IsIconVisible){
                        renderRetry.Success(CompatibilityArea.Overlay);
                        placement=CompatibilityFinding.Available;interaction=CompatibilityFinding.Available;
                    }else if(data.AllowedSides==0||indicator.SafetyState==IndicatorSafetyState.AwaitingAnchor){
                        placement=CompatibilityFinding.PlacementUnavailable;
                    }
                }
                else{
                    indicator.Hide();
                    if(front)placement=CompatibilityFinding.RenderFailed;
                }
                bool hazard=indicator.SafetyBlocked&&front;
                bool displayed=front&&indicator.IsIconVisible&&!hazard;
                var state=hazard||placement==CompatibilityFinding.RenderFailed||placement==CompatibilityFinding.PlacementUnavailable?NearbyState.OverlaySuspended:
                    wait?NearbyState.ConfirmingView:!front&&data.Drawable?NearbyState.InBackground:data.State;
                if(data.Host!=null){
                    if(placement.HasValue)journal.Record(data.Host.Version,CompatibilityArea.Overlay,placement.Value);
                    if(interaction.HasValue)journal.Record(data.Host.Version,CompatibilityArea.Interaction,interaction.Value);
                }
                notice.Update(CompatibilityNotice.Issue(data,hazard,placement),now);
                int flags=(int)state*4+(indicator.IsIconVisible?1:0)+(indicator.IsDetailVisible?2:0);
                if(flags!=lastStatus||(now-lastHealth)/(double)Stopwatch.Frequency>=.75){
                    SetHealth(state,indicator.IsIconVisible,indicator.IsDetailVisible,data.Host==null?0:data.Host.Pid,
                        data.NativePercent,data.Retained,displayed&&!wait?data.Bound:null,data,placement,interaction);
                    lastStatus=flags;lastHealth=now;
                }
            }
            catch(Exception ex)
            {
                if(ex is OutOfMemoryException)throw;
                // If an overlay cannot be withdrawn, end this independent process so Windows tears down its HWNDs.
                try{indicator.Hide();}catch(Exception hideFailure){if(hideFailure is OutOfMemoryException)throw;timer.Stop();ExitThread();return;}
                long now=Stopwatch.GetTimestamp();
                var data=observer.Latest;
                renderRetry.Fail(CompatibilityArea.Overlay,(long)(now*1000d/Stopwatch.Frequency),CompatibilityFinding.RenderFailed);
                if(data.Host!=null)journal.Record(data.Host.Version,CompatibilityArea.Overlay,CompatibilityFinding.RenderFailed);
                SetHealth(NearbyState.OverlaySuspended,false,false,0,-1,0,null,data,CompatibilityFinding.RenderFailed,null);
            }
        }
        private void SetHealth(NearbyState state,bool icon,bool detail,int pid,int percent,int retained,Guid? bound,
                               Pulse data,CompatibilityFinding? placement,CompatibilityFinding? interaction)
        {
            // Reporting is independent of the passive window's safety decisions.
            try{status.Set(state,icon,detail,pid,percent,retained,bound,data,placement,interaction);}
            catch(Exception error){if(error is OutOfMemoryException)throw;}
        }
        private void RecordObservation(Pulse p)
        {
            if(ReferenceEquals(recorded,p))return;
            recorded=p;
            if(p.Host==null){
                CompatibilityFinding result;
                if(p.Ended||(p.Checks.TryGetValue(CompatibilityArea.Host,out result)&&result==CompatibilityFinding.Unverified))
                    journal.Record(p.Version,CompatibilityArea.Host,CompatibilityFinding.Unverified);
                return;
            }
            if(!HostWindows.SameProcess(renderHost,p.Host)){renderHost=p.Host;renderRetry.Reset();}
            if(p.Version!=recordedVersion){
                recordedVersion=p.Version;
                journal.Record(recordedVersion,CompatibilityArea.Host,CompatibilityFinding.Probe);
            }
            foreach(var item in p.Checks)journal.Record(p.Version,item.Key,CompatibilityReadout.JournalFinding(item.Key,item.Value,p.TokenEvidence));
        }
        protected override void Dispose(bool disposing)
        {
            if(disposing){timer.Stop();timer.Tick-=Tick;timer.Dispose();indicator.Dispose();reasoning.Dispose();observer.Dispose();notice.Dispose();journal.Dispose();status.Dispose();stop.Dispose();showDetails.Dispose();}
            base.Dispose(disposing);
        }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                if(args.Length==1 && args[0]=="--check")return Inspect();
                if(args.Length==1 && args[0]=="--stop")return Signal("Stop",0);
                if(args.Length==1 && args[0]=="--details")return Signal("Details",4);
                if(args.Length!=0)return 2;
                bool created;var sid=WindowsIdentity.GetCurrent().User;
                var acl=new MutexSecurity();acl.SetAccessRuleProtection(true,false);
                acl.AddAccessRule(new MutexAccessRule(sid,MutexRights.FullControl,AccessControlType.Allow));
                using(var instance=new Mutex(false,@"Local\CodexNearStats.Instance."+LiveStatus.Suffix,out created,acl)){
                    if(!created)return 0;
                    Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
                    using(var context=new NearContext())Application.Run(context);
                    GC.KeepAlive(instance);
                }
                return 0;
            }
            catch(Exception ex){if(ex is OutOfMemoryException)throw;return 3;}
        }
        private static int Signal(string name,int missing)
        {
            try{using(var e=EventWaitHandle.OpenExisting(@"Local\CodexNearStats."+name+"."+LiveStatus.Suffix,EventWaitHandleRights.Modify))e.Set();}
            catch(WaitHandleCannotBeOpenedException){return missing;}
            return 0;
        }
        // Read-only installation diagnostic: one visible host window, no overlay and no input API.
        private static int Inspect()
        {
            using(var observer=new Observer(true))
            {
                observer.Start();var watch=Stopwatch.StartNew();Pulse p=observer.Latest;
                while(watch.ElapsedMilliseconds<25000)
                {
                    Thread.Sleep(120);p=observer.Latest;
                    if(p.Bound.HasValue||p.Ended)break;
                }
                string expected=Environment.GetEnvironmentVariable("CODEX_THREAD_ID");Guid check;
                bool? matches=Guid.TryParse(expected,out check)&&p.Bound.HasValue?(bool?)(p.Bound.Value==check):null;
                var reasoning=p.Reasoning==null || p.Data==null ? null : p.Data.Reasoning;
                var receipt=p.Reasoning==null ? null : p.Reasoning.Session.LastConfirmed;
                var evidence=new { verified=p.Bound.HasValue,contextSampleInSync=p.ContextInSync,state=p.State.ToString(),window=p.Handle!=IntPtr.Zero,
                    originalRingPercent=p.NativePercent,observedViews=p.Retained,matchesInvokingThread=matches,
                    statsAvailable=p.Bound.HasValue&&p.Data!=null&&(p.Data.TotalInput.HasValue||p.Data.TotalOutput.HasValue||p.Data.CacheHit.HasValue||p.Data.TotalReasoning.HasValue),
                    drawable=p.Drawable,codexVersion=p.Version,capabilities=CompatibilityReadout.Describe(p,null,null),
                    availableUsageFields=p.Fields.ToString(),usageEvidence=p.TokenEvidence,retryAfterSeconds=p.RetryAfterSeconds,
                    reasoning=reasoning==null?null:new { scope=reasoning.Scope,status=reasoning.State,
                        reasoningTokens=reasoning.Reasoning,outputTokens=reasoning.Output,receipts=reasoning.Requests,
                        sessionHasConfirmedReceipt=receipt!=null&&receipt.IsConfirmedRequest,scopeLastReceiptReasoning=reasoning.LastReasoning,
                        verifiedUtc=p.Reasoning.VerifiedUtc.ToString("o",CultureInfo.InvariantCulture) }};
                Console.WriteLine(new JavaScriptSerializer().Serialize(evidence));
                return p.Bound.HasValue?0:4;
            }
        }
    }
}
