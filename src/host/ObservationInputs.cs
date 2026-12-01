using System;
using System.Diagnostics;
using System.IO;
using DesktopMonitor;

namespace DesktopMonitor.Nearby
{
    // These inputs are sampled on the observer thread. The executable always constructs this implementation.
    internal class ObservationInputs : IDisposable
    {
        private readonly string home;
        private SurfaceReader surface;
        private ViewLedger ledger;
        private LocalTitleCatalog catalog;
        private MonitorService service;
        private string requested;
        private bool paused;
        private int readerFailures;
        private long retryReaderAt;

        internal ObservationInputs(string codexHome) { home=codexHome; }
        internal static string SourceHome()
        {
            string value=Environment.GetEnvironmentVariable("CODEX_HOME");
            try{
                return ReadOnlyFiles.LocalPath(String.IsNullOrWhiteSpace(value)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".codex") : value);
            }catch(IOException){return null;}catch(ArgumentException){return null;}catch(NotSupportedException){return null;}
        }
        internal virtual long Timestamp {get{return Stopwatch.GetTimestamp();}}
        internal virtual DateTime UtcNow {get{return DateTime.UtcNow;}}
        internal virtual string ObservedVersion {get{return HostIdentity.LastObservedVersion;}}
        internal virtual bool FamilyStillAlive(){return HostIdentity.ObservedFamilyStillAlive();}
        internal virtual IntPtr Foreground(){return HostWindows.GetForegroundWindow();}
        internal virtual HostProcess AtWindow(IntPtr window){return HostWindows.FromWindow(window);}
        internal virtual HostProcess FindHost(){return HostWindows.FindDesktop();}
        internal virtual bool Alive(HostProcess process){return HostWindows.IsAlive(process);}
        internal virtual Func<string, Reducer, System.Threading.CancellationToken, long> ArchiveReader
        {
            get { return service == null ? null : (Func<string, Reducer, System.Threading.CancellationToken, long>)service.ReplaySelectedArchive; }
        }
        internal virtual Func<string, ReadFileStamp?> ArchiveStamp
        {
            get {return service==null?null:(Func<string,ReadFileStamp?>)service.CurrentArchiveStamp;}
        }
        internal virtual SurfaceObservation ReadSurface(bool inspectBackground)
        {
            if(surface==null)surface=new SurfaceReader();
            return inspectBackground?surface.ReadSingleVisibleWindow():surface.ReadForeground();
        }
        internal virtual ViewLedgerSnapshot ReadLedger(HostProcess host)
        {
            if(ledger==null)ledger=new ViewLedger();
            return ledger.Poll(host.Pid,host.Started);
        }
        internal virtual TitleProof ReadTitle(Guid id)
        {
            if(catalog==null)catalog=new LocalTitleCatalog(home);
            return catalog.Lookup(id);
        }
        internal virtual MonitorFrame ReadSession(string id)
        {
            if(service!=null&&service.Frame.ReaderStopped){
                var failed=service.Frame;
                long now=Timestamp;
                if(retryReaderAt==0){
                    int delay=readerFailures==0?2:readerFailures==1?5:readerFailures==2?15:60;
                    readerFailures=Math.Min(3,readerFailures+1);retryReaderAt=now+delay*Stopwatch.Frequency;
                }
                if(now<retryReaderAt)return failed;
                service.Dispose();service=null;requested=null;paused=false;retryReaderAt=0;
            }
            if(service==null){service=new MonitorService(home);service.Start();}
            if(paused){service.SetPaused(false);paused=false;}
            if(requested!=id){requested=id;service.Request(id);}
            var frame=service.Frame;
            if(!frame.ReaderStopped&&Array.Exists(frame.Sessions,s=>s.Id==id&&s.Loaded))readerFailures=0;
            return frame;
        }
        internal virtual void PauseUsage()
        {
            if(service!=null&&!paused){service.SetPaused(true);paused=true;}
        }
        internal virtual void ResetSurface()
        {
            if(surface!=null){try{surface.Dispose();}finally{surface=null;}}
        }
        internal virtual void ResetHost()
        {
            try {ResetSurface();}
            finally {
                if(ledger!=null){ledger.Dispose();ledger=null;}
                if(service!=null){service.Dispose();service=null;}
                catalog=null;requested=null;paused=false;readerFailures=0;retryReaderAt=0;
            }
        }
        public virtual void Dispose(){ResetHost();}
    }
}
