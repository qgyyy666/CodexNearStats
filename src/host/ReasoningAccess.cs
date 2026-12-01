using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using DesktopMonitor;

namespace DesktopMonitor.Nearby
{
    // Published only after the normal foreground identity, title and usage fences pass.
    internal sealed class ReasoningBinding
    {
        internal readonly MonitorFrame Frame;
        internal readonly SessionData Session;
        internal readonly string SessionId, Row;
        internal readonly DateTime VerifiedUtc;
        internal readonly HostProcess Host;
        internal readonly IntPtr Handle;
        internal readonly long Writer;
        internal readonly Func<string, Reducer, CancellationToken, long> Replay;
        internal readonly Func<string,ReadFileStamp?> Stamp;

        internal ReasoningBinding(MonitorFrame frame, SessionData session, DateTime confirmed, HostProcess host,
            IntPtr window, string row, long writer, Func<string, Reducer, CancellationToken, long> replay,
            Func<string,ReadFileStamp?> stamp=null)
        {
            Frame=frame; Session=session; SessionId=session.Id; VerifiedUtc=confirmed;
            Host=host; Handle=window; Row=row; Writer=writer; Replay=replay; Stamp=stamp;
        }

        internal bool SameView(ReasoningBinding other)
        {
            return other!=null && SessionId==other.SessionId && Handle==other.Handle && Row==other.Row &&
                Writer==other.Writer && HostWindows.SameProcess(Host,other.Host);
        }
    }

    internal sealed class ReasoningArchivePage
    {
        internal long Index, Pages;
        internal ReasoningDetailTable Table;
    }

    // A manual read retains eight adjacent pages of projected counts and metadata in memory.
    // There is no persisted index and no replay on a timer, a hover or an ordinary UI refresh.
    internal sealed class ReasoningArchive
    {
        internal const int PageSize=40;
        private const int BlockSize=8*PageSize;
        private sealed class Block
        {
            internal long First, Count;
            internal SessionData Version;
            internal ReadFileStamp? Stamp;
            internal string Note;
            internal RequestPoint[] Requests;
            internal TurnPoint[] Turns;
        }
        private readonly object gate=new object();
        private Block requests, turns;

        internal ReasoningArchivePage Read(ReasoningBinding view, SessionData owner, bool byRequest, long index, CancellationToken stop)
        {
            if(view.Replay==null)throw new IOException("当前会话的历史来源暂不可用。");
            if(index<0 || index>long.MaxValue/PageSize-1)throw new ArgumentOutOfRangeException("index");
            stop.ThrowIfCancellationRequested();
            long first=index*PageSize, blockFirst=first-first%BlockSize;
            var current=CheckSource(view,owner);
            Block block;
            lock(gate)block=byRequest?requests:turns;
            if(block==null || block.First!=blockFirst || block.Version!=owner || !Unchanged(current,block.Stamp)){
                block=Load(view,owner,byRequest,blockFirst,stop);
                if(first>=block.Count && first!=0){
                    // A file may have shrunk between explicit page requests. Use its new last page.
                    index=block.Count==0?0:(block.Count-1)/PageSize;
                    first=index*PageSize;
                    if(first-first%BlockSize!=blockFirst)block=Load(view,owner,byRequest,first-first%BlockSize,stop);
                }
                stop.ThrowIfCancellationRequested();
                var after=CheckSource(view,owner);
                // A validated, concurrently growing prefix is safe to display with its read time.
                // Only a stable prefix is eligible for an adjacent-page cache hit.
                if(Unchanged(current,after)){
                    block.Stamp=after;
                    lock(gate){if(byRequest)requests=block;else turns=block;}
                }
            }
            long pages=block.Count==0?1:1+(block.Count-1)/PageSize;
            if(index>=pages || first<block.First)throw new IOException("历史范围正在变化，请重新读取。");
            int local=(int)(first-block.First);
            var r=byRequest?Slice(block.Requests,local):new RequestPoint[0];
            var t=byRequest?new TurnPoint[0]:Slice(block.Turns,local);
            return new ReasoningArchivePage {Index=index,Pages=pages,
                Table=ReasoningProjection.ArchiveRows(r,t,byRequest,owner.Id,first,block.Note)};
        }

        private static bool Unchanged(ReadFileStamp? a,ReadFileStamp? b)
        {
            return !a.HasValue ? !b.HasValue : b.HasValue && a.Value.SameFile(b.Value) &&
                a.Value.Length==b.Value.Length && a.Value.Written==b.Value.Written;
        }

        private static ReadFileStamp? CheckSource(ReasoningBinding view,SessionData owner)
        {
            if(view.Stamp==null)return null;
            var expected=owner.ArchiveIdentity;var current=view.Stamp(owner.Id);
            if(!expected.HasValue || !current.HasValue || !current.Value.SameFile(expected.Value) ||
                current.Value.Length<expected.Value.Length || (current.Value.Length==expected.Value.Length &&
                current.Value.Written!=expected.Value.Written))
                throw new IOException("历史来源在上次核验后已更换、截短或改写。");
            return current;
        }

        private static T[] Slice<T>(T[] data,int first)
        {
            if(data==null || first>=data.Length)return new T[0];
            int length=Math.Min(PageSize,data.Length-first);
            var part=new T[length];Array.Copy(data,first,part,0,length);return part;
        }

