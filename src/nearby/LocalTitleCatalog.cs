using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;

namespace DesktopMonitor.Nearby
{
    public sealed class TitleProof
    {
        // A successful proof describes one revalidated committed snapshot.
        public bool SnapshotRead { get; private set; }
        public bool Current { get { return SnapshotRead; } }
        public bool UniqueLocal { get; private set; }
        public bool? WalPresent { get; private set; }
        public string[] ExactNames { get; private set; }
        public string[] UniqueNames { get; private set; }

        internal TitleProof(bool read, bool local, bool? wal, string title, bool uniqueTitle = false)
        {
            SnapshotRead = read;
            UniqueLocal = local;
            WalPresent = wal;
            ExactNames = title == null ? new string[0] : new string[] { title };
            UniqueNames = uniqueTitle && title != null ? new string[] { title } : new string[0];
        }
    }

    public sealed partial class LocalTitleCatalog
    {
        private readonly string home;
        private const int MaxTitleCharacters = 1024;
        private const int Ok = 0, Row = 100, Done = 101;
        private const int NoMutex = 0x8000, PrivateCache = 0x40000;
        private const int SqlText = 3;
        // ECMAScript String.trim uses WhiteSpace and LineTerminator, as in the shipped adapter.
        private const string JsWhiteSpace = "\t\n\v\f\r \u00a0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006" +
            "\u2007\u2008\u2009\u200a\u2028\u2029\u202f\u205f\u3000\ufeff";
        private static readonly char[] TrimCharacters = JsWhiteSpace.ToCharArray();
        private const string Dll = "winsqlite3.dll";
        private const CallingConvention Call = CallingConvention.Cdecl;
        private static readonly byte[] MainDatabase = new byte[] { 109, 97, 105, 110, 0 };
        private static readonly byte[] TableCheck = Utf8(
            "SELECT count(*) FROM main.sqlite_master WHERE type='table' AND rootpage>0 AND name IN ('local_thread_catalog','local_thread_catalog_hosts')");
        // A second live catalog row, including one with an unknown host kind, makes attribution ambiguous.
        // Read the display string only for a positively identified native local row.
        private static readonly byte[] SelectTitle = Utf8(
            "SELECT CASE WHEN c.host_id='local' AND h.host_kind='local' AND c.source_kind!='chatgpt' THEN 1 ELSE 0 END," +
            " CASE WHEN c.host_id='local' AND h.host_kind='local' AND c.source_kind!='chatgpt'" +
            " AND typeof(c.display_title)='text' AND length(c.display_title) BETWEEN 1 AND 1024 THEN c.display_title END" +
            " FROM main.local_thread_catalog AS c NOT INDEXED LEFT JOIN main.local_thread_catalog_hosts AS h NOT INDEXED ON h.host_id=c.host_id" +
            " WHERE c.thread_id=?1 AND c.missing_candidate=0 LIMIT 2");
        // All registered and unregistered hosts, including ChatGPT, may introduce a same-label collision.
        private static readonly byte[] FindOtherOwner = Utf8(
            "SELECT 1 FROM main.local_thread_catalog NOT INDEXED WHERE missing_candidate=0 AND" +
            " (host_id IS NOT 'local' OR thread_id IS NOT ?1) AND" +
            " trim(display_title,?3) COLLATE BINARY=?2 LIMIT 1");

        public LocalTitleCatalog(string codexHome) { home = codexHome; }

        public TitleProof Lookup(Guid threadId)
        {
            bool? wal = null;
            if (threadId == Guid.Empty) return Unknown(wal);
            try
            {
                string path = VerifiedPath(home);
                if (path == null || sqlite3_libversion_number() < 3031000) return Unknown(wal);
                using (var files = new CatalogFiles(path))
                {
                    wal = files.HasWal;
                    var timer = Stopwatch.StartNew();
                    Progress progress = delegate(IntPtr ignored) { return timer.ElapsedMilliseconds >= 300 ? 1 : 0; };
                    TitleProof result = ProjectTitle(files, threadId, progress, timer);
                    GC.KeepAlive(progress);
                    return files.StillCurrent() ? result : Unknown(wal);
                }
            }
            catch (InvalidDataException) { return Unknown(wal); }
            catch (IOException) { return Unknown(wal); }
            catch (UnauthorizedAccessException) { return Unknown(wal); }
            catch (SecurityException) { return Unknown(wal); }
            catch (ArgumentException) { return Unknown(wal); }
            catch (NotSupportedException) { return Unknown(wal); }
            catch (DllNotFoundException) { return Unknown(wal); }
            catch (EntryPointNotFoundException) { return Unknown(wal); }
            catch (BadImageFormatException) { return Unknown(wal); }
        }

        private static TitleProof Unknown(bool? wal) { return new TitleProof(false, false, wal, null); }

