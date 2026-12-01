using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace DesktopMonitor.Nearby
{
    internal static class CompatibilityReadout
    {
        internal static readonly CompatibilityArea[] Areas=(CompatibilityArea[])Enum.GetValues(typeof(CompatibilityArea));
        internal static string LogDirectory()
        {
            string app=Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory).TrimEnd('\\');
            if(String.Equals(Path.GetDirectoryName(app),@"D:\APP\CodexNearStats",StringComparison.OrdinalIgnoreCase))
                return CompatibilityJournal.InstalledDirectory;
            return Path.Combine(app,"diagnostics");
        }
        internal static Dictionary<string,string> Describe(Pulse p,CompatibilityFinding? placement,CompatibilityFinding? interaction)
        {
            var result=new Dictionary<string,string>();
            foreach(var area in Areas){
                CompatibilityFinding f;
                string name=p.Checks.TryGetValue(area,out f)?f.ToString():"NotProbed";
                if(area==CompatibilityArea.Overlay&&placement.HasValue)name=placement.Value.ToString();
                if(area==CompatibilityArea.Interaction&&interaction.HasValue)name=interaction.Value.ToString();
                result.Add(area.ToString(),name);
            }
            return result;
        }
        internal static CompatibilityFinding Safety(IndicatorSafetyState state)
        {
            switch(state){
                case IndicatorSafetyState.UnsafeWindowStyle:case IndicatorSafetyState.UnsafeWindowRelationship:return CompatibilityFinding.StyleMismatch;
                case IndicatorSafetyState.UnsafeFocus:return CompatibilityFinding.FocusRisk;
                case IndicatorSafetyState.HitTestIntercepted:return CompatibilityFinding.HitTestFailed;
                case IndicatorSafetyState.GeometryMismatch:return CompatibilityFinding.GeometryMismatch;
                default:return CompatibilityFinding.InteractionUnavailable;
            }
        }
        internal static CompatibilityFinding JournalFinding(CompatibilityArea area,CompatibilityFinding finding,string fieldEvidence)
        {
            if(area!=CompatibilityArea.TokenFields)return finding;
            switch(fieldEvidence){
                case "context-shape":return CompatibilityFinding.ContextFormat;
                case "composition-shape":return CompatibilityFinding.CompositionFormat;
                case "log-limit":return CompatibilityFinding.CoverageLimit;
                default:return finding;
            }
        }
    }

    // A user-initiated tray command can open details without putting controls on the passive overlay.
    internal sealed class CompatibilityNotice:IDisposable
    {
        private NotifyIcon icon;
        private ContextMenuStrip menu;
        private Icon ownIcon;
        private readonly Action openDetails;
        private string previous;
        private long since,retryAt;
        internal CompatibilityNotice(Action openDetails){this.openDetails=openDetails;}
        internal void Update(string issue,long now)
        {
            if(issue!=previous){previous=issue;since=now;}
            if(now<retryAt)return;
            try{
                if(icon==null){
                    menu=new ContextMenuStrip();
                    menu.Items.Add("打开推理统计明细",null,delegate {openDetails();});
                    ownIcon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                    icon=new NotifyIcon{Icon=ownIcon??SystemIcons.Information,ContextMenuStrip=menu};
                    icon.DoubleClick+=delegate{openDetails();};
                }
                string text=issue!=null && (now-since)/(double)Stopwatch.Frequency>=12
                    ?"Codex 输入区统计 · "+issue:"CodexNearStats · 双击查看推理统计";
                if(icon.Text!=text)icon.Text=text;
                if(!icon.Visible)icon.Visible=true;
            }
            catch(Exception error){if(error is OutOfMemoryException)throw;ClearIcon();retryAt=now+30*Stopwatch.Frequency;}
        }
        internal static string Issue(Pulse p,bool hazard,CompatibilityFinding? placement)
        {
            if(hazard)return "交互安全未通过，浮层已隐藏";
            if(p.State==NearbyState.InBackground)return null;
            if(p.Host==null){
                CompatibilityFinding f;
                return p.Version!=null&&p.Checks.TryGetValue(CompatibilityArea.Host,out f)&&f==CompatibilityFinding.Unverified
                    ?"已检测到 Codex，主窗口身份待核实":null;
            }
            if(placement==CompatibilityFinding.RenderFailed||placement==CompatibilityFinding.GeometryMismatch||
                placement==CompatibilityFinding.PlacementUnavailable)return "浮层位置或显示待核实";
            foreach(var kv in p.Checks){
                switch(kv.Value){
                    case CompatibilityFinding.ProviderUnavailable:case CompatibilityFinding.TimedOut:return "当前窗口的只读接口暂不可用";
                    case CompatibilityFinding.GeometryMismatch:case CompatibilityFinding.PlacementUnavailable:return "当前布局没有可核实的安全位置";
                    case CompatibilityFinding.UnrecognizedFormat:case CompatibilityFinding.InvalidFields:return "部分记录的格式或统计口径有变";
                    case CompatibilityFinding.LogUnavailable:return "当前对话的本地统计暂不可读";
                }
            }
            return null;
        }
        private void ClearIcon(){
            if(icon!=null){icon.Dispose();icon=null;}
            if(menu!=null){menu.Dispose();menu=null;}
            if(ownIcon!=null){ownIcon.Dispose();ownIcon=null;}
        }
        public void Dispose(){ClearIcon();}
    }
}
