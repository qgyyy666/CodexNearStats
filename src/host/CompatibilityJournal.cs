using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DesktopMonitor.Nearby
{
    internal enum CompatibilityArea { Host, Surface, Thread, SessionLog, TokenFields, Overlay, Interaction, Reasoning }
    internal enum CompatibilityFinding
    {
        Probe, Available, NoComposer, NoContextRing, Ambiguous, ProviderUnavailable, TimedOut, Unverified,
        LogUnavailable, UnrecognizedFormat, MissingFields, PlacementUnavailable, RenderFailed,
        InteractionUnavailable, Waiting, SourceChanged, InvalidFields, FocusRisk, HitTestFailed,
        GeometryMismatch, StyleMismatch, ContextFormat, CompositionFormat, CoverageLimit
    }

    internal sealed class CompatibilityJournal : IDisposable
    {
        internal const string InstalledDirectory = @"D:\APP\CodexNearStats\diagnostics";
        internal const string CurrentFile = "compatibility.jsonl", PreviousFile = "compatibility.previous.jsonl";
        internal const int FileLimit = 32 * 1024;
        private const int ProbeLane = (int)CompatibilityArea.Reasoning + 1, LaneCount = ProbeLane + 1;
        private const string Timestamp = "yyyy-MM-dd'T'HH:mm:ss'Z'";
        private const string LinePrefix = "{\"utc\":\"";
        private static readonly Regex Line = new Regex(
            @"\A\{""utc"":""([0-9TZ:-]{20})"",""codexVersion"":""(unknown|[0-9.]{7,23})"",""area"":""([A-Za-z]{1,16})"",""finding"":""([A-Za-z]{1,24})"",""result"":""(observed|available|recovered|waiting|changed|unavailable)""\}\z",
            RegexOptions.CultureInvariant);

        private sealed class Entry
        {
            internal string Version;
            internal CompatibilityArea Area;
            internal CompatibilityFinding Finding;
            internal DateTime Utc;
            internal bool Recovered;
            internal int Lane { get { return Finding == CompatibilityFinding.Probe ? ProbeLane : (int)Area; } }
        }

        private sealed class State
        {
            private string version;
            private CompatibilityFinding finding;
            private bool impaired;

            internal bool Same(string nextVersion, CompatibilityFinding nextFinding)
            { return finding == nextFinding && version == nextVersion; }

            internal string Accept(string nextVersion, CompatibilityFinding nextFinding, bool observedRecovery)
            {
                if (nextVersion != version) impaired = false;
                version = nextVersion;
                finding = nextFinding;
                switch (finding)
                {
                    case CompatibilityFinding.Probe: return "observed";
                    case CompatibilityFinding.Waiting: return "waiting";
                    case CompatibilityFinding.SourceChanged: return "changed";
                    case CompatibilityFinding.Available:
                        bool recovered = impaired || observedRecovery;
                        impaired = false;
                        return recovered ? "recovered" : "available";
                    default: impaired = true; return "unavailable";
                }
            }
        }

        private readonly object gate = new object();
        private readonly string directory;
        private readonly int initialDelay, batchDelay, retryDelay, maxRetry;
        private readonly Stopwatch age = Stopwatch.StartNew();
        private readonly Timer timer;
        private readonly State[] observed = NewStates();
        private List<Entry> pending = new List<Entry>(LaneCount * 3);
        private bool closing, stopped, scheduled, writing;
        private int retry;
        private long nextWrite;

        internal CompatibilityJournal(string directory) : this(directory, 750, 30000, 60000, 900000) { }

#if JOURNAL_TESTS
        private int attempts;
        internal int Attempts { get { lock (gate) return attempts; } }
        internal
#else
        private
#endif
        CompatibilityJournal(string directory, int initialDelay, int batchDelay, int retryDelay, int maxRetry)
        {
            this.initialDelay = initialDelay;
            this.batchDelay = batchDelay;
            this.retryDelay = retryDelay;
            this.maxRetry = maxRetry;
            try { this.directory = ApprovedDirectory(directory); } catch (Exception) { }
            if (this.directory != null) timer = new Timer(Flush, null, Timeout.Infinite, Timeout.Infinite);
        }

        private static State[] NewStates()
        {
            var states = new State[LaneCount];
            for (int i = 0; i < states.Length; i++) states[i] = new State();
            return states;
        }

        private static bool ValidVersion(string value, bool prefix = false)
        {
            if (value == null || (!prefix && value.Length < 7) || value.Length > 23) return false;
            int parts = 0, digits = 0, number = 0;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c == '.')
                {
                    if (digits == 0 || ++parts > 3) return false;
                    digits = 0; number = 0;
                    continue;
                }
                if (c < '0' || c > '9' || digits == 1 && number == 0 || ++digits > 5) return false;
                number = number * 10 + c - '0';
                if (number > UInt16.MaxValue) return false;
            }
            return prefix || (parts == 3 && digits != 0);
        }

        private static bool Allowed(CompatibilityArea area, CompatibilityFinding finding)
        {
            return (uint)area <= (uint)CompatibilityArea.Reasoning && (uint)finding <= (uint)CompatibilityFinding.CoverageLimit
                && (finding != CompatibilityFinding.Probe || area == CompatibilityArea.Host);
        }

        private static bool IsFailure(CompatibilityFinding finding)
        {
            return finding != CompatibilityFinding.Probe && finding != CompatibilityFinding.Available &&
                   finding != CompatibilityFinding.Waiting && finding != CompatibilityFinding.SourceChanged;
        }

        // Preserve the first actual failure and the two latest transitions during a burst of waiting states.
        private static void Add(List<Entry> queue, Entry entry)
        {
            int count = 0, first = -1, second = -1, failure = -1;
            for (int i = 0; i < queue.Count; i++)
            {
                if (queue[i].Lane != entry.Lane) continue;
                if (++count == 1) first = i;
                else if (count == 2) second = i;
                if (failure < 0 && IsFailure(queue[i].Finding)) failure = i;
            }
            if (count >= 3) queue.RemoveAt(failure < 0 || first == failure ? second : first);
            queue.Add(entry);
        }

        internal void Record(string codexVersion, CompatibilityArea area, CompatibilityFinding finding)
        {
            if (timer == null || !Allowed(area, finding)) return;
            string version = ValidVersion(codexVersion) ? codexVersion : "unknown";
            int lane = finding == CompatibilityFinding.Probe ? ProbeLane : (int)area;
            lock (gate)
            {
                if (closing || observed[lane].Same(version, finding)) return;
                bool recovery = observed[lane].Accept(version, finding, false) == "recovered";
                Add(pending, new Entry { Version = version, Area = area, Finding = finding, Utc = DateTime.UtcNow, Recovered = recovery });
                if (!scheduled && !writing) Schedule(Math.Max(initialDelay, nextWrite - age.ElapsedMilliseconds));
            }
        }

        private void Schedule(long delay)
        {
            scheduled = true;
            timer.Change((int)Math.Max(0, delay), Timeout.Infinite);
        }

        private void Flush(object unused)
        {
            List<Entry> batch;
            lock (gate)
            {
                scheduled = false;
                if (stopped || writing || pending.Count == 0) return;
                writing = true;
                batch = pending;
                pending = new List<Entry>(LaneCount * 3);
#if JOURNAL_TESTS
                attempts++;
#endif
            }
            bool success = false;
            try { Store(batch); success = true; }
            catch (Exception) { } // Storage is optional. No error text or fallback destination.
            lock (gate)
            {
                writing = false;
                if (!stopped)
                {
                    if (success) retry = 0;
                    else
                    {
                        foreach (Entry change in pending) Add(batch, change);
                        pending = batch;
                        retry = retry == 0 ? retryDelay : Math.Min(maxRetry, retry * 2);
                    }
                    int delay = success ? batchDelay : retry;
                    nextWrite = age.ElapsedMilliseconds + delay;
                    if (pending.Count > 0 && (!closing || success)) Schedule(closing ? 0 : delay);
                }
                Monitor.PulseAll(gate);
            }
        }

        public void Dispose()
        {
            if (timer == null) return;
            lock (gate)
            {
                if (closing) return;
                closing = true;
                timer.Change(Timeout.Infinite, Timeout.Infinite);
                scheduled = false;
                if (!writing && pending.Count > 0 && retry == 0) Schedule(0);
                long end = age.ElapsedMilliseconds + 250;
                int left;
                while ((writing || scheduled) && (left = (int)(end - age.ElapsedMilliseconds)) > 0) Monitor.Wait(gate, left);
                stopped = true;
                pending.Clear();
                timer.Dispose();
            }
        }

        private static bool Within(string path, string ancestor)
        {
            if (String.IsNullOrEmpty(ancestor)) return false;
            string prefix = Path.GetFullPath(ancestor).TrimEnd('\\');
            return String.Equals(path, prefix, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase);
        }

        private static string ApprovedDirectory(string path)
        {
            if (String.IsNullOrEmpty(path) || path.Length < 4 || path[1] != ':' || path[2] != '\\' ||
                path.IndexOf(':', 2) >= 0 || !String.Equals(path, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                return null;
            string own = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "diagnostics");
            bool allowed = String.Equals(path, InstalledDirectory, StringComparison.OrdinalIgnoreCase) ||
                           String.Equals(path, own, StringComparison.OrdinalIgnoreCase);
#if JOURNAL_TESTS
            if (Within(path, Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "journal-fixtures")) &&
                String.Equals(Path.GetFileName(path), "diagnostics", StringComparison.OrdinalIgnoreCase)) allowed = true;
#endif
            if (!allowed) return null;
            foreach (string part in path.Split('\\'))
                if (String.Equals(part, ".codex", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(part, "WindowsApps", StringComparison.OrdinalIgnoreCase)) return null;
            if (Within(path, Environment.GetEnvironmentVariable("CODEX_HOME"))) return null;
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            foreach (string parent in new[] { local, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) })
                if (Within(path, Path.Combine(parent, "Codex")) || Within(path, Path.Combine(parent, @"OpenAI\Codex"))) return null;
            if (Within(path, Path.Combine(local, @"Packages\OpenAI.Codex_2p2nqsd0c76g0")) ||
                Within(path, Path.Combine(local, @"Programs\OpenAI\Codex"))) return null;
            return path;
        }

        private static string Format(Entry entry, string result)
        {
            return LinePrefix + entry.Utc.ToString(Timestamp, CultureInfo.InvariantCulture) +
                "\",\"codexVersion\":\"" + entry.Version + "\",\"area\":\"" + entry.Area +
                "\",\"finding\":\"" + entry.Finding + "\",\"result\":\"" + result + "\"}\n";
        }

        private static void ReadLine(string text, State[] states)
        {
            Match m = Line.Match(text);
            DateTime utc;
            CompatibilityArea area;
            CompatibilityFinding finding;
            if (!m.Success || !DateTime.TryParseExact(m.Groups[1].Value, Timestamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out utc) ||
                (m.Groups[2].Value != "unknown" && !ValidVersion(m.Groups[2].Value)) ||
                !Enum.TryParse(m.Groups[3].Value, out area) || !Enum.TryParse(m.Groups[4].Value, out finding) || !Allowed(area, finding))
                throw new InvalidDataException();
            int lane = finding == CompatibilityFinding.Probe ? ProbeLane : (int)area;
            string result = states[lane].Accept(m.Groups[2].Value, finding, false);
            string stored = m.Groups[5].Value;
            if (result != stored && !(finding == CompatibilityFinding.Available && (stored == "recovered" || stored == "available")))
                throw new InvalidDataException();
        }

        private static bool Literal(string text, ref int at, string token)
        {
            int count = Math.Min(text.Length - at, token.Length);
            bool matches = String.CompareOrdinal(text, at, token, 0, count) == 0;
            at += count;
            return matches;
        }

        private static string Field(string text, ref int at, out bool partial)
        {
            int end = text.IndexOf('"', at);
            partial = end < 0;
            if (partial) end = text.Length;
            string field = text.Substring(at, end - at);
            at = end;
            return field;
        }

        private static bool Choice(string text, ref int at, string[] options)
        {
            bool partial;
            string field = Field(text, ref at, out partial);
            foreach (string value in options)
                if (partial ? value.StartsWith(field, StringComparison.Ordinal) : value == field) return true;
            return false;
        }

        // A foreign JSON line can start with "utc" too. Check every available byte before repairing a torn append.
        private static bool JournalFragment(string text)
        {
            int at = 0;
            if (!Literal(text, ref at, LinePrefix)) return false;
            const string date = "####-##-##T##:##:##Z";
            int start = at;
            foreach (char expected in date)
            {
                if (at == text.Length) return true;
                char c = text[at++];
                if (expected == '#' ? c < '0' || c > '9' : expected != c) return false;
            }
            DateTime parsed;
            if (!DateTime.TryParseExact(text.Substring(start, date.Length), Timestamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed) ||
                !Literal(text, ref at, "\",\"codexVersion\":\"")) return false;
            bool partial;
            string version = Field(text, ref at, out partial);
            if (!ValidVersion(version, partial) && !(partial ? "unknown".StartsWith(version, StringComparison.Ordinal) : version == "unknown")) return false;
            return Literal(text, ref at, "\",\"area\":\"") && Choice(text, ref at, Enum.GetNames(typeof(CompatibilityArea))) &&
                Literal(text, ref at, "\",\"finding\":\"") && Choice(text, ref at, Enum.GetNames(typeof(CompatibilityFinding))) &&
                Literal(text, ref at, "\",\"result\":\"") && Choice(text, ref at, new[] { "observed", "available", "recovered", "waiting", "changed", "unavailable" }) &&
                Literal(text, ref at, "\"}") && at == text.Length;
        }

        private static byte[] ReadSlot(FileStream file, State[] states, out bool needsNewline)
        {
            needsNewline = false;
            if (file == null) return new byte[0];
            long length = file.Length;
            if (length < 0 || length > FileLimit) throw new InvalidDataException();
            byte[] bytes = new byte[(int)length];
            int read = 0, start = 0;
            while (read < bytes.Length)
            {
                int n = file.Read(bytes, read, bytes.Length - read);
                if (n == 0) throw new EndOfStreamException();
                read += n;
            }
            for (int i = 0; i < bytes.Length; i++)
            {
                if (bytes[i] > 127 || i - start > 160) throw new InvalidDataException();
                if (bytes[i] != (byte)'\n') continue;
                ReadLine(Encoding.ASCII.GetString(bytes, start, i - start), states);
                start = i + 1;
            }
            if (start != bytes.Length)
            {
                // A crash can leave the final append incomplete. Only discard a recognizable journal fragment.
                string tail = Encoding.ASCII.GetString(bytes, start, bytes.Length - start);
                if (tail.EndsWith("}", StringComparison.Ordinal))
                {
                    ReadLine(tail, states);
                    needsNewline = true;
                }
                else
                {
                    if (!JournalFragment(tail)) throw new InvalidDataException();
                    Array.Resize(ref bytes, start);
                }
            }
            return bytes;
        }

        private void Store(List<Entry> batch)
        {
            using (var parent = new DirectoryGuard(directory))
            using (var current = parent.Log(CurrentFile, true)) // Exclusive writer on this endpoint serializes all instances.
            using (var previous = parent.Log(PreviousFile, false))
            {
                State[] disk = NewStates();
                bool needsNewline;
                ReadSlot(previous, disk, out needsNewline);
                byte[] old = ReadSlot(current, disk, out needsNewline);
                var changed = new StringBuilder();
                foreach (Entry entry in batch)
                {
                    State lane = disk[entry.Lane];
                    if (lane.Same(entry.Version, entry.Finding)) continue;
                    string result = lane.Accept(entry.Version, entry.Finding, entry.Recovered);
                    changed.Append(Format(entry, result));
                }
                if (changed.Length == 0) return;
                byte[] append = Encoding.ASCII.GetBytes(changed.ToString());
                if (append.Length > FileLimit) throw new InvalidDataException();
                int at = old.Length;
                if (at + (needsNewline ? 1 : 0) + append.Length > FileLimit)
                {
                    if (previous == null)
                    {
                        using (var created = parent.NewPrevious()) SavePrevious(created, old);
                    }
                    else SavePrevious(previous, old);
                    at = 0;
                    needsNewline = false;
                }
                if (current.Length != at) current.SetLength(at);
                current.Position = at;
                if (needsNewline) current.WriteByte((byte)'\n');
                current.Write(append, 0, append.Length);
                current.Flush();
            }
        }

        private static void SavePrevious(FileStream previous, byte[] bytes)
        {
            previous.SetLength(0);
            previous.Position = 0;
            previous.Write(bytes, 0, bytes.Length);
            previous.Flush(true); // Preserve the full prior segment before reusing the current file.
        }

        // Open each single component relative to a verified directory handle. Parent handles disallow rename until the write finishes.
        private sealed class DirectoryGuard : IDisposable
        {
            private const uint ReadAttributes = 0x80, Traverse = 0x20, Synchronize = 0x100000;
            private const uint DirectoryOnly = 1, Synchronous = 0x20, FileOnly = 0x40, OpenReparse = 0x200000;
            private const uint Open = 1, Create = 2, OpenIf = 3;
            private const uint FileAccessMask = 0xC0000000; // GENERIC_READ | GENERIC_WRITE
            private readonly Stack<SafeFileHandle> chain = new Stack<SafeFileHandle>();
            private readonly string directory;

            internal DirectoryGuard(string directory)
            {
                this.directory = directory;
                string root = Path.GetPathRoot(directory);
                if (new DriveInfo(root).DriveType != DriveType.Fixed) throw new IOException();
                try
                {
                    var rootHandle = CreateFileW(root, ReadAttributes | Traverse, FileShare.ReadWrite, IntPtr.Zero,
                        3, OpenReparse | 0x02000000, IntPtr.Zero); // OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS
                    chain.Push(rootHandle);
                    Verify(rootHandle, root, true);
                    string path = root;
                    foreach (string part in directory.Substring(root.Length).Split('\\'))
                    {
                        path = Path.Combine(path, part);
                        uint disposition = String.Equals(path, directory, StringComparison.OrdinalIgnoreCase) ? OpenIf : Open;
                        var next = Relative(part, path, true, disposition, false);
                        chain.Push(next);
                    }
                }
                catch { Dispose(); throw; }
            }

            internal FileStream Log(string name, bool create)
            { return Stream(name, create ? OpenIf : Open, !create); }

            internal FileStream NewPrevious() { return Stream(PreviousFile, Create, false); }

            private FileStream Stream(string name, uint disposition, bool optional)
            {
                SafeFileHandle handle = Relative(name, Path.Combine(directory, name), false, disposition, optional);
                if (handle == null) return null;
                try { return new FileStream(handle, FileAccess.ReadWrite, 4096, false); }
                catch { handle.Dispose(); throw; }
            }

            private SafeFileHandle Relative(string name, string expected, bool folder, uint disposition, bool optional)
            {
                IntPtr chars = Marshal.StringToHGlobalUni(name);
                IntPtr pointer = IntPtr.Zero;
                try
                {
                    var unicode = new UnicodeName { Length = checked((ushort)(name.Length * 2)),
                        Capacity = checked((ushort)((name.Length + 1) * 2)), Text = chars };
                    pointer = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(UnicodeName)));
                    Marshal.StructureToPtr(unicode, pointer, false);
                    var attributes = new ObjectAttributes { Size = Marshal.SizeOf(typeof(ObjectAttributes)),
                        Root = chain.Peek().DangerousGetHandle(), Name = pointer, Flags = 0x1040 }; // DONT_REPARSE | CASE_INSENSITIVE
                    IoStatus io;
                    SafeFileHandle handle;
                    int status = NtCreateFile(out handle, Synchronize | (folder ? ReadAttributes | Traverse : FileAccessMask),
                        ref attributes, out io, IntPtr.Zero, 0x80, folder ? FileShare.ReadWrite : FileShare.Read,
                        disposition, OpenReparse | Synchronous | (folder ? DirectoryOnly : FileOnly), IntPtr.Zero, 0);
                    if (status < 0)
                    {
                        if (handle != null) handle.Dispose();
                        if (optional && (status == unchecked((int)0xC0000034) || status == unchecked((int)0xC000000F))) return null;
                        throw new IOException();
                    }
                    try { Verify(handle, expected, folder); return handle; }
                    catch { handle.Dispose(); throw; }
                }
                finally { if (pointer != IntPtr.Zero) Marshal.FreeHGlobal(pointer); Marshal.FreeHGlobal(chars); }
            }

            private static void Verify(SafeFileHandle handle, string expected, bool folder)
            {
                FileInfoNative info;
                if (handle == null || handle.IsInvalid || GetFileType(handle) != 1 || !GetFileInformationByHandle(handle, out info))
                    throw new IOException();
                const FileAttributes blocked = FileAttributes.ReparsePoint | FileAttributes.Device;
                FileAttributes attrs = (FileAttributes)info.Attributes;
                if ((attrs & blocked) != 0 || ((attrs & FileAttributes.Directory) != 0) != folder ||
                    (!folder && (info.Links != 1 || (attrs & FileAttributes.ReadOnly) != 0))) throw new IOException();
                var resolved = new StringBuilder(1024);
                uint size = GetFinalPathNameByHandleW(handle, resolved, (uint)resolved.Capacity, 0);
                if (size == 0 || size >= resolved.Capacity ||
                    !String.Equals(resolved.ToString(), @"\\?\" + expected, StringComparison.OrdinalIgnoreCase)) throw new IOException();
            }

            public void Dispose() { while (chain.Count != 0) chain.Pop().Dispose(); }

            [StructLayout(LayoutKind.Sequential)] private struct UnicodeName { internal ushort Length, Capacity; internal IntPtr Text; }
            [StructLayout(LayoutKind.Sequential)] private struct ObjectAttributes
            { internal int Size; internal IntPtr Root, Name; internal uint Flags; internal IntPtr Security, Quality; }
            [StructLayout(LayoutKind.Sequential)] private struct IoStatus { internal IntPtr Status, Information; }
            [StructLayout(LayoutKind.Sequential)] private struct FileInfoNative
            { internal uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WriteLow, WriteHigh, Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }
            [DllImport("ntdll.dll", ExactSpelling = true)] private static extern int NtCreateFile(out SafeFileHandle file, uint access,
                ref ObjectAttributes attributes, out IoStatus status, IntPtr size, uint fileAttributes, FileShare share,
                uint disposition, uint options, IntPtr ea, uint eaLength);
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern SafeFileHandle CreateFileW(
                string path, uint access, FileShare share, IntPtr security, uint disposition, uint flags, IntPtr template);
            [DllImport("kernel32.dll")] private static extern uint GetFileType(SafeFileHandle file);
            [DllImport("kernel32.dll")] private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoNative info);
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint GetFinalPathNameByHandleW(
                SafeFileHandle file, StringBuilder name, uint capacity, uint flags);
        }
    }
}