        private static bool SafeSql(IntPtr db)
        {
            return RunSetting(db, "PRAGMA trusted_schema=OFF") && RunSetting(db, "PRAGMA query_only=ON") &&
                RunSetting(db, "PRAGMA temp_store=MEMORY") && RunSetting(db, "PRAGMA automatic_index=OFF");
        }

        // Enforce column-level capability at SQLite statement compilation, including the collision query.
        private static readonly Authorize TitleAccess = delegate(IntPtr context,int action,IntPtr first,IntPtr second,IntPtr schema,IntPtr origin)
        {
            const int allow=0, deny=1;
            if (origin!=IntPtr.Zero) return deny;
            if (action==21) return allow; // SQLITE_SELECT
            string field=Marshal.PtrToStringAnsi(second);
            if (action==31) return field=="trim" || field=="typeof" || field=="length" ? allow : deny;
            if (action!=20 || Marshal.PtrToStringAnsi(schema)!="main") return deny; // SQLITE_READ
            string table=Marshal.PtrToStringAnsi(first);
            if (table=="local_thread_catalog_hosts") return field=="host_id" || field=="host_kind" ? allow : deny;
            if (table!="local_thread_catalog") return deny;
            return field=="host_id" || field=="thread_id" || field=="display_title" || field=="source_kind" || field=="missing_candidate" ? allow : deny;
        };

