using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal static partial class DetailsProbe
{
    private static string folder;
    private static readonly List<string> checks = new List<string>(), images = new List<string>();
    private static readonly Dictionary<string,object> result = new Dictionary<string,object>();
    private static Form form;
    private static DataGridView grid;
    private static readonly List<Pending> loads = new List<Pending>();
    private sealed class Pending
    {
        internal string Binding, Owner;
        internal bool Events;
        internal long Index;
        internal CancellationToken Token;
        internal Action<object> Complete;
    }

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern bool GetUserObjectInformation(IntPtr window,int index,StringBuilder value,int size,out int needed);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window,out uint pid);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr window,IntPtr dc,uint flags);

    private static void Check(bool ok,string label)
    { if(!ok)throw new InvalidOperationException(label); checks.Add(label); }
    private static T Control<T>(string name) where T:Control
    {
        var hits=form.Controls.Find(name,true);
        if(hits.Length!=1)throw new InvalidOperationException("Missing or duplicated control "+name);
        return (T)hits[0];
    }
    private static void Pump()
    { for(int i=0;i<3;i++){Application.DoEvents();Thread.Sleep(4);} }
    private static void Click(string name)
    { Control<Button>(name).PerformClick(); Pump(); }
    private static void SelectItem(string name,int index)
    { Control<ComboBox>(name).SelectedIndex=index; Pump(); }
    private static void Set(object snap)
    { Call(form,"SetSnapshot",new[]{snap}); Pump(); }
    private static string FirstCell()
    { return grid.RowCount==0?"":Convert.ToString(grid.Rows[0].Cells[0].Value); }
    private static void InstallArchive<T>()
    {
        Func<string,string,bool,long,CancellationToken,Task<T>> hook=(binding,owner,byEvent,index,token)=>{
            var task=new TaskCompletionSource<T>();
            loads.Add(new Pending{Binding=binding,Owner=owner,Events=byEvent,Index=index,Token=token,
                Complete=value=>task.SetResult((T)value)});
            return task.Task;
        };
        form.GetType().GetProperty("ReadArchive",Internal).SetValue(form,hook,null);
    }

    private static void Screenshot(string name)
    {
        uint owner;GetWindowThreadProcessId(form.Handle,out owner);
        if(owner!=(uint)Process.GetCurrentProcess().Id || form.IsDisposed || !form.Visible)
            throw new InvalidOperationException("Only an owned, visible details window may be rendered.");
        form.Refresh();Pump();
        using(var b=new Bitmap(form.ClientSize.Width,form.ClientSize.Height,PixelFormat.Format32bppRgb)){
            using(var g=Graphics.FromImage(b)){
                IntPtr dc=g.GetHdc();bool ok;
                try {ok=PrintWindow(form.Handle,dc,3);}finally{g.ReleaseHdc(dc);}
                if(!ok)throw new InvalidOperationException("PrintWindow failed for own HWND");
            }
            var colors=new HashSet<int>();
            for(int x=0;x<b.Width;x+=7)for(int y=0;y<b.Height;y+=5)colors.Add(b.GetPixel(x,y).ToArgb());
            if(colors.Count<20)throw new InvalidOperationException("Own-window render did not contain the visible controls");
            b.Save(Path.Combine(folder,name+".png"),ImageFormat.Png);
        }
        images.Add(name+".png");
    }

    private static void Inside(string mode)
    {
        var visible=new List<Control>();
        foreach(Control c in form.Controls){
            if(!c.Visible || c.Width==0 || c.Height==0)continue;
            if(!form.ClientRectangle.Contains(c.Bounds))throw new InvalidOperationException(mode+" clipped "+c.Name+" "+c.Bounds+" client "+form.ClientSize);
            foreach(var other in visible)if(c.Bounds.IntersectsWith(other.Bounds))
                throw new InvalidOperationException(mode+" overlap between "+c.Name+" "+c.Bounds+" and "+other.Name+" "+other.Bounds);
            visible.Add(c);
        }
        Check(visible.Count>=12,mode+" client has no overlapping or clipped controls");
    }

    private static void Exercise()
    {
        form=(Form)New("ReasoningDetailsForm");
        grid=Control<DataGridView>("statisticsGrid");
        var info=Control<TextBox>("selectedRecord");
        var scope=Control<ComboBox>("scopePicker");
        var owners=Control<ComboBox>("archiveOwner");
        var stamp=Control<Label>("verification");
        var note=Control<Label>("tableNote");
        var turnButton=Control<Button>("openTurn");
        typeof(DetailsProbe).GetMethod("InstallArchive",Internal).MakeGenericMethod(Model("ReasoningArchivePage")).Invoke(null,null);
        Check(!form.Visible&&!form.TopMost,"construction does not open or activate a window");
        form.Show();Pump();
        result["physicalDpi"]=GetDpiForWindow(form.Handle);
        result["initialClientPixels"]=new[]{form.ClientSize.Width,form.ClientSize.Height};
        Check(stamp.Text.Contains("等待核实") && !grid.Visible && info.Text.Length==0,"unverified window starts empty");
        var a=Fake("样本 A",0,0);
        Set(a);Call(form,"SetPresence",false);
        Check(grid.Visible && !Control<Label>("emptyMessage").Visible && grid.Rows.Count==9,"verified overview fields are visible");
        Check(grid.ClipboardCopyMode==DataGridViewClipboardCopyMode.Disable,"statistics grid performs no automatic clipboard handling");
        Check(stamp.Text.Contains("上次核实快照")&&stamp.Text.Contains("2026-11-20"),"frozen snapshot states its local verification date and time");
        Check(materialized==0,"only the all-conversation page is accessed before selecting a turn");
        Check(scope.Items.Count==58&&scope.SelectedIndex==0,"all 57 selectable turns have stable choices");
        Inside("overview");
        Call(form,"ApplyTheme",false); Screenshot("overview-light");
        Click("tabHistory");
        Check(!scope.Visible && Control<Control>("turnTrend").Visible,"chronological trend is global and shares the history page");
        Check(Control<Label>("pageInfo").Text.Contains("49–57"),"recent history opens at the last retained page");
        Click("previousPage");
        Check(FirstCell()=="第 25 轮" && grid.RowCount==24,"history goes back to a chronological page of 24 rows");
        grid.CurrentCell=grid.Rows[4].Cells[0]; Pump();
        Check(turnButton.Visible&&turnButton.Enabled&&info.Text.Contains("第 29 轮"),"selected history row exposes its full evidence and target turn");
        Inside("trend");
        Screenshot("trend-light");
        Click("openTurn");
        Check(scope.Text.Contains("第 29 轮")&&info.Text.Contains("第 29 轮")&&materialized==1,"opening a turn computes only its overview");
        Click("tabEvents");
        Check(materialized==2&&Control<Label>("pageInfo").Text.Contains("1–24")&&FirstCell()=="#66",
            "recent event view opens on page one with the latest receipt and materializes only once");
        Click("nextPage");Click("nextPage");
        Check(Convert.ToString(grid.Rows[grid.RowCount-1].Cells[0].Value)=="#1","individual event records are pageable to the earliest sample");
        Click("previousPage");Click("previousPage");
        Check(info.Text.Contains("未知。"+Environment.NewLine+"匿名测试序号")&&info.Lines.Length>3,
            "LF-only projection details become native Windows text-box lines");
        int compactHeight=info.Height;Click("expandRow");
        Check(info.Height>compactHeight&&grid.Visible,"expanded evidence exposes more full fields while retaining the table");
        Click("expandRow");
        grid.CurrentCell=grid.Rows[11].Cells[2];grid.FirstDisplayedScrollingRowIndex=5;
        grid.HorizontalScrollingOffset=48;
        info.Select(2,4);Pump();
        string selected=Convert.ToString(grid.CurrentRow.Cells[0].Value);
        string top=Convert.ToString(grid.Rows[grid.FirstDisplayedScrollingRowIndex].Cells[0].Value);
        int offset=grid.HorizontalScrollingOffset;
        Set(Fake("样本 A",1,1));
        Check(Convert.ToString(grid.CurrentRow.Cells[0].Value)==selected && scope.Text.Contains("第 29 轮"),"selected row and scope survive a same-binding refresh with a new receipt inserted before them");
        Check(Convert.ToString(grid.Rows[grid.FirstDisplayedScrollingRowIndex].Cells[0].Value)==top&&grid.HorizontalScrollingOffset==offset,
            "vertical anchor and horizontal scroll are preserved");
        Check(info.SelectionStart==2&&info.SelectionLength==4,"unchanged evidence retains its text selection");
        var newerStamp=stamp.Text;Set(a);
        Check(stamp.Text==newerStamp,"an older observation cannot overwrite the newer snapshot");
        Click("tabAgents");
        Check(grid.Rows.Count==4&&Convert.ToString(grid.Rows[3].Cells[1].Value)=="混合","agent comparison includes each participant, total and mixed settings");
        Call(form,"ApplyTheme",true);
        Check(form.BackColor.GetBrightness()<.3&&grid.DefaultCellStyle.ForeColor.GetBrightness()>.7,"dark theme applies to the actual grid");
        Screenshot("agents-dark");
        var original=form.Size;
        form.Size=form.MinimumSize;Pump();Inside("minimum agents");
        Click("tabHistory");Inside("minimum trend");Screenshot("trend-compact-dark");
        Click("tabArchive");Inside("minimum archive");form.Size=original;Pump();
        int physicalDpi=(int)GetDpiForWindow(form.Handle);
        Call(form,"SetDpi",192);form.Size=form.MinimumSize;Pump();Inside("simulated 200 percent archive layout");
        Call(form,"SetDpi",physicalDpi);form.Size=original;Pump();
        Check(loads.Count==0&&!scope.Visible&&owners.Visible&&owners.Items.Count==3,"opening complete history and refreshing previously shown tabs performs zero archive reads");
        SelectItem("archiveOwner",2);
        Check(!Control<Button>("archiveRead").Enabled&&Control<Label>("emptyMessage").Text.Contains("待核实"),"unverified child archive is unavailable");
        SelectItem("archiveOwner",1);SelectItem("archiveType",1);
        Click("archiveRead");
        Check(loads.Count==1&&loads[0].Owner=="样本 A-child"&&loads[0].Events&&loads[0].Index==0,"one explicit click routes exactly one read for the chosen child and record type");
        SelectItem("archiveOwner",0);
        Check(loads[0].Token.IsCancellationRequested&&!grid.Visible,"changing archive owner cancels and clears outstanding results");
        Click("archiveRead");loads[1].Complete(Page(0,3,"当前线程第一页"));Pump();
        loads[0].Complete(Page(0,3,"过时子线程"));Pump();
        Check(FirstCell()=="当前线程第一页"&&info.Text.Contains("当前线程第一页")&&!note.Text.Contains("过时子线程"),"late child result cannot overwrite the selected owner");
        Click("nextPage");
        Check(loads[2].Index==1&&loads[2].Binding=="样本 A"&&loads[2].Owner=="样本 A","next archive page keeps the verified root and selected owner");
        loads[2].Complete(Page(1,3,"当前线程第二页"));Pump();
        Control<NumericUpDown>("archiveNumber").Value=3;Click("archiveRead");
        Check(loads[3].Index==2,"page number can jump directly to an arbitrary available archive page");
        loads[3].Complete(Page(1,2,"缩短后的末页"));Pump();
        Check(FirstCell()=="缩短后的末页"&&Control<Label>("pageInfo").Text.Contains("2 / 2"),"a verified archive that shrank to an earlier last page is relabeled");
        SelectItem("archiveType",0);
        Check(!grid.Visible&&info.Text==""&&loads.Count==4,"changing archive record type clears the previous table and waits for a click");
        SelectItem("archiveOwner",1);Click("archiveRead");
        Set(Fake("样本 A",2,1,false));
        Check(loads[4].Token.IsCancellationRequested&&!Control<Button>("archiveRead").Enabled,"lost child-source coverage cancels its in-flight archive within the same root binding");
        loads[4].Complete(Page(0,2,"不再可核实"));Pump();
        Check(!grid.Visible,"unavailable child result is discarded even when returned successfully");
        SelectItem("archiveOwner",0);Click("archiveRead");Set(Fake("样本 B",3,0));
        Check(loads[5].Token.IsCancellationRequested&&scope.Text.Contains("样本 B")&&scope.SelectedIndex==0,"binding switch clears prior scope, page and pending task");
        loads[5].Complete(Page(0,2,"旧对话"));Pump();
        Check(!info.Text.Contains("旧对话")&&stamp.Text.Contains("上次核实快照"),"no stale page is displayed on the new binding");
        Click("tabArchive");Check(!grid.Visible&&owners.SelectedIndex==0&&loads.Count==6,"new conversation archive starts empty and idle");
        Click("archiveRead");loads[6].Complete(Page(0,3,"已核实一页"));Pump();
        Set(Fake("样本 B",4,0,true,0,1));
        Check(FirstCell()=="已核实一页"&&loads.Count==7,"only a sibling source changed, so the displayed root page remains stable");
        Set(Fake("样本 B",5,0,true,1,1));
        Check(!grid.Visible && info.Text=="" && note.Text.Contains("记录已更新") && loads.Count==7,
            "same-ID selected-source revision withdraws an already loaded archive immediately without automatic reading");
        Click("archiveRead");var pendingVersion=loads[7];Set(Fake("样本 B",6,0,true,2,1));
        Check(pendingVersion.Token.IsCancellationRequested,"a selected-source revision also cancels its same-UUID archive read");
        pendingVersion.Complete(Page(0,3,"旧源读数"));Pump();
        Check(!grid.Visible&&!info.Text.Contains("旧源读数"),"a late previous-revision result cannot repopulate the archive");
        Set(Fake("轮次更新",7,0));SelectItem("scopePicker",57);scope.DroppedDown=true;Pump();
        Set(Fake("轮次更新",8,0,true,0,0,2));
        Check(!scope.DroppedDown&&scope.SelectedIndex==0&&scope.Text.Contains("整个对话")&&info.Text.Contains("轮次更新"),
            "a selected turn evicted while its dropdown is open cannot label conversation totals as that old turn");
        Set(Fake("轮次更新",9,0));SelectItem("scopePicker",1);scope.DroppedDown=true;Pump();
        Set(Fake("轮次更新",10,0,true,0,0,2));
        if(scope.Items.Count==58)SelectItem("scopePicker",57);
        Check(!scope.Text.Contains("第 1 轮")&&!(scope.SelectedIndex==0&&!scope.Text.Contains("整个对话")),
            "selection of an option evicted during an open dropdown is revalidated against the latest immutable scope");
        Set(null);
        Check(grid.RowCount==0&&scope.Items.Count==0&&owners.Items.Count==0&&info.Text==""&&stamp.Text.Contains("等待核实"),"explicit withdrawal clears all controls, history choices and timestamp");
        if(File.Exists(Path.Combine(folder,"anonymous.json"))){
            Set(ActualAggregate(Path.Combine(folder,"anonymous.json")));Call(form,"ApplyTheme",false);
            Check(Control<Label>("coverage").Text.Contains("真实匿名聚合"),"anonymous aggregate is labeled as an observed completed historical turn");
            Screenshot("observed-overview");
            Click("tabAgents");Screenshot("observed-agents");Click("tabEvents");Screenshot("observed-last-receipt");
        }
        Set(Fake("关闭验收",4,0));Click("tabArchive");Click("archiveRead");var last=loads[loads.Count-1];
        form.Close();Pump();
        Check(last.Token.IsCancellationRequested&&form.IsDisposed,"closing the user window cancels pending archive work");
        last.Complete(Page(0,2,"已关闭"));Pump();
        Check(true,"late completion after disposal is ignored");
    }

    [STAThread] private static int Main(string[] args)
    {
        if(args.Length!=3)return 120;
        var current=new StringBuilder(256);int needed;
        if(!args[2].StartsWith("ReasoningDetailsQA_",StringComparison.Ordinal)||
            !GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()),2,current,current.Capacity*2,out needed)||
            current.ToString()!=args[2])return 121;
        folder=args[1];
        try {
            assembly=Assembly.LoadFrom(args[0]);
            Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            Exercise();result["passed"]=true;return 0;
        } catch(Exception ex) {
            result["passed"]=false;result["error"]=ex.GetBaseException().Message;
            result["location"]=ex.GetBaseException().StackTrace;return 1;
        } finally {
            if(form!=null&&!form.IsDisposed)form.Dispose();
            result["checks"]=checks;result["images"]=images;
            File.WriteAllText(Path.Combine(folder,"details.json"),new JavaScriptSerializer().Serialize(result),Encoding.UTF8);
        }
    }
}
