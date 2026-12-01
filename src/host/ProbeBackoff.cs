using System;
using System.Collections.Generic;

namespace DesktopMonitor.Nearby
{
    // Three spaced retries, then one low-frequency health probe per minute.
    // Separate budgets keep an unreadable rollout from blocking window observation.
    internal sealed class ProbeBackoff
    {
        private static readonly int[] Delays={2000,5000,15000,60000};
        private sealed class Budget
        {
            internal int Failures;
            internal long Due, WaitingSince=-1;
            internal CompatibilityFinding Last;
        }
        private readonly Dictionary<CompatibilityArea,Budget> budgets=new Dictionary<CompatibilityArea,Budget>();
        private Budget Entry(CompatibilityArea area)
        {
            Budget item;if(!budgets.TryGetValue(area,out item)){item=new Budget();budgets.Add(area,item);}return item;
        }
        internal bool Allow(CompatibilityArea area,long elapsedMs)
        {
            Budget item;return !budgets.TryGetValue(area,out item)||elapsedMs>=item.Due;
        }
        internal int Remaining(CompatibilityArea area,long elapsedMs)
        {
            Budget item;
            if(!budgets.TryGetValue(area,out item)||elapsedMs>=item.Due)return 0;
            return (int)((item.Due-elapsedMs+999)/1000);
        }
        internal CompatibilityFinding Last(CompatibilityArea area){return Entry(area).Last;}
        internal void Fail(CompatibilityArea area,long elapsedMs){Fail(area,elapsedMs,CompatibilityFinding.Unverified);}
        internal void Fail(CompatibilityArea area,long elapsedMs,CompatibilityFinding finding)
        {
            Budget item=Entry(area);
            if(elapsedMs<item.Due)return;
            int delay=Delays[Math.Min(item.Failures,Delays.Length-1)];
            // A new or empty chat often legitimately has no ring. Recheck normal navigation sooner.
            if(finding==CompatibilityFinding.NoComposer||finding==CompatibilityFinding.NoContextRing)delay=Math.Min(delay,15000);
            item.Due=elapsedMs+delay;item.Last=finding;item.WaitingSince=-1;
            item.Failures=Math.Min(item.Failures+1,Delays.Length);
        }
        internal void Pending(CompatibilityArea area,long elapsedMs)
        {
            Budget item=Entry(area);
            if(item.WaitingSince<0)item.WaitingSince=elapsedMs;
            else if(elapsedMs-item.WaitingSince>=4000)Fail(area,elapsedMs,CompatibilityFinding.Waiting);
        }
        internal void Success(CompatibilityArea area){budgets.Remove(area);}
        internal void Reset(){budgets.Clear();}
    }
}