        private static string VerifiedPath(string directory)
        {
            if (String.IsNullOrWhiteSpace(directory) || directory.Length < 3 ||
                !((directory[0] >= 'A' && directory[0] <= 'Z') || (directory[0] >= 'a' && directory[0] <= 'z')) ||
                directory[1] != ':' || (directory[2] != '\\' && directory[2] != '/') ||
                directory.IndexOf(':', 2) >= 0 || directory.IndexOf('\0') >= 0) return null;
            string path = Path.GetFullPath(Path.Combine(directory, "sqlite", "codex.db"));
            string root = Path.GetPathRoot(path);
            if (root == null || new DriveInfo(root).DriveType != DriveType.Fixed) return null;
            FileAttributes attrs = File.GetAttributes(path);
            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Directory)) != 0) return null;
            for (var item = new DirectoryInfo(Path.GetDirectoryName(path)); item != null; item = item.Parent)
            {
                attrs = item.Attributes;
                if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                    (attrs & FileAttributes.Directory) == 0) return null;
            }
            return path;
        }

        private static bool SameOrdinaryPath(IntPtr handle, string path)
        {
            if (GetFileType(handle) != 1) return false;
            var resolved = new StringBuilder(path.Length + 16);
            uint written = GetFinalPathNameByHandleW(handle, resolved, (uint)resolved.Capacity, 0);
            if (written == 0 || written >= resolved.Capacity) return false;
            return String.Equals(resolved.ToString(), @"\\?\" + path, StringComparison.OrdinalIgnoreCase);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileTime { internal uint Low, High; }
        [StructLayout(LayoutKind.Sequential)]
        private struct FileInfoNative
        {
            internal uint Attributes;
            internal FileTime Created, Accessed, Written;
            internal uint Volume, SizeHigh, SizeLow, Links, IdHigh, IdLow;
            internal bool SameFileAndRevision(FileInfoNative b)
            {
                return Volume == b.Volume && IdHigh == b.IdHigh && IdLow == b.IdLow &&
                    Created.High == b.Created.High && Created.Low == b.Created.Low &&
                    Written.High == b.Written.High && Written.Low == b.Written.Low &&
                    SizeHigh == b.SizeHigh && SizeLow == b.SizeLow;
            }
        }

        private static bool ReadStamp(IntPtr handle, out FileInfoNative info)
        {
            return GetFileInformationByHandle(handle, out info) && info.Links == 1 &&
                ((FileAttributes)info.Attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) == 0;
        }

        private static bool ExpectedTables(IntPtr db)
        {
            IntPtr stmt = IntPtr.Zero;
            try
            {
                return Prepare(db, TableCheck, out stmt) && sqlite3_step(stmt) == Row && sqlite3_column_int(stmt, 0) == 2 &&
                    sqlite3_step(stmt) == Done;
            }
            finally { if (stmt != IntPtr.Zero) sqlite3_finalize(stmt); }
        }

        private static TitleProof ReadTitle(IntPtr db, Guid id, bool wal)
        {
            IntPtr stmt = IntPtr.Zero;
            try
            {
                if (!Prepare(db, SelectTitle, out stmt)) return Unknown(wal);
                string idText = id.ToString("D");
                if (!Bind(stmt, 1, idText)) return Unknown(wal);
                int run = sqlite3_step(stmt);
                if (run == Done) return new TitleProof(true, false, wal, null);
                if (run != Row) return Unknown(wal);
                bool local = sqlite3_column_int(stmt, 0) == 1;
                string title = null;
                if (local && sqlite3_column_type(stmt, 1) == SqlText)
                {
                    IntPtr p = sqlite3_column_text16(stmt, 1);
                    int bytes = sqlite3_column_bytes16(stmt, 1);
                    if (p != IntPtr.Zero && bytes > 0 && bytes <= MaxTitleCharacters * 2 && (bytes & 1) == 0)
                    {
                        string raw = Marshal.PtrToStringUni(p, bytes / 2);
                        // The shipped catalog adapter trims this field before providing displayTitle.
                        if (raw != null && raw.IndexOf('\0') < 0)
                        {
                            string clean = raw.Trim(TrimCharacters);
                            if (clean.Length > 0) title = clean;
                        }
                    }
                }
                run = sqlite3_step(stmt);
                if (run == Row) return new TitleProof(true, false, wal, null);
                if (run != Done) return Unknown(wal);
                bool unique = local && title != null && NameIsUnique(db, idText, title);
                return new TitleProof(true, local, wal, title, unique);
            }
            finally { if (stmt != IntPtr.Zero) sqlite3_finalize(stmt); }
        }

        private static bool NameIsUnique(IntPtr db, string id, string title)
        {
            IntPtr stmt = IntPtr.Zero;
            try
            {
                return Prepare(db, FindOtherOwner, out stmt) && Bind(stmt, 1, id) && Bind(stmt, 2, title) &&
                    Bind(stmt, 3, JsWhiteSpace) && sqlite3_step(stmt) == Done;
            }
            finally { if (stmt != IntPtr.Zero) sqlite3_finalize(stmt); }
        }

        private static bool Bind(IntPtr stmt, int index, string text)
        {
            byte[] bytes = Utf8(text);
            return sqlite3_bind_text(stmt, index, bytes, bytes.Length - 1, new IntPtr(-1)) == Ok;
        }

        private static bool RunSetting(IntPtr db, string sql)
        {
            IntPtr stmt = IntPtr.Zero;
            try { return Prepare(db, Utf8(sql), out stmt) && sqlite3_step(stmt) == Done; }
            finally { if (stmt != IntPtr.Zero) sqlite3_finalize(stmt); }
        }

        private static byte[] Utf8(string text) { return Encoding.UTF8.GetBytes(text + "\0"); }
        private static bool Prepare(IntPtr db, byte[] sql, out IntPtr stmt)
        {
            return sqlite3_prepare_v2(db, sql, sql.Length - 1, out stmt, IntPtr.Zero) == Ok && stmt != IntPtr.Zero;
        }

        [UnmanagedFunctionPointer(Call)] private delegate int Progress(IntPtr context);
        [UnmanagedFunctionPointer(Call)] private delegate int Authorize(IntPtr context,int action,IntPtr first,IntPtr second,IntPtr schema,IntPtr origin);
        [DllImport(Dll, CallingConvention = Call), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int sqlite3_set_authorizer(IntPtr db,Authorize authorizer,IntPtr context);
        [DllImport(Dll, CallingConvention = Call), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int sqlite3_libversion_number();
        [DllImport(Dll, CallingConvention = Call), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);
        [DllImport(Dll, CallingConvention = Call), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern void sqlite3_progress_handler(IntPtr db, int steps, Progress callback, IntPtr arg);
        [DllImport(Dll, CallingConvention = Call), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int bytes, out IntPtr statement, IntPtr tail);
        [DllImport(Dll, CallingConvention = Call), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int sqlite3_bind_text(IntPtr stmt, int index, byte[] text, int bytes, IntPtr destructor);
        [DllImport(Dll, CallingConvention = Call), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int sqlite3_step(IntPtr stmt);
        [DllImport(Dll, CallingConvention = Call), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int sqlite3_column_int(IntPtr stmt, int index);
        [DllImport(Dll, CallingConvention = Call), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int sqlite3_column_type(IntPtr stmt, int index);
        [DllImport(Dll, CallingConvention = Call), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr sqlite3_column_text16(IntPtr stmt, int index);
        [DllImport(Dll, CallingConvention = Call), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int sqlite3_column_bytes16(IntPtr stmt, int index);
        [DllImport(Dll, CallingConvention = Call), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int sqlite3_finalize(IntPtr stmt);
        [DllImport(Dll, CallingConvention = Call), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int sqlite3_close(IntPtr db);
        [DllImport("kernel32.dll", ExactSpelling = true)] private static extern uint GetFileType(IntPtr handle);
        [DllImport("kernel32.dll", ExactSpelling = true)] private static extern bool GetFileInformationByHandle(IntPtr handle, out FileInfoNative info);
        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern uint GetFinalPathNameByHandleW(IntPtr handle, StringBuilder buffer, uint capacity, uint flags);
    }
}
