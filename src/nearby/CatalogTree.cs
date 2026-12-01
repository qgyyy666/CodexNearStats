using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DesktopMonitor.Nearby
{
    public sealed partial class LocalTitleCatalog
    {
        private static readonly byte[] TreeCheck = Utf8(
            "SELECT pageno,pagetype IN ('internal','leaf','overflow') FROM dbstat('main') WHERE name=?1 COLLATE BINARY");
        private static readonly byte[] TreeRoot = Utf8(
            "SELECT rootpage FROM main.sqlite_schema WHERE type='table' AND name=?1 AND rootpage>0");
        private static readonly byte[] BuiltinStat = Utf8(
            "SELECT count(*) FROM main.sqlite_schema WHERE name='dbstat' COLLATE NOCASE");

        // Only structural fields are decoded. Payload bytes, cell values and user columns are left to SQLite.
        // Offsets, local payload lengths and overflow links follow https://sqlite.org/fileformat2.html#b_tree_pages .
        private sealed class TreeImage
        {
            private readonly CatalogFiles files;
            private readonly int usable;
            private readonly Stopwatch timer;
            private readonly HashSet<int> owned=new HashSet<int>();
            internal readonly byte[] Bytes;

            internal TreeImage(CatalogFiles files,Stopwatch timer)
            {
                this.files=files;
                this.timer=timer;
                byte[] h=files.Page(1);
                int size=Number16(h,16);
                Require(Equal(h,0,Utf8("SQLite format 3"),0,16) && (size==1 ? 65536 : size)==files.PageSize);
                Require(h[18]==h[19] && (h[18]==1 || h[18]==2) && h[21]==64 && h[22]==32 && h[23]==32);
                usable=files.PageSize-h[20];
                Require(usable>=480);
                if (Word(h,24,true)==Word(h,92,true) && Word(h,28,true)!=0) Require(Word(h,28,true)==files.Pages);
                Bytes=new byte[files.Pages*files.PageSize]; // unrelated page slots contain anonymous zeroes
            }
            private static int Number16(byte[] p,int at) { return p[at]*256+p[at+1]; }
            private static ulong Varint(byte[] page,ref int at,int limit)
            {
                ulong value=0;
                for(int i=0;i<8;i++)
                {
                    Require(at<limit);
                    byte b=page[at++];
                    value=(value<<7)|(uint)(b&127);
                    if ((b&128)==0) return value;
                }
                Require(at<limit);
                return (value<<8)|page[at++];
            }
            private int LinkedPage(byte[] page,int at)
            {
                Require(at>=0 && at<=usable-4);
                uint number=Word(page,at,true);
                Require(number>=2 && number<=files.Pages);
                return (int)number;
            }
            private byte[] AddPage(int pg,HashSet<int> tree)
            {
                Require(pg>=1 && pg<=files.Pages && owned.Count<MaxTreePages && owned.Add(pg) && tree.Add(pg));
                if ((owned.Count&31)==0) Require(timer.ElapsedMilliseconds<300);
                byte[] page=files.Page(pg);
                Buffer.BlockCopy(page,0,Bytes,(pg-1)*files.PageSize,files.PageSize);
                return page;
            }
            private void Overflow(byte[] page,int at,int payload,bool tableLeaf,HashSet<int> tree)
            {
                int upper=tableLeaf ? usable-35 : ((usable-12)*64/255)-23;
                if (payload<=upper) { Require(at<=usable-payload); return; }
                int lower=((usable-12)*32/255)-23;
                int candidate=lower+(payload-lower)%(usable-4);
                int local=candidate<=upper ? candidate : lower;
                Require(at<=usable-local-4);
                int next=LinkedPage(page,at+local);
                int remaining=payload-local;
                while (remaining>0)
                {
                    byte[] chunk=AddPage(next,tree);
                    remaining-=Math.Min(remaining,usable-4);
                    if (remaining==0) Require(Word(chunk,0,true)==0);
                    else next=LinkedPage(chunk,0);
                }
            }
            private void Visit(int pg,HashSet<int> tree,int depth,bool? expectedIndex)
            {
                Require(depth<32);
                byte[] page=AddPage(pg,tree);
                int start=pg==1 ? 100 : 0;
                int type=page[start];
                bool leaf=type==10 || type==13, index=type==2 || type==10;
                Require((leaf || type==2 || type==5) && (!expectedIndex.HasValue || expectedIndex.Value==index));
                int count=Number16(page,start+3), first=Number16(page,start+5);
                if (first==0) first=65536;
                int pointers=start+(leaf ? 8 : 12);
                Require(pointers+2*count<=first && first<=usable);
                var cells=new HashSet<int>();
                for(int i=0;i<count;i++)
                {
                    int at=Number16(page,pointers+2*i);
                    Require(at>=first && at<usable && cells.Add(at));
                    if (!leaf)
                    {
                        int child=LinkedPage(page,at); at+=4;
                        Visit(child,tree,depth+1,index);
                    }
                    if (type==5) { Varint(page,ref at,usable); continue; } // table-interior key has no payload
                    ulong payload=Varint(page,ref at,usable);
                    Require(payload<=MaxImageBytes);
                    if (type==13) Varint(page,ref at,usable); // skip the rowid without interpreting record fields
                    Overflow(page,at,(int)payload,type==13,tree);
                }
                if (!leaf) Visit(LinkedPage(page,start+8),tree,depth+1,index);
            }
            internal HashSet<int> ReadTree(int root,bool isSchema)
            {
                var pages=new HashSet<int>();
                Visit(root,pages,0,isSchema ? (bool?)false : null);
                return pages;
            }
        }

        private static int FindRoot(IntPtr db,string name)
        {
            IntPtr stmt=IntPtr.Zero;
            try
            {
                Require(Prepare(db,TreeRoot,out stmt) && Bind(stmt,1,name) && sqlite3_step(stmt)==Row);
                int root=sqlite3_column_int(stmt,0); Require(root>1 && sqlite3_step(stmt)==Done); return root;
            }
            finally { if (stmt!=IntPtr.Zero) sqlite3_finalize(stmt); }
        }
        private static void CheckBuiltinStat(IntPtr db)
        {
            IntPtr stmt=IntPtr.Zero;
            try { Require(Prepare(db,BuiltinStat,out stmt) && sqlite3_step(stmt)==Row && sqlite3_column_int(stmt,0)==0 && sqlite3_step(stmt)==Done); }
            finally { if (stmt!=IntPtr.Zero) sqlite3_finalize(stmt); }
        }
        private static void CheckTree(IntPtr db,string name,HashSet<int> pages)
        {
            IntPtr stmt=IntPtr.Zero; var observed=new HashSet<int>();
            try
            {
                Require(Prepare(db,TreeCheck,out stmt) && Bind(stmt,1,name));
                int rc;
                while((rc=sqlite3_step(stmt))==Row)
                {
                    int page=sqlite3_column_int(stmt,0);
                    Require(pages.Contains(page) && observed.Add(page) && sqlite3_column_int(stmt,1)==1);
                }
                Require(rc==Done && observed.Count==pages.Count);
            }
            finally { if(stmt!=IntPtr.Zero) sqlite3_finalize(stmt); }
        }
        private static IntPtr OpenPrivate(IntPtr data,int size,Progress progress)
        {
            IntPtr db=IntPtr.Zero;
            try
            {
                Require(sqlite3_open_v2(Utf8(":memory:"),out db,2|4|NoMutex|PrivateCache,IntPtr.Zero)==Ok);
                Require(sqlite3_deserialize(db,MainDatabase,data,size,size,4)==Ok); // SQLITE_DESERIALIZE_READONLY
                sqlite3_progress_handler(db,2000,progress,IntPtr.Zero);
                Require(SafeSql(db) && ExpectedTables(db));
                CheckBuiltinStat(db);
                return db;
            }
            catch { if(db!=IntPtr.Zero) sqlite3_close(db); throw; }
        }
        private static TitleProof ProjectTitle(CatalogFiles files,Guid id,Progress progress,Stopwatch timer)
        {
            var image=new TreeImage(files,timer);
            var sets=new HashSet<int>[Trees.Length];
            sets[0]=image.ReadTree(1,true);
            // Per sqlite3_deserialize documentation, use rollback-mode header bytes in this private image.
            image.Bytes[18]=1; image.Bytes[19]=1;
            GCHandle pin=GCHandle.Alloc(image.Bytes,GCHandleType.Pinned);
            try
            {
                int[] roots=new int[Trees.Length];
                IntPtr schema=OpenPrivate(pin.AddrOfPinnedObject(),image.Bytes.Length,progress);
                try
                {
                    CheckTree(schema,Trees[0],sets[0]);
                    for(int i=1;i<Trees.Length;i++) roots[i]=FindRoot(schema,Trees[i]);
                }
                finally { sqlite3_close(schema); }
                for(int i=1;i<Trees.Length;i++) sets[i]=image.ReadTree(roots[i],false);
                Require(timer.ElapsedMilliseconds<300);
                IntPtr db=OpenPrivate(pin.AddrOfPinnedObject(),image.Bytes.Length,progress);
                try
                {
                    for(int i=0;i<Trees.Length;i++) CheckTree(db,Trees[i],sets[i]);
                    Require(sqlite3_set_authorizer(db,TitleAccess,IntPtr.Zero)==Ok);
                    return ReadTitle(db,id,files.HasWal);
                }
                finally { sqlite3_close(db); }
            }
            finally { pin.Free(); }
        }
        [DllImport(Dll,CallingConvention=Call),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int sqlite3_deserialize(IntPtr db,byte[] schema,IntPtr data,long size,long bufferSize,uint flags);
    }
}
