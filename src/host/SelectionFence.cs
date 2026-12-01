using System;
using System.Collections.Generic;
using System.Linq;

namespace DesktopMonitor.Nearby
{
    // A checkpoint title plus an arbitrary old positive view edge cannot identify a *new* row.
    // A confirmed row is per native window and writer generation. No titles or keys are persisted.
    internal sealed class SelectionFence
    {
        private sealed class WindowState
        {
            internal readonly Dictionary<string,Guid> Known=new Dictionary<string,Guid>(StringComparer.Ordinal);
            internal string Row;
            internal DateTime From,First,Last;
            internal bool HasPublished;
        }
        private readonly Dictionary<IntPtr,WindowState> windows=new Dictionary<IntPtr,WindowState>();
        private long generation;
        internal void Clear(){generation=0;windows.Clear();}
        internal void Observe(IntPtr hwnd,string row,long utilityGeneration,DateTime now)
        {
            if(utilityGeneration==0||String.IsNullOrEmpty(row))return;
            if(utilityGeneration!=generation){windows.Clear();generation=utilityGeneration;}
            WindowState s;
            if(!windows.TryGetValue(hwnd,out s)){
                if(windows.Count>=8)windows.Clear();
                s=new WindowState();windows.Add(hwnd,s);
            }
            if(s.Row!=row||s.Last==default(DateTime)||now-s.Last>TimeSpan.FromSeconds(5)){
                s.From=s.Last!=default(DateTime)&&now>=s.Last&&now-s.Last<=TimeSpan.FromSeconds(5)?s.Last:now;
                s.First=now;s.Row=row;
            }
            s.Last=now;
        }
        internal bool CanBind(IntPtr hwnd,string row,Guid selected,Guid[] retained,long epoch,DateTime checkedUtc,
                              Func<Guid,DateTime?> positive,bool headerOnly,bool confirmedLiveTitle)
        {
            WindowState s;
            if(epoch==0||generation!=epoch||!windows.TryGetValue(hwnd,out s)||s.Row!=row||checkedUtc<=s.First)return false;
            if(confirmedLiveTitle)return true; // Exact, unique in the committed catalog that includes the WAL.
            Guid known;
            if(!headerOnly&&s.Known.TryGetValue(row,out known)&&known==selected)return true;
            // With a single observed local view, allow a cold start only after a subsequent ledger check and stable UI.
            if(!s.HasPublished&&retained.Length==1&&retained[0]==selected&&checkedUtc-s.First>=TimeSpan.FromMilliseconds(400))return true;
            if(headerOnly&&retained.Length==1&&s.Known.TryGetValue(row,out known)&&known==selected)return true;
            var fresh=retained.Where(id=>{
                DateTime? at=positive(id);
                return at.HasValue&&at.Value>s.From&&at.Value<=checkedUtc;
            }).Take(2).ToArray();
            return fresh.Length==1&&fresh[0]==selected;
        }
        internal void Published(IntPtr hwnd,string row,Guid id)
        {
            WindowState s;if(!windows.TryGetValue(hwnd,out s)||s.Row!=row)return;
            if(s.Known.Count>=96&&!s.Known.ContainsKey(row))s.Known.Clear();
            s.Known[row]=id;s.HasPublished=true;
        }
    }
}