        private static Block Load(ReasoningBinding view,SessionData owner,bool byRequest,long first,CancellationToken stop)
        {
            var reducer=new Reducer(owner.Id);
            reducer.RetainPage(byRequest?first:0,byRequest?BlockSize:0,byRequest?0:first,byRequest?0:BlockSize);
            long skipped=view.Replay(owner.Id,reducer,stop);
            stop.ThrowIfCancellationRequested();
            if(!String.Equals(owner.Id,reducer.OwnerId,StringComparison.OrdinalIgnoreCase))
                throw new IOException("日志所属会话已变化。");
            var snapshot=reducer.Snapshot();
            string code=snapshot.UsageCompatibility;
            bool invalid=skipped!=0 || snapshot.AttributionUncertain || reducer.LimitReached ||
                (code!=null && code!="usage-fields" && code!="usage-unobserved" && code!="context-shape" && code!="composition-shape");
            string note="本地日志回读于 "+DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            if(invalid)note+=" · 归属、计量或记录范围未核实，本页用量已撤下";
            else if(snapshot.Partial || code!=null)note+=" · 已观测记录，缺项显示为未知";
            return new Block {Version=owner, First=first, Count=invalid?0:byRequest?reducer.RequestCount:reducer.TurnCount,
                Requests=byRequest&&!invalid?reducer.GetRequestPage():null,Turns=!byRequest&&!invalid?reducer.GetTurnPage():null,Note=note};
        }
    }

    // The tray may take foreground before its menu command arrives. Keep only a labelled
    // last-confirmed session while another application is foreground. Any new selection
    // or loss of evidence inside the Codex host withdraws it immediately.
    internal sealed class ReasoningAccess : IDisposable
    {
        private ReasoningBinding bound;
        private ReasoningDetailsForm form;
        private MonitorFrame rendered;
        private bool viewingCodex,disposed;
        private CancellationTokenSource epoch=new CancellationTokenSource();
        private ReasoningArchive archive=new ReasoningArchive();

        internal void Observe(Pulse packet, IntPtr foreground, bool fresh)
        {
            bool live=fresh && packet.Bound.HasValue && packet.Reasoning!=null && packet.Handle==foreground &&
                String.Equals(packet.Bound.Value.ToString("D"), packet.Reasoning.SessionId,StringComparison.OrdinalIgnoreCase);
            bool elsewhere=!live && bound!=null && foreground!=bound.Handle;
            if(elsewhere && foreground!=IntPtr.Zero){
                uint foregroundPid;IndicatorWindows.GetWindowThreadProcessId(foreground,out foregroundPid);
                elsewhere=foregroundPid!=(uint)bound.Host.Pid;
            }
            bool keepLast=elsewhere && !packet.Ended && HostWindows.SameProcess(bound.Host,packet.Host) &&
                (packet.State==NearbyState.InBackground || (packet.Reasoning!=null && bound.SameView(packet.Reasoning)));
            if(live){
                if(!packet.Reasoning.SameView(bound))Invalidate();
                bound=packet.Reasoning;
            }else if(!keepLast && bound!=null)Invalidate();
            viewingCodex=live;
            RefreshForm();
        }

        private void Invalidate()
        {
            var old=epoch;epoch=new CancellationTokenSource();old.Cancel();old.Dispose();
            bound=null;rendered=null;archive=new ReasoningArchive();
            if(form!=null&&!form.IsDisposed)form.SetSnapshot(null);
        }

        private void RefreshForm()
        {
            if(form==null||form.IsDisposed)return;
            try{
                if(bound!=null && rendered!=bound.Frame){
                    var snapshot=ReasoningProjection.Details(bound.Frame,bound.Session,bound.VerifiedUtc);
                    form.SetSnapshot(snapshot);rendered=bound.Frame;
                }
                form.SetPresence(viewingCodex);
            }catch(Exception error){
                if(error is OutOfMemoryException)throw;
                form.SetSnapshot(null);rendered=bound==null?null:bound.Frame;
            }
        }

        internal void Open()
        {
            if(disposed)return;
            if(form==null||form.IsDisposed){
                form=new ReasoningDetailsForm();rendered=null;
                form.ReadArchive=ReadArchive;
                form.FormClosed+=delegate { form=null;rendered=null;archive=new ReasoningArchive(); };
            }
            RefreshForm();
            if(!form.Visible)form.Show();
            if(form.WindowState==FormWindowState.Minimized)form.WindowState=FormWindowState.Normal;
            form.Activate(); // Only an explicit tray or command-line action reaches this method.
        }

        private async Task<ReasoningArchivePage> ReadArchive(string key,string ownerId,bool requests,long index,CancellationToken token)
        {
            var snapshot=bound;
            if(snapshot==null || !String.Equals(snapshot.SessionId,key,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("请先在 Codex 中打开可核实的对话。");
            if(!ReasoningProjection.CanReadArchive(snapshot.Frame,snapshot.Session,ownerId))
                throw new InvalidOperationException("此线程的归属或记录尚未核实。");
            var owner=Array.Find(snapshot.Frame.Sessions,s=>s!=null && s.Id==ownerId);
            if(owner==null)throw new InvalidOperationException("尚无该线程的已核实快照。");
            var cache=archive;
            using(var linked=CancellationTokenSource.CreateLinkedTokenSource(epoch.Token,token)){
                var page=await Task.Run(()=>cache.Read(snapshot,owner,requests,index,linked.Token),linked.Token);
                linked.Token.ThrowIfCancellationRequested();
                if(disposed || !snapshot.SameView(bound) || !ReasoningProjection.CanReadArchive(bound.Frame,bound.Session,ownerId) ||
                    !Array.Exists(bound.Frame.Sessions,item=>Object.ReferenceEquals(item,owner)))
                    throw new OperationCanceledException();
                return page;
            }
        }

        public void Dispose()
        {
            disposed=true;epoch.Cancel();epoch.Dispose();
            if(form!=null&&!form.IsDisposed)form.Dispose();
            bound=null;rendered=null;
        }
    }
}
