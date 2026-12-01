using System;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;
using System.Text;
using System.Web.Script.Serialization;

namespace DesktopMonitor.Nearby
{
    internal enum NearbyState
    {
        WaitingForCodex=1, InBackground, LookingForInput, UnsupportedSurface,
        ConfirmingView, ReadingLog, Ready, Ambiguous, OldSample,
        Unavailable=11, PartialMetrics=12, OverlaySuspended=13, AwaitingUsage=14
    }
    // Local diagnostic channel for installation verification. No disk file, RPC or socket.
    internal sealed class LiveStatus:IDisposable
    {
        private readonly MemoryMappedFile file;
        private readonly MemoryMappedViewAccessor view;
        private int sequence, switches, openings, closings;private long previous, cachedKey;
        private Guid? cachedId;private bool wasOpen;
        private readonly JavaScriptSerializer json=new JavaScriptSerializer();
        private const int Capacity=2048;
        internal static string Suffix {get {return WindowsIdentity.GetCurrent().User.Value;}}
        internal LiveStatus()
        {
            var access=new MemoryMappedFileSecurity();
            access.SetAccessRuleProtection(true,false);
            access.AddAccessRule(new AccessRule<MemoryMappedFileRights>(WindowsIdentity.GetCurrent().User,MemoryMappedFileRights.FullControl,AccessControlType.Allow));
            file=MemoryMappedFile.CreateNew(@"Local\CodexNearStats.Status."+Suffix,Capacity,MemoryMappedFileAccess.ReadWrite,MemoryMappedFileOptions.None,access,System.IO.HandleInheritability.None);
            view=file.CreateViewAccessor(0,Capacity,MemoryMappedFileAccess.ReadWrite);
        }
        private static long Key(Guid? id)
        {
            if(!id.HasValue)return 0;
            using(var hash=SHA256.Create())return BitConverter.ToInt64(hash.ComputeHash(id.Value.ToByteArray()),0);
        }
        internal void Set(NearbyState state,bool icon,bool detail,int hostPid,int nativePercent,int retained,Guid? id,
                          Pulse packet,CompatibilityFinding? placement,CompatibilityFinding? interaction)
        {
            var diagnostic=new {CodexVersion=packet.Version,
                Checks=CompatibilityReadout.Describe(packet,placement,interaction),AvailableUsageFields=packet.Fields.ToString(),UsageEvidence=packet.TokenEvidence,
                RetryAfterSeconds=packet.RetryAfterSeconds};
            byte[] bytes=Encoding.UTF8.GetBytes(json.Serialize(diagnostic));
            if(bytes.Length>Capacity-128)bytes=new byte[0];
            if(id!=cachedId){cachedId=id;cachedKey=Key(id);}
            long key=cachedKey;if(key!=0 && key!=previous){previous=key;switches++;}
            if(detail!=wasOpen){if(detail)openings++;else closings++;wasOpen=detail;}
            int next=sequence+2;view.Write(0,next-1);Thread.MemoryBarrier();
            view.Write(4,2);view.Write(8,DateTime.UtcNow.Ticks);view.Write(16,(int)state);
            view.Write(20,icon?1:0);view.Write(24,detail?1:0);view.Write(28,hostPid);
            view.Write(32,nativePercent);view.Write(36,retained);view.Write(40,key);view.Write(48,switches);
            view.Write(52,openings);view.Write(56,closings);
            view.Write(60,bytes.Length);view.WriteArray(128,bytes,0,bytes.Length);
            Thread.MemoryBarrier();view.Write(0,next);sequence=next;
        }
        public void Dispose(){view.Dispose();file.Dispose();}
    }
}
