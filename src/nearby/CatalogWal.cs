using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace DesktopMonitor.Nearby
{
    public sealed partial class LocalTitleCatalog
    {
        private const int MaxFrames = 8192, MaxTreePages = 2048, MaxImageBytes = 32 * 1024 * 1024;
        private static readonly string[] Trees = { "sqlite_schema", "local_thread_catalog", "local_thread_catalog_hosts" };

        private static void Require(bool valid) { if (!valid) throw new InvalidDataException(); }
        private static uint Word(byte[] a, int at, bool big)
        {
            if (big) return ((uint)a[at] << 24) | ((uint)a[at+1] << 16) | ((uint)a[at+2] << 8) | a[at+3];
            return a[at] | ((uint)a[at+1] << 8) | ((uint)a[at+2] << 16) | ((uint)a[at+3] << 24);
        }
        private static bool Equal(byte[] a, int x, byte[] b, int y, int n)
        {
            for (int i = 0; i < n; i++) if (a[x+i] != b[y+i]) return false;
            return true;
        }
        private static void Sum(byte[] a, int n, bool big, ref uint x, ref uint y)
        {
            unchecked { for (int i = 0; i < n; i += 8) { x += Word(a,i,big) + y; y += Word(a,i+4,big) + x; } }
        }
        private static byte[] At(FileStream file, long offset, int n)
        {
            file.Position = offset;
            var data = new byte[n];
            for (int used = 0; used < n;) { int count = file.Read(data, used, n-used); Require(count > 0); used += count; }
            return data;
        }
        private static IntPtr Handle(FileStream file) { return file.SafeFileHandle.DangerousGetHandle(); }

        // Raw numbered pages and framing only. No SQLite source locks, SHM mappings, journal creation or writable handles.
        private sealed class CatalogFiles : IDisposable
        {
            private readonly string path;
            private readonly Stopwatch clock = Stopwatch.StartNew();
            private FileStream main, wal, shm;
            private FileInfoNative mainStamp, walStamp, shmStamp;
            private byte[] databaseHeader, walHeader, indexHeader, pageMap;
            private byte[][] frameHeaders;
            private bool bigChecksum;
            private int last;
            private readonly Dictionary<int,int> frameForPage = new Dictionary<int,int>();
            private readonly Dictionary<int,byte[]> sampled = new Dictionary<int,byte[]>();
            internal bool HasWal { get { return wal != null; } }
            internal int PageSize { get; private set; }
            internal int Pages { get; private set; }

            internal CatalogFiles(string path)
            {
                this.path = path;
                try
                {
                    Require(Missing(path+"-journal"));
                    main = Open(path, false, out mainStamp);
                    databaseHeader = At(main, 0, 100);
                    Require(Equal(databaseHeader,0,Utf8("SQLite format 3"),0,16));
                    PageSize = databaseHeader[16] * 256 + databaseHeader[17];
                    if (PageSize == 1) PageSize = 65536;
                    Require(PageSize >= 512 && PageSize <= 65536 && (PageSize & (PageSize-1)) == 0);
                    Require(databaseHeader[18] == databaseHeader[19] && (databaseHeader[18] == 1 || databaseHeader[18] == 2));
                    Require(main.Length > 0 && main.Length % PageSize == 0 && main.Length <= MaxImageBytes);
                    Pages = (int)(main.Length / PageSize);
                    wal = Open(path+"-wal", true, out walStamp);
                    shm = Open(path+"-shm", true, out shmStamp);
                    Require((wal == null) == (shm == null));
                    if (wal != null) LoadWal();
                }
                catch { Dispose(); throw; }
            }

            private static bool Missing(string name)
            {
                try { File.GetAttributes(name); return false; }
                catch (FileNotFoundException) { return true; }
            }
            private static FileStream Open(string name, bool optional, out FileInfoNative stamp)
            {
                stamp = new FileInfoNative();
                FileStream file;
                try
                {
                    var attrs = File.GetAttributes(name);
                    Require((attrs & (FileAttributes.Directory|FileAttributes.Device|FileAttributes.ReparsePoint)) == 0);
                    file = new FileStream(name,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete,1,FileOptions.RandomAccess);
                }
                catch (FileNotFoundException) { if (optional) return null; throw; }
                try { Require(SameOrdinaryPath(Handle(file),name) && ReadStamp(Handle(file),out stamp)); return file; }
                catch { file.Dispose(); throw; }
            }
            private static bool SameNamedFile(string name, FileStream initial, FileInfoNative stamp)
            {
                FileInfoNative other;
                using (var file = Open(name, true, out other))
                    return initial == null ? file == null : file != null && stamp.SameFileAndRevision(other);
            }
            private long FrameOffset(int index) { return 32L + (index-1L)*(24L+PageSize); }
            private byte[] IndexPages()
            {
                byte[] map = new byte[4*last];
                int done = 0, block = 0;
                while (done < last)
                {
                    int header = block == 0 ? 136 : 0;
                    int count = Math.Min(last-done, block == 0 ? 4062 : 4096);
                    byte[] part = At(shm,32768L*block+header,count*4);
                    Buffer.BlockCopy(part,0,map,4*done,part.Length);
                    done += count; block++;
                }
                return map;
            }
            private void LoadWal()
            {
                Require(databaseHeader[18] == 2 && BitConverter.IsLittleEndian && shm.Length >= 32768);
                indexHeader = At(shm,0,100); // stops before any lock byte, includes the completed backfill count
                Require(Equal(indexHeader,0,indexHeader,48,48) && Word(indexHeader,0,false)==3007000 && indexHeader[12]==1 && indexHeader[13]<=1);
                uint x=0,y=0; Sum(indexHeader,40,false,ref x,ref y);
                Require(x==Word(indexHeader,40,false) && y==Word(indexHeader,44,false));
                uint mx=Word(indexHeader,16,false);
                Require(mx<=MaxFrames && Word(indexHeader,96,false)<=mx);
                last=(int)mx;
                if (last==0) { Require(wal.Length==0); return; }
                Require(PageSize == (indexHeader[14]==1 && indexHeader[15]==0 ? 65536 : indexHeader[14]+indexHeader[15]*256));
                uint nPage=Word(indexHeader,20,false);
                Require(nPage>0 && (long)nPage*PageSize<=MaxImageBytes);
                Pages=(int)nPage;
                walHeader=At(wal,0,32);
                uint magic=Word(walHeader,0,true);
                Require((magic==0x377f0682 || magic==0x377f0683) && Word(walHeader,4,true)==3007000 && Word(walHeader,8,true)==PageSize);
                bigChecksum=magic==0x377f0683;
                Require((indexHeader[13]==1)==bigChecksum && Equal(walHeader,16,indexHeader,32,8));
                x=0; y=0; Sum(walHeader,24,bigChecksum,ref x,ref y);
                Require(x==Word(walHeader,24,true) && y==Word(walHeader,28,true));
                long length=wal.Length-32;
                Require(length>=0 && length%(PageSize+24)==0 && length/(PageSize+24)<=MaxFrames);
                int physical=(int)(length/(PageSize+24));
                Require(physical>=last);
                pageMap=IndexPages();
                frameHeaders=new byte[physical+1][];
                for (int i=1;i<=physical;i++)
                {
                    if ((i&127)==0) Require(clock.ElapsedMilliseconds<400);
                    byte[] h=frameHeaders[i]=At(wal,FrameOffset(i),24);
                    bool sameSalt=Equal(h,8,walHeader,16,8);
                    if (i>last)
                    {
                        // A newer physical commit missed by a stale SHM read is never treated as the old snapshot.
                        Require(!sameSalt || Word(h,4,true)==0); continue;
                    }
                    uint page=Word(h,0,true);
                    Require(sameSalt && page>0 && page<0xffffffff && page==Word(pageMap,4*(i-1),false));
                    if (page<=nPage) frameForPage[(int)page]=i;
                }
                byte[] end=frameHeaders[last];
                Require(Word(end,4,true)==nPage && Word(end,16,true)==Word(indexHeader,24,false) && Word(end,20,true)==Word(indexHeader,28,false));
            }
            private byte[] ReadPage(int page)
            {
                Require(page>=1 && page<=Pages);
                int frame;
                if (!frameForPage.TryGetValue(page,out frame)) return At(main,(long)(page-1)*PageSize,PageSize);
                byte[] h=frameHeaders[frame];
                byte[] bytes=At(wal,FrameOffset(frame)+24,PageSize);
                byte[] prev=frame==1 ? walHeader : frameHeaders[frame-1];
                int seed=frame==1 ? 24 : 16;
                uint x=Word(prev,seed,true),y=Word(prev,seed+4,true);
                Sum(h,8,bigChecksum,ref x,ref y); Sum(bytes,bytes.Length,bigChecksum,ref x,ref y);
                Require(x==Word(h,16,true) && y==Word(h,20,true));
                return bytes;
            }
            internal byte[] Page(int page)
            {
                byte[] bytes;
                if (!sampled.TryGetValue(page,out bytes)) { bytes=ReadPage(page); sampled.Add(page,bytes); }
                return bytes;
            }
            internal bool StillCurrent()
            {
                if (!Missing(path+"-journal") || !SameNamedFile(path,main,mainStamp) || !SameNamedFile(path+"-wal",wal,walStamp) ||
                    !SameNamedFile(path+"-shm",shm,shmStamp) || !Equal(databaseHeader,0,At(main,0,100),0,100)) return false;
                foreach (var p in sampled) if (!Equal(p.Value,0,ReadPage(p.Key),0,PageSize)) return false;
                if (last>0)
                {
                    if (!Equal(pageMap,0,IndexPages(),0,pageMap.Length)) return false;
                    for (int i=1;i<frameHeaders.Length;i++)
                    {
                        if ((i&127)==0 && clock.ElapsedMilliseconds>=400) return false;
                        if (!Equal(frameHeaders[i],0,At(wal,FrameOffset(i),24),0,24)) return false;
                    }
                    if (!Equal(walHeader,0,At(wal,0,32),0,32)) return false;
                }
                if (HasWal && !Equal(indexHeader,0,At(shm,0,100),0,100)) return false;
                return Missing(path+"-journal") && SameNamedFile(path,main,mainStamp) &&
                    SameNamedFile(path+"-wal",wal,walStamp) && SameNamedFile(path+"-shm",shm,shmStamp);
            }
            public void Dispose()
            {
                if (shm!=null) shm.Dispose();
                if (wal!=null) wal.Dispose();
                if (main!=null) main.Dispose();
            }
        }

    }
}
