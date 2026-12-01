using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DesktopMonitor.Nearby
{
    internal sealed class LedgerIssue : Exception
    {
        internal readonly string Status;
        internal LedgerIssue(string status) { Status = status; }
    }

    internal struct LedgerFileStamp
    {
        internal uint Volume;
        internal ulong Index;
        internal long Created, Length, Written;

        internal bool SameObject(LedgerFileStamp other)
        {
            return Volume == other.Volume && Index == other.Index && Created == other.Created;
        }
    }

    internal sealed class LedgerSource
    {
        private const string Family = HostIdentity.Family;
        private const FileShare Sharing = FileShare.ReadWrite | FileShare.Delete;
        private const FileAttributes Unsafe = FileAttributes.Device | FileAttributes.ReparsePoint;
        private readonly string testRoot = null;

        internal LedgerSource() { }
#if LEDGER_TESTS
        internal LedgerSource(string syntheticRoot) { testRoot = Path.GetFullPath(syntheticRoot); }
#endif

        [StructLayout(LayoutKind.Sequential)]
        private struct TimeParts
        {
            internal uint Low, High;
            internal long Value { get { return (long)(((ulong)High << 32) | Low); } }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HandleInfo
        {
            internal uint Attributes;
            internal TimeParts Creation, Access, Write;
            internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
                                                        uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint size, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out HandleInfo info);
        [DllImport("kernel32.dll")]
        private static extern uint GetFileType(SafeFileHandle file);

        private static bool SamePath(string a, string b)
        {
            return String.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        private static string LocalFixed(string path)
        {
            if (String.IsNullOrEmpty(path) || path.Length < 3 || path[1] != ':' || path[2] != '\\' ||
                path.IndexOf(':', 2) >= 0 || !Char.IsLetter(path[0])) throw new LedgerIssue("source-unverified");
            string full = Path.GetFullPath(path);
            if (new DriveInfo(Path.GetPathRoot(full)).DriveType != DriveType.Fixed) throw new LedgerIssue("source-unverified");
            return full;
        }

        private static string FinalPath(SafeFileHandle handle)
        {
            var buffer = new StringBuilder(1024);
            uint count = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            if (count == 0 || count >= buffer.Capacity) throw new LedgerIssue("source-unverified");
            string path = buffer.ToString();
            if (!path.StartsWith(@"\\?\", StringComparison.Ordinal)) throw new LedgerIssue("source-unverified");
            return LocalFixed(path.Substring(4));
        }

        private static void OrdinaryDirectories(string path)
        {
            LocalFixed(path);
            var stack = new Stack<string>();
            for (string p = path; p != null; p = Path.GetDirectoryName(p)) stack.Push(p);
            while (stack.Count > 0)
            {
                FileAttributes a = File.GetAttributes(stack.Pop());
                if ((a & (Unsafe | FileAttributes.Directory)) != FileAttributes.Directory)
                    throw new LedgerIssue("source-unverified");
            }
        }

        internal string ResolveRoot()
        {
            if (testRoot != null) { OrdinaryDirectories(testRoot); return testRoot; }
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string ordinaryLocal = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Local");
            // A Codex child may inherit the package sandbox's redirected LocalAppData value.
            if (local.StartsWith(Path.Combine(ordinaryLocal, "Packages", Family) + "\\", StringComparison.OrdinalIgnoreCase))
                local = ordinaryLocal;
            string package = LocalFixed(Path.Combine(local, "Packages", Family));
            OrdinaryDirectories(package);
            string cache = Path.Combine(package, "LocalCache");
            string physical;
            using (SafeFileHandle dir = CreateFileW(cache, 0x80, Sharing, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero))
            {
                if (dir.IsInvalid) throw new LedgerIssue("source-unavailable");
                physical = FinalPath(dir);
            }
            if (!SamePath(cache, physical))
            {
                // Windows moves Store app data to this exact per-user path on a local volume.
                string sid;
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent()) sid = identity.User.Value;
                string expected = Path.Combine(Path.GetPathRoot(physical), "WpSystem", sid, "AppData", "Local", "Packages", Family, "LocalCache");
                if (!SamePath(physical, expected)) throw new LedgerIssue("source-unverified");
            }
            string root = Path.Combine(physical, "Local", "Codex", "Logs");
            OrdinaryDirectories(root);
            return root;
        }

        internal static string DayFolder(string root, DateTime day)
        {
            return Path.Combine(root, day.ToString("yyyy", CultureInfo.InvariantCulture),
                                day.ToString("MM", CultureInfo.InvariantCulture), day.ToString("dd", CultureInfo.InvariantCulture));
        }

        internal static IEnumerable<string> ForDay(string root, DateTime day, int pid)
        {
            string directory = DayFolder(root, day);
            try { OrdinaryDirectories(directory); }
            catch (DirectoryNotFoundException) { return new string[0]; }
            catch (FileNotFoundException) { return new string[0]; }
            string pattern = "codex-desktop-*-" + pid.ToString(CultureInfo.InvariantCulture) + "-t0-i*-*.log";
            return Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly);
        }

        internal static LedgerFileStamp Stamp(FileStream stream)
        {
            HandleInfo info;
            if (!GetFileInformationByHandle(stream.SafeFileHandle, out info) || info.Links != 1 ||
                ((FileAttributes)info.Attributes & (Unsafe | FileAttributes.Directory)) != 0)
                throw new LedgerIssue("source-unverified");
            return new LedgerFileStamp { Created = info.Creation.Value, Written = info.Write.Value, Volume = info.Volume,
                Index = ((ulong)info.IndexHigh << 32) | info.IndexLow, Length = (long)(((ulong)info.SizeHigh << 32) | info.SizeLow) };
        }

        internal static FileStream OpenSegment(string path)
        {
            // No data is read until the same handle's physical path and file identity pass.
            if ((File.GetAttributes(path) & (Unsafe | FileAttributes.Directory)) != 0) throw new LedgerIssue("source-unverified");
            var file = new FileStream(path, FileMode.Open, FileAccess.Read, Sharing, 65536, FileOptions.SequentialScan);
            try
            {
                if (GetFileType(file.SafeFileHandle) != 1 || !SamePath(FinalPath(file.SafeFileHandle), path))
                    throw new LedgerIssue("source-unverified");
                Stamp(file);
                return file;
            }
            catch { file.Dispose(); throw; }
        }
    }

    internal interface ILedgerProcesses
    {
        bool IsMain(int pid, DateTime expectedStart);
        bool ChildStart(int main, DateTime mainStart, int child, out DateTime childStart);
    }

    internal sealed class LedgerProcesses : ILedgerProcesses
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool Process32FirstW(IntPtr snapshot, IntPtr entry);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool Process32NextW(IntPtr snapshot, IntPtr entry);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntryLayout
        {
            internal uint Size, Usage, Pid;
            internal UIntPtr Heap;
            internal uint Module, Threads, Parent;
            internal int Priority;
            internal uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string ImageName;
        }

        private static bool HasParent(int child, int main)
        {
            IntPtr snapshot = CreateToolhelp32Snapshot(2, 0);
            if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1)) return false;
            int size = Marshal.SizeOf(typeof(ProcessEntryLayout));
            int pidOffset = Marshal.OffsetOf(typeof(ProcessEntryLayout), "Pid").ToInt32();
            int parentOffset = Marshal.OffsetOf(typeof(ProcessEntryLayout), "Parent").ToInt32();
            IntPtr entry = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.WriteInt32(entry, size);
                for (bool ok = Process32FirstW(snapshot, entry); ok; ok = Process32NextW(snapshot, entry))
                    if (Marshal.ReadInt32(entry, pidOffset) == child) return Marshal.ReadInt32(entry, parentOffset) == main;
                return false;
            }
            finally { Marshal.FreeHGlobal(entry); CloseHandle(snapshot); }
        }

        public bool IsMain(int pid, DateTime expectedStart)
        {
            var host = HostIdentity.FromPid(pid);
            return host != null && host.Started == expectedStart;
        }

        public bool ChildStart(int main, DateTime mainStart, int child, out DateTime childStart)
        {
            childStart = DateTime.MinValue;
            if (child == main) return false;
            var owner = HostIdentity.FromPid(main);
            if (owner == null || owner.Started != mainStart) return false;
            var writer = HostIdentity.FromPid(child);
            if (writer == null || writer.Started < mainStart ||
                !String.Equals(owner.Package, writer.Package, StringComparison.OrdinalIgnoreCase) ||
                !String.Equals(owner.Image, writer.Image, StringComparison.OrdinalIgnoreCase) || !HasParent(child, main)) return false;
            childStart = writer.Started;
            return true;
        }
    }
}
