using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using DesktopMonitor.Nearby;

internal static class CatalogCheck
{
    public sealed class Input { public string Id { get; set; } public string Expected { get; set; } }

    private static int Main(string[] args)
    {
        if (!Console.IsInputRedirected) return 11;
        if (args.Length == 4 && args[0] == "--synthetic-hold")
            return LocalTitleCatalog.HoldSynthetic(args[1], Guid.Parse(args[2]), Int32.Parse(args[3]));
        if (args.Length != 2 || args[0] != "--synthetic") return 15;
        var json = new JavaScriptSerializer();
        Console.InputEncoding = new UTF8Encoding(false, true);
        char[] text = new char[32769];
        int n = Console.In.ReadBlock(text, 0, text.Length);
        if (n == text.Length) return 12;
        Input[] inputs = json.Deserialize<Input[]>(new string(text, 0, n));
        if (inputs == null || inputs.Length > 32) return 13;
        var reader = new LocalTitleCatalog(args[1]);
        var proofs = new List<TitleProof>();
        foreach (var x in inputs)
        {
            Guid id;
            if (!Guid.TryParseExact(x.Id, "D", out id)) return 14;
            proofs.Add(reader.Lookup(id));
        }
        var results = inputs.Select((x, i) => new {
            read = proofs[i].SnapshotRead, local = proofs[i].UniqueLocal, wal = proofs[i].WalPresent,
            exact = proofs[i].ExactNames.Length, unique = proofs[i].UniqueNames.Length,
            found = Array.IndexOf(proofs[i].ExactNames, x.Expected) >= 0,
            uniqueMatch = Array.IndexOf(proofs[i].UniqueNames, x.Expected) >= 0
        });
        Console.WriteLine(json.Serialize(results.ToArray()));
        return 0;
    }
}

namespace DesktopMonitor.Nearby
{
    public sealed partial class LocalTitleCatalog
    {
        // Included only in the synthetic check executable. The test holds already-open read-only handles.
        internal static int HoldSynthetic(string home,Guid id,int unrelatedRoot)
        {
            using(var files=new CatalogFiles(VerifiedPath(home)))
            {
                var clock=Stopwatch.StartNew(); Progress progress=delegate(IntPtr arg){ return clock.ElapsedMilliseconds<300 ? 0 : 1; };
                var result=ProjectTitle(files,id,progress,clock);
                var field=typeof(CatalogFiles).GetField("sampled",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance);
                var sampled=(Dictionary<int,byte[]>)field.GetValue(files);
                if(!result.Current || sampled.ContainsKey(unrelatedRoot) || !DeniedUnusedColumn()) return 21;
                Console.WriteLine("ready");Console.Out.Flush();
                if(Console.ReadLine()!="resume") return 22;
                Console.WriteLine(files.StillCurrent()?"same":"changed");
                return 0;
            }
        }
        private static bool DeniedUnusedColumn()
        {
            IntPtr db=IntPtr.Zero,stmt=IntPtr.Zero;
            try
            {
                if (sqlite3_open_v2(Utf8(":memory:"),out db,2|4|NoMutex|PrivateCache,IntPtr.Zero)!=Ok ||
                    !RunSetting(db,"CREATE TABLE local_thread_catalog(host_id TEXT, private_payload BLOB)") ||
                    sqlite3_set_authorizer(db,TitleAccess,IntPtr.Zero)!=Ok) return false;
                if (!Prepare(db,Utf8("SELECT host_id FROM local_thread_catalog"),out stmt)) return false;
                sqlite3_finalize(stmt);stmt=IntPtr.Zero;
                return !Prepare(db,Utf8("SELECT private_payload FROM local_thread_catalog"),out stmt);
            }
            finally { if(stmt!=IntPtr.Zero) sqlite3_finalize(stmt);if(db!=IntPtr.Zero) sqlite3_close(db); }
        }
    }
}
